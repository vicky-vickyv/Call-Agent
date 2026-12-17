using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Microsoft.Extensions.Options;
using IVRAgent.Application.Abstractions;
using IVRAgent.Application.Options;

namespace IVRAgent.Voice.Calls;

// Every call, in memory and as call-records/<CallSid>.json (Agent:CallsFolder, relative to the project folder). The file is
// rewritten while the call goes on (start, after each reply, the end, Twilio's final status), so a crash keeps most of it.
// The newest Agent:MaxCallsInMemory files are read back when the app starts. One lock guards everything: the writes
// are small and rare next to the audio.
// A call's record read from its file (see CallStore.ReadSaved)
public sealed record SavedCall(CallRecord? Record, string? Problem);

// Removed: a memory entry or a file was deleted. Error: a file that is still there could not be deleted.
public readonly record struct SavedDeleteResult(bool Removed, string? Error);

public sealed partial class CallStore : IDisposable
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly object _gate = new();
    private readonly Dictionary<string, CallRecord> _calls = new();
    private readonly ConcurrentDictionary<string, byte> _deleted = new(StringComparer.Ordinal);   // an operator deleted this call: do not write it again
    // The history insert and the delete take this together, so one cannot pass the other. It holds this process only.
    // A second process is not stopped by it; the .deleted file is what a restart, or a process that shares this folder, can see.
    private readonly SemaphoreSlim _historyGate = new(1, 1);
    private readonly HashSet<string> _loadedPending = new(StringComparer.Ordinal);   // read back at start-up still waiting for their call history row
    private readonly string _folder;
    private readonly ILogger _logger;
    private readonly int _maxInMemory;
    private readonly int _retentionDays;

    // Saving in the background (Agent:SaveRecordsInBackground): Save only notes that a record changed and a writer task writes it. A record saved again
    // before the writer reached it is written once, as it is then. _fileGate keeps the writes of one record in order: a record is turned into JSON and
    // written under it, so an older version can never overwrite a newer one (the order is always _fileGate, then _gate, never the other way round).
    private readonly bool _background;
    private readonly object _fileGate = new();
    private readonly HashSet<string> _dirty = new(StringComparer.Ordinal);
    private readonly Channel<string>? _writes;
    private readonly Task? _writer;

    public CallStore(IOptions<AgentOptions> options, IWebHostEnvironment env, ILogger<CallStore> logger)
        : this(Path.IsPathRooted(options.Value.CallsFolder) ? options.Value.CallsFolder : Path.Combine(env.ContentRootPath, options.Value.CallsFolder),
               logger, options.Value.MaxCallsInMemory, options.Value.CallRecordRetentionDays, options.Value.SaveRecordsInBackground)
    {
    }

    public CallStore(string folder, ILogger logger, int maxInMemory = 200, int retentionDays = 0, bool saveInBackground = false)
    {
        _folder = folder;
        _logger = logger;
        _maxInMemory = Math.Max(1, maxInMemory);
        _retentionDays = Math.Max(0, retentionDays);
        Load();
        _background = saveInBackground;
        if (_background)
        {
            _writes = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
            _writer = Task.Run(WriteLoopAsync);
        }
    }

    public string Folder => _folder;

    // A call has just been marked ended (its record has the end and the reason): the one place to save what is kept after a call
    public event Action<string>? CallEnded;

    internal void RaiseEnded(string sid)
    {
        try
        {
            CallEnded?.Invoke(sid);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CALLS [{Sid}] something that follows a call's end failed", sid);   // never the call's concern
        }
    }

    // The call's trace: creates the record the first time a CallSid is seen (the webhook, the audio stream or Twilio's
    // status), and returns the same record's trace every time after
    public CallTrace Open(string? callSid, string? from = null, string? to = null, string? direction = null)
    {
        if (string.IsNullOrWhiteSpace(callSid))
            return CallTrace.Off;
        var sid = callSid.Trim();

        // A call that is not in memory but has a saved file (it was pushed out by newer calls, or a restart came and it was older than what start-up reads back) is read from its file: a late
        // report of Twilio's must not make an empty record that the next save would write over the saved one. Read outside the lock (the order of the locks is _fileGate, then _gate).
        CallRecord? onDisk = null;
        bool known;
        lock (_gate)
            known = _calls.ContainsKey(sid);
        if (!known)
            onDisk = ReadFile(sid);

        lock (_gate)
        {
            if (WasDeleted(sid))
            {
                _logger.LogInformation("CALLS [{Sid}] not opened: an operator deleted this call", sid);
                return CallTrace.Off;
            }
            if (!_calls.TryGetValue(sid, out var record))
            {
                record = onDisk ?? CallRecord.Create(sid, CallTrace.Tag(sid), DateTimeOffset.Now);
                if (onDisk is not null)
                    record.OrderTranscript();
                _calls[sid] = record;
                Evict(sid);
            }
            record.From ??= Clean(from);   // as Twilio gave them: the call history keeps them, the dashboard and the API show them masked (PhoneMask.Shown), the logs never have them whole
            record.To ??= Clean(to);
            record.Direction ??= string.IsNullOrWhiteSpace(direction) ? null : direction.Trim();
            return new CallTrace(this, record.CallSid, record.Tag, _logger);
        }
    }

    private static string? Clean(string? number) => string.IsNullOrWhiteSpace(number) ? null : number.Trim();

    // The record in the call's saved file, as it was last written; null when there is none, it cannot be read, or it holds another call
    private CallRecord? ReadFile(string sid)
    {
        try
        {
            var path = PathFor(sid);
            if (!File.Exists(path))
                return null;
            var record = JsonSerializer.Deserialize<CallRecord>(File.ReadAllText(path), Json);
            return record is not null && string.Equals(record.CallSid, sid, StringComparison.Ordinal) ? record : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning("CALLS {File} could not be read to open the call again: {Error}", FileSafe(sid) + ".json", ex.Message);
            return null;
        }
    }

    // Changes a record under the lock
    internal void Update(string sid, Action<CallRecord> change)
    {
        lock (_gate)
            if (_calls.TryGetValue(sid, out var record))
                change(record);
    }

    // Saves the record: at once, or (saving in the background) by the writer a moment later, so the caller of Save never waits for the disk.
    // The first successful write is the "record saved" checkpoint.
    internal void Save(string sid)
    {
        if (WasDeleted(sid))
            return;
        if (!_background)
        {
            Write(sid);
            return;
        }
        lock (_gate)
            if (!_calls.ContainsKey(sid) || !_dirty.Add(sid))
                return;   // not a call of this store, or already waiting for the writer (it writes the record as it is when it gets there)
        if (!_writes!.Writer.TryWrite(sid))
            Write(sid);   // the writer has stopped (the application is shutting down): written at once
    }

    // A record that waits for the writer is written now (a reader of the file must see the latest; also at shut-down). Under _fileGate, so a write the background writer has
    // already begun (it takes the record off the waiting list when it starts) is finished first: the reader never sees the file before it, or while it is being replaced.
    public void Flush(string callSid)
    {
        var sid = callSid.Trim();
        lock (_fileGate)
        {
            bool waiting;
            lock (_gate)
                waiting = _dirty.Contains(sid);
            if (waiting)
                Write(sid);
        }
    }

    // Every record that waits for the writer is written now
    public void FlushAll()
    {
        List<string> waiting;
        lock (_gate)
            waiting = _dirty.ToList();
        foreach (var sid in waiting)
            Write(sid);
    }

    private async Task WriteLoopAsync()
    {
        await foreach (var sid in _writes!.Reader.ReadAllAsync())
        {
            try
            {
                Write(sid);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "CALLS [{Sid}] the background save failed", sid);   // never stops the writer
            }
        }
    }

    // Writes the file now: the record is turned into JSON under the store's lock (memory only), the disk is written outside it
    private void Write(string sid)
    {
        lock (_fileGate)
        {
            string json, tag, path;
            lock (_gate)
            {
                _dirty.Remove(sid);
                if (!_calls.TryGetValue(sid, out var record))
                    return;
                path = PathFor(sid);
                tag = record.Tag;
                if (record.Get(CallCheckpoints.Stored) is { State: CheckpointState.Waiting })
                    if (record.Reach(CallCheckpoints.Stored, Path.GetFileName(path), DateTimeOffset.Now) is { } stored)
                        _logger.LogInformation("CHECKPOINT [{Tag}] {Id} {Name}: passed (+{Ms} ms) - {File}", record.Tag, stored.Id, stored.Name,
                            stored.SincePreviousMs, Path.GetFileName(path));
                json = JsonSerializer.Serialize(record, Json);
            }
            WriteFile(sid, path, json, tag);
        }
    }

    // The disk part of a save (under _fileGate): a reader never sees half a file. A deleted call is not written back.
    private void WriteFile(string sid, string path, string json, string tag)
    {
        if (WasDeleted(sid))
            return;
        try
        {
            Directory.CreateDirectory(_folder);
            var temp = path + ".tmp";
            File.WriteAllText(temp, json);
            if (WasDeleted(sid))
            {
                TryDeleteFile(temp, out _);
                return;
            }
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError("CALLS [{Tag}] could not save {Path}: {Error}", tag, path, ex.Message);
        }
    }

    // Changes the record of a call this store has and saves it: in memory, or only in its saved file (a late report, such as Twilio's about a recording: it comes after the call
    // has ended, maybe after a restart or once the call has left memory). Unlike Open it never starts a record, so it can never put an empty one over a saved file: false for a
    // call it does not know, or whose file cannot be read now.
    public bool Change(string? callSid, Action<CallRecord> change)
    {
        var sid = callSid?.Trim() ?? "";
        if (sid.Length == 0 || WasDeleted(sid))
            return false;
        var inMemory = false;
        lock (_gate)
            if (!WasDeleted(sid) && _calls.TryGetValue(sid, out var record))
            {
                change(record);
                inMemory = true;
            }
        if (inMemory)
        {
            Save(sid);
            return true;
        }

        lock (_fileGate)
        {
            SavedCall saved;
            try
            {
                saved = ReadSaved(sid);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("CALLS {File} could not be read to change it: {Error}", FileSafe(sid) + ".json", ex.Message);
                return false;
            }
            if (saved.Record is not { } kept || WasDeleted(sid))
                return false;
            change(kept);
            if (WasDeleted(sid))
                return false;
            WriteFile(sid, PathFor(sid), JsonSerializer.Serialize(kept, Json), kept.Tag);
            return true;
        }
    }

    // The application is stopping: the writer finishes and every record still waiting is written
    public void Dispose()
    {
        _writes?.Writer.TryComplete();
        try { _writer?.Wait(TimeSpan.FromSeconds(10)); }
        catch (AggregateException) { /* the loop logs its own errors */ }
        FlushAll();
    }

    // The record as JSON (a copy: safe to send while the call goes on), or null when there is no such call. A call no longer kept in memory (only the newest
    // Agent:MaxCallsInMemory are) is read from its file, as it was last saved; it is not put back in memory.
    public string? ToJson(string callSid)
    {
        var sid = callSid.Trim();
        lock (_gate)
        {
            if (_calls.TryGetValue(sid, out var record))
                return JsonSerializer.Serialize(record, Json);
        }
        return FromFile(sid);
    }

    // The saved file of a call that is not in memory, or null (no file, or one that cannot be read)
    private string? FromFile(string sid)
    {
        try
        {
            var saved = ReadSaved(sid);
            if (saved.Record is not { } record)
            {
                if (saved.Problem is not (null or NoSavedFile))
                    _logger.LogWarning("CALLS {File} could not be read: {Error}", FileSafe(sid) + ".json", saved.Problem);
                return null;
            }
            record.OrderTranscript();   // a record saved before the lines were kept in the order they were said
            return JsonSerializer.Serialize(record, Json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("CALLS {File} could not be read: {Error}", FileSafe(sid) + ".json", ex.Message);
            return null;
        }
    }

    public const string NoSavedFile = "there is no saved file";

    // A call's record as its file on disk holds it (not the copy in memory), exactly as saved: Record is null and Problem says why when the file is missing, is not a record, or holds
    // another call. A file that is busy or cannot be opened throws IOException: the caller may try again.
    public SavedCall ReadSaved(string callSid)
    {
        var sid = callSid.Trim();
        if (sid.Length == 0)
            return new SavedCall(null, "no CallSid");
        Flush(sid);   // a save still waiting for the background writer is written first: the file is the latest
        var path = PathFor(sid);
        if (!File.Exists(path))
            return new SavedCall(null, NoSavedFile);
        try
        {
            var record = JsonSerializer.Deserialize<CallRecord>(File.ReadAllText(path), Json);
            if (record is null)
                return new SavedCall(null, "the file is empty");
            if (!string.Equals(record.CallSid, sid, StringComparison.Ordinal))
                return new SavedCall(null, "the file holds another call");   // a file named for this CallSid is not this call's record when it says another
            return new SavedCall(record, null);
        }
        catch (JsonException ex)
        {
            return new SavedCall(null, "the file is not a call record: " + ex.Message);
        }
    }

    // This instance has the call: in memory, or as a saved file
    public bool Knows(string callSid)
    {
        var sid = callSid.Trim();
        if (sid.Length == 0)
            return false;
        lock (_gate)
            if (_calls.ContainsKey(sid))
                return true;
        return File.Exists(PathFor(sid));
    }

    // The calls read back at start-up that have ended without their row in the call history: those a restart cut off, and those that ended just before it.
    // (A call of this run is saved when it ends: it is never in this list.)
    public IReadOnlyList<string> PendingHistory()
    {
        lock (_gate)
            return _calls.Values.Where(r => _loadedPending.Contains(r.CallSid) && r.HistoryPending && r.EndedAt is not null)
                .OrderBy(r => r.StartedAt).Select(r => r.CallSid).ToList();
    }

    // The call history has the call's row: the record says so (and its file is saved)
    public void HistorySaved(string callSid)
    {
        if (WasDeleted(callSid))
            return;
        var sid = callSid.Trim();
        var known = false;
        Update(sid, r =>
        {
            known = true;
            r.HistoryPending = false;
        });
        if (known)
            Save(sid);
    }

    // A copy of the record as it is now (safe to read while the call goes on), or null when there is no such call
    public CallRecord? Snapshot(string callSid)
    {
        var json = ToJson(callSid);
        return json is null ? null : JsonSerializer.Deserialize<CallRecord>(json, Json);
    }

    // A view of each call kept in memory, newest first, made under the store's lock: the record is read where it is, not copied to JSON and back
    // (a page that shows many calls costs the calls nothing). view must only read the record, and keep nothing of it that can still change.
    public IReadOnlyList<T> Select<T>(int limit, Func<CallRecord, T> view)
    {
        lock (_gate)
            return _calls.Values.OrderByDescending(r => r.StartedAt).Take(Math.Max(1, limit)).Select(view).ToList();
    }

    public IReadOnlyList<CallSummary> List(int limit = 50)
    {
        lock (_gate)
            return _calls.Values.OrderByDescending(r => r.StartedAt).Take(Math.Max(1, limit)).Select(r => r.Summary()).ToList();
    }

    public int Count
    {
        get { lock (_gate) return _calls.Count; }
    }

    // Still on the phone: the record is in memory and has not ended. A finished call is not in progress.
    public bool IsInProgress(string callSid)
    {
        var sid = callSid.Trim();
        lock (_gate)
            return _calls.TryGetValue(sid, out var record) && record.EndedAt is null;
    }

    // The history insert and the delete of one call. The lock is released on every way out, including a failure.
    // WaitAsync throwing means the lock was not taken, so it is not released here.
    public async Task<T> WithHistoryAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        await _historyGate.WaitAsync(ct);
        try
        {
            return await action();
        }
        finally
        {
            _historyGate.Release();
        }
    }

    // The operator deleted this call. The marker is written and flushed before the memory mark, so a crash
    // still has it. False when the marker could not be written: the call is not marked and the database is left alone.
    public bool MarkDeleted(string callSid)
    {
        var sid = callSid.Trim();
        if (sid.Length is 0 or > 64 || !string.Equals(sid, FileSafe(sid), StringComparison.Ordinal))
            return false;
        if (!TryWriteMarker(sid))
            return false;
        _deleted[sid] = 1;
        return true;
    }

    // Takes the mark off. False when the marker file is still there: the mark stays, so the call cannot be saved again.
    public bool UnmarkDeleted(string callSid)
    {
        var sid = callSid.Trim();
        _deleted.TryRemove(sid, out _);
        if (sid.Length == 0 || !string.Equals(sid, FileSafe(sid), StringComparison.Ordinal))
            return true;
        try
        {
            var path = MarkerPath(sid);
            if (File.Exists(path))
                File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _deleted[sid] = 1;
            _logger.LogError("CALLS [{Sid}] the deleted-call marker could not be removed: {Error}", sid, ex.Message);
            return false;
        }
    }

    public bool WasDeleted(string? callSid)
    {
        if (string.IsNullOrWhiteSpace(callSid))
            return false;
        var sid = callSid.Trim();
        if (_deleted.ContainsKey(sid))
            return true;
        if (sid.Length is 0 or > 64 || !string.Equals(sid, FileSafe(sid), StringComparison.Ordinal))
            return false;
        if (!File.Exists(MarkerPath(sid)))
            return false;
        _deleted[sid] = 1;
        return true;
    }

    private bool TryWriteMarker(string sid)
    {
        var path = MarkerPath(sid);
        try
        {
            Directory.CreateDirectory(_folder);
            using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 256, FileOptions.WriteThrough);
            stream.Write(Encoding.UTF8.GetBytes(sid));
            stream.Flush(true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError("CALLS [{Sid}] the deleted-call marker could not be written: {Error}", sid, ex.Message);
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                // a marker left behind still says the call was deleted
            }
            return false;
        }
    }

    private string MarkerPath(string sid) => Path.Combine(_folder, FileSafe(sid) + ".deleted");

    // Drops a finished call from memory and deletes its saved file. An in-progress call is left alone.
    // Error is set when a file that is there could not be deleted.
    public SavedDeleteResult DeleteSaved(string callSid)
    {
        var sid = callSid.Trim();
        if (sid.Length == 0 || sid.Length > 64 || !string.Equals(sid, FileSafe(sid), StringComparison.Ordinal))
            return new SavedDeleteResult(false, "That call id is not valid.");
        lock (_fileGate)
        {
            bool removed;
            lock (_gate)
            {
                if (_calls.TryGetValue(sid, out var record) && record.EndedAt is null)
                    return new SavedDeleteResult(false, "This call is still in progress.");
                removed = _calls.Remove(sid);
                _dirty.Remove(sid);
                _loadedPending.Remove(sid);
            }
            var path = PathFor(sid);
            var deleted = TryDeleteFile(path, out var error);
            var deletedTemp = TryDeleteFile(path + ".tmp", out var tempError);
            error ??= tempError;
            if (removed || deleted || deletedTemp)
                _logger.LogInformation("CALLS [{Sid}] the saved call record was deleted", sid);
            return new SavedDeleteResult(removed || deleted || deletedTemp, error);
        }
    }

    private static bool TryDeleteFile(string path, out string? error)
    {
        error = null;
        try
        {
            if (!File.Exists(path))
                return false;
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"could not delete {Path.GetFileName(path)}";
            return false;
        }
    }

    private string PathFor(string sid) => Path.Combine(_folder, FileSafe(sid) + ".json");

    // A CallSid as a file name: nothing but letters, digits, _ and -, so it cannot name another folder
    internal static string FileSafe(string sid)
    {
        var safe = UnsafeChars().Replace(sid, "_");
        return safe.Length <= 64 ? safe : safe[..64];
    }

    [GeneratedRegex("[^A-Za-z0-9_-]")]
    private static partial Regex UnsafeChars();

    // Keeps the newest calls only; an unfinished call is never dropped
    // keep: the call that has just been opened (an old, ended call read back from its file would otherwise be the first to go)
    private void Evict(string keep)
    {
        while (_calls.Count > _maxInMemory)
        {
            var oldest = _calls.Values.Where(r => r.EndedAt is not null && r.CallSid != keep).OrderBy(r => r.StartedAt).FirstOrDefault();
            if (oldest is null)
                return;
            _calls.Remove(oldest.CallSid);
        }
    }

    private void Load()
    {
        if (!Directory.Exists(_folder))
            return;
        foreach (var file in new DirectoryInfo(_folder).EnumerateFiles("*.deleted"))
        {
            var sid = Path.GetFileNameWithoutExtension(file.Name);
            if (sid.Length is > 0 and <= 64 && string.Equals(sid, FileSafe(sid), StringComparison.Ordinal))
                _deleted[sid] = 1;
        }
        if (_retentionDays > 0)
        {
            var cutoff = DateTime.UtcNow.AddDays(-_retentionDays);
            var removed = 0;
            foreach (var file in new DirectoryInfo(_folder).EnumerateFiles("*.json"))
            {
                if (file.LastWriteTimeUtc >= cutoff) continue;
                try { file.Delete(); removed++; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { _logger.LogWarning("CALLS {File} exceeded {Days}-day retention but could not be deleted: {Error}", file.Name, _retentionDays, ex.Message); }
            }
            if (removed > 0) _logger.LogInformation("CALLS removed {Count} call record file(s) older than {Days} days", removed, _retentionDays);
            // A marker goes only once its call file is already gone. While the file remains, dropping the marker would load the call again.
            var removedMarkers = 0;
            foreach (var file in new DirectoryInfo(_folder).EnumerateFiles("*.deleted"))
            {
                if (file.LastWriteTimeUtc >= cutoff) continue;
                var sid = Path.GetFileNameWithoutExtension(file.Name);
                if (File.Exists(Path.Combine(_folder, sid + ".json")) || File.Exists(Path.Combine(_folder, sid + ".json.tmp")))
                    continue;
                try
                {
                    file.Delete();
                    _deleted.TryRemove(sid, out _);
                    removedMarkers++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { _logger.LogWarning("CALLS {File} exceeded {Days}-day retention but could not be deleted: {Error}", file.Name, _retentionDays, ex.Message); }
            }
            if (removedMarkers > 0) _logger.LogInformation("CALLS removed {Count} deleted-call marker(s) older than {Days} days", removedMarkers, _retentionDays);
        }
        var loaded = 0;
        var recovered = new List<string>();
        foreach (var file in new DirectoryInfo(_folder).EnumerateFiles("*.json").OrderByDescending(f => f.LastWriteTimeUtc).Take(_maxInMemory))
        {
            try
            {
                var record = JsonSerializer.Deserialize<CallRecord>(File.ReadAllText(file.FullName), Json);
                if (record is null || string.IsNullOrWhiteSpace(record.CallSid))
                    continue;
                if (WasDeleted(record.CallSid))
                {
                    _logger.LogInformation("CALLS [{Sid}] not loaded: an operator deleted this call", record.CallSid);
                    continue;
                }
                record.OrderTranscript();   // a record saved before the lines were kept in the order they were said
                if (record.EndedAt is null)
                {
                    Recover(record, new DateTimeOffset(file.LastWriteTime));
                    recovered.Add(record.CallSid);
                }
                _calls[record.CallSid] = record;
                if (record.HistoryPending)
                    _loadedPending.Add(record.CallSid);
                loaded++;
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                _logger.LogWarning("CALLS {File} could not be read and is skipped: {Error}", file.Name, ex.Message);
            }
        }
        foreach (var sid in recovered)
            Save(sid);   // the file says it has ended now: a second restart does not recover it again
        if (loaded > 0)
            _logger.LogInformation("CALLS loaded {Count} earlier call(s) from {Folder}{Interrupted}", loaded, _folder,
                recovered.Count == 0 ? "" : $" ({recovered.Count} were cut off by a restart: marked ended at the last moment they were saved, and their call history row is saved now)");
    }

    // A call a restart cut off never ended: it ends at the last moment anything of it was saved, says so, and still gets its call history row
    internal static void Recover(CallRecord record, DateTimeOffset lastWritten)
    {
        var start = record.StreamStartedAt ?? record.StartedAt;
        var lastSaid = record.Transcript.Count == 0 ? (DateTimeOffset?)null : start.AddMilliseconds(record.Transcript.Max(t => t.AtMs));
        var lastCheckpoint = record.Checkpoints.Where(c => c.At.HasValue).Select(c => c.At!.Value).DefaultIfEmpty(record.StartedAt).Max();
        var end = new[] { lastWritten, lastCheckpoint, lastSaid ?? record.StartedAt, record.StartedAt }.Max();

        record.EndReason ??= "unknown: the app stopped while this call was running";
        record.EndedAt = end;
        record.DurationSeconds ??= Math.Round(Math.Max(0, (end - start).TotalSeconds), 1);
        record.Fail(CallCheckpoints.Ended, "the app stopped while this call was running: it is taken as ended at the last moment it was saved", end);
        record.HistoryPending = true;
    }
}
