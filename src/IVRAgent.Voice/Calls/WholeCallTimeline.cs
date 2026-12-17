using System.Globalization;

namespace IVRAgent.Voice.Calls;

// Where our own recordings are in Twilio's recording of the whole call, and so who is heard when: what the stage that downloads the file records (WholeCallRecording.OffsetMs, Segments).
// Segments: the stretches of the file; OffsetBasis: how well the file was placed on the call's timeline.
public sealed record Placement(long? OffsetMs, string? Basis, IReadOnlyList<CallSegment> Segments, string Note);

// A line of the part of a call passed to a person, on the call's timeline (ms from the start of its first audio stream): what the person said ("person") and what the caller said to them ("caller")
public sealed record TeamLine(string Who, long StartMs, long EndMs, string Text);

// Where one of our recordings starts in Twilio's file, and how sure that is (Score: how alike the two sounds are, -1 to 1; Lead: how far ahead of the best other place it is)
public sealed record StartFound(long StartMs, double Score, double Lead, bool Confident);

// Our recorder writes what the app heard and said from the moment the audio stream opened (caller left, agent right); Twilio's recording of the whole call starts when the call is answered,
// before the stream, and holds the same sound plus whatever the stream did not carry (the ringing, the person the call was passed to). The two are laid over each other by when each
// channel is loud and when it is quiet, which sets the file's time zero on the call's timeline to the frame (20 ms): the file's times and the transcript's times then agree. It knows
// nothing of any business or flow: it uses sound and the times in the call's record alone.
public static class WholeCallTimeline
{
    public const int FrameMs = 20;
    public const int MaxFrames = 300 * 1000 / FrameMs;       // only the first five minutes of a recording are compared
    public const double MinScore = 0.45, MinLead = 0.15;     // how alike, and how far ahead of any other place, to be taken as the place (the same sound twice scores 0.8 or more; unrelated sound, 0.3 at most)
    public const long MinGapMs = 1500;                       // a stretch no recording of ours covers shorter than this is part of the one before
    public const long ClockCentreMs = 500;                   // Twilio gives the recording's start to the second: the middle of that second is the best guess
    public const long FirstRangeMs = 6000, LaterRangeMs = 2000;
    private const int KeepApartFrames = 15;

    // ── placing ─────────────────────────────────────────────────────────────────────────

    // Lays each recording of the call over Twilio's file (twilio: its channels, the first the caller, the second whoever the caller heard) and builds the segments. A recording that is
    // missing or cannot be read is placed from the times alone ("clock", about a second out); a call with none of this (no start time from Twilio) is not placed.
    public static Placement Place(CallRecord record, string recordingsFolder, short[][] twilio, int rate)
    {
        var whole = record.WholeRecording;
        if (whole is null || rate <= 0 || twilio.Length == 0 || twilio[0].Length == 0)
            return new Placement(null, null, [], "there is no recording to place");
        var fileMs = (long)(twilio[0].Length * 1000.0 / rate);
        var parts = new List<(RecordingInfo Info, short[][]? Samples, int Rate)>();
        if (record.Recording is { } first)
            parts.Add((first, Load(recordingsFolder, first, out var firstRate), firstRate));
        foreach (var more in record.MoreRecordings.Where(m => m.StartsAtMs > 0))   // 0: an older record that did not note where the stream started
            parts.Add((more, Load(recordingsFolder, more, out var moreRate), moreRate));
        if (parts.Count == 0)
            return new Placement(ClockOffset(record), ClockOffset(record) is null ? null : "clock", [], "our own recording is not there to lay over Twilio's, so the call is not divided into parts");

        var clock = ClockOffset(record);
        var notes = new List<string>();

        // the first recording sets the offset
        long start0;
        string basis;
        var head = parts[0];
        var found = head.Samples is null ? null : Find(twilio, rate, head.Samples, head.Rate, clock ?? 2000, clock is null ? 2 * FirstRangeMs : FirstRangeMs);
        if (found is { Confident: true })
        {
            start0 = found.StartMs;
            basis = "audio";
            notes.Add($"the first recording is laid over Twilio's at {start0} ms (score {found.Score.ToString("0.00", CultureInfo.InvariantCulture)})");
        }
        else if (clock is { } guess)
        {
            start0 = guess;
            basis = "clock";
            notes.Add(found is null ? "our own recording could not be read: placed from the start times" : $"the sounds did not match clearly (score {found.Score.ToString("0.00", CultureInfo.InvariantCulture)}): placed from the start times");
        }
        else
            return new Placement(null, null, [], "the recording could not be placed: no start time from Twilio and the sounds did not match");

        // each recording on its own spot: the first at the offset, later ones where the stream says they start, checked against the sound
        var ranges = new List<(long From, long To)>();
        foreach (var (info, samples, ourRate) in parts)
        {
            var predicted = start0 + info.StartsAtMs;
            var at = predicted;
            if (!ReferenceEquals(info, head.Info) && samples is not null && Find(twilio, rate, samples, ourRate, predicted, LaterRangeMs) is { Confident: true } later)
                at = later.StartMs;
            ranges.Add((at, at + (long)Math.Round(info.Seconds * 1000)));
        }

        var segments = Segments(ranges, fileMs, record.Transfer, record.StreamStartedAt ?? record.StartedAt, start0);
        return new Placement(start0, basis, segments, string.Join("; ", notes));
    }

