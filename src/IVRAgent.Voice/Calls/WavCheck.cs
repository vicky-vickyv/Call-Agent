using System.Buffers.Binary;
using System.Text;

namespace IVRAgent.Voice.Calls;

// What a recording file of ours is, from its 44-byte header and its length (CallRecorder writes: stereo, 16-bit PCM, 8 kHz). Only the header is read: a recording of an hour is not
// loaded to find out whether it is a recording.
public sealed record WavInfo(bool Valid, string? Problem, long FileBytes, long DataBytes, int Channels, int SampleRate, int Bits, double Seconds);

public static class WavCheck
{
    private const int HeaderBytes = 44;

    // The file's facts and whether it is what the recorder writes. A file that does not exist or cannot be opened throws (the caller decides whether that is a wait or a failure).
    public static WavInfo Inspect(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var length = file.Length;
        if (length < HeaderBytes)
            return Bad($"the file is {length} bytes, shorter than a WAV header", length);

        var header = new byte[HeaderBytes];
        file.ReadExactly(header);
        var span = header.AsSpan();
        if (Encoding.ASCII.GetString(span[0..4]) != "RIFF" || Encoding.ASCII.GetString(span[8..12]) != "WAVE" || Encoding.ASCII.GetString(span[12..16]) != "fmt ")
            return Bad("it is not a RIFF/WAVE file", length);

        var format = BinaryPrimitives.ReadUInt16LittleEndian(span[20..22]);
        var channels = BinaryPrimitives.ReadUInt16LittleEndian(span[22..24]);
        var rate = BinaryPrimitives.ReadInt32LittleEndian(span[24..28]);
        var bits = BinaryPrimitives.ReadUInt16LittleEndian(span[34..36]);
        var dataBytes = (long)BinaryPrimitives.ReadUInt32LittleEndian(span[40..44]);
        var seconds = rate > 0 && channels > 0 && bits > 0 ? Math.Round((double)dataBytes / (rate * channels * (bits / 8)), 1) : 0;

        string? problem =
            Encoding.ASCII.GetString(span[36..40]) != "data" ? "the header has no data chunk where the recorder puts it"
            : format != 1 ? $"it is not PCM (format {format})"
            : channels != 2 ? $"it has {channels} channel(s), not the caller and the agent on two"
            : rate != CallRecorder.SampleRate ? $"it is {rate} Hz, not {CallRecorder.SampleRate}"
            : bits != 16 ? $"it is {bits}-bit, not 16"
            : dataBytes == 0 ? "it holds no audio"
            : dataBytes % 4 != 0 ? "its audio does not end on a whole sample"
            : dataBytes != length - HeaderBytes ? $"the header says {dataBytes} bytes of audio but the file holds {length - HeaderBytes}"
            : null;
        return new WavInfo(problem is null, problem, length, dataBytes, channels, rate, bits, seconds);
    }

    private static WavInfo Bad(string problem, long length) => new(false, problem, length, 0, 0, 0, 0, 0);
}
