

using IVRAgent.Voice.Brain;

namespace IVRAgent.Voice.Calls;

// What the rest of the code says about one call: "this checkpoint was reached", "this was said", "this broke".
// It writes into the call's record and puts a CHECKPOINT line in the daily log for each checkpoint, tagged
// [twilio:xxxxxx] like every other line of the call. Safe to use from several threads. CallTrace.Off does nothing,
// for code that runs without a call record (the text test endpoint and most tests).
public sealed class CallTrace
{
    public static readonly CallTrace Off = new();

    private readonly CallStore? _store;
    private readonly string _sid = "";
    private readonly string _tag = "";
    private readonly ILogger? _logger;

    // A later audio stream of the same call (the person passed to was not reached and the agent took over again) continues the record: its times count from the start of the
    // call's FIRST stream, its replies are numbered after the first stream's, and its counters and recording are added to the first's. Set by Continue().
    private bool _continued;
    private long _msBase;
    private int _turnBase;
    private CallCounters? _countersBase;

    private CallTrace()
    {
    }

    internal CallTrace(CallStore store, string sid, string tag, ILogger logger)
    {
        _store = store;
        _sid = sid;
        _tag = tag;
        _logger = logger;
    }

    public static string Tag(string? callSid) =>
        string.IsNullOrEmpty(callSid) ? "twilio:-" : $"twilio:{callSid[^Math.Min(6, callSid.Length)..]}";

    public bool IsOn => _store is not null;

    // This trace belongs to a later audio stream of a call that already had one
    public void Continue()
    {
        if (_store is null)
            return;
        _store.Update(_sid, r =>
        {
            _continued = true;
            _turnBase = r.TurnLog.Select(t => t.Turn).DefaultIfEmpty(0).Max();
            _msBase = (long)Math.Max(0, (DateTimeOffset.Now - (r.StreamStartedAt ?? r.StartedAt)).TotalMilliseconds);
            _countersBase = r.Counters;
        });
    }

    public void Reach(string id, string? detail = null, DateTimeOffset? at = null)
    {
        if (_store is null)
            return;
        Checkpoint? reached = null;
        string name = "";
        _store.Update(_sid, r =>
        {
            reached = r.Reach(id, detail, at ?? DateTimeOffset.Now);
            name = r.Get(id)?.Name ?? "";
        });
        if (reached is not null)
            _logger!.LogInformation("CHECKPOINT [{Tag}] {Id} {Name}: passed{Since}{Detail}", _tag, id, name,
                reached.SincePreviousMs is { } ms ? $" (+{ms} ms)" : "", string.IsNullOrEmpty(detail) ? "" : $" - {detail}");
    }

    public void Fail(string id, string reason)
    {
        if (_store is null)
            return;
        string name = "";
        _store.Update(_sid, r =>
        {
            r.Fail(id, reason, DateTimeOffset.Now);
            name = r.Get(id)?.Name ?? "";
        });
        var hint = CallCheckpoints.Info(id)?.Hint;
        _logger!.LogWarning("CHECKPOINT [{Tag}] {Id} {Name}: FAILED - {Reason}{Hint}", _tag, id, name, reason, hint is null ? "" : $" | check: {hint}");
    }

    // A hop that does not apply to this call
    public void Skip(string id, string reason)
    {
        if (_store is null)
            return;
        string name = "";
        Checkpoint? skipped = null;
        _store.Update(_sid, r =>
        {
            skipped = r.Skip(id, reason);
            name = r.Get(id)?.Name ?? "";
        });
        if (skipped is not null)
            _logger!.LogInformation("CHECKPOINT [{Tag}] {Id} {Name}: skipped - {Reason}", _tag, id, name, reason);
    }

    public void Recording(RecordingInfo recording) =>
        _store?.Update(_sid, r =>
        {
            if (_continued && r.Recording is not null)
                r.MoreRecordings.Add(recording with { StartsAtMs = _msBase });   // the later stream has a recording of its own, next to the first, starting where the stream did
            else
                r.Recording = recording with { StartsAtMs = 0 };
        });

    // Twilio was asked to record the whole call (once per call: a later answer of the same call does not ask again)
    public void WholeRecordingAsked() =>
        _store?.Update(_sid, r => r.WholeRecording ??= new WholeCallRecording { AskedAt = DateTimeOffset.UtcNow });

    // The call came from the dev phone
    public void WebPhone(WebPhoneInfo info) =>
        _store?.Update(_sid, r => r.WebPhone = info);

    // The flow that answers the call and the stream it arrives on
    public void Started(string streamSid, string flow, string persona, string organization, DateTimeOffset at) =>
        _store?.Update(_sid, r =>
        {
            if (_continued)
                return;   // the call keeps the flow, persona and start of its first stream
            r.StreamSid = streamSid;
            r.Flow = flow;
            r.Persona = persona;
            r.Organization = organization;
            r.StreamStartedAt = at;
        });

    // turn: the reply an agent line belongs to (its number in this stream; a later stream's are numbered after the first's, like in TurnLog)
    public void Say(long atMs, string who, string text, string? note = null, int? turn = null) =>
        _store?.Update(_sid, r => r.AddLine(new TranscriptLine(atMs + _msBase, who, text, note, turn is { } t ? t + _turnBase : null)));   // in the order it was said

