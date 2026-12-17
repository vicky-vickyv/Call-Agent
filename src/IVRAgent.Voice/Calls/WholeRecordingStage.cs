using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using IVRAgent.Application.Abstractions;
using IVRAgent.Application.Options;

namespace IVRAgent.Voice.Calls;

// The stage after the inputs check, when Twilio records the whole call (Agent:Recording:WholeCall): it waits for Twilio's report that the file is ready (the recording status
// callback), downloads the file from our own Twilio account by the recording's id, levels it (WholeCallAudio), keeps it as <CallSid>.full.wav next to our own recording, and
// deletes Twilio's copy. Nothing here can fail the call or the stages after it: a recording that never comes is "missing", one Twilio could not make is "failed", and the chain
// goes on either way. A failure of Twilio's API throws, so the job is tried again after the back-off.
public sealed class WholeRecordingStage : IPostCallStage
{
    public static readonly TimeSpan Retry = TimeSpan.FromSeconds(10);
    private static readonly JsonSerializerOptions Compact = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly CallStore _calls;
    private readonly RecordingStore _recordings;
    private readonly ITwilioRecordings _twilio;
    private readonly RecordingOptions _options;
    private readonly ILogger<WholeRecordingStage> _logger;

    public WholeRecordingStage(CallStore calls, RecordingStore recordings, ITwilioRecordings twilio, IOptions<AgentOptions> options, ILogger<WholeRecordingStage> logger)
    {
        _calls = calls;
        _recordings = recordings;
        _twilio = twilio;
        _options = options.Value.Recording;
        _logger = logger;
    }

    public string Name => PostCallStageNames.WholeRecording;
    public string? Next => PostCallStageNames.SecondTranscript;
    public bool Enabled => _options is { Enabled: true, WholeCall: true };

    public async Task<PostCallStageResult> RunAsync(PostCallStageContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var sid = context.Job.CallSid;
        var tag = CallTrace.Tag(sid);
        var saved = _calls.ReadSaved(sid);
        if (saved.Record is not { } record)
            return Skipped("the call's record is not there: " + saved.Problem);
        if (record.WholeRecording is not { } whole)
            return Skipped("Twilio was not asked to record this call");

        switch (whole.Status)
        {
            case WholeCallRecording.Downloaded:
                return Skipped("the recording is already downloaded");
            case WholeCallRecording.Absent:
                return Skipped("Twilio heard nothing on this call: there is no file");
            case WholeCallRecording.Failed:
            case WholeCallRecording.Missing:
                return Skipped($"the recording is {whole.Status}: {whole.Error}");
            case WholeCallRecording.Completed:
                break;
            default:   // asked, recording: Twilio has not said the file is ready
                if (!context.WaitExpired)
                    return PostCallStageResult.Wait("Twilio's report that the recording is ready", Retry);
                return Ended(sid, tag, WholeCallRecording.Missing, "Twilio never said the recording was ready");
        }

        if (!_twilio.Ready)
            return Ended(sid, tag, WholeCallRecording.Failed, "the Twilio account and its credentials are not set, so the file cannot be fetched");

        var file = await _twilio.DownloadAsync(whole.Sid!, tag, ct);
        if (file is null)
        {
            if (!context.WaitExpired)
                return PostCallStageResult.Wait("Twilio's recording file", Retry);
            return Ended(sid, tag, WholeCallRecording.Missing, "Twilio did not have the file");
        }

        // where our own recordings are in Twilio's file, so that the file's times and the call's agree and each stretch of it is known (never a reason to fail the stage). It is placed
        // as Twilio made it, before any levelling.
        Placement placement;
        try
        {
            var rate = WholeCallAudio.ReadPcm(file.Wav, out var raw).Rate;
            placement = WholeCallTimeline.Place(record, _recordings.Folder, raw, rate);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            placement = new Placement(null, null, [], "the recording could not be placed: " + ex.Message);
        }

        LevelledWav levelled;
        try
        {
            levelled = WholeCallAudio.Prepare(file.Wav, placement.Segments.Where(s => s.Who == "ringing").Select(s => (s.FromMs, s.ToMs)).ToList());
        }
        catch (InvalidDataException ex)
        {
            return Ended(sid, tag, WholeCallRecording.Failed, "Twilio's file could not be read: " + ex.Message);
        }

        var path = _recordings.WholeCallPath(sid);
        Directory.CreateDirectory(_recordings.Folder);
        var temp = path + ".tmp";
        await File.WriteAllBytesAsync(temp, levelled.Wav, ct);
        File.Move(temp, path, overwrite: true);
        var check = WavCheck.Inspect(path);
        if (!check.Valid)
        {
            File.Delete(path);
            return Ended(sid, tag, WholeCallRecording.Failed, "the levelled file is not sound: " + check.Problem);
        }

        // Twilio's copy goes once ours is safe; if that fails the file is still ours, and the record says Twilio has a copy left
        string? left = null;
        try
        {
            await _twilio.DeleteAsync(whole.Sid!, tag, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            left = "Twilio's copy could not be deleted: " + ex.Message;
            _logger.LogWarning("POSTCALL [{Tag}] whole-call recording: {Left}", tag, left);
        }

        _calls.Change(sid, r =>
        {
            var w = r.WholeRecording ??= new WholeCallRecording();
            w.Status = WholeCallRecording.Downloaded;
            w.File = Path.GetFileName(path);
            w.Seconds = check.Seconds;
            w.Channels = levelled.Channels;
            w.TwilioCopyDeleted = left is null;
            w.Error = left;
            w.OffsetMs = placement.OffsetMs;
            w.OffsetBasis = placement.Basis;
            w.Segments = placement.Segments.ToList();
        });
        _logger.LogInformation("POSTCALL [{Tag}] whole-call recording kept: {Seconds} s, {Channels} channel(s), raised up to {Gain}x, ringing lowered to {Ring}x{Left}; {Placed}", tag, check.Seconds, levelled.Channels,
            levelled.MaxGain, levelled.RingingFactor, left is null ? ", Twilio's copy deleted" : ", Twilio's copy NOT deleted",
            placement.OffsetMs is null ? "not placed on the call's timeline: " + placement.Note : $"placed by {placement.Basis} at {placement.OffsetMs} ms, {placement.Segments.Count} segment(s)");
        return PostCallStageResult.Done(new JsonObject
        {
            ["v"] = 1, ["file"] = Path.GetFileName(path), ["seconds"] = check.Seconds, ["channels"] = levelled.Channels, ["maxGain"] = levelled.MaxGain, ["ringingFactor"] = levelled.RingingFactor,["twilioCopyDeleted"] = left is null,
            ["offsetMs"] = placement.OffsetMs, ["basis"] = placement.Basis, ["segments"] = placement.Segments.Count, ["placement"] = placement.Note,
        }.ToJsonString(Compact));
    }

    // The recording will not come (or cannot be used): the record says why, and the chain goes on without it
    private PostCallStageResult Ended(string sid, string tag, string status, string why)
    {
        _calls.Change(sid, r =>
        {
            var w = r.WholeRecording ??= new WholeCallRecording();
            w.Status = status;
            w.Error = why;
        });
        _logger.LogWarning("POSTCALL [{Tag}] whole-call recording {Status}: {Why}", tag, status, why);
        return PostCallStageResult.Done(new JsonObject { ["v"] = 1, ["status"] = status, ["why"] = why }.ToJsonString(Compact));
    }

    private static PostCallStageResult Skipped(string why) =>
        PostCallStageResult.Skipped(new JsonObject { ["v"] = 1, ["skipped"] = why }.ToJsonString(Compact));
}
