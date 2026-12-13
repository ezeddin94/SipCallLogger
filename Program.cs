using System.Net;
using System.Net.Sockets;
using System.Text;
using PacketDotNet;
using SharpPcap;
using SharpPcap.LibPcap;
using SipCallLogger;

Console.OutputEncoding = Encoding.UTF8;

var command = args.Length > 0 ? args[0].ToLowerInvariant() : "help";
var dbPath = GetOption("--db") ?? "calls.db";
var sipPort = int.TryParse(GetOption("--port"), out var port) ? port : 5060;
var verbose = args.Contains("-v") || args.Contains("--verbose");
var sipSeen = false;

try
{
    return command switch
    {
        "list"    => ListInterfaces(),
        "capture" => CaptureLive(),
        "read"    => ReadFile(),
        "calls"   => ShowCalls(),
        "stats"   => ShowStats(),
        "export"  => Export(),
        _         => Help()
    };
}
catch (Exception ex) when (ex is DllNotFoundException || ex.InnerException is DllNotFoundException)
{
    Ui.Error("Npcap wurde nicht gefunden. Installiere es von https://npcap.com");
    Ui.Error("(bei der Installation „WinPcap API-compatible mode“ anhaken).");
    return 1;
}

// ─── Commands ────────────────────────────────────────────────────────────────────────

int ListInterfaces()
{
    var devices = CaptureDeviceList.Instance;
    if (devices.Count == 0)
    {
        Ui.Error("Keine Netzwerkkarten gefunden. Ist Npcap installiert? Ggf. als Administrator starten.");
        return 1;
    }

    var recommended = RecommendedDevice(devices);
    Ui.Info("Netzwerkkarten:");
    for (var i = 0; i < devices.Count; i++)
    {
        var device = devices[i];
        var ips = string.Join(", ", IPv4Addresses(device));
        Console.ForegroundColor = i == recommended ? ConsoleColor.Green : ConsoleColor.Gray;
        Console.WriteLine($"  [{i}] {device.Description ?? device.Name}{(i == recommended ? "   ★ empfohlen" : "")}");
        Console.ResetColor();
        if (ips.Length > 0) Ui.Dim($"       IP: {ips}");
    }
    Ui.Dim("\nStarten mit:  dotnet run -- capture            (wählt ★ automatisch)");
    Ui.Dim("        oder:  dotnet run -- capture <Nummer>");
    return 0;
}

int CaptureLive()
{
    var devices = CaptureDeviceList.Instance;
    int index;
    var choice = Positional(0);

    if (choice is null)
    {
        // No number given: pick the real network card (with an IPv4 address, not virtual)
        if (RecommendedDevice(devices) is not { } auto)
        {
            Ui.Error("Keine passende Netzwerkkarte gefunden. Siehe:  dotnet run -- list");
            return 1;
        }
        index = auto;
        Ui.Dim($"Netzwerkkarte automatisch gewählt: [{index}]");
    }
    else if (!int.TryParse(choice, out index))
    {
        Ui.Error("Die Netzwerkkarte bitte als Nummer angeben, z. B.:  dotnet run -- capture 2");
        Ui.Dim("Die Nummern zeigt:  dotnet run -- list");
        return 1;
    }

    if (index < 0 || index >= devices.Count)
    {
        Ui.Error($"Netzwerkkarte {index} gibt es nicht. Siehe:  dotnet run -- list");
        return 1;
    }

    using var repo = new CallRepository(dbPath);
    var tracker = CreateTracker(repo);
    var device = devices[index];

    device.OnPacketArrival += (_, e) => HandlePacket(e.GetPacket(), tracker);
    device.Open(DeviceModes.Promiscuous, 1000);
    device.Filter = $"port {sipPort}";

    var deviceIps = string.Join(", ", IPv4Addresses(device));
    Ui.Info($"Lausche auf SIP (Port {sipPort}) an: {device.Description ?? device.Name}"
            + (deviceIps.Length > 0 ? $"  [{deviceIps}]" : ""));
    Ui.Dim($"Anrufe werden in {Path.GetFullPath(dbPath)} gespeichert. Beenden mit Strg+C.\n");

    using var stop = new ManualResetEventSlim();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Set(); };

    // Close calls that never get an answer (no response / ringing too long)
    using var expiry = new Timer(_ => tracker.Expire(DateTime.UtcNow), null, 5000, 5000);

    device.StartCapture();
    stop.Wait();
    device.StopCapture();
    device.Close();

    if (tracker.OpenCalls > 0)
        Ui.Dim($"{tracker.OpenCalls} Anruf(e) liefen beim Beenden noch und wurden nicht gespeichert.");
    return 0;
}

