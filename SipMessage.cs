using System.Text;

namespace SipCallLogger;

/// <summary>
/// The parts of a SIP message we need to follow a call.
/// SIP is a text protocol (like HTTP), so we can simply read the first line and a few headers.
/// </summary>
public sealed record SipMessage(
    bool IsRequest,
    string? Method,     // INVITE, BYE, CANCEL, … (requests only)
    int StatusCode,     // 180, 200, 486, … (responses only)
    string? Reason,     // "Ringing", "Busy Here", … (responses only)
    string CallId,
    string From,
    string To,
    string CSeqMethod,  // which request a response belongs to
    string? UserAgent,  // phone or PBX software, from User-Agent / Server header
    SdpInfo? Sdp)       // media description, if the message carries one
{
    private static readonly char[] UserEnd = ['@', ';', '>', ' '];

    public static SipMessage? TryParse(byte[] data)
    {
        if (data.Length < 12) return null; // keep-alives (\r\n) and other noise

        var text = Encoding.UTF8.GetString(data);
        var headerEnd = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var head = headerEnd >= 0 ? text[..headerEnd] : text;
        var body = headerEnd >= 0 ? text[(headerEnd + 4)..] : "";
        var lines = head.Split('\n');
        var firstLine = lines[0].Trim();

        bool isRequest;
        string? method = null, reason = null;
        int statusCode = 0;

        if (firstLine.StartsWith("SIP/2.0 ", StringComparison.OrdinalIgnoreCase))
        {
            // Response, e.g. "SIP/2.0 200 OK"
            isRequest = false;
            var parts = firstLine.Split(' ', 3);
            if (parts.Length < 2 || !int.TryParse(parts[1], out statusCode)) return null;
            reason = parts.Length > 2 ? parts[2] : null;
        }
        else
        {
            // Request, e.g. "INVITE sip:200@pbx.local SIP/2.0"
            var parts = firstLine.Split(' ');
            if (parts.Length < 3 || !parts[2].StartsWith("SIP/2.0", StringComparison.OrdinalIgnoreCase)) return null;
            isRequest = true;
            method = parts[0].ToUpperInvariant();
        }

        string? callId = null, from = null, to = null, cseq = null, userAgent = null;
        foreach (var rawLine in lines.Skip(1))
        {
            var line = rawLine.TrimEnd('\r');
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;

            var name = line[..colon].Trim().ToLowerInvariant();
            var value = line[(colon + 1)..].Trim();

            // SIP also allows short header names: i = Call-ID, f = From, t = To
            switch (name)
            {
                case "call-id" or "i":         callId ??= value; break;
                case "from" or "f":            from ??= value; break;
                case "to" or "t":              to ??= value; break;
                case "cseq":                   cseq ??= value; break;
                case "user-agent" or "server": userAgent ??= value; break;
            }
        }

        if (callId is null || from is null || to is null || cseq is null) return null;

        var cseqParts = cseq.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var cseqMethod = cseqParts.Length > 1 ? cseqParts[1].ToUpperInvariant() : "";

        return new SipMessage(isRequest, method, statusCode, reason, callId,
            ExtractParty(from), ExtractParty(to), cseqMethod, userAgent, SdpInfo.TryParse(body));
    }

    /// <summary>"Alice" &lt;sip:100@pbx.local&gt;;tag=abc  →  Alice (100)</summary>
    internal static string ExtractParty(string header)
    {
        string? displayName = null;
        var lt = header.IndexOf('<');
        if (lt > 0) displayName = header[..lt].Trim().Trim('"').Trim();

        var start = header.IndexOf("sip:", StringComparison.OrdinalIgnoreCase);
        var skip = 4;
        if (start < 0) { start = header.IndexOf("sips:", StringComparison.OrdinalIgnoreCase); skip = 5; }
        if (start < 0) { start = header.IndexOf("tel:", StringComparison.OrdinalIgnoreCase); skip = 4; }

        var user = header;
        if (start >= 0)
        {
            var rest = header[(start + skip)..];
            var end = rest.IndexOfAny(UserEnd);
            user = end >= 0 ? rest[..end] : rest;
        }

        return string.IsNullOrEmpty(displayName) ? user : $"{displayName} ({user})";
    }
}

/// <summary>
/// The audio part of an SDP body: where the sound (RTP) should be sent and which codecs are offered.
///
///   c=IN IP4 192.168.1.20          → connection address
///   m=audio 4000 RTP/AVP 8 0 101   → audio port + payload types in order of preference
///   a=rtpmap:101 telephone-event/8000
/// </summary>
public sealed record SdpInfo(string? ConnectionAddress, int? AudioPort, IReadOnlyList<string> Codecs, bool HasDtmf)
{
    // Payload types with a fixed meaning (RFC 3551), often sent without a=rtpmap
    private static readonly Dictionary<string, string> StaticPayloadTypes = new()
    {
        ["0"] = "PCMU", ["3"] = "GSM", ["4"] = "G723", ["8"] = "PCMA", ["9"] = "G722", ["18"] = "G729"
    };

    public string Summary =>
        $"{(Codecs.Count > 0 ? string.Join(", ", Codecs) : "keine Codecs")}{(HasDtmf ? " + DTMF" : "")}" +
        (AudioPort is { } port ? $" · RTP {ConnectionAddress ?? "?"}:{port}" : "");

    public static SdpInfo? TryParse(string body)
    {
        if (!body.Contains("v=0")) return null;

        string? connection = null;
        int? audioPort = null;
        var payloadTypes = new List<string>();
        var rtpMap = new Dictionary<string, string>();
        var inAudio = false;

        foreach (var rawLine in body.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length < 2 || line[1] != '=') continue;
            var value = line[2..];

            switch (line[0])
            {
                case 'c' when connection is null || inAudio: // media-level c= overrides session-level
                    var c = value.Split(' ');
                    if (c.Length >= 3) connection = c[2].Split('/')[0];
                    break;

                case 'm':
                    inAudio = value.StartsWith("audio ", StringComparison.OrdinalIgnoreCase);
                    if (inAudio && audioPort is null)
                    {
                        var m = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        if (m.Length >= 3 && int.TryParse(m[1], out var port)) audioPort = port;
                        payloadTypes.AddRange(m.Skip(3));
                    }
                    break;

                case 'a' when inAudio && value.StartsWith("rtpmap:", StringComparison.OrdinalIgnoreCase):
                    var map = value[7..];
                    var space = map.IndexOf(' ');
                    if (space > 0) rtpMap[map[..space]] = map[(space + 1)..];
                    break;
            }
        }

        var codecs = new List<string>();
        var dtmf = false;
        foreach (var pt in payloadTypes)
        {
            var name = rtpMap.TryGetValue(pt, out var mapped)
                ? mapped.Split('/')[0]
                : StaticPayloadTypes.GetValueOrDefault(pt, $"PT{pt}");

            if (name.Equals("telephone-event", StringComparison.OrdinalIgnoreCase)) dtmf = true;
            else if (!name.Equals("CN", StringComparison.OrdinalIgnoreCase)) codecs.Add(name);
        }

        return new SdpInfo(connection, audioPort, codecs, dtmf);
    }
}
