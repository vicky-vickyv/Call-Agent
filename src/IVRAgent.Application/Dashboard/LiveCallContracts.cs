namespace IVRAgent.Application.Dashboard;

public sealed class LiveCallSummaryDto
{
    public string CallSid { get; set; } = "";
    public string? From { get; set; }
    public string? Direction { get; set; }
    public string? Flow { get; set; }
    public string? Persona { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    public double? DurationSeconds { get; set; }
    public string? TwilioStatus { get; set; }
    public int? TwilioDurationSeconds { get; set; }
    public string? EndReason { get; set; }
    public int Turns { get; set; }
    public int Replies { get; set; }
    public bool? CallerKnown { get; set; }
    public bool? Verified { get; set; }
    public bool RequestSubmitted { get; set; }
    public bool HasRecording { get; set; }
    public string? LastPassedCheckpoint { get; set; }
}

public sealed class LiveCallDetailDto
{
    public string CallSid { get; set; } = "";
    public string? Tag { get; set; }
    public string? From { get; set; }
    public string? To { get; set; }
    public string? Direction { get; set; }
    public string? Flow { get; set; }
    public string? Persona { get; set; }
    public string? Organization { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    public double? DurationSeconds { get; set; }
    public string? TwilioStatus { get; set; }
    public int? TwilioDurationSeconds { get; set; }
    public string? EndReason { get; set; }
    public bool? CallerKnown { get; set; }
    public string? CallerName { get; set; }
    public bool? Verified { get; set; }
    public bool HasRecording { get; set; }

    // What the player plays: "whole" (Twilio's recording of the whole call, with the part passed to a person) or "own" (the agent and the caller only); null: none. OffsetMs: a moment of
    // the call at T ms is at T + OffsetMs ms of a whole recording. Segments: who is heard when in it (assistant, ringing, person), in ms of the file. WholeStatus: how Twilio's
    // recording got on (null: it was not asked for).
    public string? RecordingKind { get; set; }
    public long RecordingOffsetMs { get; set; }
    public double? RecordingSeconds { get; set; }
    public object? Segments { get; set; }
    public string? WholeStatus { get; set; }

    // The caller was passed to a person: the team's name, when in the stream, how the ring ended, how long the person talked (never the number)
    public object? Transfer { get; set; }
    public object? Transcript { get; set; }
    public object? Checkpoints { get; set; }
    public object? Problems { get; set; }
    public object? Tools { get; set; }
}

public interface ICallReadStore
{
    IReadOnlyList<LiveCallSummaryDto> List(int limit);
    LiveCallDetailDto? Snapshot(string callSid);
}

public interface IRecordingReadStore
{
    bool HasRecording(string callSid);
}

public interface IFlowReadStore
{
    int Count { get; }
}

public interface IHostEnvironmentInfo
{
    string EnvironmentName { get; }
}