int ReadFile()
{
    var path = Positional(0);
    if (path is null || !File.Exists(path))
    {
        Ui.Error("Bitte eine .pcap-Datei angeben, z. B.:  dotnet run -- read samples/demo.pcap");
        return 1;
    }

    using var repo = new CallRepository(dbPath);
    var tracker = CreateTracker(repo);

    using var reader = new CaptureFileReaderDevice(path);
    reader.Open();
    reader.Filter = $"port {sipPort}";

    var packets = 0;
    var finished = new List<CallRecord>();
    tracker.CallEnded += finished.Add;

    while (reader.GetNextPacket(out PacketCapture e) == GetPacketStatus.PacketRead)
    {
        packets++;
        HandlePacket(e.GetPacket(), tracker);
    }
    reader.Close();

    // Summary of this file
    Ui.Info($"\n📋 {Path.GetFileName(path)}: {packets} SIP-Pakete, {finished.Count} Anrufe\n");
    foreach (var group in finished.GroupBy(c => c.Status).OrderByDescending(g => g.Count()))
    {
        var status = group.Key.ToString();
        Ui.Line($"  {Ui.StatusText(status),-15} {group.Count(),3}  {Ui.Bar(group.Count(), finished.Count)}", Ui.StatusColor(status));
    }
    var talk = finished.Where(c => c.Duration is not null).Select(c => c.Duration!.Value.TotalSeconds).ToList();
    if (talk.Count > 0)
        Console.WriteLine($"\n  Gesprächszeit gesamt {Ui.Duration(talk.Sum())}, Durchschnitt {Ui.Duration(talk.Average())}");
    if (tracker.OpenCalls > 0)
        Ui.Dim($"  {tracker.OpenCalls} Anruf(e) ohne Ende in der Aufzeichnung (nicht gespeichert)");

    Ui.Dim($"\nGespeichert in {Path.GetFullPath(dbPath)}");
    Ui.Dim("Weiter mit:  calls (Anrufliste)  ·  stats (Statistik)  ·  export (CSV für Excel)");
    return 0;
}

int ShowCalls()
{
    var limit = int.TryParse(Positional(0), out var n) ? n : 20;
    using var repo = new CallRepository(dbPath);
    var calls = repo.Recent(limit);
    if (calls.Count == 0)
    {
        Ui.Dim("Noch keine Anrufe gespeichert.");
        return 0;
    }

    Ui.Info($"Letzte {calls.Count} Anrufe:\n");
    Ui.Dim($"  {"Zeit",-17} {"Von",-26} {"An",-26} {"Dauer",7}  {"Codec",-7} Status");
    foreach (var c in calls)
    {
        Console.Write($"  {c.StartedUtc.ToLocalTime():dd.MM.yy HH:mm}    {Shorten(c.Caller, 26),-26} {Shorten(c.Callee, 26),-26} {Ui.Duration(c.DurationSeconds),7}  {c.Codec ?? "–",-7} ");
        Ui.Line(Ui.StatusText(c.Status) + (c.SipCode is { } code ? $" ({code})" : ""), Ui.StatusColor(c.Status));
    }
    return 0;
}

