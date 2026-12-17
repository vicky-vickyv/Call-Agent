using System.Collections.Concurrent;

namespace IVRAgent.Voice.Speak;

// The audio of the lines the application says word for word (the greeting, a menu line, the goodbye, the apology), kept once they have been
// spoken: the next time, on any call, they play at once without asking the voice. That takes Aura's wait for its first audio (about 0.3 s)
// out of every fixed line, and lets the greeting start before the voice has even connected (about 1 s at the start of a call).
// Only fixed lines are kept: never the model's words, and never a greeting that names the caller. In memory, shared by all calls; a line
// that changes (a flow is edited) is simply a new line.
public sealed class SpeechCache
{
    public const int MaxLines = 64;
    public const int MaxBytesPerLine = 8000 * 30;   // 30 s of phone audio (mu-law, 8000 bytes a second)

    private readonly ConcurrentDictionary<string, byte[]> _lines = new(StringComparer.Ordinal);

    public int Count => _lines.Count;

    public bool TryGet(string voice, string text, out byte[] audio) => _lines.TryGetValue(Key(voice, text), out audio!);

    // Keeps the audio of a line that was spoken in full (a line cut off is never kept: it is not the whole line)
    public void Put(string voice, string text, byte[] audio)
    {
        if (audio.Length == 0 || audio.Length > MaxBytesPerLine || string.IsNullOrWhiteSpace(text))
            return;
        var key = Key(voice, text);
        if (_lines.Count >= MaxLines && !_lines.ContainsKey(key))
            return;   // full: the lines kept first are the ones every call says
        _lines[key] = audio;
    }

    private static string Key(string voice, string text) => voice + "\n" + text.Trim();
}
