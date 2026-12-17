namespace IVRAgent.Domain.Entities.IvrAgent;

public sealed class CallHistory
{
    public int CallHistoryId { get; set; }
    public string CallSid { get; set; } = "";
    public string? Tag { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    public decimal? DurationSeconds { get; set; }
    public string? TwilioStatus { get; set; }
    public int? TwilioDurationSeconds { get; set; }
    public string? TwilioError { get; set; }
    public string? Direction { get; set; }
    public string Source { get; set; } = "";
    public string? CallerNumber { get; set; }
    public string? CalledNumber { get; set; }
    public string? CallAs { get; set; }
    public bool CallerKnown { get; set; }
    public bool Verified { get; set; }
    public int WrongTries { get; set; }
    public string? Flow { get; set; }
    public string? EndFlow { get; set; }
    public string? Persona { get; set; }
    public string? Organization { get; set; }
    public string? EndReason { get; set; }
    public string? EndedBy { get; set; }
    public string? ReachedUpTo { get; set; }
    public int CheckpointsPassed { get; set; }
    public string? FailedCheckpoint { get; set; }
    public int Problems { get; set; }
    public int Turns { get; set; }
    public int IgnoredTurns { get; set; }
    public int Replies { get; set; }
    public int Failures { get; set; }
    public int KeysPressed { get; set; }
    public string? MenuChoice { get; set; }
    public int Lookups { get; set; }
    public int HandOffs { get; set; }
    public int GuardReplaced { get; set; }
    public bool RequestSaved { get; set; }
    public string? RequestId { get; set; }
    public int? GreetingStartMs { get; set; }
    public int? AvgFirstAudioMs { get; set; }
    public int? MaxFirstAudioMs { get; set; }
    public decimal? ReplySpeechSeconds { get; set; }
    public long FramesIn { get; set; }
    public long FramesOut { get; set; }
    public long BytesIn { get; set; }
    public long BytesOut { get; set; }
    public string? RecordingFile { get; set; }
    public decimal? RecordingSeconds { get; set; }
    public long? RecordingBytes { get; set; }
    public string? CallRecordFile { get; set; }
    public DateTimeOffset SavedAt { get; set; }
}
