

namespace IVRAgent.Voice.Calls;

public enum CheckpointState { Waiting, Passed, Failed, Skipped }

// One hop a call takes, in the order it happens. Each has a plain-words hint: what to check when the call stops here.
public sealed record CheckpointInfo(string Id, string Name, string Hint);

public static class CallCheckpoints
{
    public const string Webhook = "C6";
    public const string Answered = "C7";
    public const string Socket = "C8";
    public const string Started = "C9";
    public const string Ears = "C10";
    public const string Mouth = "C11";
    public const string FirstAudio = "C12";
    public const string Greeted = "C13";
    public const string CallerAudio = "C14";
    public const string FirstTranscript = "C15";
    public const string FirstReply = "C16";
    public const string Ended = "C17";
    public const string TwilioDone = "C18";
    public const string Recorded = "C19";
    public const string Stored = "C20";

    // C1 to C5 (the Call button, the outbound call, the phone ringing) belong to calls WE place; there are none yet.
    public static readonly IReadOnlyList<CheckpointInfo> All =
    [
        new(Webhook, "Twilio asked what to do with the call", "Twilio never reached /twiml/voice: check that the tunnel is running, that PublicUrl is its address, and that the number's voice webhook is PublicUrl/twiml/voice (POST), and that the signature check passes (Twilio:AuthToken)."),
        new(Answered, "We answered with the audio stream", "We could not answer with the audio stream: check PublicUrl and Twilio:AnswerWith."),
        new(Socket, "Audio connection accepted", "Twilio's audio WebSocket was not accepted: check the signature (Twilio:AuthToken, PublicUrl) and Agent:MaxConcurrentCalls."),
        new(Started, "Twilio started the stream", "Twilio opened the audio connection but sent no start message within 10 s."),
        new(Ears, "Speech recognition connected (Deepgram Flux)", "Flux did not connect: check the Deepgram key and that the account has Flux access."),
        new(Mouth, "Voice connected (Deepgram Aura)", "Aura did not connect: check the Deepgram key and its Aura limits."),
        new(FirstAudio, "First audio sent to Twilio", "The greeting never produced audio: check Aura (the TTS lines in the log) and the voice name."),
        new(Greeted, "Caller heard the greeting", "Twilio never confirmed the greeting was played: the caller hung up first, or the audio did not reach the caller."),
        new(CallerAudio, "Caller audio arriving", "No audio came from the caller: check the microphone, or the call leg."),
        new(FirstTranscript, "First thing the caller said was understood", "The caller said nothing, or Flux did not hear it: check the STT lines in the log."),
        new(FirstReply, "First reply produced", "GPT did not answer: check the OpenAI key and the LLM and BRAIN lines in the log."),
        new(Ended, "Call ended", "The app stopped before the call was closed properly."),
        new(TwilioDone, "Twilio reports the call finished", "Twilio's call-status webhook never arrived: check the number's \"Call status changes\" webhook (PublicUrl/twilio/status, POST)."),
        new(Recorded, "Recording saved", "No recording was saved: check Agent:Recording (Enabled, and that the Folder can be written)."),
        new(Stored, "Call record saved", "The record could not be written: check the Agent:CallsFolder permissions."),
    ];

    public static CheckpointInfo? Info(string id) => All.FirstOrDefault(c => c.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    // C6 to C16: the path of the call itself; C17, C18 and C20 are bookkeeping around it
    public static bool IsPath(string id) => Index(id) is >= 0 and <= 10;

    public static int Index(string id)
    {
        for (var i = 0; i < All.Count; i++)
            if (All[i].Id.Equals(id, StringComparison.OrdinalIgnoreCase))
                return i;
        return -1;
    }
}

public sealed class Checkpoint
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public CheckpointState State { get; set; }
    public DateTimeOffset? At { get; set; }
    public long? SincePreviousMs { get; set; }
    public string? Detail { get; set; }
}

// What was said, in order. AtMs counts from the moment Twilio started the stream. A caller turn that was not
// answered carries a note saying why. Turn (agent lines): the reply's number, the same as in TurnLog, whose PlayedMs says whether
// Twilio confirmed the caller heard all of it (empty: not confirmed). A reply that was cut off says so in its note: its text is what was
// sent to the voice, not what the caller heard.
public sealed record TranscriptLine(long AtMs, string Who, string Text, string? Note = null, int? Turn = null);