    // The offset the two start times give: where the call's timeline starts in the file (negative when the recording was started after the stream, as one started from outside the call is)
    public static long? ClockOffset(CallRecord record)
    {
        if (record.WholeRecording?.StartedAt is not { } recordingStart)
            return null;
        var streamStart = record.StreamStartedAt ?? record.StartedAt;
        return (long)Math.Round((streamStart - recordingStart).TotalMilliseconds) - ClockCentreMs;
    }

    private static short[][]? Load(string folder, RecordingInfo info, out int rate)
    {
        rate = 0;
        try
        {
            var path = Path.Combine(folder, Path.GetFileName(info.File));
            if (!File.Exists(path))
                return null;
            // the first minutes only: a long recording is not read whole to be placed
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var bytes = new byte[(int)Math.Min(stream.Length, 44 + 8000L * 4 * (MaxFrames * FrameMs / 1000 + 1))];
            stream.ReadExactly(bytes);
            (rate, _) = WholeCallAudio.ReadPcm(bytes, out var samples);
            return samples.Length >= 2 ? samples : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }
    }

    // ── finding where a recording starts ────────────────────────────────────────────────

    // Slides our recording along Twilio's file within rangeMs either side of centreMs and keeps the place where the loud and quiet stretches of each channel agree best (the caller's channel
    // with the caller's, the agent's with the whole call's second channel). Confident: clearly alike, and clearly better than any place more than a third of a second away.
    public static StartFound Find(short[][] twilio, int twilioRate, short[][] ours, int ourRate, long centreMs, long rangeMs)
    {
        var frames = Math.Min(MaxFrames, ours[0].Length / Math.Max(1, ourRate * FrameMs / 1000));
        int centre = (int)Math.Round(centreMs / (double)FrameMs), range = (int)(rangeMs / FrameMs);
        if (frames < 50 || twilio.Length == 0)
            return new StartFound(centreMs, 0, 0, false);   // under a second of sound: nothing to go by

        var twilioFrames = Math.Min(twilio[0].Length / Math.Max(1, twilioRate * FrameMs / 1000), Math.Max(0, centre + range + frames));
        var pairs = new List<(double[] Ours, double[] Twilio)>();
        if (twilio.Length >= 2 && ours.Length >= 2)
        {
            for (var c = 0; c < 2; c++)
                AddPair(pairs, Envelope(ours[c], ourRate, frames), Envelope(twilio[c], twilioRate, twilioFrames));
        }
        else
            AddPair(pairs, Envelope(Mix(ours), ourRate, frames), Envelope(twilio[0], twilioRate, twilioFrames));
        if (pairs.Count == 0)
            return new StartFound(centreMs, 0, 0, false);

        var scores = new double[2 * range + 1];
        var valid = new bool[scores.Length];
        for (var k = -range; k <= range; k++)
        {
            var shift = centre + k;
            int from = Math.Max(0, -shift), to = Math.Min(frames, twilioFrames - shift);
            if (to - from < Math.Max(25, (int)(0.7 * frames)))
                continue;
            double sum = 0;
            foreach (var (a, b) in pairs)
                for (var f = from; f < to; f++)
                    sum += a[f] * b[f + shift];
            scores[k + range] = sum / ((to - from) * pairs.Count);
            valid[k + range] = true;
        }

        var best = -1;
        for (var i = 0; i < scores.Length; i++)
            if (valid[i] && (best < 0 || scores[i] > scores[best]))
                best = i;
        if (best < 0)
            return new StartFound(centreMs, 0, 0, false);
        var other = double.NegativeInfinity;
        for (var i = 0; i < scores.Length; i++)
            if (valid[i] && Math.Abs(i - best) > KeepApartFrames)
                other = Math.Max(other, scores[i]);
        var lead = double.IsNegativeInfinity(other) ? scores[best] : scores[best] - other;
        return new StartFound((long)(centre + best - range) * FrameMs, scores[best], lead, scores[best] >= MinScore && lead >= MinLead);
    }

