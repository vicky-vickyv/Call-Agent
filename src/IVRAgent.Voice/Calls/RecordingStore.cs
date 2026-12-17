using Microsoft.Extensions.Options;
using IVRAgent.Application.Options;

namespace IVRAgent.Voice.Calls;

// The file to play for a call: Kind "whole" (Twilio's recording of the whole call: a moment of the call at T ms is at T + OffsetMs ms in it) or "own" (our recording of the audio stream:
// the call's times as they are); Segments: who is heard when in a whole file, in ms of the file; WholeStatus: how Twilio's recording got on (null: it was never asked for)
public sealed record PlaybackChoice(string? Path, string? Kind, long OffsetMs, double? Seconds, IReadOnlyList<CallSegment> Segments, string? WholeStatus)
{
    public const string Whole = "whole", Own = "own";
}

// Deleted: how many recording files were removed. Error: a matching file could not be deleted.
public readonly record struct RecordingDeleteResult(int Deleted, string? Error);

// Where call recordings live (Agent:Recording:Folder, relative to the project folder, never under wwwroot): one
// <CallSid>.wav per call, and <CallSid>.wav.part while the call is going on. At start-up it finishes the recordings a
// crash left behind and deletes the ones older than Agent:Recording:RetentionDays.

public sealed class RecordingStore
{
    private readonly RecordingOptions _options;
    private readonly string _folder;
    private readonly ILogger _logger;

    public RecordingStore(IOptions<AgentOptions> options, IWebHostEnvironment env, ILogger<RecordingStore> logger)
        : this(options.Value.Recording, Path.IsPathRooted(options.Value.Recording.Folder)
                   ? options.Value.Recording.Folder : Path.Combine(env.ContentRootPath, options.Value.Recording.Folder), logger)
    {
        if (Enabled)
            Maintain();
    }

    public RecordingStore(RecordingOptions options, string folder, ILogger logger)
    {
        _options = options;
        _folder = folder;
        _logger = logger;
    }

    public bool Enabled => _options.Enabled;
    public string Folder => _folder;
    public string ConsentLine => (_options.ConsentLine ?? IVRAgent.Voice.Policy.Policy.Current.Text("consent")).Trim();
    public int RetentionDays => _options.RetentionDays;

    // The recorder for a call, or null when recording is off or the folder cannot be written (the call goes on without it)
    public CallRecorder? Begin(string callSid, string tag, out string? problem)
    {
        problem = null;
        if (!Enabled)
            return null;
        try
        {
            DeleteOld();
            return new CallRecorder(NextFreePath(callSid));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            problem = $"could not start the recording in {_folder}: {ex.Message}";
            _logger.LogError("RECORDING [{Tag}] {Problem}", tag, problem);
            return null;
        }
    }

    // The finished recording of a call, or null
    public string? FindFile(string callSid)
    {
        var path = PathFor(callSid);
        return File.Exists(path) ? path : null;
    }

    public bool IsRecording(string callSid) => File.Exists(PathFor(callSid) + CallRecorder.PartSuffix);

    // Twilio's recording of the whole call as kept here (<CallSid>.full.wav), or null
    public string? FindWholeFile(string callSid)
    {
        var path = WholeCallPath(callSid);
        return File.Exists(path) ? path : null;
    }

    // What to play for a call, and how its times map onto it. The recording of the whole call when it is kept AND was placed on the call's timeline (it has the part with a person);
    // else our own recording (the agent and the caller only); a whole-call file that was not placed is played only when ours is gone (the times of the transcript then do not fit it).
    public PlaybackChoice Playback(CallRecord? record, string callSid)
    {
        var own = FindFile(callSid);
        if (record?.WholeRecording is { Status: WholeCallRecording.Downloaded } whole && FindWholeFile(callSid) is { } wholePath && (whole.OffsetMs is not null || own is null))
            return new PlaybackChoice(wholePath, PlaybackChoice.Whole, whole.OffsetMs ?? 0, whole.Seconds, whole.Segments, whole.Status);
        return own is null ? new PlaybackChoice(null, null, 0, null, [], record?.WholeRecording?.Status)
            : new PlaybackChoice(own, PlaybackChoice.Own, 0, record?.Recording?.Seconds, [], record?.WholeRecording?.Status);
    }

    // Deletes the finished recording of one call, including a second take (<CallSid>-2.wav) and a leftover part file.
    // Error is set when a matching file could not be deleted. A file of another call is left alone.
    public RecordingDeleteResult Delete(string callSid)
    {
        var sid = callSid.Trim();
        var safe = CallStore.FileSafe(sid);
        if (sid.Length == 0 || !string.Equals(sid, safe, StringComparison.Ordinal) || !Directory.Exists(_folder))
            return new RecordingDeleteResult(0, null);
        var deleted = 0;
        string? error = null;
        foreach (var file in new DirectoryInfo(_folder).EnumerateFiles(safe + "*.wav*"))
        {
            if (!IsRecordingName(file.Name, safe))
                continue;
            try
            {
                file.Delete();
                deleted++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error ??= $"could not delete {file.Name}";
                _logger.LogWarning("RECORDING {File} could not be deleted: {Error}", file.Name, ex.Message);
            }
        }
        if (deleted > 0)
            _logger.LogInformation("RECORDING deleted {Count} file(s) for {Sid}", deleted, sid);
        return new RecordingDeleteResult(deleted, error);
    }

