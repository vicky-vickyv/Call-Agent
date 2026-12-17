using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace IVRAgent.Voice.Calls;

// What the model is shown about one call: the facts the system recorded, the numbers measured from the recording, and the transcript with a number on every line.
// Nothing here is a guess: each line comes from the call's own record.
public sealed record ReviewPacket(string Text, int Lines, IReadOnlyList<int> HelloLines);

public static partial class ReviewPacketBuilder
{
    private const int MaxTools = 40;
    private const int MaxLineChars = 600;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    // team: the part of the call passed to a person, in words (null or empty: the call has none). Its lines continue the N numbers after the transcript, so every line the review can cite has one.
    public static ReviewPacket Build(CallRecord r, CallMeasures? measures, IReadOnlyList<SecondLine>? second = null, CodeCheckRun? checks = null, CodeCheckSettings? settings = null,
        IReadOnlyList<TeamLine>? team = null)
    {
        var lines = r.Transcript.OrderBy(l => l.AtMs).ToList();
        var hellos = lines.Select((l, i) => (l, n: i + 1)).Where(x => x.l.Who == "caller" && x.l.AtMs > 10_000 && Greeting().IsMatch(x.l.Text.Trim())).Select(x => x.n).ToList();
        var text = new StringBuilder();
        text.AppendLine(Facts(r, settings));
        text.AppendLine();
        text.AppendLine(Measured(measures, hellos));
        text.AppendLine();
        if (checks is not null)
        {
            text.AppendLine(Found(checks));
            text.AppendLine();
        }
        if (settings is not null && Steps(r, settings) is { Length: > 0 } steps)
        {
            text.AppendLine(steps);
            text.AppendLine();
        }

        text.AppendLine("TRANSCRIPT (N numbers; seconds from the start of the call)");
        for (var i = 0; i < lines.Count; i++)
        {
            var l = lines[i];
            var who = l.Who == "agent" ? "assistant" : l.Who;
            var content = l.Text.Length <= MaxLineChars ? l.Text : l.Text[..MaxLineChars] + "…";
            text.Append($"N{i + 1} [{(l.AtMs / 1000.0).ToString("0.0", Inv)}s] {who}: {content}");
            if (!string.IsNullOrWhiteSpace(l.Note))
                text.Append($"   [{l.Note}]");
            text.AppendLine();
        }

        text.AppendLine();
        if (second is null)
            text.AppendLine("SECOND CALLER TRANSCRIPT: not available for this call");
        else
        {
            text.AppendLine("SECOND CALLER TRANSCRIPT (the caller's channel written again after the call by a batch speech recogniser; L numbers; seconds from the start of the call)");
            var callerLines = second.Where(l => l.Who == "caller").ToList();
            for (var i = 0; i < callerLines.Count; i++)
            {
                var l = callerLines[i];
                text.Append($"L{i + 1} [{l.Start.ToString("0.0", Inv)}-{l.End.ToString("0.0", Inv)}s] caller: {(l.Text.Length <= MaxLineChars ? l.Text : l.Text[..MaxLineChars] + "…")}");
                if (l.Confidence is < 0.8)
                    text.Append($"   (recognition confidence {l.Confidence.Value.ToString("0.00", Inv)})");
                text.AppendLine();
            }
            if (callerLines.Count == 0)
                text.AppendLine("(the second recogniser heard no caller speech)");
        }

        if (team is { Count: > 0 })
        {
            text.AppendLine();
            var teamLines = team.Count(l => l.Who == "person");
            text.AppendLine("THE PART PASSED TO A PERSON (the caller and a team member, written after the call; the lines continue the N numbers after the transcript; "
                + "seconds from the start of the call; the team member is a person, not the assistant)");
            text.AppendLine($"(in this part the team member said {teamLines} line(s) and the caller {team.Count - teamLines} line(s){(team.Count == teamLines ? ": the caller said nothing to the team member" : "")})");
            for (var i = 0; i < team.Count; i++)
            {
                var l = team[i];
                var content = l.Text.Length <= MaxLineChars ? l.Text : l.Text[..MaxLineChars] + "…";
                text.AppendLine($"N{lines.Count + i + 1} [{(l.StartMs / 1000.0).ToString("0.0", Inv)}s] {(l.Who == "person" ? "team member" : "caller (to the team member)")}: {content}");
            }
        }
        return new ReviewPacket(text.ToString().TrimEnd(), lines.Count, hellos);
    }

