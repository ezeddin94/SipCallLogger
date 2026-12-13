# 📞 SIP Call Logger

A **network call logger for SIP / VoIP**, written in **C# / .NET 10**.
It listens to SIP signalling on the network (like a tiny, specialised Wireshark), follows every call from `INVITE` to `BYE`, and stores a clean call history in a local **SQLite** database, with statistics and CSV export.

Works with **any SIP phone or PBX** on the network (Asterisk, FreePBX, 3CX, softphones, …). No changes to the phones needed.

![.NET](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white)
![C#](https://img.shields.io/badge/C%23-512BD4?logo=dotnet&logoColor=white)
![SIP](https://img.shields.io/badge/SIP%20%2F%20VoIP-2E7D32)
![SQLite](https://img.shields.io/badge/SQLite-003B57?logo=sqlite&logoColor=white)

## ✨ Features

- 🎧 **Live capture** of SIP traffic (UDP and TCP, port 5060 or any port)
- 📂 **Analyse Wireshark recordings** (`.pcap`), handy for troubleshooting
- 🔁 **Call state machine:** answered, cancelled, missed, rejected, unreachable and failed calls, incl. auth retries (401/407) and SIP timeouts
- 🔍 **Detail mode (`-v`):** every SIP message with addresses, the phone/PBX software and the **SDP** (offered codecs, DTMF, RTP address and port)
- 🎵 **Codec per call:** the negotiated audio codec (PCMA, PCMU, G722, Opus …) is stored with each call
- 🖧 **Automatic network card selection:** picks the real adapter, skips virtual/VPN ones
- 💾 **SQLite history:** every finished call with caller, callee, start time, talk time, status, SIP code, codec and device
- 📊 **Statistics:** calls by status, average/total talk time, top callers, calls per day
- 📤 **CSV export** that opens directly in Excel

## 🖥️ Demo

```text
> dotnet run -- read samples/demo.pcap -v

── Donnerstag, 10.12.2026 ──
09:02:10.000    → INVITE                     192.168.1.100:5060 → 192.168.1.10:5060
                                             Gerät: PhonerLite 3.27
                                             SDP: PCMA, PCMU, G722 + DTMF · RTP 192.168.1.100:40100
09:02:10  ☎ Ez Eddin (100) → 200                     klingelt …
09:02:10.500    ← 180 Ringing                192.168.1.10:5060 → 192.168.1.100:5060
09:02:16.000    ← 200 OK                     192.168.1.10:5060 → 192.168.1.100:5060
                                             Gerät: Linphone/5.2
                                             SDP: PCMA + DTMF · RTP 192.168.1.200:50200
09:02:16  📞 Ez Eddin (100) → 200                     angenommen (PCMA)
09:03:51  ✔ Ez Eddin (100) → 200                     beendet nach 01:35
10:15:00  ☎ Lager (101) → 200                        klingelt …
10:15:18  ✔ Lager (101) → 200                        abgebrochen
11:40:00  ☎ Empfang (102) → 300                      klingelt …
11:40:03  ✔ Empfang (102) → 300                      abgelehnt (486)
…

📋 demo.pcap: 58 SIP-Pakete, 10 Anrufe

  beendet           5  ██████████
  abgebrochen       2  ████
  abgelehnt         2  ████
  nicht erreichbar  1  ██
```

(The console output is in German; the code and docs are in English.)

## 🚀 Getting started

**Requirements**
- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- Windows: [Npcap](https://npcap.com) (tick *"WinPcap API-compatible mode"*; already installed if you use Wireshark or Nmap)
- Linux: `libpcap` (`sudo apt install libpcap-dev`)

```bash
git clone https://github.com/ezeddin94/SipCallLogger.git
cd SipCallLogger

# Try it without a phone: analyse the included demo recording
dotnet run -- read samples/demo.pcap
dotnet run -- stats
```

**Live capture** (run the terminal as administrator / with sudo):

```bash
dotnet run -- list          # show network interfaces
dotnet run -- capture       # picks the network card automatically, stop with Ctrl+C
dotnet run -- capture -v    # same, with every SIP message and SDP details
```

## ⌨️ Commands

| Command | Description |
|---|---|
| `list` | Show network interfaces |
| `capture [nr]` | Capture live (card chosen automatically if no number) |
| `read <file.pcap>` | Analyse a Wireshark/tcpdump recording |
| `calls [count]` | Show the latest calls |
| `stats` | Show statistics |
| `export [file.csv]` | Export all calls as CSV |

Options: `-v` (detail mode), `--port <nr>` (default `5060`), `--db <file>` (default `calls.db`)

**Call states**

| Status | Meaning | SIP |
|---|---|---|
| completed | answered and hung up | `200 OK` … `BYE` |
| cancelled | caller hung up before answer | `CANCEL` / `487` |
| missed | nobody answered | `408`, `480`, ringing > 3 min |
| rejected | busy or declined | `486`, `600`, `603` |
| unreachable | no reply at all | no response within 32 s (SIP Timer B) |
| failed | other errors | e.g. `404`, `503` |

## 🧩 How it works

```
 Network ──► SharpPcap (Npcap/libpcap, filter "port 5060")
                │
                ▼
          SipMessage.TryParse     reads first line + Call-ID / From / To / CSeq
                │
                ▼
          CallTracker             state machine per Call-ID
                │                 INVITE → 180 Ringing → 200 OK → BYE
                ▼
          CallRepository          SQLite: calls.db  ──►  stats / CSV export
```

| File | Role |
|---|---|
| `Program.cs` | Commands, packet capture, console output |
| `SipMessage.cs` | Minimal SIP parser (incl. compact headers `i:`, `f:`, `t:`) |
| `CallTracker.cs` | Call state machine and status mapping (486 → rejected, 487 → cancelled, timeouts, …) |
| `CallRepository.cs` | SQLite storage, statistics, CSV export |
| `samples/demo.pcap` | Generated recording with 10 example calls incl. SDP |

## ⚠️ Legal note

Only capture traffic on networks you own or are explicitly allowed to monitor. Recording other people's call metadata without permission may be illegal (e.g. under GDPR / §88 TKG in Germany). This tool only reads **signalling** (who called whom and when), never audio.

## 🛣️ Ideas for next steps

- [ ] Web dashboard (ASP.NET Core + charts)
- [ ] Reconstruct SIP messages split across several TCP segments
- [ ] Alerts for missed calls (e-mail / Teams)
- [ ] Call quality (RTP packet loss and jitter)
