using System.Buffers.Binary;

namespace IVRAgent.Voice.Calls;

// What the recording shows about the call, computed in code and never asked of a model: who talked how long, how much of the call was silent, the silent stretches, how
// quickly the assistant answered and how much they talked over each other.
public sealed record CallMeasures(
    double AudioSeconds, double AssistantTalkSeconds, double CallerTalkSeconds, int AssistantTalkPct, int SilencePct,
    IReadOnlyList<(double From, double To)> Gaps, double LongestGapSeconds, double? MedianResponseSeconds, double? MaxResponseSeconds, double TalkOverSeconds);

public static class RecordingMeasures
{
    public const double MinGapSeconds = 3;

    private const int FrameSamples = 160;            // 20 ms at 8 kHz

    // The assistant's channel is clean synthetic speech: anything above a low level is talk. The caller's channel is a phone line with noise and the caller's room, so only
    // clearly loud stretches count and short blips are dropped; these limits were set by comparing five real calls with a speech recogniser's own talk times (the assistant's
    // total was within 10%, the caller's is an estimate: use it for orders of magnitude, not exact seconds).
    private static readonly TalkRule AgentRule = new(FloorRms: 200, NoiseFactor: 4, MinFrames: 5, BridgeFrames: 15);
    private static readonly TalkRule CallerRule = new(FloorRms: 1200, NoiseFactor: 4, MinFrames: 12, BridgeFrames: 25);

    private sealed record TalkRule(double FloorRms, double NoiseFactor, int MinFrames, int BridgeFrames);

    // The recording is stereo 16-bit (CallRecorder): the caller on the left, the assistant on the right. Null when the file is not one of ours.
    public static CallMeasures? Measure(string path)
    {
        var info = WavCheck.Inspect(path);
        if (!info.Valid)
            return null;
        var (caller, agent) = Intervals(path, info);
        return FromIntervals(info.Seconds, caller, agent);
    }

    // A call with several streams (it was passed to a person who did not answer, and the assistant came back): each stream has a recording of its own, starting StartsAt seconds into the
    // call. They are measured together, on the call's clock; the stretch between two streams (somebody's phone ringing) is not audio of this call, so it counts for no silence, no long gap
    // and no wait for an answer. Null when none of the files is one of ours.
    public static CallMeasures? MeasureStreams(IReadOnlyList<(string Path, double StartsAt)> streams)
    {
        var caller = new List<(double From, double To)>();
        var agent = new List<(double From, double To)>();
        var skips = new List<(double From, double To)>();
        double seconds = 0, previousEnd = 0;
        var any = false;
        foreach (var (path, startsAt) in streams.OrderBy(s => s.StartsAt))
        {
            if (!File.Exists(path))
                continue;
            var info = WavCheck.Inspect(path);
            if (!info.Valid)
                continue;
            var (c, a) = Intervals(path, info);
            caller.AddRange(c.Select(p => (p.From + startsAt, p.To + startsAt)));
            agent.AddRange(a.Select(p => (p.From + startsAt, p.To + startsAt)));
            if (any && startsAt > previousEnd)
                skips.Add((previousEnd, startsAt));
            previousEnd = startsAt + info.Seconds;
            seconds += info.Seconds;
            any = true;
        }
        return any ? FromIntervals(seconds, caller, agent, skips) : null;
    }

