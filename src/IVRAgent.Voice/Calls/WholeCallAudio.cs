using System.Buffers.Binary;
using System.Text;
using IVRAgent.Voice.Audio;

namespace IVRAgent.Voice.Calls;

// Twilio's recording of the whole call, made into a file like our own recorder's (stereo, 16-bit PCM, a 44-byte header): the caller on the left, whoever the caller heard on the right
// (the agent, or the person the call was passed to). Channels: how many channels Twilio's file had (1: both sides mixed, put on both). MaxGain: the most any stretch was raised.
public sealed record LevelledWav(byte[] Wav, int Channels, int SampleRate, double Seconds, double MaxGain, double RingingFactor = 1);

// Levelling, of the second channel only: the first is the caller alone, one voice from one phone, and is kept as it is. The second carries whoever the caller heard, the agent
// (clean and loud) and the person the call was passed to (over a phone line, about 5 times quieter in the plan's step 0), so a stretch of speech that is quieter than the channel's
// usual speech is raised to it, at most 8 times. Nothing is ever lowered. A stretch more than 8 times quieter than the usual speech is echo or line noise, not a voice, and is left
// as it is, and so is a second with no speech near it. It works on loudness alone, never on who is talking, so it suits any call and any flow. A mono file (both sides mixed by
// Twilio) is kept as it is.
// Ringing: the stretches where Twilio rings the person (known once the file is placed on the call's timeline) hold Twilio's ring tone, several times louder than any voice. They take no part
// in what counts as the usual speech, and are lowered to it (the one place anything is lowered), so that playing the call never jumps.
public static class WholeCallAudio
{
    public const int FrameMs = 20;          // loudness is measured in frames of 20 ms
    public const int StretchMs = 1500;      // a stretch's loudness: the speech within a second and a half either side
    public const int SmoothMs = 200;        // the gain changes over a fifth of a second, never in a click
    public const double MaxRaise = 8;
    public const double UsualShare = 0.6;   // the channel's usual speech: louder than 60 % of its speech frames
    public const double MinSpeechRms = 80;  // quieter than this (of 32768) is never speech
    public const double MaxNoiseRms = 250;  // the line's own noise is taken to be at most this loud: a channel with no silence at all keeps its quiet speech as speech
    private const double Ceiling = 30000;   // above this a raised sample is softly limited, never clipped hard

    // ringingMs: the stretches of the file (ms) where Twilio rang the person; none for a file that could not be placed
    public static LevelledWav Prepare(ReadOnlySpan<byte> file, IReadOnlyList<(long From, long To)>? ringingMs = null)
    {
        var (rate, channels) = ReadPcm(file, out var samples);
        var factor = 1.0;
        var maxGain = samples.Length > 1 ? Level(samples[1], rate, ringingMs, out factor) : 1.0;
        var left = samples[0];
        var right = samples.Length > 1 ? samples[1] : samples[0];
        return new LevelledWav(WriteStereo(left, right, rate), channels, rate, Math.Round(left.Length / (double)rate, 1), Math.Round(maxGain, 1), Math.Round(factor, 2));
    }

    // Levels one channel in place; returns the largest gain used
    public static double Level(short[] x, int rate) => Level(x, rate, null, out _);