// A tool the model used: its log line, and its arguments and result as JSON with passcodes and phone numbers masked (TraceRedaction)
public sealed record ToolLine(long AtMs, string Name, string Log, string? Args = null, string? Result = null);

public sealed record GuardLine(long AtMs, string Sentence);

public sealed record TimingLine(int Turn, long? FirstTextMs, long? FirstSentenceMs, long? FirstAudioMs, long? AuraLagMs, double SpeechSeconds, int Characters);

public sealed record ProblemLine(string Checkpoint, DateTimeOffset At, string Text);

// The call's recording: the file name in the recordings folder, how long it is and how big. StartsAtMs: where it starts on the call's timeline (milliseconds from the start of the
// call's FIRST audio stream, the base the transcript's times use): 0 for the first stream's recording, later for a stream that continued the call.
public sealed record RecordingInfo(string File, double Seconds, long Bytes, long StartsAtMs = 0);

// One stretch of Twilio's recording of the whole call, in milliseconds of THAT file: "assistant" (the agent talks to the caller), "ringing" (the caller waits while the person's phone
// rings) or "person" (what the caller hears from the person the call was passed to: the team member, or a voicemail)
public sealed record CallSegment(string Who, long FromMs, long ToMs)
{
    public const string Assistant = "assistant", Ringing = "ringing", Person = "person";
}

// A call placed from the dev phone (wwwroot/phone.html): the browser's own call (the same as this one when it went straight to the
// agent), who it called as (the label chosen on the page; null: nothing chosen) and the route ("number": through our number, "agent": straight)
public sealed record WebPhoneInfo(string BrowserCallSid, string? CallAs, string Route);

// The caller was passed to a person: who (the transfer's name and label, never the number), when in the stream, and how the ring ended (Twilio's DialCallStatus:
// completed, no-answer, busy, failed, canceled) with the seconds the person talked. Outcome stays empty until Twilio reports it.
// Twilio's recording of the whole call (Agent:Recording:WholeCall): asked for when the call was answered; what Twilio reported about it (its id, when it started, how long,
// how many channels; "absent": Twilio heard nothing); and the file once it is downloaded. Status: asked, recording, completed, absent, failed, downloaded, missing.
// Only the recording's id is kept, never its link: the file is fetched from our own Twilio account by that id.
public sealed class WholeCallRecording
{
    public const string Asked = "asked", Recording = "recording", Completed = "completed", Absent = "absent", Failed = "failed", Downloaded = "downloaded", Missing = "missing";