    // What the exact checks (code, from the record alone) found: facts the model must not contradict. Findings of severity info are left out: the model has both transcripts.
    private static string Found(CodeCheckRun checks)
    {
        var f = new StringBuilder("FOUND BY EXACT CHECKS (made by code from this call's record: facts, not opinions; never contradict them, explain them in the summary and the diagnosis)");
        var shown = checks.Findings.Where(x => x.Severity != "info").Take(12).ToList();
        if (shown.Count == 0)
            return f.Append("\n- none").ToString();
        foreach (var x in shown)
        {
            var evidence = x.Evidence.ToJsonString();
            f.Append($"\n- {(x.Line is { } n ? $"N{n}" : "the whole call")} [{x.Severity}] {x.Check}: {x.Text} {(evidence.Length <= 240 ? evidence : evidence[..240] + "…")}");
        }
        return f.ToString();
    }

    // For every save that worked, the steps that had worked before it (from the tools' own results): a step listed here really happened
    private static string Steps(CallRecord r, CodeCheckSettings settings)
    {
        var steps = CallChecks.StepsBeforeSaves(r, settings);
        if (steps.Count == 0)
            return "";
        var f = new StringBuilder("STEPS BEFORE EACH SAVE (tool steps that worked before each save, from the tools' results: a step listed here happened, so never report it as missing or unchecked)");
        foreach (var s in steps)
            f.Append($"\n- {s.Commit.Name} at {(s.Commit.AtMs / 1000.0).ToString("0.0", Inv)}s was preceded by: "
                + (s.Before.Count == 0 ? "no step that worked" : string.Join("; ", s.Before.TakeLast(8).Select(t => $"{t.Log} ({(t.AtMs / 1000.0).ToString("0.0", Inv)}s)"))));
        return f.ToString();
    }

