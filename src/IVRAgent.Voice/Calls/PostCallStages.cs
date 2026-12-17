using System.Text.Json;
using System.Text.Json.Nodes;

namespace IVRAgent.Voice.Calls;

public static class PostCallStageNames
{
    // Checks that what the later stages need is there and sound. It changes nothing and asks no service.
    public const string Inputs = "inputs";

    // Twilio's recording of the whole call (Agent:Recording:WholeCall), with the part passed to a person: downloaded, levelled and kept as <CallSid>.full.wav, Twilio's copy deleted
    public const string WholeRecording = "whole_recording";

    // A second transcript of the recording, written after the call by a batch speech recogniser, one channel each (Data/sql/13-call-second-transcript.sql)
    public const string SecondTranscript = "second_transcript";

    // The review of the call: the model's structured analysis, saved as one row (Data/sql/12-call-analysis.sql)
    public const string Analysis = "analysis";

    // What Twilio really charged for the call, written a few minutes after it ends; corrects the estimated cost (Data/sql/20-twilio-price.sql)
    public const string TwilioPrice = "twilio_price";
}

public enum PostCallStageKind { Done, Skipped, Waiting }

// How a run of a stage went: finished (with the outcome as a short JSON), not applicable, or waiting for an input that has not arrived (looked for again after RetryAfter)
// EndsChain: the call is not worth any later stage either (a skip that is only about this stage lets the chain go on)
public sealed record PostCallStageResult(PostCallStageKind Kind, string? Json = null, string? WaitingFor = null, TimeSpan? RetryAfter = null, bool EndsChain = false)
{
    public static PostCallStageResult Done(string? json) => new(PostCallStageKind.Done, json);
    public static PostCallStageResult Skipped(string? json, bool endsChain = false) => new(PostCallStageKind.Skipped, json, EndsChain: endsChain);
    public static PostCallStageResult Wait(string waitingFor, TimeSpan? retryAfter = null) => new(PostCallStageKind.Waiting, WaitingFor: waitingFor, RetryAfter: retryAfter);
}

// What a stage is given. WaitExpired: the job has already waited as long as it may for its inputs, so the stage must finish with what it has (it may not ask to wait again).
public sealed class PostCallStageContext
{
    public required PostCallJob Job { get; init; }
    public required DateTimeOffset Now { get; init; }
    public bool WaitExpired { get; init; }

    // A stage that runs longer than a lease can ask for a new one (the worker also renews it by itself while the stage runs). False: the job is no longer ours.
    public Func<CancellationToken, Task<bool>> RenewLease { get; init; } = _ => Task.FromResult(true);
}

public interface IPostCallStage
{
    string Name { get; }

    // The stage whose job is made when this stage's job has finished (done), or null. Adding a stage to the chain is registering it and naming it here.
    string? Next => null;

    // False: this stage's job is not made (it has no table, or is switched off)
    bool Enabled => true;

    // Throwing is a failed attempt (tried again after the back-off); cancelling is a shutdown or a lost lease
    Task<PostCallStageResult> RunAsync(PostCallStageContext context, CancellationToken ct);
}

// The first stage: are the things the later stages work from there, and readable? The call's saved record, its transcript (in the order it was said), the end of the call and
// Twilio's final status, and the recording our own recorder made (a stereo WAV). Twilio's recordings are not an input: the application does not ask for them.
// An input that has not arrived (the recording is still being finished, Twilio has not yet said how the call ended) is waited for, not failed; once the wait is over the stage
// finishes with what is there and names what is not. The outcome is a short JSON: "ready", what is missing or wrong, and the numbers.
public sealed class InputsStage : IPostCallStage
{
    private static readonly JsonSerializerOptions Compact = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private const int MaxListed = 10;

    private readonly CallStore _calls;
    private readonly RecordingStore _recordings;
    private readonly ILogger<InputsStage> _logger;

    public InputsStage(CallStore calls, RecordingStore recordings, ILogger<InputsStage> logger)
    {
        _calls = calls;
        _recordings = recordings;
        _logger = logger;
    }

    public string Name => PostCallStageNames.Inputs;

    public string? Next => PostCallStageNames.WholeRecording;   // passed over to the second transcript when it is off