    // ringingMs: stretches left out of the usual speech and lowered to it; ringingFactor: the most they were lowered by (1: not at all)
    public static double Level(short[] x, int rate, IReadOnlyList<(long From, long To)>? ringingMs, out double ringingFactor)
    {
        ringingFactor = 1;
        var frame = Math.Max(1, rate * FrameMs / 1000);
        var frames = (x.Length + frame - 1) / frame;
        if (frames == 0)
            return 1;
        var energy = new double[frames];
        for (var f = 0; f < frames; f++)
        {
            double sum = 0;
            var end = Math.Min(x.Length, (f + 1) * frame);
            for (var i = f * frame; i < end; i++)
                sum += (double)x[i] * x[i];
            energy[f] = sum / Math.Max(1, end - f * frame);
        }

        var rms = energy.Select(Math.Sqrt).ToArray();
        var ring = new bool[frames];   // a frame inside a stretch where the person's phone was ringing
        foreach (var (from, to) in ringingMs ?? [])
            for (var f = (int)Math.Max(0, from / FrameMs); f < frames && f * FrameMs < to; f++)
                ring[f] = true;
        var noise = Percentile(rms, 0.1);
        var threshold = Math.Clamp(noise * 3, MinSpeechRms, MaxNoiseRms);
        var speech = rms.Select((r, f) => r > threshold && !ring[f]).ToArray();
        var speechRms = rms.Where((_, f) => speech[f]).ToArray();
        if (speechRms.Length == 0)
            return 1;   // nothing that sounds like speech: left as it is
        var target = Percentile(speechRms, UsualShare);

        // each frame's gain from the speech energy within a stretch either side (prefix sums), then smoothed
        var sumEnergy = new double[frames + 1];
        var sumCount = new int[frames + 1];
        for (var f = 0; f < frames; f++)
        {
            sumEnergy[f + 1] = sumEnergy[f] + (speech[f] ? energy[f] : 0);
            sumCount[f + 1] = sumCount[f] + (speech[f] ? 1 : 0);
        }
        var reach = StretchMs / FrameMs;
        var gain = new double[frames];
        for (var f = 0; f < frames; f++)
        {
            int from = Math.Max(0, f - reach), to = Math.Min(frames, f + reach + 1);
            var count = sumCount[to] - sumCount[from];
            var needed = count == 0 ? 1 : target / Math.Sqrt((sumEnergy[to] - sumEnergy[from]) / count);
            gain[f] = !ring[f] && needed is > 1 and <= MaxRaise ? needed : 1;   // never lowered; far too quiet to be a voice: left alone
        }
        var smooth = Smooth(gain, SmoothMs / FrameMs);

        // applied sample by sample, the gain drawn straight between the frames' middles
        for (var i = 0; i < x.Length; i++)
        {
            var at = (i - frame / 2.0) / frame;
            var f0 = Math.Clamp((int)Math.Floor(at), 0, frames - 1);
            var f1 = Math.Min(frames - 1, f0 + 1);
            var t = Math.Clamp(at - f0, 0, 1);
            var g = smooth[f0] + (smooth[f1] - smooth[f0]) * t;
            x[i] = Limit(x[i] * g);
        }

        ringingFactor = Lower(x, frame, rms, ring, threshold, target);
        return smooth.Max();
    }

    // Each ringing stretch is lowered so that its tone is as loud as the usual speech (its loud frames are measured; the quiet gaps between rings come down with it), with a short
    // ramp at each end. Returns the smallest factor used.
    private static double Lower(short[] x, int frame, double[] rms, bool[] ring, double threshold, double target)
    {
        var smallest = 1.0;
        for (var start = 0; start < ring.Length;)
        {
            if (!ring[start]) { start++; continue; }
            var end = start;
            while (end < ring.Length && ring[end]) end++;
            var tone = Enumerable.Range(start, end - start).Where(f => rms[f] > threshold).Select(f => rms[f] * rms[f]).ToArray();
            var level = tone.Length == 0 ? 0 : Math.Sqrt(tone.Average());
            if (level > target)
            {
                var factor = target / level;
                smallest = Math.Min(smallest, factor);
                var a = start * frame;
                var b = Math.Min(x.Length, end * frame);
                var ramp = Math.Max(1, Math.Min(frame * 3, (b - a) / 2));
                for (var i = a; i < b; i++)
                {
                    var edge = Math.Min(i - a, b - 1 - i);
                    var g = edge >= ramp ? factor : 1 + (factor - 1) * edge / ramp;
                    x[i] = (short)Math.Round(x[i] * g);
                }
            }
            start = end;
        }
        return smallest;
    }

    private static short Limit(double v)
    {
        var a = Math.Abs(v);
        if (a > Ceiling)
            a = Ceiling + (32767 - Ceiling) * Math.Tanh((a - Ceiling) / (32767 - Ceiling));
        return (short)Math.Round(Math.Sign(v) * Math.Min(32767, a));
    }

    private static double[] Smooth(double[] values, int reach)
    {
        var sums = new double[values.Length + 1];
        for (var i = 0; i < values.Length; i++)
            sums[i + 1] = sums[i] + values[i];
        var smooth = new double[values.Length];
        for (var i = 0; i < values.Length; i++)
        {
            int from = Math.Max(0, i - reach), to = Math.Min(values.Length, i + reach + 1);
            smooth[i] = (sums[to] - sums[from]) / (to - from);
        }
        return smooth;
    }

    private static double Percentile(double[] values, double share)
    {
        var sorted = values.OrderBy(v => v).ToArray();
        return sorted[Math.Clamp((int)Math.Floor(share * (sorted.Length - 1)), 0, sorted.Length - 1)];
    }