    private static string Facts(CallRecord r, CodeCheckSettings? settings)
    {
        var c = r.Collected;
        var f = new StringBuilder("CALL FACTS (recorded by the system)\n");
        var length = r.Length();
        var withAssistant = r.Transfer is not null && length is { } whole && r.DurationSeconds is { } mine && whole > mine + 0.5 ? $" ({Num(mine)} s of it with the assistant; the rest was ringing and the person)" : "";
        f.AppendLine($"- started {r.StartedAt.UtcDateTime:yyyy-MM-dd HH:mm} UTC; length {Num(length)} s{withAssistant}; {CallHistoryRow.SourceOf(r)}");
        f.AppendLine($"- flow at the start: {r.Flow ?? "?"}; flow at the end: {c?.Flow ?? r.Flow ?? "?"}; the assistant is \"{r.Persona}\" of \"{r.Organization}\"");
        f.AppendLine($"- ended by: {CallHistoryRow.EndedBy(r.EndReason)} ({r.EndReason}); Twilio status: {r.TwilioStatus ?? "unknown"}");
        f.AppendLine($"- the caller's number was on file: {YesNo(c?.CallerKnown)}; verified (the caller proved who they are): {YesNo(c?.Verified)}; failed verification tries: {c?.WrongTries ?? 0}; keys pressed: {r.Counters?.KeysPressed ?? 0}");
        if (r.Transcript.FirstOrDefault(t => t.Note?.StartsWith("menu: ", StringComparison.Ordinal) == true)?.Note is { } menu)
            f.AppendLine($"- first menu choice: {menu["menu: ".Length..]}");
        if (c is { Known.Count: > 0 })
            f.AppendLine("- details the assistant saved for the caller (what the system holds; may be wrong if speech recognition misheard): " + string.Join("; ", c.Known.Select(k => $"{k.Key} = {k.Value}")));
        else
            f.AppendLine("- details the assistant saved for the caller: none");
        if (c is { StillNeeded.Count: > 0 })
            f.AppendLine("- details the flow still needed at the end: " + string.Join(", ", c.StillNeeded));
        f.AppendLine($"- request saved: {YesNo(c?.RequestSubmitted)}{(c?.RequestId is { } id ? $" (id {id})" : "")}; the assistant ended the call itself: {YesNo(c?.EndRequested)}");
        if (r.Transfer is { } t)
        {
            f.AppendLine($"- the caller was passed to {t.Label} at {(t.AtMs / 1000.0).ToString("0", Inv)} s; ring result: {t.Outcome ?? "unknown"}; the person talked {t.Seconds?.ToString(Inv) ?? "?"} s; the assistant took over again afterwards: {YesNo(r.StreamsEnded > 1)}");   // only a second audio stream is the assistant back (Resumes only says it was asked to)
            if (t.Outcome == "completed" && r.StreamsEnded <= 1)
                f.AppendLine("- the call ended while the person was on the line: the assistant did not come back, and the phone network does not say who hung up (the caller or the person)");
        }
        var stats = ConversationStats.From(r);
        var spoken = ConversationStats.SpokenWords(r);
        f.AppendLine($"- what the caller did with the assistant: {(spoken == 0 ? "said nothing in words" : $"spoke {spoken} words")}; key presses: {r.Transcript.Count(ConversationStats.IsKeyLine)}"
            + (spoken == 0 ? " (so nothing the caller wanted, felt or agreed to can be read from this call except what the key presses chose)" : ""));
        f.AppendLine($"- exact counts: caller turns {stats.CallerTurns}, assistant replies {stats.AssistantReplies}, words said by the caller {stats.CallerWords} and by the assistant {stats.AssistantWords}, "
            + $"lookups {stats.Lookups}, hand-offs {stats.HandOffs}, replies cut off {stats.CutOffReplies}, interruptions {stats.Interruptions}, caller turns recognised with low confidence {stats.LowConfidenceTurns}");
        if (r.Guarded.Count > 0)
            f.AppendLine($"- sentences the safety guard replaced before they were spoken: {r.Guarded.Count}");
        if (r.Problems.Count > 0)
            f.AppendLine("- problems the system recorded: " + string.Join(" | ", r.Problems.Take(5).Select(p => p.Text)));
        if (r.Tools.Count > 0)
        {
            f.AppendLine("- tools the assistant used (time, name: what it came to):");
            foreach (var tool in r.Tools.OrderBy(x => x.AtMs).Take(MaxTools))
                f.AppendLine($"  {(tool.AtMs / 1000.0).ToString("0", Inv)} s {tool.Name}: {tool.Log}"
                    + (settings is not null && settings.IsRole(tool.Name, "free_text") && !string.IsNullOrWhiteSpace(tool.Args) ? $" (arguments: {(tool.Args.Length <= 300 ? tool.Args : tool.Args[..300] + "…")})" : ""));
        }
        return f.ToString().TrimEnd();
    }

    private static string Measured(CallMeasures? m, IReadOnlyList<int> hellos)
    {
        if (m is null)
            return "MEASURED FROM THE AUDIO: not available (no usable audio). Do not say anything about silence, talk time or response times.";
        var s = new StringBuilder("MEASURED FROM THE AUDIO (computed in code; the assistant's numbers are exact, the caller's are estimates from the signal level)\n");
        s.AppendLine($"- length {Num(m.AudioSeconds)} s; the assistant talked {Num(m.AssistantTalkSeconds)} s and the caller about {Num(m.CallerTalkSeconds)} s ({m.AssistantTalkPct}% of the talk was the assistant); nobody was talking about {m.SilencePct}% of the time");
        s.AppendLine($"- silent stretches of 3 s or more (from s, to s): {(m.Gaps.Count == 0 ? "none" : string.Join(", ", m.Gaps.Select(g => $"{g.From.ToString("0", Inv)}-{g.To.ToString("0", Inv)}")))}; longest about {Num(m.LongestGapSeconds)} s");
        s.AppendLine($"- after the caller stopped, the assistant started after a median of {Num(m.MedianResponseSeconds)} s (longest {Num(m.MaxResponseSeconds)} s); talk-over about {Num(m.TalkOverSeconds)} s");
        if (hellos.Count > 0)
            s.AppendLine($"- caller lines that are only a greeting after the first 10 s (the caller checking that someone is there): {string.Join(", ", hellos.Select(n => "N" + n))}");
        return s.ToString().TrimEnd();
    }

    private static string YesNo(bool? v) => v == true ? "yes" : "no";
    private static string Num(double? v) => v is null ? "?" : v.Value.ToString("0.#", Inv);

    [GeneratedRegex(@"^(hello|hi|hey)\W*$", RegexOptions.IgnoreCase)]
    private static partial Regex Greeting();
}