    public Task<PostCallStageResult> RunAsync(PostCallStageContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var sid = context.Job.CallSid;
        var checks = new JsonObject();
        var missing = new List<string>();     // not there (yet)
        var problems = new List<string>();    // there, and wrong
        var waiting = new List<string>();     // not there yet, and still worth waiting for

        // the saved record (an IO error is a failed attempt: the file may be busy for a moment)
        var saved = _calls.ReadSaved(sid);
        if (saved.Record is not { } record)
        {
            checks["record"] = saved.Problem;
            return Task.FromResult(PostCallStageResult.Done(Json(false, checks, ["record"], [], null, null, null)));
        }
        checks["record"] = "ok";

        // the transcript: readable, each line sound, in the order it was said, and which lines were cut off
        var lines = record.Transcript;
        var ordered = lines.Zip(lines.Skip(1)).All(p => p.First.AtMs <= p.Second.AtMs);
        var bad = lines.Count(l => l.AtMs < 0 || string.IsNullOrWhiteSpace(l.Who) || string.IsNullOrWhiteSpace(l.Text));
        var cut = lines.Where(l => l.Note is not null && l.Note.StartsWith("cut off", StringComparison.Ordinal)).ToList();
        checks["transcript"] = bad > 0 ? "invalid" : lines.Count == 0 ? "empty" : "ok";
        checks["order"] = ordered ? "ok" : "reordered";   // the application sorts such a record when it reads it
        if (bad > 0)
            problems.Add($"transcript: {bad} line(s) without a speaker, text or a valid time");
        var transcript = new JsonObject
        {
            ["lines"] = lines.Count, ["caller"] = lines.Count(l => l.Who == "caller"), ["agent"] = lines.Count(l => l.Who == "agent"),
            ["ordered"] = ordered, ["cutOff"] = cut.Count,
            ["cutOffTurns"] = new JsonArray(cut.Where(l => l.Turn.HasValue).Select(l => (JsonNode?)l.Turn!.Value).Take(MaxListed).ToArray()),
        };

        // the end of the call
        var ended = record.EndedAt is not null && !string.IsNullOrWhiteSpace(record.EndReason);
        checks["end"] = ended ? "ok" : "missing";
        if (!ended)
            missing.Add("end of the call");

        // Twilio's final status (a call the app lost to a restart will never get one)
        if (CallRecord.IsFinalStatus(record.TwilioStatus))
            checks["status"] = "ok";
        else if (record.EndReason?.StartsWith("unknown: the app stopped", StringComparison.Ordinal) == true && record.TwilioStatus is null)
            checks["status"] = "not expected";
        else
        {
            checks["status"] = "missing";
            waiting.Add("twilio status");
        }

        // the recording
        CheckRecording(record, checks, problems, waiting, out var recordingJson);

        // what is still missing: wait for it, unless the wait is over
        if (waiting.Count > 0 && !context.WaitExpired)
        {
            _logger.LogDebug("POSTCALL [{Tag}] inputs: waiting for {Waiting}", CallTrace.Tag(sid), string.Join(", ", waiting));
            return Task.FromResult(PostCallStageResult.Wait(string.Join(", ", waiting)));
        }
        missing.AddRange(waiting);

        var call = new JsonObject
        {
            ["status"] = record.TwilioStatus, ["endedBy"] = CallHistoryRow.EndedBy(record.EndReason), ["seconds"] = record.DurationSeconds, ["streams"] = Math.Max(1, record.StreamsEnded),
        };
        var ready = missing.Count == 0 && problems.Count == 0;
        _logger.LogInformation("POSTCALL [{Tag}] inputs: {Ready}{Detail}", CallTrace.Tag(sid), ready ? "ready" : "NOT ready",
            ready ? "" : $" (missing: {(missing.Count == 0 ? "-" : string.Join(", ", missing))}; wrong: {(problems.Count == 0 ? "-" : string.Join(", ", problems))})");
        return Task.FromResult(PostCallStageResult.Done(Json(ready, checks, missing, problems, transcript, recordingJson, call)));
    }

    // The recording of the call: the file the record names (or, for a record that names none, one the folder has), whether it is a sound WAV, and how long and how big it is.
    // A file not there yet is waited for; no recording at all is a fact (it was off, or the call carried no audio), not a fault.
    private void CheckRecording(CallRecord record, JsonObject checks, List<string> problems, List<string> waiting, out JsonObject? json)
    {
        json = null;
        var sid = record.CallSid;
        string? fileName = record.Recording?.File;
        if (fileName is null)
        {
            if (_recordings.IsRecording(sid))   // a .part file: the recording is still being finished
            {
                checks["recording"] = "missing";
                waiting.Add("recording");
                return;
            }
            if (_recordings.FindFile(sid) is { } found)
                fileName = Path.GetFileName(found);   // the file is there although the record does not name it
        }
        if (fileName is null)
        {
            checks["recording"] = "none";
            json = new JsonObject { ["why"] = record.Get(CallCheckpoints.Recorded)?.Detail ?? "no recording was made" };
            return;
        }

        var path = Path.Combine(_recordings.Folder, Path.GetFileName(fileName));   // a file name only: the record never makes this read another folder
        if (!File.Exists(path))
        {
            checks["recording"] = "missing";
            waiting.Add("recording");
            return;
        }

        var wav = WavCheck.Inspect(path);
        checks["recording"] = wav.Valid ? "ok" : "invalid";
        if (!wav.Valid)
            problems.Add($"recording: {wav.Problem}");
        var more = record.MoreRecordings.Select(m => Path.Combine(_recordings.Folder, Path.GetFileName(m.File))).ToList();
        var moreValid = more.Count(p => File.Exists(p) && WavCheck.Inspect(p).Valid);
        if (moreValid < more.Count)
            problems.Add($"recording: {more.Count - moreValid} of {more.Count} later recording(s) missing or not sound");
        json = new JsonObject
        {
            ["file"] = Path.GetFileName(path), ["seconds"] = wav.Seconds, ["bytes"] = wav.FileBytes, ["channels"] = wav.Channels, ["hz"] = wav.SampleRate, ["bits"] = wav.Bits,
            ["matchesRecord"] = record.Recording is null || Math.Abs(record.Recording.Seconds - wav.Seconds) <= 1.0,
            ["more"] = new JsonObject { ["count"] = more.Count, ["valid"] = moreValid },
        };
    }

    private static string Json(bool ready, JsonObject checks, IEnumerable<string> missing, IEnumerable<string> problems, JsonObject? transcript, JsonObject? recording, JsonObject? call)
    {
        var result = new JsonObject
        {
            ["v"] = 1, ["ready"] = ready, ["checks"] = checks,
            ["missing"] = new JsonArray(missing.Take(MaxListed).Select(m => (JsonNode?)m).ToArray()),
            ["wrong"] = new JsonArray(problems.Take(MaxListed).Select(m => (JsonNode?)Short(m)).ToArray()),
        };
        if (call is not null) result["call"] = call;
        if (transcript is not null) result["transcript"] = transcript;
        if (recording is not null) result["recording"] = recording;
        return result.ToJsonString(Compact);
    }

    private static string Short(string text) => text.Length <= 120 ? text : text[..120] + "…";
}