    public string Status { get; set; } = Asked;
    public DateTimeOffset? AskedAt { get; set; }   // null: Twilio reported a recording this app did not ask for
    public string? Sid { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public double? Seconds { get; set; }
    public int? Channels { get; set; }
    public DateTimeOffset? ReportedAt { get; set; }
    public string? File { get; set; }               // <CallSid>.full.wav in the recordings folder, once downloaded and levelled
    public bool? TwilioCopyDeleted { get; set; }    // false: Twilio still has its copy (the reason is in Error)

    // Where the file's time zero is on the call's timeline: a moment of the call at T ms from the start of its first audio stream is at T + OffsetMs ms of the file. Found by laying
    // our own recording over Twilio's ("audio": to the frame) or, when that cannot be done reliably, from the two start times ("clock": about a second out).
    public long? OffsetMs { get; set; }
    public string? OffsetBasis { get; set; }
    public List<CallSegment> Segments { get; set; } = [];   // who is heard when, in ms of the file; empty when our own recording was not there to lay over it
    public string? Error { get; set; }

    // A Twilio recording id: RE and 32 hex digits
    public static bool IsSid(string? sid) =>
        sid is { Length: 34 } && sid.StartsWith("RE", StringComparison.Ordinal) && sid.Skip(2).All(char.IsAsciiHexDigit);

    // Twilio's report (its recording status callback) put on the record; returns what it did, for the log. A report Twilio sends again changes nothing that is
    // further on; a report of another recording than the call's own is left out; a file already downloaded is never set back.
    public static string Apply(CallRecord record, WholeCallReport report, DateTimeOffset now)
    {
        if (!IsSid(report.Sid))
            return "left out: the report has no valid recording id";
        var whole = record.WholeRecording ??= new WholeCallRecording();
        if (whole.Sid is not null && !string.Equals(whole.Sid, report.Sid, StringComparison.Ordinal))
            return $"left out: the call already has the recording ...{Tail(whole.Sid)}, this is ...{Tail(report.Sid)}";
        if (whole.Status == Downloaded)
            return "nothing to change: the file is already downloaded";

        whole.Sid = report.Sid;
        whole.StartedAt = report.StartedAt ?? whole.StartedAt;
        whole.Seconds = report.Seconds ?? whole.Seconds;
        whole.Channels = report.Channels ?? whole.Channels;
        whole.ReportedAt = now;
        switch (report.Status?.Trim().ToLowerInvariant())
        {
            case "completed":
                whole.Status = Completed;
                whole.Error = null;
                return $"ready: {whole.Seconds?.ToString("0", System.Globalization.CultureInfo.InvariantCulture) ?? "?"} s, {whole.Channels?.ToString() ?? "?"} channel(s)";
            case "absent":
                whole.Status = Absent;
                return "Twilio heard nothing: there is no file";
            case "in-progress":
                if (whole.Status == Asked)
                    whole.Status = Recording;
                return "recording";
            default:
                if (whole.Status is Completed or Absent)
                    return $"left out: the recording is already {whole.Status}, the report says \"{report.Status}\"";
                whole.Status = Failed;
                whole.Error = $"Twilio said \"{(string.IsNullOrWhiteSpace(report.Status) ? "nothing" : report.Status.Trim())}\""
                              + (string.IsNullOrWhiteSpace(report.ErrorCode) ? "" : $", error {report.ErrorCode.Trim()}");
                return "failed: " + whole.Error;
        }
    }

    private static string Tail(string sid) => sid.Length <= 6 ? sid : sid[^6..];
}

// What Twilio's recording status callback says (empty fields are null)
public sealed record WholeCallReport(string? Sid, string? Status, DateTimeOffset? StartedAt, double? Seconds, int? Channels, string? ErrorCode);

public sealed class TransferInfo
{
    public string Name { get; set; } = "";
    public string Label { get; set; } = "";
    public long AtMs { get; set; }
    public string? Outcome { get; set; }
    public int? Seconds { get; set; }
    public DateTimeOffset? ResultAt { get; set; }   // when Twilio reported how the ring ended: the end of the person's part, to the second
    public bool Resumes { get; set; }     // the person was not reached and the agent took over again on a second audio stream
}

public sealed record CallCounters(long FramesIn, long BytesIn, long FramesOut, long BytesOut, int Turns, int IgnoredTurns, int Replies, int Failures, int KeysPressed = 0);

public sealed record CollectedData(string Flow, IReadOnlyDictionary<string, string> Known, IReadOnlyList<string> StillNeeded,
    bool RequestSubmitted, string? RequestId, bool EndRequested, bool CallerKnown = false, bool Verified = false, int WrongTries = 0, string? CallerName = null);

// One reply of the agent, as a row of the call's history: what started it, how it ended, how long each part took (milliseconds from the moment the caller's turn
// ended, so they can be compared between turns) and what it used. No words: only counts. Turn is the reply's number in the call (the audio mark is r<Turn>).
public sealed class TurnLogEntry
{
    public int Turn { get; set; }
    public string Trigger { get; set; } = "";        // greeting | speech | keys | menu | menu key | failure | timer
    public string ReplyKind { get; set; } = "";      // Greeting, Llm, Menu, Fallback, Goodbye
    public string Outcome { get; set; } = "";        // spoken | failed | cancelled | interrupted
    public long StartedAtMs { get; set; }             // when the caller's turn ended, from the start of the stream
    public double? SttConfidence { get; set; }
    public int CallerChars { get; set; }              // how much the caller said or typed (a length, never the words)
    public bool Interrupted { get; set; }
    public int Rounds { get; set; }                   // requests to the model
    public int ToolCalls { get; set; }
    public int Lookups { get; set; }
    public int Guarded { get; set; }
    public long? FirstTextMs { get; set; }
    public long? FirstSentenceMs { get; set; }
    public long? FirstAudioMs { get; set; }
    public long? PlayedMs { get; set; }               // until Twilio said the caller had heard it all
    public int SpokenChars { get; set; }
    public double SpeechSeconds { get; set; }
    public string? Failure { get; set; }
}

// One step of a turn: when it began (milliseconds from the start of the stream), how long it lasted, and what it was. Steps are what the time between them is
// measured from: end_of_turn, llm_request (with its tokens), lookup (with its rows), first_text, first_sentence, first_audio, played, ignored.
public sealed record StepLogEntry(int Turn, string Step, long StartMs, long DurationMs, string? Detail = null, long? FirstTextMs = null,
    int? PromptTokens = null, int? CachedTokens = null, int? CompletionTokens = null, int? Rows = null, string? Model = null);

// Everything known about one call, kept in memory and written to call-records/<CallSid>.json as the call goes on.
public sealed class CallRecord
{
    public string CallSid { get; set; } = "";
    public string Tag { get; set; } = "";
    public string? StreamSid { get; set; }
    public string? Direction { get; set; }
    public string? From { get; set; }              // the number as Twilio gave it (older records: masked); shown masked by the dashboard and the API, never logged whole
    public string? To { get; set; }
    public string? Flow { get; set; }             // the flow that answered
    public string? Persona { get; set; }
    public string? Organization { get; set; }
    public DateTimeOffset StartedAt { get; set; }  // when we first heard of the call
    public DateTimeOffset? StreamStartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    public double? DurationSeconds { get; set; }
    public string? EndReason { get; set; }
    public string? TwilioStatus { get; set; }
    public int? TwilioDurationSeconds { get; set; }
    public string? TwilioError { get; set; }

