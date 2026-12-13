namespace SipCallLogger;

public enum CallStatus
{
    Ringing,
    Active,
    Completed,   // answered and hung up normally
    Missed,      // callee did not answer (no reply in time, 408/480, ring timeout)
    Rejected,    // callee declined or was busy (486/600/603)
    Failed,      // other errors (404, 503, …)
    Cancelled,   // caller hung up before the call was answered (CANCEL / 487)
    Unreachable  // no response at all to the INVITE
}

public sealed class CallRecord
{
    public required string CallId { get; init; }
    public required string From { get; init; }
    public required string To { get; init; }
    public required DateTime StartedUtc { get; init; }
    public DateTime? AnsweredUtc { get; set; }
    public DateTime? EndedUtc { get; set; }
    public CallStatus Status { get; set; } = CallStatus.Ringing;
    public int? SipCode { get; set; }

    /// <summary>True once any response to the INVITE was seen (100 Trying, 180 Ringing, …).</summary>
    public bool GotResponse { get; set; }

    /// <summary>True if the call was closed by a timeout instead of a SIP message.</summary>
    public bool TimedOut { get; set; }

    /// <summary>Negotiated audio codec, taken from the SDP of the 200 OK (e.g. "PCMA", "opus").</summary>
    public string? Codec { get; set; }

    /// <summary>Software of the calling phone (User-Agent header of the INVITE).</summary>
    public string? UserAgent { get; set; }

    /// <summary>Talk time: from answer to hang-up.</summary>
    public TimeSpan? Duration => AnsweredUtc is { } a && EndedUtc is { } e ? e - a : null;
}

/// <summary>
/// Follows calls by their Call-ID, like a small state machine:
///
///   INVITE ──► Ringing ──200 OK──► Active ──BYE──► Completed
///                 │
///                 ├── CANCEL / 487 (caller hung up) ─────► Cancelled
///                 ├── 408 / 480 / ring timeout ──────────► Missed
///                 ├── 486 Busy / 603 Decline ────────────► Rejected
///                 ├── no response at all (32 s) ─────────► Unreachable
///                 └── other error ───────────────────────► Failed
///
/// Thread-safe: live capture and the timeout timer call it from different threads.
/// </summary>
public sealed class CallTracker
{
    /// <summary>SIP Timer B: a caller gives up after 64 × 500 ms without any response.</summary>
    public static readonly TimeSpan NoResponseTimeout = TimeSpan.FromSeconds(32);

    /// <summary>Longest time a call may ring before we count it as missed.</summary>
    public static readonly TimeSpan RingTimeout = TimeSpan.FromMinutes(3);

    private readonly Dictionary<string, CallRecord> _open = new();
    private readonly HashSet<string> _finished = new(); // ignore late retransmissions
    private readonly Lock _gate = new();

    public event Action<CallRecord>? CallStarted;
    public event Action<CallRecord>? CallAnswered;
    public event Action<CallRecord>? CallEnded;

    public int OpenCalls
    {
        get { lock (_gate) return _open.Count; }
    }

    public void Process(SipMessage message, DateTime timestampUtc)
    {
        lock (_gate)
        {
            ExpireLocked(timestampUtc);
            if (message.IsRequest) HandleRequest(message, timestampUtc);
            else HandleResponse(message, timestampUtc);
        }
    }

    /// <summary>Closes calls that have been waiting too long. Call regularly during live capture.</summary>
    public void Expire(DateTime nowUtc)
    {
        lock (_gate) ExpireLocked(nowUtc);
    }

    private void ExpireLocked(DateTime nowUtc)
    {
        foreach (var call in _open.Values.ToList())
        {
            if (call.AnsweredUtc is not null) continue; // a running conversation can take as long as it likes

            if (!call.GotResponse && nowUtc - call.StartedUtc > NoResponseTimeout)
                Finish(call, CallStatus.Unreachable, call.StartedUtc + NoResponseTimeout, timedOut: true);
            else if (nowUtc - call.StartedUtc > RingTimeout)
                Finish(call, CallStatus.Missed, call.StartedUtc + RingTimeout, timedOut: true);
        }
    }

    private void HandleRequest(SipMessage msg, DateTime ts)
    {
        switch (msg.Method)
        {
            case "INVITE":
                // A second INVITE with the same Call-ID is a retransmission, re-INVITE or auth retry
                if (_open.ContainsKey(msg.CallId) || _finished.Contains(msg.CallId)) return;
                var newCall = new CallRecord
                {
                    CallId = msg.CallId, From = msg.From, To = msg.To, StartedUtc = ts,
                    UserAgent = msg.UserAgent
                };
                _open[msg.CallId] = newCall;
                CallStarted?.Invoke(newCall);
                break;

            case "CANCEL":
                if (_open.TryGetValue(msg.CallId, out var cancelled) && cancelled.AnsweredUtc is null)
                    Finish(cancelled, CallStatus.Cancelled, ts);
                break;

            case "BYE":
                if (_open.TryGetValue(msg.CallId, out var ended))
                    Finish(ended, ended.AnsweredUtc is null ? CallStatus.Cancelled : CallStatus.Completed, ts);
                break;
        }
    }

    private void HandleResponse(SipMessage msg, DateTime ts)
    {
        if (msg.CSeqMethod != "INVITE" || !_open.TryGetValue(msg.CallId, out var call)) return;

        call.GotResponse = true;

        // 401/407: the phone has to log in first and will send the INVITE again
        if (msg.StatusCode is 401 or 407) return;

        if (msg.StatusCode is >= 200 and < 300)
        {
            if (call.AnsweredUtc is null)
            {
                // The answer's first codec is the one both sides will actually use
                if (msg.Sdp?.Codecs.FirstOrDefault() is { } codec) call.Codec = codec;
                call.AnsweredUtc = ts;
                call.Status = CallStatus.Active;
                CallAnswered?.Invoke(call);
            }
        }
        else if (msg.StatusCode >= 300 && call.AnsweredUtc is null)
        {
            call.SipCode = msg.StatusCode;
            var status = msg.StatusCode switch
            {
                486 or 600 or 603 => CallStatus.Rejected,
                487 => CallStatus.Cancelled,
                408 or 480 => CallStatus.Missed,
                _ => CallStatus.Failed
            };
            Finish(call, status, ts);
        }
    }

    private void Finish(CallRecord call, CallStatus status, DateTime ts, bool timedOut = false)
    {
        call.Status = status;
        call.EndedUtc = ts;
        call.TimedOut = timedOut;
        _open.Remove(call.CallId);
        _finished.Add(call.CallId);
        CallEnded?.Invoke(call);
    }
}