    // The samples of each channel of a WAV: 16-bit PCM or 8-bit mu-law, mono or stereo, any chunks before or after. Throws InvalidDataException with a plain reason.
    public static (int Rate, int Channels) ReadPcm(ReadOnlySpan<byte> file, out short[][] samples)
    {
        if (file.Length < 12 || Encoding.ASCII.GetString(file[0..4]) != "RIFF" || Encoding.ASCII.GetString(file[8..12]) != "WAVE")
            throw new InvalidDataException("not a WAV file (no RIFF/WAVE header)");
        int format = 0, channels = 0, rate = 0, bits = 0;
        ReadOnlySpan<byte> data = default;
        bool fmt = false, found = false;
        for (var pos = 12; pos + 8 <= file.Length;)
        {
            var id = Encoding.ASCII.GetString(file[pos..(pos + 4)]);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(file[(pos + 4)..(pos + 8)]);
            var body = pos + 8;
            var length = (int)Math.Min(size, (uint)(file.Length - body));
            if (id == "fmt " && length >= 16)
            {
                format = BinaryPrimitives.ReadUInt16LittleEndian(file[body..]);
                channels = BinaryPrimitives.ReadUInt16LittleEndian(file[(body + 2)..]);
                rate = BinaryPrimitives.ReadInt32LittleEndian(file[(body + 4)..]);
                bits = BinaryPrimitives.ReadUInt16LittleEndian(file[(body + 14)..]);
                if (format == 0xFFFE && length >= 26)
                    format = BinaryPrimitives.ReadUInt16LittleEndian(file[(body + 24)..]);   // "extensible": the sub-format's first two bytes
                fmt = true;
            }
            else if (id == "data")
            {
                data = file.Slice(body, length);
                found = true;
            }
            pos = body + length + (length & 1);
        }
        if (!fmt || !found)
            throw new InvalidDataException("the WAV file has no fmt or data chunk");
        if (channels is < 1 or > 2)
            throw new InvalidDataException($"the WAV file has {channels} channels, not 1 or 2");
        if (rate <= 0)
            throw new InvalidDataException("the WAV file has no sample rate");

        byte[] pcm = format switch
        {
            1 when bits == 16 => data.ToArray(),
            7 when bits == 8 => MuLaw.ToLinear16(data),
            _ => throw new InvalidDataException($"the WAV format {format} with {bits}-bit samples is not supported"),
        };
        var count = pcm.Length / 2 / channels;
        samples = new short[channels][];
        for (var c = 0; c < channels; c++)
        {
            samples[c] = new short[count];
            for (var i = 0; i < count; i++)
                samples[c][i] = BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan((i * channels + c) * 2));
        }
        if (count == 0)
            throw new InvalidDataException("the WAV file holds no audio");
        return (rate, channels);
    }

    // A stereo 16-bit PCM file with the plain 44-byte header our recorder writes
    public static byte[] WriteStereo(short[] left, short[] right, int rate)
    {
        var count = Math.Min(left.Length, right.Length);
        var wav = new byte[44 + count * 4];
        var span = wav.AsSpan();
        Encoding.ASCII.GetBytes("RIFF", span[0..4]);
        BinaryPrimitives.WriteInt32LittleEndian(span[4..8], 36 + count * 4);
        Encoding.ASCII.GetBytes("WAVE", span[8..12]);
        Encoding.ASCII.GetBytes("fmt ", span[12..16]);
        BinaryPrimitives.WriteInt32LittleEndian(span[16..20], 16);
        BinaryPrimitives.WriteUInt16LittleEndian(span[20..22], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(span[22..24], 2);
        BinaryPrimitives.WriteInt32LittleEndian(span[24..28], rate);
        BinaryPrimitives.WriteInt32LittleEndian(span[28..32], rate * 4);
        BinaryPrimitives.WriteUInt16LittleEndian(span[32..34], 4);
        BinaryPrimitives.WriteUInt16LittleEndian(span[34..36], 16);
        Encoding.ASCII.GetBytes("data", span[36..40]);
        BinaryPrimitives.WriteInt32LittleEndian(span[40..44], count * 4);
        for (var i = 0; i < count; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(span[(44 + i * 4)..], left[i]);
            BinaryPrimitives.WriteInt16LittleEndian(span[(46 + i * 4)..], right[i]);
        }
        return wav;
    }
}
