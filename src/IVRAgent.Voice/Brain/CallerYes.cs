using System.Text.RegularExpressions;

namespace IVRAgent.Voice.Brain;

// Whether the caller's words answer a read-back with a clear yes. The application's own check on the model's submit: the model decides when
// to save, this decides whether the caller agreed. The words are in Data/policy.json (confirm.yes, confirm.notYes).
//   Yes:    a yes phrase and nothing that takes it back ("yes", "that's right", "yes, and when will they call?")
//   NotYes: a no, a correction or a hesitation ("no", "wait", "let me think about it", "make it 6"), or any digit (a new detail, not a yes)
//   Neither: anything else ("so is it done?", "what happens next?", a bare "okay"): an earlier yes stands, none is made
// A missed yes costs one more question; a wrong yes saves a request the caller did not agree to, so anything unclear is not a yes.
public static partial class CallerYes
{
    public enum Answer { Neither, Yes, NotYes }

    public static Answer Of(string? words)
    {
        var plain = Plain(words);
        if (plain.Length == 0)
            return Answer.Neither;
        var confirm = Policy.Policy.Current.Confirm;
        if (plain.Any(char.IsDigit) || Has(plain, confirm.NotYes))
            return Answer.NotYes;
        return Has(plain, confirm.Yes) ? Answer.Yes : Answer.Neither;
    }

    private static bool Has(string plain, IEnumerable<string> phrases) =>
        phrases.Select(Plain).Any(phrase => phrase.Length > 0 && plain.Contains(phrase, StringComparison.Ordinal));   // both padded with one space: whole words only

    // lower case, curly apostrophes made straight, every other mark a space, spaces collapsed, one space at each end
    private static string Plain(string? text)
    {
        var lowered = (text ?? "").ToLowerInvariant().Replace('’', '\'');
        var spaced = NotWord().Replace(lowered, " ").Trim();
        return spaced.Length == 0 ? "" : $" {Spaces().Replace(spaced, " ")} ";
    }

    [GeneratedRegex(@"[^\p{L}\p{N}']+")]
    private static partial Regex NotWord();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
