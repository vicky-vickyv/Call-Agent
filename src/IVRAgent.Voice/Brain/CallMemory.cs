using System.Text.RegularExpressions;
using IVRAgent.Voice.Flows;

namespace IVRAgent.Voice.Brain;

public sealed record SaveOutcome(bool Ok, string? Error, string? Stored);

public sealed record SubmitCheck(bool Ok, string? Code, string? Error);

// What the agent has learned in this call, and the rules about when it may act on it. Code, not GPT, decides:
//   • a detail is stored only if it passes its check (a phone number needs 7 to 15 digits, an email needs an @);
//   • the details can be read back only when every required one is known;
//   • a request can be submitted only after the read-back was heard in full, only after the CALLER has said a clear yes
//     to it (their own words, checked here: CallerYes), only if nothing changed since the read-back, and only once.
// Not thread-safe: the brain calls it under its own lock.
public sealed partial class CallMemory
{
    private readonly IReadOnlyList<FlowField> _fields;
    private readonly bool _confirmBefore;
    private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);
    private string? _readBackSnapshot;
    private int _readBackTurn = -1;
    private bool _readBackAgain;
    private Dictionary<string, string>? _heard;   // the values of the last read-back, as the caller heard them; null: none, or it was cut off
    private int _yesTurn = -1;   // the caller turn whose words were a clear yes to the current read-back; -1: none (9 Dec 2026: the model alone decided it, and "no" was saved)
    private const int TurnsForYes = 2;   // the caller's answer to the read-back: their next turn, or the one after a short question of theirs   // the caller went back to a detail after the read-back, even to the same value: read them back again

    // confirmBefore false (the flow says so): no read-back and no yes are needed, only the required details
    public CallMemory(IReadOnlyList<FlowField> fields, bool confirmBefore = true)
    {
        _fields = fields;
        _confirmBefore = confirmBefore;
    }

    public bool ConfirmBefore => _confirmBefore;

    // Caller turns so far in this call
    public int Turn { get; set; }

    public bool RequestSubmitted { get; private set; }
    public string? RequestId { get; private set; }

    public IReadOnlyDictionary<string, string> Known => new Dictionary<string, string>(_values, StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<string> MissingRequired =>
        _fields.Where(f => f.Required && !_values.ContainsKey(f.Name)).Select(f => f.Name).ToList();

    public IReadOnlyList<string> MissingOptional =>
        _fields.Where(f => !f.Required && !_values.ContainsKey(f.Name)).Select(f => f.Name).ToList();

    public FlowField? Field(string name) => _fields.FirstOrDefault(f => f.Name.Equals(name?.Trim(), StringComparison.OrdinalIgnoreCase));

    public IReadOnlyList<string> FieldList => _fields.Select(f => f.Name).ToList();

    public string FieldNames => string.Join(", ", FieldList);

    public SaveOutcome Save(string field, string value)
    {
        if (Field(field) is not { } def)
            return new(false, $"unknown field '{field}': use one of {FieldNames}", null);
        if (RequestSubmitted)
            return new(false, "the request was already submitted: for anything new use take_message", null);

        var text = (value ?? "").Trim();
        if (text.Length == 0)
            return new(false, $"no value for {def.Name}", null);

        string stored;
        switch (def.Kind.ToLowerInvariant())
        {
            case "phone":
                stored = SpokenNumbers.ToDigits(text);
                var digits = stored.Count(char.IsAsciiDigit);
                if (digits is < 7 or > 15)
                    return new(false, Policy.Policy.Current.Text("memoryPhoneDigits", ("digits", digits.ToString())), null);
                break;

            case "email":
                stored = NormalizeEmail(text);
                if (!EmailShape().IsMatch(stored))
                    return new(false, Policy.Policy.Current.Text("memoryEmailShape"), null);
                break;

            default:
                stored = text.Length <= 200 ? text : text[..200];
                break;
        }

        _values[def.Name] = stored;
        return new(true, null, stored);
    }

    // "john dot smith at example dot com" -> john.smith@example.com
    private static string NormalizeEmail(string spoken) =>
        spoken.Trim().Replace(" at ", "@", StringComparison.OrdinalIgnoreCase).Replace(" dot ", ".", StringComparison.OrdinalIgnoreCase).Replace(" ", "");

    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$")]
    private static partial Regex EmailShape();

    // ── read-back and submit ──────────────────────────────────────────────────

    private string Snapshot() => string.Join("|", _fields.Select(f => $"{f.Name}={(_values.TryGetValue(f.Name, out var v) ? v : "")}"));

    // What the agent reads to the caller, phone numbers digit by digit
    // The flow's read-back sentence (FlowCompletion.ReadBack); null: each detail with its label
    public string? ReadBackText { get; init; }

    // Each known detail as it is said, phone numbers in their groups
    public IReadOnlyDictionary<string, string> SpokenValues() => _fields.Where(f => _values.ContainsKey(f.Name)).ToDictionary(f => f.Name,
        f => f.Kind.Equals("phone", StringComparison.OrdinalIgnoreCase) ? SpokenNumbers.Speakable(_values[f.Name]) : _values[f.Name].TrimEnd(' ', '.'));

    // The details that differ from what the caller last heard read back (empty: none differ). Null: nothing was read back, or the caller did not hear it all: everything is to be read
    public IReadOnlyList<string>? ChangedSinceReadBack() => _heard is null ? null
        : _fields.Where(f => _values.TryGetValue(f.Name, out var v) && (!_heard.TryGetValue(f.Name, out var before) || before != v)).Select(f => f.Name).ToList();

    public void ReadBackNotHeard() => _heard = null;

    public string Summary()
    {
        var spoken = SpokenValues();
        if (!string.IsNullOrWhiteSpace(ReadBackText) && FlowText.Names(ReadBackText).All(spoken.ContainsKey))
            return FlowText.Fill(ReadBackText, spoken).Trim();
        return string.Join(". ", _fields.Where(f => spoken.ContainsKey(f.Name)).Select(f => $"{Capitalise(f.Label)}: {spoken[f.Name]}")) + ".";
    }

    private static string Capitalise(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    // Every required detail is known and the caller has not heard them as they are now: time to read them back
    public bool ReadBackDue => _confirmBefore && !RequestSubmitted && MissingRequired.Count == 0 && (_readBackSnapshot != Snapshot() || _readBackAgain);

    // The details were read back and nothing changed since: the request waits for the caller's yes
    public bool AwaitingYes => _confirmBefore && !RequestSubmitted && MissingRequired.Count == 0 && _readBackSnapshot == Snapshot();

    // The caller chose a detail again after the read-back (seen live: "no", other times asked, then the same time picked; nothing was due, and the model asked for the name it had)
    public void ReadBackAgain()
    {
        if (_readBackSnapshot is not null && !RequestSubmitted)
            _readBackAgain = true;
    }

    // Hand-off: details the caller already gave to the previous flow, kept where the new flow has such a field.
    // They go through the usual checks. Returns what was carried.
    public IReadOnlyDictionary<string, string> CarryFrom(IReadOnlyDictionary<string, string> known, IEnumerable<string> keys)
    {
        var carried = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in keys)
            if (known.TryGetValue(key, out var value) && Field(key) is { } field && Save(field.Name, value).Ok)
                carried[field.Name] = _values[field.Name];
        return carried;
    }

    public string? CheckReadBack() =>
        RequestSubmitted ? Policy.Policy.Current.Text("memoryAlreadySubmitted")
        : MissingRequired.Count > 0 ? Policy.Policy.Current.Text("memoryStillMissing", ("missing", string.Join(", ", MissingRequired)))
        : null;

    public void MarkReadBack()
    {
        _readBackSnapshot = Snapshot();
        _readBackTurn = Turn;
        _readBackAgain = false;
        _heard = new Dictionary<string, string>(_values, StringComparer.OrdinalIgnoreCase);
        _yesTurn = -1;   // a yes answers one read-back: this one needs its own
    }

    // The caller's words of the current turn (the whole turn, when they kept talking). After a read-back they heard, a clear yes is
    // recorded; a no, a correction or a hesitation takes back an earlier one; anything else (a question, "okay") changes nothing.
    public void NoteCallerWords(string words)
    {
        if (!_confirmBefore || RequestSubmitted || _readBackSnapshot is null || _heard is null || Turn <= _readBackTurn)
            return;
        switch (CallerYes.Of(words))
        {
            case CallerYes.Answer.Yes: _yesTurn = Turn; break;
            case CallerYes.Answer.NotYes: _yesTurn = -1; break;
        }
    }

    // The caller said a clear yes to the read-back as the details are now
    public bool YesHeard => _yesTurn > _readBackTurn && _readBackSnapshot is not null && _readBackSnapshot == Snapshot();

    public SubmitCheck CheckSubmit(bool callerConfirmed)
    {
        if (RequestSubmitted)
            return new(false, "already_submitted", Policy.Policy.Current.Text("submitAlready"));
        if (MissingRequired.Count > 0)
            return new(false, "missing_details", Policy.Policy.Current.Text("submitMissing", ("missing", string.Join(", ", MissingRequired))));
        if (!_confirmBefore)
            return new(true, null, null);   // this flow needs no read-back and no yes
        if (_readBackSnapshot is null)
            return new(false, "no_read_back", Policy.Policy.Current.Text("submitNoReadBack"));
        if (Turn <= _readBackTurn)
            return new(false, "same_turn", Policy.Policy.Current.Text("submitSameTurn"));
        if (_readBackSnapshot != Snapshot())
            return new(false, "changed_since_read_back", Policy.Policy.Current.Text("submitChanged"));
        if (Turn - _readBackTurn > TurnsForYes)
        {
            _readBackAgain = true;   // the system reads them back again in this reply
            return new(false, "read_back_too_long_ago", Policy.Policy.Current.Text("submitStale"));
        }
        if (_heard is null)
        {
            _readBackAgain = true;   // the caller cut the read-back off: the system reads them back again in this reply
            return new(false, "read_back_not_heard", Policy.Policy.Current.Text("submitNotHeard"));
        }
        if (!callerConfirmed)
            return new(false, "not_confirmed", Policy.Policy.Current.Text("submitNotConfirmed"));
        return new(true, null, null);
    }

    public void MarkSubmitted(string id)
    {
        RequestSubmitted = true;
        RequestId = id;
    }

    // What the agent is told about the call at the start of every turn, so it never asks for what it already has
    // forLog: phone numbers masked (the model gets them whole)
    public string StateSummary(bool forLog = false)
    {
        var policy = Policy.Policy.Current;
        return policy.Text("stateSummary",
            ("known", _values.Count == 0 ? policy.Text("stateNothing") : string.Join("; ", _fields.Where(f => _values.ContainsKey(f.Name)).Select(f => $"{f.Name} = {(forLog && f.Kind.Equals("phone", StringComparison.OrdinalIgnoreCase) ? IVRAgent.Application.Abstractions.PhoneMask.Mask(_values[f.Name]) : _values[f.Name])}"))),
            // a detail only the application sets (the time of a meeting) is said so here: the model kept trying to save it (and was refused) every time it saw it as still needed
            ("needed", MissingRequired.Count == 0 ? policy.Text("stateNothing") : string.Join(", ", MissingRequired.Select(n => _fields.Any(f => f.Name == n && f.Slot) ? $"{n} ({policy.Text("stateSlotNote")})" : n))),
            ("optional", MissingOptional.Count > 0 ? string.Join(", ", MissingOptional) : null),
            ("status", RequestSubmitted ? policy.Text("stateSubmitted", ("id", RequestId)) : AwaitingYes ? policy.Text("stateAwaitingYes") : policy.Text("stateNotSubmitted")));
    }
}