    // Public for the tests: the stretches of talk of each channel, in seconds
    public static (List<(double From, double To)> Caller, List<(double From, double To)> Agent) Intervals(string path, WavInfo info)
    {
        var frames = (int)(info.DataBytes / 4 / FrameSamples);
        var rmsCaller = new double[frames];
        var rmsAgent = new double[frames];
        using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            file.Seek(44, SeekOrigin.Begin);
            var buffer = new byte[FrameSamples * 4];
            for (var i = 0; i < frames; i++)
            {
                file.ReadExactly(buffer);
                double a = 0, b = 0;
                for (var s = 0; s < FrameSamples; s++)
                {
                    double l = BinaryPrimitives.ReadInt16LittleEndian(buffer.AsSpan(s * 4, 2));
                    double r = BinaryPrimitives.ReadInt16LittleEndian(buffer.AsSpan(s * 4 + 2, 2));
                    a += l * l;
                    b += r * r;
                }
                rmsCaller[i] = Math.Sqrt(a / FrameSamples);
                rmsAgent[i] = Math.Sqrt(b / FrameSamples);
            }
        }
        return (Talk(rmsCaller, CallerRule), Talk(rmsAgent, AgentRule));
    }

    // Frames louder than the rule's level (and the channel's own noise floor), bridged over short pauses, without the blips
    private static List<(double From, double To)> Talk(double[] rms, TalkRule rule)
    {
        if (rms.Length == 0)
            return [];
        var sorted = rms.OrderBy(x => x).ToArray();
        var noise = sorted[(int)(sorted.Length * 0.1)];
        var threshold = Math.Max(rule.FloorRms, noise * rule.NoiseFactor);

        var talk = new List<(int From, int To)>();
        int? start = null;
        for (var i = 0; i <= rms.Length; i++)
        {
            var loud = i < rms.Length && rms[i] > threshold;
            if (loud && start is null)
                start = i;
            else if (!loud && start is { } from)
            {
                talk.Add((from, i));
                start = null;
            }
        }

        var bridged = new List<(int From, int To)>();
        foreach (var piece in talk)
            if (bridged.Count > 0 && piece.From - bridged[^1].To <= rule.BridgeFrames)
                bridged[^1] = (bridged[^1].From, piece.To);
            else
                bridged.Add(piece);

        const double frameSeconds = FrameSamples / 8000.0;
        return bridged.Where(p => p.To - p.From >= rule.MinFrames).Select(p => (p.From * frameSeconds, p.To * frameSeconds)).ToList();
    }

    // Public for the tests
    // skips: stretches of the call's clock that are not audio of this call (between two streams); audioSeconds is then the audio only
    public static CallMeasures FromIntervals(double audioSeconds, IReadOnlyList<(double From, double To)> caller, IReadOnlyList<(double From, double To)> agent, IReadOnlyList<(double From, double To)>? skips = null)
    {
        double Sum(IEnumerable<(double From, double To)> x) => x.Sum(p => p.To - p.From);
        double callerTalk = Sum(caller), agentTalk = Sum(agent);
        skips ??= [];

        static List<(double From, double To)> Merge(IEnumerable<(double From, double To)> pieces)
        {
            var merged = new List<(double From, double To)>();
            foreach (var piece in pieces.OrderBy(p => p.From))
                if (merged.Count > 0 && piece.From <= merged[^1].To)
                    merged[^1] = (merged[^1].From, Math.Max(merged[^1].To, piece.To));
                else
                    merged.Add(piece);
            return merged;
        }
        var spoken = Sum(Merge(caller.Concat(agent)));

        // a stretch that is not audio is never silence: it closes the gap on both sides
        var around = Merge(caller.Concat(agent).Concat(skips));
        var gaps = new List<(double From, double To)>();
        for (var i = 0; i + 1 < around.Count; i++)
            if (around[i + 1].From - around[i].To >= MinGapSeconds)
                gaps.Add((around[i].To, around[i + 1].From));

        // How long the agent took to start after the caller stopped. A caller sound that ends while the agent is already talking (a blip, a word over the greeting, the browser's noise) is
        // not waiting for an answer: paired with the agent's NEXT turn it would read as a long wait that never was (a real call showed 7.4 s that way), so it is left out (it counts as talk-over).
        var responses = new List<double>();
        foreach (var said in caller.Where(c => !agent.Any(a => a.From < c.To - 0.2 && a.To > c.To)))
            if (agent.Where(a => a.From >= said.To - 0.2).Select(a => (double?)a.From).FirstOrDefault() is { } next && !skips.Any(s => s.From < next && s.To > said.To))   // no answer across the stretch between streams
                responses.Add(Math.Round(next - said.To, 1));
        responses.Sort();

        var over = caller.Sum(c => agent.Sum(a => Math.Max(0, Math.Min(c.To, a.To) - Math.Max(c.From, a.From))));
        var total = Math.Max(0.1, audioSeconds);
        return new CallMeasures(
            Math.Round(audioSeconds, 1), Math.Round(agentTalk, 1), Math.Round(callerTalk, 1),
            (int)Math.Round(100 * agentTalk / Math.Max(0.1, agentTalk + callerTalk)),
            (int)Math.Round(Math.Clamp(100 * (total - spoken) / total, 0, 100)),
            gaps.Select(g => (Math.Round(g.From), Math.Round(g.To))).ToList(),
            Math.Round(gaps.Select(g => g.To - g.From).DefaultIfEmpty(0).Max(), 1),
            responses.Count == 0 ? null : responses.Count % 2 == 1 ? responses[responses.Count / 2] : Math.Round((responses[responses.Count / 2 - 1] + responses[responses.Count / 2]) / 2, 2),
            responses.Count == 0 ? null : responses[^1],
            Math.Round(over, 1));
    }
}
