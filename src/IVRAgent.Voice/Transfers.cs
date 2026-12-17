using System.Collections.Concurrent;
using IVRAgent.Application.Options;

namespace IVRAgent.Voice;

public sealed record TransferNote(string Name, string? CallerNumber, string? CalledNumber);

public sealed class TransferNotes
{
    // The start parameter of the audio stream that takes a transferred call back: its value says why (nobody answered, or the person talked to the caller)
    public const string ResumeParameter = "resume";
    public const string ResumeNobody = "transfer";
    public const string ResumeTalked = "talked";

    private sealed class Entry(TransferNote note, DateTimeOffset at)
    {
        public TransferNote Note { get; } = note;
        public DateTimeOffset PutAt { get; } = at;
        public bool Claimed { get; set; }
    }

    private static readonly TimeSpan ToClaim = TimeSpan.FromMinutes(1);       // Twilio asks what to do next right after the stream closes
    private static readonly TimeSpan ToFinish = TimeSpan.FromHours(6);        // a claimed one lives while the person talks to the caller
    private readonly ConcurrentDictionary<string, Entry> _notes = new();
    private readonly TimeProvider _clock;

    public TransferNotes(TimeProvider? clock = null) => _clock = clock ?? TimeProvider.System;

    public void Put(string callSid, TransferNote note)
    {
        Purge();
        _notes[callSid] = new Entry(note, _clock.GetUtcNow());
    }

    // The note of the call, once, and only soon after it was left (a note nobody came for is not used a minute later)
    public TransferNote? Claim(string callSid)
    {
        if (!_notes.TryGetValue(callSid, out var entry) || entry.Claimed || _clock.GetUtcNow() - entry.PutAt > ToClaim)
            return null;
        entry.Claimed = true;
        return entry.Note;
    }

    // The note of a claimed transfer, for the dial's result; it is removed
    public TransferNote? Finish(string callSid) => _notes.TryRemove(callSid, out var entry) && entry.Claimed ? entry.Note : null;

    public int Count => _notes.Count;

    private void Purge()
    {
        var now = _clock.GetUtcNow();
        foreach (var (sid, entry) in _notes)
            if (now - entry.PutAt > (entry.Claimed ? ToFinish : ToClaim))
                _notes.TryRemove(sid, out _);
    }
}
