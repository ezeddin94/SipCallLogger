using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;

namespace SipCallLogger;

public sealed record StoredCall(
    string Caller, string Callee, DateTime StartedUtc, double? DurationSeconds, string Status, int? SipCode, string? Codec);

public sealed record CallStats(
    int Total,
    IReadOnlyList<(string Status, int Count)> ByStatus,
    double AverageTalkSeconds,
    double TotalTalkSeconds,
    IReadOnlyList<(string Caller, int Count)> TopCallers,
    IReadOnlyList<(string Day, int Count)> PerDay);

/// <summary>Stores finished calls in a local SQLite file (calls.db).</summary>
public sealed class CallRepository : IDisposable
{
    private readonly SqliteConnection _db;

    public CallRepository(string path)
    {
        _db = new SqliteConnection($"Data Source={path}");
        _db.Open();
        using var cmd = _db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS calls (
                id           INTEGER PRIMARY KEY AUTOINCREMENT,
                call_id      TEXT    NOT NULL UNIQUE,
                caller       TEXT    NOT NULL,
                callee       TEXT    NOT NULL,
                started_utc  TEXT    NOT NULL,
                answered_utc TEXT,
                ended_utc    TEXT,
                duration_s   REAL,
                status       TEXT    NOT NULL,
                sip_code     INTEGER,
                codec        TEXT,
                user_agent   TEXT
            );
            """;
        cmd.ExecuteNonQuery();

        // Databases created by older versions lack the newer columns
        AddColumnIfMissing("codec", "TEXT");
        AddColumnIfMissing("user_agent", "TEXT");
    }

    private void AddColumnIfMissing(string column, string type)
    {
        using var check = _db.CreateCommand();
        check.CommandText = "SELECT COUNT(*) FROM pragma_table_info('calls') WHERE name = $name;";
        check.Parameters.AddWithValue("$name", column);
        if ((long)check.ExecuteScalar()! > 0) return;

        using var alter = _db.CreateCommand();
        alter.CommandText = $"ALTER TABLE calls ADD COLUMN {column} {type};";
        alter.ExecuteNonQuery();
    }

    /// <summary>Saves a call. Returns false if it was already in the database.</summary>
    public bool Save(CallRecord call)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = """
            INSERT OR IGNORE INTO calls
                (call_id, caller, callee, started_utc, answered_utc, ended_utc, duration_s, status, sip_code, codec, user_agent)
            VALUES
                ($callId, $caller, $callee, $started, $answered, $ended, $duration, $status, $sipCode, $codec, $userAgent);
            """;
        cmd.Parameters.AddWithValue("$callId", call.CallId);
        cmd.Parameters.AddWithValue("$caller", call.From);
        cmd.Parameters.AddWithValue("$callee", call.To);
        cmd.Parameters.AddWithValue("$started", call.StartedUtc.ToString("o"));
        cmd.Parameters.AddWithValue("$answered", (object?)call.AnsweredUtc?.ToString("o") ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ended", (object?)call.EndedUtc?.ToString("o") ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$duration", (object?)call.Duration?.TotalSeconds ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$status", call.Status.ToString());
        cmd.Parameters.AddWithValue("$sipCode", (object?)call.SipCode ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$codec", (object?)call.Codec ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$userAgent", (object?)call.UserAgent ?? DBNull.Value);
        return cmd.ExecuteNonQuery() > 0;
    }

    public IReadOnlyList<StoredCall> Recent(int limit)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = """
            SELECT caller, callee, started_utc, duration_s, status, sip_code, codec
            FROM calls ORDER BY started_utc DESC LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", limit);
        return ReadCalls(cmd);
    }

    public CallStats Stats()
    {
        var total = (int)Scalar<long>("SELECT COUNT(*) FROM calls;");

        var byStatus = Pairs("SELECT status, COUNT(*) FROM calls GROUP BY status ORDER BY COUNT(*) DESC;");
        var topCallers = Pairs("SELECT caller, COUNT(*) FROM calls GROUP BY caller ORDER BY COUNT(*) DESC LIMIT 5;");
        var perDay = Pairs("""
            SELECT substr(started_utc, 1, 10) AS day, COUNT(*) FROM calls
            GROUP BY day ORDER BY day DESC LIMIT 7;
            """);

        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT AVG(duration_s), SUM(duration_s) FROM calls WHERE status = 'Completed';";
        using var r = cmd.ExecuteReader();
        r.Read();
        var avg = r.IsDBNull(0) ? 0 : r.GetDouble(0);
        var sum = r.IsDBNull(1) ? 0 : r.GetDouble(1);

        return new CallStats(total, byStatus, avg, sum, topCallers, perDay);
    }

    /// <summary>Writes all calls to a CSV file (opens in Excel). Returns the number of rows.</summary>
    public int ExportCsv(string path)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = """
            SELECT caller, callee, started_utc, duration_s, status, sip_code, codec
            FROM calls ORDER BY started_utc;
            """;
        var calls = ReadCalls(cmd);

        var csv = new StringBuilder();
        csv.AppendLine("caller;callee;started_local;duration_seconds;status;sip_code;codec");
        foreach (var c in calls)
        {
            csv.AppendLine(string.Join(';',
                Escape(c.Caller),
                Escape(c.Callee),
                c.StartedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                c.DurationSeconds?.ToString("0", CultureInfo.InvariantCulture) ?? "",
                c.Status,
                c.SipCode?.ToString(CultureInfo.InvariantCulture) ?? "",
                c.Codec ?? ""));
        }
        // UTF-8 with BOM so Excel shows umlauts correctly
        File.WriteAllText(path, csv.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        return calls.Count;

        static string Escape(string value) => $"\"{value.Replace("\"", "\"\"")}\"";
    }

    public void Dispose() => _db.Dispose();

    // ─── Helpers ─────────────────────────────────────────────────────────────────────

    private static List<StoredCall> ReadCalls(SqliteCommand cmd)
    {
        var result = new List<StoredCall>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            result.Add(new StoredCall(
                r.GetString(0),
                r.GetString(1),
                DateTime.Parse(r.GetString(2), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                r.IsDBNull(3) ? null : r.GetDouble(3),
                r.GetString(4),
                r.IsDBNull(5) ? null : r.GetInt32(5),
                r.IsDBNull(6) ? null : r.GetString(6)));
        }
        return result;
    }

    private T Scalar<T>(string sql)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        return (T)cmd.ExecuteScalar()!;
    }

    private List<(string, int)> Pairs(string sql)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        var list = new List<(string, int)>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add((r.GetString(0), r.GetInt32(1)));
        return list;
    }
}