    // A channel's loudness in frames of 20 ms, on a log scale, as its distance from its own mean in standard deviations. null: the channel is silent (nothing to go by)
    private static void AddPair(List<(double[], double[])> pairs, double[]? ours, double[]? twilio)
    {
        if (ours is not null && twilio is not null)
            pairs.Add((ours, twilio));
    }

    private static double[]? Envelope(short[] x, int rate, int maxFrames)
    {
        var frame = Math.Max(1, rate * FrameMs / 1000);
        var frames = Math.Min(maxFrames, x.Length / frame);
        if (frames <= 0)
            return null;
        var env = new double[frames];
        for (var f = 0; f < frames; f++)
        {
            double sum = 0;
            for (var i = f * frame; i < (f + 1) * frame; i++)
                sum += (double)x[i] * x[i];
            env[f] = Math.Log(1 + Math.Sqrt(sum / frame));
        }
        var mean = env.Average();
        var std = Math.Sqrt(env.Sum(v => (v - mean) * (v - mean)) / env.Length);
        if (std < 0.05)
            return null;   // a channel that never changes tells nothing
        for (var f = 0; f < frames; f++)
            env[f] = (env[f] - mean) / std;
        return env;
    }

    private static short[] Mix(short[][] channels)
    {
        var mixed = new short[channels.Min(c => c.Length)];
        for (var i = 0; i < mixed.Length; i++)
            mixed[i] = (short)(channels.Sum(c => c[i]) / channels.Length);
        return mixed;
    }

    // ── the segments ────────────────────────────────────────────────────────────────────

    // From the stretches of the file our recordings cover (the agent talking to the caller) to every stretch of it: the agent's, and between them the ringing and the person. Gaps are only
    // taken as the person's when the call was passed to one. The ring's result gives the split: the person was on the line for Transfer.Seconds up to the moment Twilio reported the ring over.
    public static IReadOnlyList<CallSegment> Segments(IEnumerable<(long From, long To)> covered, long fileMs, TransferInfo? transfer, DateTimeOffset streamStart, long offsetMs)
    {
        var ranges = covered.Where(r => r.To > r.From).OrderBy(r => r.From).ToList();
        var segments = new List<CallSegment>();
        if (ranges.Count == 0)
            return segments;
        for (var i = 0; i < ranges.Count; i++)
        {
            var from = i == 0 ? 0 : Math.Max(ranges[i].From, ranges[i - 1].To);
            var to = Math.Clamp(ranges[i].To, from, Math.Max(from, fileMs));
            var next = i + 1 < ranges.Count ? Math.Max(ranges[i + 1].From, to) : fileMs;
            var hole = next - to;
            if (hole >= MinGapMs && transfer is not null)
            {
                segments.Add(new CallSegment(CallSegment.Assistant, from, to));
                segments.AddRange(Gap(to, next, transfer, streamStart, offsetMs));
            }
            else
                segments.Add(new CallSegment(CallSegment.Assistant, from, Math.Max(to, next)));   // a short gap, or no transfer: the same stretch
        }

        // stretches of the same kind that touch are one stretch (the agent's two recordings with only a short gap between them)
        var merged = new List<CallSegment>();
        foreach (var segment in segments)
            if (merged.Count > 0 && merged[^1].Who == segment.Who && merged[^1].ToMs >= segment.FromMs)
                merged[^1] = merged[^1] with { ToMs = Math.Max(merged[^1].ToMs, segment.ToMs) };
            else
                merged.Add(segment);
        return merged;
    }

