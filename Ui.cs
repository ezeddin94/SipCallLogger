namespace SipCallLogger;

/// <summary>Colored console output.</summary>
internal static class Ui
{
    private static readonly Lock Gate = new(); // capture runs on its own thread

    public static void Error(string text) => Line(text, ConsoleColor.Red);
    public static void Info(string text) => Line(text, ConsoleColor.Cyan);
    public static void Dim(string text) => Line(text, ConsoleColor.DarkGray);

    public static void Line(string text, ConsoleColor color)
    {
        lock (Gate)
        {
            Console.ForegroundColor = color;
            Console.WriteLine(text);
            Console.ResetColor();
        }
    }

    private static DateOnly? _lastDay;

    // Print a date header whenever a new day starts (caller holds the lock)
    private static void DateHeader(DateTime local)
    {
        var day = DateOnly.FromDateTime(local);
        if (day == _lastDay) return;
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine($"{(_lastDay is null ? "" : "\n")}── {local:dddd, dd.MM.yyyy} ──");
        Console.ResetColor();
        _lastDay = day;
    }

    /// <summary>One SIP message in detail mode (-v).</summary>
    public static void Detail(DateTime utc, string message, string route, string? sdp, string? userAgent)
    {
        lock (Gate)
        {
            var local = utc.ToLocalTime();
            DateHeader(local);
            Console.ForegroundColor = ConsoleColor.DarkGray;
            Console.WriteLine($"{local:HH:mm:ss.fff}    {message,-28} {route}");
            if (userAgent is not null) Console.WriteLine($"{"",16}{"",-28} Gerät: {userAgent}");
            if (sdp is not null)
            {
                Console.ForegroundColor = ConsoleColor.DarkCyan;
                Console.WriteLine($"{"",16}{"",-28} SDP: {sdp}");
            }
            Console.ResetColor();
        }
    }

    public static void CallEvent(DateTime utc, string icon, string who, string what, ConsoleColor color)
    {
        lock (Gate)
        {
            var local = utc.ToLocalTime();
            DateHeader(local);

            Console.ForegroundColor = ConsoleColor.DarkGray;
            Console.Write($"{local:HH:mm:ss}  ");
            Console.ResetColor();
            Console.Write($"{icon} {who,-40} ");
            Console.ForegroundColor = color;
            Console.WriteLine(what);
            Console.ResetColor();
        }
    }

    public static string StatusText(string status) => status switch
    {
        nameof(CallStatus.Completed) => "beendet",
        nameof(CallStatus.Missed)    => "verpasst",
        nameof(CallStatus.Rejected)  => "abgelehnt",
        nameof(CallStatus.Failed)    => "fehlgeschlagen",
        nameof(CallStatus.Cancelled) => "abgebrochen",
        nameof(CallStatus.Unreachable) => "nicht erreichbar",
        nameof(CallStatus.Active)    => "läuft",
        nameof(CallStatus.Ringing)   => "klingelt",
        _ => status
    };

    public static ConsoleColor StatusColor(string status) => status switch
    {
        nameof(CallStatus.Completed) => ConsoleColor.Green,
        nameof(CallStatus.Missed)    => ConsoleColor.Yellow,
        nameof(CallStatus.Rejected)  => ConsoleColor.Magenta,
        nameof(CallStatus.Failed)    => ConsoleColor.Red,
        nameof(CallStatus.Cancelled) => ConsoleColor.DarkYellow,
        nameof(CallStatus.Unreachable) => ConsoleColor.Red,
        _ => ConsoleColor.Gray
    };

    public static string Duration(double? seconds) =>
        seconds is { } s ? TimeSpan.FromSeconds(Math.Round(s)).ToString(s >= 3600 ? @"h\:mm\:ss" : @"mm\:ss") : "–";

    public static string Bar(int value, int max, int width = 20) =>
        max <= 0 ? "" : new string('█', Math.Max(1, (int)Math.Round(value * (double)width / max)));
}
