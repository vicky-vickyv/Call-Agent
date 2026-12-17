using System.Text.RegularExpressions;
using IVRAgent.Voice.Flows;

namespace IVRAgent.Voice.Brain;

public sealed record GuardVerdict(string Text, bool Replaced, string? Matched);

// The last line of defence for "never claim what cannot be done". WHAT may not be claimed is data (Data/policy.json, "guard"): the code
// only checks every sentence the model writes against those patterns BEFORE it reaches the voice (and before it enters the conversation
// history, so the model never sees its own false claim and repeats it). A sentence that matches is replaced by the policy's own line.
// A flow can only ADD patterns (Limits.ForbiddenClaims), never remove the policy's.
public sealed class ClaimGuard
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(200);

    private readonly IReadOnlyList<Regex> _patterns;
    private readonly FlowLimits _limits;
    private readonly Policy.Policy _policy;

    // The policy's patterns always apply; a flow can only ADD to them (Limits.ForbiddenClaims). Throws
    // ArgumentException for an added pattern that is not a valid regular expression.
    public ClaimGuard(FlowLimits limits, Policy.Policy? policy = null)
    {
        _limits = limits;
        _policy = policy ?? Policy.Policy.Current;
        _patterns = _policy.Guard.ForbiddenClaims.Concat(limits.ForbiddenClaims.Where(p => !string.IsNullOrWhiteSpace(p)))
            .Select(p => new Regex(p, Options, Timeout))
            .ToList();
    }

    // What replaces a stopped sentence: the flow's own line, else the policy's
    private string Line(bool requestPassedOn) => requestPassedOn
        ? (string.IsNullOrWhiteSpace(_limits.PassedOnLine) ? _policy.Guard.PassedOnLine : _limits.PassedOnLine)
        : (string.IsNullOrWhiteSpace(_limits.NeutralLine) ? _policy.Guard.NeutralLine : _limits.NeutralLine);

    // requestPassedOn: a request really was saved in this call, so the replacement may say so
    public GuardVerdict Check(string sentence, bool requestPassedOn)
    {
        foreach (var pattern in _patterns)
        {
            try
            {
                if (pattern.Match(sentence) is { Success: true } match)
                    return new GuardVerdict(Line(requestPassedOn), true, match.Value);
            }
            catch (RegexMatchTimeoutException)
            {
                // a pattern that cannot be evaluated in time must not let a sentence through unchecked
                return new GuardVerdict(Line(requestPassedOn), true, "(pattern timed out)");
            }
        }
        return new GuardVerdict(sentence, false, null);
    }
}
