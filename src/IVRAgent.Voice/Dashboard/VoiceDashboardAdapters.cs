using IVRAgent.Application.Dashboard;
using IVRAgent.Voice.Calls;
using IVRAgent.Voice.Flows;

namespace IVRAgent.Voice.Dashboard;

public sealed class CallReadStoreAdapter : ICallReadStore
{
    private readonly CallStore _calls;
    private readonly RecordingStore _recordings;

    public CallReadStoreAdapter(CallStore calls, RecordingStore recordings)
    {
        _calls = calls;
        _recordings = recordings;
    }

    public IReadOnlyList<LiveCallSummaryDto> List(int limit) =>
        _calls.List(limit).Select(s => MapSummary(_calls.Snapshot(s.CallSid))).Where(x => x is not null).Cast<LiveCallSummaryDto>().ToList();

    public LiveCallDetailDto? Snapshot(string callSid)
    {
        var c = _calls.Snapshot(callSid);
        return c is null ? null : MapDetail(c);
    }

    private LiveCallSummaryDto? MapSummary(CallRecord? c)
    {
        if (c is null) return null;
        return new LiveCallSummaryDto
        {
            CallSid = c.CallSid,
            From = c.From,
            Direction = c.Direction,
            Flow = c.Flow,
            Persona = c.Persona,
            StartedAt = c.StartedAt,
            EndedAt = c.EndedAt,
            DurationSeconds = c.DurationSeconds,
            TwilioStatus = c.TwilioStatus,
            TwilioDurationSeconds = c.TwilioDurationSeconds,
            EndReason = c.EndReason,
            Turns = c.Counters?.Turns ?? 0,
            Replies = c.Counters?.Replies ?? 0,
            CallerKnown = c.Collected?.CallerKnown,
            Verified = c.Collected?.Verified,
            RequestSubmitted = c.Collected?.RequestSubmitted == true,
            HasRecording = c.Recording is not null || _recordings.FindFile(c.CallSid) is not null || _recordings.FindWholeFile(c.CallSid) is not null,
            LastPassedCheckpoint = c.Checkpoints.LastOrDefault(x => x.State == CheckpointState.Passed)?.Name,
        };
    }

    private LiveCallDetailDto MapDetail(CallRecord c)
    {
        var play = _recordings.Playback(c, c.CallSid);
        return new LiveCallDetailDto
        {
            CallSid = c.CallSid,
            Tag = c.Tag,
            From = c.From,
            To = c.To,
            Direction = c.Direction,
            Flow = c.Flow,
            Persona = c.Persona,
            Organization = c.Organization,
            StartedAt = c.StartedAt,
            EndedAt = c.EndedAt,
            DurationSeconds = c.DurationSeconds,
            TwilioStatus = c.TwilioStatus,
            TwilioDurationSeconds = c.TwilioDurationSeconds,
            EndReason = c.EndReason,
            CallerKnown = c.Collected?.CallerKnown,
            CallerName = c.Collected?.CallerName,
            Verified = c.Collected?.Verified,
            HasRecording = c.Recording is not null || play.Path is not null,
            RecordingKind = play.Kind,
            RecordingOffsetMs = play.OffsetMs,
            RecordingSeconds = play.Seconds,
            Segments = play.Kind == PlaybackChoice.Whole ? play.Segments : null,
            WholeStatus = play.WholeStatus,
            Transfer = c.Transfer is { } t ? new { t.Name, t.Label, t.AtMs, t.Outcome, t.Seconds, t.Resumes } : null,
            Transcript = c.Transcript,
            Checkpoints = c.Checkpoints,
            Problems = c.Problems,
            Tools = c.Tools,
        };
    }
}

public sealed class RecordingReadStoreAdapter : IRecordingReadStore
{
    private readonly RecordingStore _recordings;
    public RecordingReadStoreAdapter(RecordingStore recordings) => _recordings = recordings;
    public bool HasRecording(string callSid) => _recordings.FindFile(callSid) is not null || _recordings.FindWholeFile(callSid) is not null;
}

public sealed class FlowReadStoreAdapter : IFlowReadStore
{
    private readonly FlowStore _flows;
    public FlowReadStoreAdapter(FlowStore flows) => _flows = flows;
    public int Count => _flows.Names.Count;
}