int ShowStats()
{
    using var repo = new CallRepository(dbPath);
    var stats = repo.Stats();
    if (stats.Total == 0)
    {
        Ui.Dim("Noch keine Anrufe gespeichert.");
        return 0;
    }

    Ui.Info($"📊 Statistik ({stats.Total} Anrufe)\n");

    Ui.Dim("Nach Status");
    foreach (var (status, count) in stats.ByStatus)
        Ui.Line($"  {Ui.StatusText(status),-15} {count,4}  {Ui.Bar(count, stats.Total)}", Ui.StatusColor(status));

    Ui.Dim("\nGesprächszeit (beendete Anrufe)");
    Console.WriteLine($"  Durchschnitt   {Ui.Duration(stats.AverageTalkSeconds)}");
    Console.WriteLine($"  Gesamt         {Ui.Duration(stats.TotalTalkSeconds)}");

    Ui.Dim("\nTop-Anrufer");
    var topMax = stats.TopCallers.Count > 0 ? stats.TopCallers[0].Count : 0;
    foreach (var (caller, count) in stats.TopCallers)
        Console.WriteLine($"  {Shorten(caller, 26),-26} {count,4}  {Ui.Bar(count, topMax, 15)}");

    Ui.Dim("\nAnrufe pro Tag (UTC)");
    var dayMax = stats.PerDay.Count > 0 ? stats.PerDay.Max(d => d.Count) : 0;
    foreach (var (day, count) in stats.PerDay)
        Console.WriteLine($"  {day}     {count,4}  {Ui.Bar(count, dayMax, 15)}");
    return 0;
}

int Export()
{
    var path = Positional(0) ?? "calls.csv";
    using var repo = new CallRepository(dbPath);
    var rows = repo.ExportCsv(path);
    Ui.Info($"{rows} Anrufe exportiert nach {Path.GetFullPath(path)}");
    return 0;
}

int Help()
{
    Ui.Line("SIP Call Logger: zeichnet SIP-Anrufe im Netzwerk auf\n", ConsoleColor.Magenta);
    Console.WriteLine("  dotnet run -- list                   Netzwerkkarten anzeigen");
    Console.WriteLine("  dotnet run -- capture [nr]           Live mitschneiden (ohne Nr: Karte automatisch, Strg+C beendet)");
    Console.WriteLine("  dotnet run -- read <datei.pcap>      Wireshark-Mitschnitt auswerten");
    Console.WriteLine("  dotnet run -- calls [anzahl]         Letzte Anrufe anzeigen");
    Console.WriteLine("  dotnet run -- stats                  Statistik");
    Console.WriteLine("  dotnet run -- export [datei.csv]     Als CSV exportieren (Excel)");
    Ui.Dim("\nOptionen:  -v           Details: jede SIP-Nachricht, Gerät, SDP (Codecs, RTP-Adresse)");
    Ui.Dim("           --port <nr>  SIP-Port (Standard 5060)");
    Ui.Dim("           --db <datei> Datenbank (Standard calls.db)");
    Ui.Dim("Zum Ausprobieren ohne Telefon:  dotnet run -- read samples/demo.pcap");
    return 0;
}

// ─── Packet handling ─────────────────────────────────────────────────────────────────────

void HandlePacket(RawCapture raw, CallTracker tracker)
{
    Packet packet;
    try { packet = raw.GetPacket(); }
    catch { return; } // broken packet

    var payload = packet.Extract<UdpPacket>()?.PayloadData
               ?? packet.Extract<TcpPacket>()?.PayloadData;
    if (payload is null || payload.Length == 0) return;

    var message = SipMessage.TryParse(payload);
    if (message is null) return;

    if (!sipSeen)
    {
        sipSeen = true;
        Ui.Dim("✓ SIP-Verkehr erkannt");
    }
    if (verbose) PrintDetail(message, packet, raw.Timeval.Date);
    tracker.Process(message, raw.Timeval.Date);
}