    private static IEnumerable<CallSegment> Gap(long from, long to, TransferInfo transfer, DateTimeOffset streamStart, long offsetMs)
    {
        if (transfer.Outcome == "completed")
        {
            // the person was on the line for Seconds, up to the end of the ring (when Twilio reported it)
            var dialEnd = transfer.ResultAt is { } at ? Math.Clamp((long)(at - streamStart).TotalMilliseconds + offsetMs, from, to) : to;
            var personFrom = transfer.Seconds is > 0 ? Math.Clamp(dialEnd - transfer.Seconds.Value * 1000L, from, dialEnd) : from;
            if (personFrom - from >= 200)
                yield return new CallSegment(CallSegment.Ringing, from, personFrom);
            yield return new CallSegment(CallSegment.Person, personFrom, to);
        }
        else if (!string.IsNullOrWhiteSpace(transfer.Outcome))
            yield return new CallSegment(CallSegment.Ringing, from, to);   // nobody answered, it was busy or failed: the caller only heard it ring
        else
            yield return new CallSegment(CallSegment.Person, from, to);    // Twilio never said how the ring ended (the call ended first): the person's side as far as is known
    }

    // ── the lines ───────────────────────────────────────────────────────────────────────

    // The lines of the second transcript (already on the call's timeline) that belong to the part passed to a person: the person's own, and the caller's lines while the call rang or the
    // person was on the line (the caller's lines at other times are in the live transcript). Segments are in ms of the whole-call file, so they move by the offset.
    public static IReadOnlyList<TeamLine> TeamPart(IReadOnlyList<SecondLine> lines, IReadOnlyList<CallSegment> segments, long offsetMs)
    {
        var transfer = segments.Where(s => s.Who != CallSegment.Assistant).Select(s => (From: s.FromMs - offsetMs, To: s.ToMs - offsetMs)).ToList();
        bool During(SecondLine l)
        {
            var middle = (l.Start + l.End) / 2 * 1000;
            return transfer.Any(t => middle >= t.From && middle < t.To);
        }
        return lines.Where(l => l.Who == "person" || (l.Who == "caller" && During(l)))
            .Select(l => new TeamLine(l.Who, (long)Math.Round(l.Start * 1000), (long)Math.Round(l.End * 1000), l.Text))
            .OrderBy(l => l.StartMs).ToList();
    }

    // Lines written from the whole-call file (their times in seconds of the file, the second channel as "assistant") put on the call's timeline: the second channel's lines inside the
    // ringing or the person's stretch become "person", and every time moves by the offset, so that they sit among the live transcript's lines (which count from the start of the first
    // audio stream). Nothing before the stream is kept as a negative time.
    public static IReadOnlyList<SecondLine> OnCallTimeline(IReadOnlyList<SecondLine> lines, IReadOnlyList<CallSegment> segments, long offsetMs)
    {
        var shift = offsetMs / 1000.0;
        return lines.Select(l =>
        {
            var middle = (l.Start + l.End) / 2 * 1000;
            var who = l.Who == "assistant" && segments.Any(s => s.Who != CallSegment.Assistant && middle >= s.FromMs && middle < s.ToMs) ? "person" : l.Who;
            var start = Math.Round(Math.Max(0, l.Start - shift), 2);
            return l with { Who = who, Start = start, End = Math.Round(Math.Max(start, l.End - shift), 2) };
        }).OrderBy(l => l.Start).ToList();
    }
}