    // Twilio's last word on a call: the other statuses (initiated, ringing, in-progress) say it is still going on
    public static readonly string[] FinalStatuses = ["completed", "busy", "no-answer", "failed", "canceled"];
    public static bool IsFinalStatus(string? status) => status is not null && FinalStatuses.Contains(status);

    // How long the call lasted: DurationSeconds is the audio stream, and a call passed to a person goes on after it (see CallLength). A method, so that it is not saved in the file.
    public double? Length() => IVRAgent.Application.Dashboard.CallLength.Seconds(DurationSeconds, TwilioDurationSeconds);

    public List<Checkpoint> Checkpoints { get; set; } = [];
    public List<TranscriptLine> Transcript { get; set; } = [];
    public List<ToolLine> Tools { get; set; } = [];
    public List<GuardLine> Guarded { get; set; } = [];
    public List<TimingLine> Timings { get; set; } = [];
    public List<ProblemLine> Problems { get; set; } = [];
    public CallCounters? Counters { get; set; }
    public CollectedData? Collected { get; set; }
    public RecordingInfo? Recording { get; set; }
    public WebPhoneInfo? WebPhone { get; set; }
    public TransferInfo? Transfer { get; set; }
    public WholeCallRecording? WholeRecording { get; set; }
    public int StreamsEnded { get; set; }                      // audio streams of the call that have ended (a call passed to a person who was not reached has two)
    public List<RecordingInfo> MoreRecordings { get; set; } = [];   // the recordings of its later streams (Recording is the first)
    public List<TurnLogEntry> TurnLog { get; set; } = [];
    public List<StepLogEntry> StepLog { get; set; } = [];

    // The call has ended and its row in the call history is not saved yet. Set when it ends (or when the app finds, at start-up, a call a restart cut off),
    // cleared once the row is in: a call still marked at start-up gets its row then.
    public bool HistoryPending { get; set; }

    public static CallRecord Create(string callSid, string tag, DateTimeOffset now) => new()
    {
        CallSid = callSid,
        Tag = tag,
        StartedAt = now,
        Checkpoints = CallCheckpoints.All.Select(c => new Checkpoint { Id = c.Id, Name = c.Name, State = CheckpointState.Waiting }).ToList(),
    };