// Detail mode (-v): every SIP message with addresses, device and SDP
void PrintDetail(SipMessage message, Packet packet, DateTime timestampUtc)
{
    var ip = packet.Extract<IPPacket>();
    var udp = packet.Extract<UdpPacket>();
    var tcp = packet.Extract<TcpPacket>();
    var sourcePort = udp?.SourcePort ?? tcp?.SourcePort;
    var destinationPort = udp?.DestinationPort ?? tcp?.DestinationPort;
    var route = ip is null ? "" : $"{ip.SourceAddress}:{sourcePort} → {ip.DestinationAddress}:{destinationPort}";

    var text = message.IsRequest
        ? $"→ {message.Method}"
        : $"← {message.StatusCode} {message.Reason}" + (message.CSeqMethod != "INVITE" ? $" ({message.CSeqMethod})" : "");

    // Only show the device for the first INVITE and for answers, not for every retransmission
    var showDevice = message.Method == "INVITE" || message.StatusCode is >= 200 and < 300;
    Ui.Detail(timestampUtc, Shorten(text, 28), route, message.Sdp?.Summary, showDevice ? message.UserAgent : null);
}

// ─── Network card helpers ──────────────────────────────────────────────────────────────────

static List<IPAddress> IPv4Addresses(ILiveDevice device) =>
    device is LibPcapLiveDevice live
        ? live.Addresses
            .Select(a => a.Addr?.ipAddress)
            .Where(ip => ip is not null && ip.AddressFamily == AddressFamily.InterNetwork)
            .Select(ip => ip!)
            .ToList()
        : new List<IPAddress>();

// The first card with a real IPv4 address that is not a virtual/VPN/Bluetooth adapter
static int? RecommendedDevice(CaptureDeviceList devices)
{
    string[] virtualNames = ["miniport", "virtual", "hyper-v", "vmware", "virtualbox", "bluetooth", "loopback", "vpn", "tap-", "wsl"];
    int? fallback = null;
    for (var i = 0; i < devices.Count; i++)
    {
        var usable = IPv4Addresses(devices[i])
            .Any(ip => !IPAddress.IsLoopback(ip) && !ip.ToString().StartsWith("169.254."));
        if (!usable) continue;

        var name = (devices[i].Description ?? devices[i].Name).ToLowerInvariant();
        if (!virtualNames.Any(v => name.Contains(v))) return i;
        fallback ??= i;
    }
    return fallback;
}

CallTracker CreateTracker(CallRepository repo)
{
    var tracker = new CallTracker();
    tracker.CallStarted += c =>
        Ui.CallEvent(c.StartedUtc, "☎", $"{c.From} → {c.To}", "klingelt …", ConsoleColor.DarkYellow);
    tracker.CallAnswered += c =>
        Ui.CallEvent(c.AnsweredUtc!.Value, "📞", $"{c.From} → {c.To}",
            "angenommen" + (c.Codec is null ? "" : $" ({c.Codec})"), ConsoleColor.Cyan);
    tracker.CallEnded += c =>
    {
        repo.Save(c);
        var status = c.Status.ToString();
        var detail = c.Duration is { } d ? $" nach {Ui.Duration(d.TotalSeconds)}"
                   : c.SipCode is { } code ? $" ({code})"
                   : c.TimedOut ? " (Timeout)" : "";
        Ui.CallEvent(c.EndedUtc!.Value, "✔", $"{c.From} → {c.To}", Ui.StatusText(status) + detail, Ui.StatusColor(status));
    };
    return tracker;
}

// ─── Argument helpers ──────────────────────────────────────────────────────────────────────

string? GetOption(string name)
{
    var i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}

// Arguments after the command that are not --options
string? Positional(int index)
{
    var values = new List<string>();
    for (var i = 1; i < args.Length; i++)
    {
        if (args[i] is "-v" or "--verbose") continue;      // flag without value
        if (args[i].StartsWith("--")) { i++; continue; }  // option with value
        values.Add(args[i]);
    }
    return index < values.Count ? values[index] : null;
}

static string Shorten(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
