using System.Buffers.Binary;
using System.Text;

namespace IVRAgent.Voice.Audio;

// Minimal WAV reading and writing for the test endpoints.
//   Write: 16-bit PCM mono (mu-law is decoded first, so every player opens the file).
//   Read:  16-bit PCM or 8-bit mu-law, mono or stereo (stereo is mixed down), plain or "extensible" header.
public static class Wav
{
    private const ushort FormatPcm = 1, FormatMuLaw = 7, FormatExtensible = 0xFFFE;

    public static byte[] Write(ReadOnlySpan<byte> audio, AudioFormat format)
    {
        var pcm = format.Encoding == AudioEncoding.MuLaw ? MuLaw.ToLinear16(audio) : audio.ToArray();
        var wav = new byte[44 + pcm.Length];
        var span = wav.AsSpan();

        Encoding.ASCII.GetBytes("RIFF", span[0..4]);
        BinaryPrimitives.WriteInt32LittleEndian(span[4..8], 36 + pcm.Length);
        Encoding.ASCII.GetBytes("WAVE", span[8..12]);
        Encoding.ASCII.GetBytes("fmt ", span[12..16]);
        BinaryPrimitives.WriteInt32LittleEndian(span[16..20], 16);
        BinaryPrimitives.WriteUInt16LittleEndian(span[20..22], FormatPcm);
        BinaryPrimitives.WriteUInt16LittleEndian(span[22..24], 1);                        // mono
        BinaryPrimitives.WriteInt32LittleEndian(span[24..28], format.SampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(span[28..32], format.SampleRate * 2);     // bytes per second
        BinaryPrimitives.WriteUInt16LittleEndian(span[32..34], 2);                        // bytes per frame
        BinaryPrimitives.WriteUInt16LittleEndian(span[34..36], 16);                       // bits per sample
        Encoding.ASCII.GetBytes("data", span[36..40]);
        BinaryPrimitives.WriteInt32LittleEndian(span[40..44], pcm.Length);
        pcm.CopyTo(span[44..]);
        return wav;
    }

    // Returns the raw mono samples and their format. Throws InvalidDataException with a plain reason.
    public static (AudioFormat Format, byte[] Audio) Read(ReadOnlySpan<byte> file)
    {
        if (file.Length < 12 || Encoding.ASCII.GetString(file[0..4]) != "RIFF" || Encoding.ASCII.GetString(file[8..12]) != "WAVE")
            throw new InvalidDataException("not a WAV file (no RIFF/WAVE header)");

        ushort tag = 0, channels = 0, bits = 0;
        int rate = 0;
        ReadOnlySpan<byte> data = default;
        var foundFmt = false;
        var foundData = false;

        for (int pos = 12; pos + 8 <= file.Length;)
        {
            var id = Encoding.ASCII.GetString(file[pos..(pos + 4)]);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(file[(pos + 4)..(pos + 8)]);
            var body = pos + 8;
            var length = (int)Math.Min(size, (uint)(file.Length - body));   // some writers leave the size unset

            if (id == "fmt " && length >= 16)
            {
                var fmt = file.Slice(body, length);
                tag      = BinaryPrimitives.ReadUInt16LittleEndian(fmt[0..2]);
                channels = BinaryPrimitives.ReadUInt16LittleEndian(fmt[2..4]);
                rate     = BinaryPrimitives.ReadInt32LittleEndian(fmt[4..8]);
                bits     = BinaryPrimitives.ReadUInt16LittleEndian(fmt[14..16]);
                if (tag == FormatExtensible && length >= 26)
                    tag = BinaryPrimitives.ReadUInt16LittleEndian(fmt[24..26]);   // first two bytes of the sub-format GUID
                foundFmt = true;
            }
            else if (id == "data")
            {
                data = file.Slice(body, length);
                foundData = true;
            }

            pos = body + length + (length & 1);   // chunks are padded to an even length
        }

        if (!foundFmt || !foundData)
            throw new InvalidDataException("WAV file has no fmt or data chunk");
        if (channels is < 1 or > 2)
            throw new InvalidDataException($"WAV has {channels} channels; use mono or stereo");

        if (tag == FormatPcm && bits == 16)
        {
            var mono = channels == 1 ? data.ToArray() : MixStereo16(data);
            return (new AudioFormat(AudioEncoding.Linear16, rate), mono);
        }
        if (tag == FormatMuLaw && bits == 8)
        {
            if (channels == 1)
                return (new AudioFormat(AudioEncoding.MuLaw, rate), data.ToArray());
            return (new AudioFormat(AudioEncoding.Linear16, rate), MixStereo16(MuLaw.ToLinear16(data)));
        }

        throw new InvalidDataException($"WAV format {tag} with {bits}-bit samples is not supported; save it as 16-bit PCM");
    }

    private static byte[] MixStereo16(ReadOnlySpan<byte> stereo)
    {
        var frames = stereo.Length / 4;
        var mono = new byte[frames * 2];
        for (int i = 0; i < frames; i++)
        {
            var left  = BinaryPrimitives.ReadInt16LittleEndian(stereo[(4 * i)..]);
            var right = BinaryPrimitives.ReadInt16LittleEndian(stereo[(4 * i + 2)..]);
            BinaryPrimitives.WriteInt16LittleEndian(mono.AsSpan(2 * i), (short)((left + right) / 2));
        }
        return mono;
    }
}