    public Checkpoint? Get(string id) => Checkpoints.FirstOrDefault(c => c.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    // A line of the transcript, put where it was said: after every line said at or before its AtMs. A line is often written after a later one (an agent reply is
    // written when it has finished, with the time its first audio went out; the caller may have spoken or pressed keys meanwhile). Lines with the same AtMs keep
    // the order they were written in.
    public void AddLine(TranscriptLine line)
    {
        var at = Transcript.Count;
        while (at > 0 && Transcript[at - 1].AtMs > line.AtMs)
            at--;
        Transcript.Insert(at, line);
    }

    // The transcript in the order it was said (a record saved before the lines were kept in order has them in the order they were written); a stable sort,
    // so lines with the same AtMs keep their order. Nothing else of a line changes.
    public void OrderTranscript()
    {
        if (Transcript.Zip(Transcript.Skip(1)).Any(p => p.First.AtMs > p.Second.AtMs))
            Transcript = Transcript.OrderBy(l => l.AtMs).ToList();
    }

    // Marks a checkpoint passed. Returns it when this is news, null when it had already passed (the first time counts).
    public Checkpoint? Reach(string id, string? detail, DateTimeOffset at)
    {
        if (Get(id) is not { } checkpoint || checkpoint.State == CheckpointState.Passed)
            return null;
        var previous = Checkpoints.Where(c => c.State == CheckpointState.Passed && c.At.HasValue).Select(c => c.At!.Value)
            .DefaultIfEmpty(StartedAt).Max();
        checkpoint.SincePreviousMs = Math.Max(0, (long)(at - previous).TotalMilliseconds);
        checkpoint.State = CheckpointState.Passed;
        checkpoint.At = at;
        checkpoint.Detail = detail;
        return checkpoint;
    }

    // A checkpoint that broke. One that already passed stays passed (it only gets a problem entry): a later failure
    // is a different thing from "the call never got there".
    public Checkpoint? Fail(string id, string reason, DateTimeOffset at)
    {
        Problems.Add(new ProblemLine(id, at, reason));
        if (Get(id) is not { } checkpoint || checkpoint.State == CheckpointState.Passed)
            return null;
        checkpoint.State = CheckpointState.Failed;
        checkpoint.At = at;
        checkpoint.Detail = reason;
        return checkpoint;
    }

    // The last checkpoint of the call's own path that was reached
    public string? ReachedUpTo => Checkpoints.Where(c => c.State == CheckpointState.Passed && CallCheckpoints.IsPath(c.Id))
        .OrderBy(c => CallCheckpoints.Index(c.Id)).LastOrDefault()?.Id;

    // A hop that does not apply to this call (for example the recording when it is switched off)
    public Checkpoint? Skip(string id, string reason)
    {
        if (Get(id) is not { State: CheckpointState.Waiting } checkpoint)
            return null;
        checkpoint.State = CheckpointState.Skipped;
        checkpoint.Detail = reason;
        return checkpoint;
    }

    public Checkpoint? FirstFailed => Checkpoints.FirstOrDefault(c => c.State == CheckpointState.Failed);

    // The first hop of the path that was not reached, once the call is over: where it stopped
    public Checkpoint? FirstMissing => EndedAt is null ? null
        : Checkpoints.FirstOrDefault(c => c.State != CheckpointState.Passed && CallCheckpoints.IsPath(c.Id));

    public CallSummary Summary()
    {
        var failed = FirstFailed;
        var missing = FirstMissing;
        return new CallSummary(CallSid, Tag, StartedAt, EndedAt, DurationSeconds, Flow, EndReason, TwilioStatus,
            Counters?.Turns ?? 0, Recording is not null, Collected?.RequestSubmitted ?? false, Collected?.RequestId, ReachedUpTo,
            failed is null ? null : $"{failed.Id}: {failed.Detail}",
            missing is null ? null : $"{missing.Id} {missing.Name}",
            missing is null ? null : CallCheckpoints.Info(missing.Id)?.Hint,
            Problems.Count);
    }
}

public sealed record CallSummary(string CallSid, string Tag, DateTimeOffset StartedAt, DateTimeOffset? EndedAt, double? DurationSeconds,
    string? Flow, string? EndReason, string? TwilioStatus, int Turns, bool Recorded, bool RequestSubmitted, string? RequestId, string? ReachedUpTo,
    string? Failed, string? NotReached, string? NotReachedHint, int Problems);
