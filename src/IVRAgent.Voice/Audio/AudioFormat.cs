namespace IVRAgent.Voice.Audio;

// Raw (headerless) mono audio as it travels to and from Deepgram:
//   phone -> mu-law 8 kHz (1 byte per sample), what Twilio sends and expects back
//   wide  -> 16-bit linear PCM 16 kHz (2 bytes per sample, little-endian), browser / uploaded files
public enum AudioEncoding
{
    Linear16,
    MuLaw
}

public readonly record struct AudioFormat(AudioEncoding Encoding, int SampleRate)
{
    public static readonly AudioFormat Phone = new(AudioEncoding.MuLaw, 8000);
    public static readonly AudioFormat Wide  = new(AudioEncoding.Linear16, 16000);

    public int BytesPerSample => Encoding == AudioEncoding.Linear16 ? 2 : 1;
    public int BytesPerSecond => SampleRate * BytesPerSample;

    // Deepgram's query-string name for the encoding
    public string WireName => Encoding == AudioEncoding.MuLaw ? "mulaw" : "linear16";

    public double SecondsOf(int byteCount) => (double)byteCount / BytesPerSecond;

    // How many bytes hold this much audio: always a whole number of samples
    public int BytesFor(int milliseconds) => SampleRate * milliseconds / 1000 * BytesPerSample;

    // Digital silence. Mu-law has no zero byte: silence is 0xFF.
    public byte[] Silence(int byteCount)
    {
        var silence = new byte[byteCount];
        if (Encoding == AudioEncoding.MuLaw)
            Array.Fill(silence, (byte)0xFF);
        return silence;
    }

    // "phone" or "wide" (case-insensitive); null or empty means phone, the format of a real call
    public static bool TryParse(string? name, out AudioFormat format)
    {
        switch (name?.Trim().ToLowerInvariant())
        {
            case null or "" or "phone":
                format = Phone;
                return true;
            case "wide":
                format = Wide;
                return true;
            default:
                format = default;
                return false;
        }
    }

    public override string ToString() => $"{WireName}/{SampleRate}";
}