    // Our own recording of a call (<sid>.wav and a later stream's <sid>-2.wav), deleted once Twilio's recording of the whole call (<sid>.full.wav) is kept here AND placed on the
    // call's timeline: it then has all ours has (and the part with a person), and it is what plays. Called when the call's after-call work is finished. Kept when Twilio's never came,
    // failed or could not be placed, while the call is still being recorded, and when Agent:Recording:KeepOwnWhenWhole is on.
    public RecordingDeleteResult DropOwnWhenWholeKept(CallRecord? record, string callSid)
    {
        // Twilio's started partway through the call (it records from the transfer): ours is the only one of what came before, so it is kept
        if (_options.KeepOwnWhenWhole || record?.WholeRecording is not { Status: WholeCallRecording.Downloaded, OffsetMs: >= -2000 } || FindWholeFile(callSid) is null || IsRecording(callSid))
            return new RecordingDeleteResult(0, null);
        var result = Delete(callSid);
        if (result.Deleted > 0)
            _logger.LogInformation("RECORDING [{Tag}] our own recording deleted ({Count} file(s)): Twilio's recording of the whole call is kept and placed", CallTrace.Tag(callSid), result.Deleted);
        return result;
    }

    // <sid>.wav, <sid>.wav.part, <sid>-2.wav, <sid>-2.wav.part. Not another call whose id only starts with this one.
    private static bool IsRecordingName(string name, string safe)
    {
        var part = CallRecorder.PartSuffix;
        if (name.Equals(safe + ".wav", StringComparison.OrdinalIgnoreCase))
            return true;
        if (name.Equals(safe + ".wav" + part, StringComparison.OrdinalIgnoreCase))
            return true;
        var prefix = safe + "-";
        if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;
        var rest = name[prefix.Length..];
        const string wav = ".wav";
        if (rest.EndsWith(wav + part, StringComparison.OrdinalIgnoreCase))
            rest = rest[..^(wav.Length + part.Length)];
        else if (rest.EndsWith(wav, StringComparison.OrdinalIgnoreCase))
            rest = rest[..^wav.Length];
        else
            return false;
        return rest.Length > 0 && rest.All(char.IsDigit);
    }

    // The finished recording of a call as the record names it (file, seconds, bytes), or null: for a call a restart cut off, whose recording was finished at start-up
    public RecordingInfo? Describe(string callSid)
    {
        if (FindFile(callSid) is not { } path)
            return null;
        try
        {
            var bytes = new FileInfo(path).Length;
            var seconds = Math.Round((double)Math.Max(0, bytes - 44) / (CallRecorder.SampleRate * 4), 1);   // stereo 16-bit: 4 bytes a sample, after the 44-byte header
            return new RecordingInfo(Path.GetFileName(path), seconds, bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // Where Twilio's recording of the whole call is kept once downloaded: next to our own, so the same retention deletes it
    public string WholeCallPath(string callSid) => Path.Combine(_folder, CallStore.FileSafe(callSid.Trim()) + ".full.wav");

    private string PathFor(string callSid) => Path.Combine(_folder, CallStore.FileSafe(callSid.Trim()) + ".wav");

    // A call can have a second audio stream (it was passed to a person who was not reached, and the agent took over again): that recording is <CallSid>-2.wav, never over the first
    private string NextFreePath(string callSid)
    {
        var path = PathFor(callSid);
        for (var n = 2; File.Exists(path) || File.Exists(path + CallRecorder.PartSuffix); n++)
            path = Path.Combine(_folder, $"{CallStore.FileSafe(callSid.Trim())}-{n}.wav");
        return path;
    }

    // At start-up (the app calls it): finish what a crash left, then delete what is too old
    public void Maintain()
    {
        if (!Directory.Exists(_folder))
            return;
        foreach (var part in Directory.GetFiles(_folder, "*.wav" + CallRecorder.PartSuffix))
        {
            try
            {
                var seconds = CallRecorder.Recover(part, part[..^CallRecorder.PartSuffix.Length]);
                _logger.LogWarning("RECORDING {File}: the app stopped during this call; the recording was finished ({Seconds} s kept)",
                    Path.GetFileName(part), seconds);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("RECORDING {File} could not be recovered: {Error}", Path.GetFileName(part), ex.Message);
            }
        }
        DeleteOld();
    }

    // Recordings older than the retention are deleted (by the time they were last written)
    public int DeleteOld()
    {
        if (_options.RetentionDays <= 0 || !Directory.Exists(_folder))
            return 0;
        var limit = DateTime.UtcNow.AddDays(-_options.RetentionDays);
        var deleted = 0;
        foreach (var file in new DirectoryInfo(_folder).EnumerateFiles("*.wav"))
        {
            try
            {
                if (file.LastWriteTimeUtc >= limit)
                    continue;
                file.Delete();
                deleted++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("RECORDING {File} could not be deleted: {Error}", file.Name, ex.Message);
            }
        }
        if (deleted > 0)
            _logger.LogInformation("RECORDING deleted {Count} recording(s) older than {Days} days", deleted, _options.RetentionDays);
        return deleted;
    }
}
