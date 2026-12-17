using System.Text.RegularExpressions;

namespace IVRAgent.Voice.Reports;

// The talk about emailing a report on one call, for a VERIFIED caller only (the flows call this after the passcode). It works from the words alone,
// with no model, so questions about the data go on exactly as before. It never takes an address from the caller and sends nothing without a yes.
public sealed class ReportTalk(ReportMail mail, string realm, string callSid, string tag)
{
    private const string Else = "What else would you like to know?";
    private const string YesWords = @"^\W*(yes|yeah|yep|yup|sure|ok|okay|please( do| send)?|go ahead|send it|do it)\b";
    private const string NoWords = @"^\W*(no|nope|not now|don'?t|cancel|never ?mind)\b";
    private Report? _pending;   // waiting for yes or no
    private bool _choosing;     // the list was read: the next words name one

    private IReadOnlyList<Report> Mine => mail.Catalog.For(realm);

    private static bool Is(string words, string pattern) => Regex.IsMatch(words, pattern, RegexOptions.IgnoreCase);

    // is this about having a report emailed?
    private static bool Wants(string words) =>
        !Is(words, @"\b(message|voicemail)\b")
        && !Is(words, @"\breport(ing)? (an? |the |this |that )?(new )?(issue|problem|fault|bug|error|crash)\b")
        && (Is(words, @"\b(e-?mail|mail) (me|us|it|that|this|them|the|a|my)\b(?! address)")
            || Is(words, @"\b(by|via|over|to my|in|in an|on) e-?mail\b")
            || Is(words, @"\b(send|get|give|forward|want|need)\b.*\b(your|my|an?) e-?mail\b") && !Is(words, @"\baddress\b")
            || Is(words, @"\breports?\b") && Is(words, @"\b(send|get|give|need|want|share|which|what)\b")
            || Is(words, @"\bsend (me|us)\b.*\b(summary|pdf)\b"));

    private Report? Named(string words) => Mine.FirstOrDefault(r => Is(words, r.Asked));

    // true when HandleAsync would answer these words (nothing need be asked of the model for them)
    public bool Takes(string words) =>
        mail.Ready(realm) && (Wants(words) || _pending is not null && (Is(words, YesWords) || Is(words, NoWords)) || _choosing && Named(words) is not null);

    // null: not about a report, the flow goes on as usual
    public async Task<string?> HandleAsync(string words, string userId, CancellationToken ct)
    {
        if (!mail.Ready(realm))
            return null;
        var (pending, choosing) = (_pending, _choosing);
        (_pending, _choosing) = (null, false);

        if (pending is not null)
        {
            if (Is(words, NoWords))
                return $"No problem, I won't send it. {Else}";
            if (Is(words, YesWords))
                return await mail.QueueAsync(pending, userId, callSid, tag, ct)
                    ? $"Done. The {pending.Spoken} report is on its way to your email. {Else}"
                    : $"Sorry, I couldn't send it just now. {Else}";
        }
        if (choosing && Is(words, NoWords))
            return $"No problem. {Else}";
        var wants = Wants(words);
        var report = choosing || wants ? Named(words) : null;
        if (report is null)
        {
            if (!wants)
                return null;
            _choosing = true;
            var names = Mine.Reverse().Select(r => r.Spoken).ToList();
            return $"I can email you one of these reports: {string.Join(", ", names[..^1])} or {names[^1]}. Which one would you like?";
        }

        if (await mail.OverLimitAsync(userId, tag, ct))
            return $"You've had the most reports I can send for today. {Else}";
        var address = await mail.AddressAsync(realm, userId, tag, ct);
        if (address is null)
            return $"There's no email address on your account, so I can't send it. {Else}";
        _pending = report;
        var another = Is(words, @"@|\bat [a-z0-9]+ dot\b") ? "I can only use the address on your account. " : "";
        // only the part after the @ is said
        return $"{another}I'll email the {report.Spoken} report to your address ending in {address[(address.IndexOf('@') + 1)..]}. Shall I?";
    }
}