    // The tool's log line, and its arguments and result with passcodes and phone numbers masked (a lookup's result: only what it came to, never the client's rows)
    public void Tool(long atMs, ToolTrace tool) =>
        _store?.Update(_sid, r => r.Tools.Add(new ToolLine(atMs + _msBase, tool.Name, tool.Log,
            TraceRedaction.Redact(tool.ArgumentsJson),
            tool.Name == "lookup" ? TraceRedaction.RedactLookup(tool.Result) : TraceRedaction.Redact(tool.Result))));

    public void Guarded(long atMs, string sentence) =>
        _store?.Update(_sid, r => r.Guarded.Add(new GuardLine(atMs + _msBase, sentence)));

    public void Timing(TimingLine timing) =>
        _store?.Update(_sid, r => r.Timings.Add(timing));

    // A reply of the agent with its steps (when the reply is over: the time until the caller heard it is added by Played)
    public void TurnLogged(TurnLogEntry turn, IEnumerable<StepLogEntry> steps) =>
        _store?.Update(_sid, r =>
        {
            turn.Turn += _turnBase;
            turn.StartedAtMs += _msBase;
            r.TurnLog.Add(turn);
            r.StepLog.AddRange(steps.Select(s => s with { Turn = s.Turn + _turnBase, StartMs = s.StartMs + _msBase }));
        });

    public void Step(StepLogEntry step) =>
        _store?.Update(_sid, r => r.StepLog.Add(step with { Turn = step.Turn + _turnBase, StartMs = step.StartMs + _msBase }));

    // Twilio said the caller has heard the whole of reply <turn>
    public void Played(int turn, long atMs) =>
        _store?.Update(_sid, r =>
        {
            turn += _turnBase;
            atMs += _msBase;
            if (r.TurnLog.FirstOrDefault(t => t.Turn == turn) is not { } entry)
                return;
            entry.PlayedMs = Math.Max(0, atMs - entry.StartedAtMs);
            r.StepLog.Add(new StepLogEntry(turn, "played", atMs, 0));
        });

    public void Counters(CallCounters counters) =>
        _store?.Update(_sid, r => r.Counters = _countersBase is not { } first ? counters : new CallCounters(first.FramesIn + counters.FramesIn, first.BytesIn + counters.BytesIn,
            first.FramesOut + counters.FramesOut, first.BytesOut + counters.BytesOut, first.Turns + counters.Turns, first.IgnoredTurns + counters.IgnoredTurns,
            first.Replies + counters.Replies, first.Failures + counters.Failures, first.KeysPressed + counters.KeysPressed));

    public void Collected(BrainState state) =>
        _store?.Update(_sid, r => r.Collected = new CollectedData(state.Flow, state.Known, state.StillNeeded, state.RequestSubmitted, state.RequestId, state.EndRequested,
            state.CallerKnown, state.Verified, state.WrongTries, state.CallerName));

    // The call is over: why, and for how long
    public void Ended(string reason, double seconds)
    {
        _store?.Update(_sid, r =>
        {
            r.EndedAt = DateTimeOffset.Now;
            r.EndReason = reason;
            r.DurationSeconds = Math.Round(seconds + _msBase / 1000.0, 1);   // the whole call, also the time spent ringing a person
            r.StreamsEnded++;
            r.HistoryPending = true;   // until the call history has its row (a restart before that: it is saved at start-up)
        });
        Reach(CallCheckpoints.Ended, reason);
        _store?.RaiseEnded(_sid);
    }

    // The person was not reached and a second audio stream takes the caller (the history row waits for it to end)
    public void TransferResumes() =>
        _store?.Update(_sid, r =>
        {
            if (r.Transfer is not null)
                r.Transfer.Resumes = true;
        });

    // The caller is being passed to a person (the stream ends next)
    public void Transferred(string name, string label, long atMs) =>
        _store?.Update(_sid, r => r.Transfer = new TransferInfo { Name = name, Label = label, AtMs = atMs });

    // Twilio's report of the ring: how it ended and how long the person talked to the caller
    public void TransferResult(string status, string? durationSeconds)
    {
        if (_store is null || string.IsNullOrWhiteSpace(status))
            return;
        _store.Update(_sid, r =>
        {
            r.Transfer ??= new TransferInfo { Name = "?", Label = "?" };
            r.Transfer.Outcome = status;
            r.Transfer.ResultAt = DateTimeOffset.UtcNow;
            if (int.TryParse(durationSeconds, out var seconds))
                r.Transfer.Seconds = seconds;
        });
        Save();
    }

    // Twilio's call-status webhook: the last word on how the call went
    public void TwilioStatus(string status, string? durationSeconds, string? errorCode)
    {
        if (_store is null || string.IsNullOrWhiteSpace(status))
            return;
        _store.Update(_sid, r =>
        {
            if (CallRecord.IsFinalStatus(r.TwilioStatus) && !CallRecord.IsFinalStatus(status))
                return;   // reports can arrive out of order: "in-progress" after "completed" is not the call's state
            r.TwilioStatus = status;
            if (int.TryParse(durationSeconds, out var seconds))
                r.TwilioDurationSeconds = seconds;
            if (!string.IsNullOrWhiteSpace(errorCode))
                r.TwilioError = errorCode;
        });
        if (status == "completed")
            Reach(CallCheckpoints.TwilioDone, $"completed{(string.IsNullOrWhiteSpace(durationSeconds) ? "" : $", {durationSeconds} s")}");
        else if (status is "busy" or "no-answer" or "failed" or "canceled")
            Fail(CallCheckpoints.TwilioDone, $"Twilio reports {status}{(string.IsNullOrWhiteSpace(errorCode) ? "" : $" (error {errorCode})")}");
    }

    public void Save() => _store?.Save(_sid);
}
