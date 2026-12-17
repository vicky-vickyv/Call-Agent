namespace IVRAgent.Voice.Audio;

// G.711 mu-law to 16-bit PCM, so phone-format audio can be saved as a WAV any player opens.
public static class MuLaw
{
    private static readonly short[] Table = BuildTable();

    public static short Decode(byte value) => Table[value];

    // mu-law bytes -> 16-bit little-endian PCM bytes (twice as long)
    public static byte[] ToLinear16(ReadOnlySpan<byte> mulaw)
    {
        var pcm = new byte[mulaw.Length * 2];
        for (int i = 0; i < mulaw.Length; i++)
        {
            var sample = Table[mulaw[i]];
            pcm[2 * i]     = (byte)sample;
            pcm[2 * i + 1] = (byte)(sample >> 8);
        }
        return pcm;
    }

    private static short[] BuildTable()
    {
        var table = new short[256];
        for (int i = 0; i < 256; i++)
        {
            var u = (byte)~i;
            var exponent = (u >> 4) & 0x07;
            var mantissa = u & 0x0F;
            var sample = (((mantissa << 3) + 0x84) << exponent) - 0x84;
            table[i] = (short)((u & 0x80) != 0 ? -sample : sample);
        }
        return table;
    }
}
