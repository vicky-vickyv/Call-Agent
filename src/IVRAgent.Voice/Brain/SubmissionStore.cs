using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using IVRAgent.Voice.Calls;
using IVRAgent.Application.Abstractions;

namespace IVRAgent.Voice.Brain;

public sealed record SubmissionRecord(string Id, string Kind, string Flow, DateTimeOffset SavedAt, string CallSid,
    IReadOnlyDictionary<string, string> Fields, string? Message);

// Where requests and messages taken on a call are kept. The kind is the flow's own word for what it collects
// ("demo_request", "callback_request", "lead"): always a REQUEST that a person follows up, never a booking.
// "message" is anything else the caller asked to pass on. flow says which flow took it.
public interface ISubmissionStore
{
    // Returns the id the caller's request is known by
    string Save(string kind, string flow, string callSid, IReadOnlyDictionary<string, string> fields, string? message);

    // Newest first
    IReadOnlyList<SubmissionRecord> List(int limit = 50, string? kind = null);

    SubmissionRecord? Get(string id);

    // Deletes every saved request for this call. Error is set when a matching file could not be deleted.
    SubmissionDeleteResult DeleteForCall(string callSid);
}

// Deleted: how many requests were removed. Error: a matching file could not be deleted.
public readonly record struct SubmissionDeleteResult(int Deleted, string? Error);

// One JSON file per request in the submissions folder (Agent:SubmissionsFolder, relative to the project folder)
public sealed partial class FileSubmissionStore : ISubmissionStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly string _folder;
    private readonly ILogger _logger;
    private int _counter;

    public FileSubmissionStore(IOptions<AgentOptions> options, IWebHostEnvironment env, ILogger<FileSubmissionStore> logger)
        : this(Path.IsPathRooted(options.Value.SubmissionsFolder) ? options.Value.SubmissionsFolder : Path.Combine(env.ContentRootPath, options.Value.SubmissionsFolder), logger)
    {
    }

    public FileSubmissionStore(string folder, ILogger logger)
    {
        _folder = folder;
        _logger = logger;
    }

    public string Folder => _folder;

    public string Save(string kind, string flow, string callSid, IReadOnlyDictionary<string, string> fields, string? message)
    {
        Directory.CreateDirectory(_folder);
        var id = $"{DateTime.Now:yyyyMMdd-HHmmss}-{CallTrace.Tag(callSid)["twilio:".Length..]}-{Interlocked.Increment(ref _counter)}";
        var record = new SubmissionRecord(id, kind, flow, DateTimeOffset.Now, callSid, fields, message);
        File.WriteAllText(Path.Combine(_folder, $"{kind}-{id}.json"), JsonSerializer.Serialize(record, Json));

        // phone numbers are masked in the log; the file has the real ones, because that is the point of it
        var summary = string.Join(", ", fields.Select(f => $"{f.Key}={(f.Key.Contains("phone", StringComparison.OrdinalIgnoreCase) ? PhoneMask.Mask(f.Value) : f.Value)}"));
        _logger.LogInformation("SUBMISSION [{Tag}] saved {Kind} {Id} ({Flow}): {Summary}{Message}", CallTrace.Tag(callSid), kind, id, flow, summary,
            message is null ? "" : $" message=\"{message}\"");
        return id;
    }

    // The saved files, newest first (by the time each was written); one that cannot be read is skipped with a warning
    public IReadOnlyList<SubmissionRecord> List(int limit = 50, string? kind = null)
    {
        if (!Directory.Exists(_folder))
            return [];
        var records = new List<SubmissionRecord>();
        foreach (var file in new DirectoryInfo(_folder).EnumerateFiles("*.json").OrderByDescending(f => f.LastWriteTimeUtc))
        {
            if (records.Count >= Math.Max(1, limit))
                break;
            if (Read(file) is { } record && (string.IsNullOrWhiteSpace(kind) || record.Kind.Equals(kind.Trim(), StringComparison.OrdinalIgnoreCase)))
                records.Add(record);
        }
        return records;
    }

    public SubmissionRecord? Get(string id)
    {
        if (!Directory.Exists(_folder) || !SafeId().IsMatch(id ?? ""))
            return null;   // the id becomes part of a file name: nothing but letters, digits, _ and -
        return new DirectoryInfo(_folder).EnumerateFiles($"*-{id}.json").Select(Read).FirstOrDefault(r => r is not null && r.Id == id);
    }

    public SubmissionDeleteResult DeleteForCall(string callSid)
    {
        var sid = callSid.Trim();
        if (sid.Length == 0 || !Directory.Exists(_folder))
            return new SubmissionDeleteResult(0, null);
        var deleted = 0;
        string? error = null;
        foreach (var file in new DirectoryInfo(_folder).EnumerateFiles("*.json"))
        {
            SubmissionRecord? record;
            try
            {
                record = JsonSerializer.Deserialize<SubmissionRecord>(File.ReadAllText(file.FullName));
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                continue;   // not a request this store can identify; another call's file is never deleted by a failed read
            }
            if (record is null || !string.Equals(record.CallSid, sid, StringComparison.Ordinal))
                continue;
            try
            {
                file.Delete();
                deleted++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error ??= $"could not delete {file.Name}";
                _logger.LogWarning("SUBMISSION {File} could not be deleted: {Error}", file.Name, ex.Message);
            }
        }
        if (deleted > 0)
            _logger.LogInformation("SUBMISSION deleted {Count} request file(s) for {Sid}", deleted, sid);
        return new SubmissionDeleteResult(deleted, error);
    }

    [GeneratedRegex("^[A-Za-z0-9_-]+$")]
    private static partial Regex SafeId();

    private SubmissionRecord? Read(FileInfo file)
    {
        try
        {
            return JsonSerializer.Deserialize<SubmissionRecord>(File.ReadAllText(file.FullName));
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            _logger.LogWarning("SUBMISSION {File} could not be read and is skipped: {Error}", file.Name, ex.Message);
            return null;
        }
    }
}

// Keeps requests in memory only: the text test endpoint and tests
public sealed class MemorySubmissionStore : ISubmissionStore
{
    private readonly ConcurrentQueue<SubmissionRecord> _saved = new();
    private int _counter;

    public IReadOnlyList<SubmissionRecord> Saved => _saved.ToArray();

    public string Save(string kind, string flow, string callSid, IReadOnlyDictionary<string, string> fields, string? message)
    {
        var id = $"memory-{Interlocked.Increment(ref _counter)}";
        _saved.Enqueue(new SubmissionRecord(id, kind, flow, DateTimeOffset.Now, callSid, new Dictionary<string, string>(fields), message));
        return id;
    }

    public IReadOnlyList<SubmissionRecord> List(int limit = 50, string? kind = null) =>
        _saved.Reverse().Where(r => string.IsNullOrWhiteSpace(kind) || r.Kind.Equals(kind.Trim(), StringComparison.OrdinalIgnoreCase))
            .Take(Math.Max(1, limit)).ToList();

    public SubmissionRecord? Get(string id) => _saved.FirstOrDefault(r => r.Id == id);

    public SubmissionDeleteResult DeleteForCall(string callSid)
    {
        var sid = callSid.Trim();
        var kept = new List<SubmissionRecord>();
        var deleted = 0;
        while (_saved.TryDequeue(out var row))
        {
            if (string.Equals(row.CallSid, sid, StringComparison.Ordinal))
                deleted++;
            else
                kept.Add(row);
        }
        foreach (var row in kept)
            _saved.Enqueue(row);
        return new SubmissionDeleteResult(deleted, null);
    }
}
