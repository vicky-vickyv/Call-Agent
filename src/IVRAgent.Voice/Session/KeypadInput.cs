namespace IVRAgent.Voice.Session;

// A finished entry: the keys, and whether the caller ended it with # (a lone key with no # is a menu key; anything else is typed text)
public sealed record KeypadEntry(string Keys, bool EndedWithHash);

// The keys a caller presses, collected into ENTRIES ("1234#" is one entry, "1", "2", a pause, "3" is two). One per call, used only from the
// call's event loop, so it needs no locks. An entry ends when the caller presses # (the # is not part of it) or when no key has come for
// PauseMs. What an entry MEANS is not decided here: the call hands it to the brain as the caller's words (KeypadText), where a typed passcode
// is checked like a spoken one.
public sealed class KeypadInput
{
    private readonly int _pauseMs;
    private readonly List<char> _keys = [];
    private long _lastKeyAt;

    public KeypadInput(int pauseMs) => _pauseMs = pauseMs;

    // Keys pressed in the whole call (the call record counts them)
    public int Pressed { get; private set; }

    // Keys of the entry being typed
    public int Waiting => _keys.Count;

    // A key a phone keypad has: 0-9, * and #. Twilio also sends A-D on some networks: those are not keys here.
    public static bool IsKey(string? key) => key is { Length: 1 } && (char.IsAsciiDigit(key[0]) || key[0] is '*' or '#');

    // A key was pressed at time `now` (ms). Returns the finished entry when this key ended it, else null. A # with nothing before it is nothing.
    public KeypadEntry? Press(string key, long now)
    {
        if (!IsKey(key))
            return null;
        Pressed++;
        _lastKeyAt = now;
        if (key[0] != '#')
        {
            _keys.Add(key[0]);
            return null;
        }
        return Finish(endedWithHash: true);
    }

    // Called on the call's clock: the entry that has waited for one more key, else null. A LONE key waits only singleKeyPauseMs when it is given
    // (a flow with a menu: a key on the menu should not wait as long as a passcode that is still being typed).
    public KeypadEntry? Poll(long now, int? singleKeyPauseMs = null)
    {
        var pause = _keys.Count == 1 && singleKeyPauseMs is { } single ? single : _pauseMs;
        return _keys.Count > 0 && now - _lastKeyAt >= pause ? Finish(endedWithHash: false) : null;
    }

    private KeypadEntry? Finish(bool endedWithHash)
    {
        if (_keys.Count == 0)
            return null;
        var entry = new KeypadEntry(new string(_keys.ToArray()), endedWithHash);
        _keys.Clear();
        return entry;
    }
}
