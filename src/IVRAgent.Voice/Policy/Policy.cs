using System.Text.Json;
using System.Text.RegularExpressions;
using IVRAgent.Voice.Knowledge;

namespace IVRAgent.Voice.Policy;

// EVERYTHING the application says or tells the model that is wording, written as data (Data/policy.json), not in code: the sentences it
// speaks itself, the text of the prompt, and which sentences must never be spoken at all (the guard). The code only decides WHEN: it
// has no business, no product and no language of its own. Another policy file, another voice and another set of rules.
//
// The file is required: the application does not start without a valid one (the guard's rules live in it).
public sealed class Policy
{
    // The texts the code asks for BY KEY. A policy file without one of them is refused at start-up, so a missing sentence is found
    // before the first call, not in the middle of it.
    public static readonly IReadOnlyList<string> RequiredTexts =
    [
        "greeting", "goodbye", "fallback", "unavailable", "numberNotInData", "consent",
        "messagePassedOn", "thanks", "checking",
        "readBackFirst", "readBackAgain", "readBackClose", "closing",
        "submittedInstruction", "messageInstruction",
        "toolSubmitConfirm", "toolSubmitAuto", "toolMessage",
        "replyMessage", "replyMessageOnly",
        "lookupLocked", "lookupUnavailable", "lookupNotFound", "lookupFound", "lookupNotVerified", "lookupNotVerifiedFinal", "lookupNeedsRecognition",
        "toolSaveInfo", "toolReadBack", "toolHandOff", "toolHandOffWhen", "toolEndCall", "schemaSaveValue", "schemaCallerConfirmed",
        "schemaMessageText", "schemaArgsObject", "schemaArgItem", "schemaArgDescription", "schemaSave", "schemaSubmitConfirm", "schemaSubmitAuto",
        "schemaHandOff", "schemaHandOffItem", "schemaLookup", "schemaLookupItem", "schemaLookupArgument", "schemaEndCall", "schemaSay", "toolReply",
        "saveNextReadBack", "saveNextSubmit", "saveNextUnchanged", "saveNextAsk", "readBackInstruction", "submitSayLike", "submitThenGoodbye",
        "endCallNote", "messageAlreadyTaken", "lookupNeedsVerification", "lookupVerifiedWithData", "lookupMissingArgument", "lookupMissingItem", "lookupVerified",
        "lookupSeveralMatches", "lookupTooMany", "handOffAlreadySaved", "handOffNoSuchTarget", "handOffTooMany", "handOffUnavailable",
        "handOffInstruction", "handOffInstructionSaid", "roundLookupResult", "roundHeardNote", "roundRefused", "roundSubmitRefused", "roundHandOffSaid",
        "roundHandOffNotSaid", "roundSaidNothing", "memoryPhoneDigits", "memoryEmailShape", "memoryAlreadySubmitted", "memoryStillMissing",
        "submitAlready", "submitMissing", "submitNotConfirmed", "submitNoReadBack", "submitSameTurn", "submitChanged", "submitStale", "endUnsent", "stateSummary",
        "stateNothing", "stateSubmitted", "stateNotSubmitted", "stateAwaitingYes", "groundingRefusal", "groundingQuestion", "groundingDigits", "groundingEmail",
        "groundingText", "menuNotOnMenu", "transferNobody",
        "promptToday", "slotAccepted", "slotNotBookable", "slotNoneFree", "slotUnavailable", "slotUnavailableWords", "slotFieldRefused", "slotWhy_past", "slotWhy_taken", "slotWhy_off_grid", "slotWhy_none_that_day", "slotChoose", "slotWhy_choose", "stateSlotNote",
    ];

    public GuardPolicy Guard { get; set; } = new();

    // The role a persona has when its flow does not say ("assistant")
    public Dictionary<string, string> Defaults { get; set; } = new();

    // Words that say nothing of WHICH kind of thing is meant ("units", "equipment"): left out when the caller's words are matched with a name (NameMatch)
    public List<string> GenericWords { get; set; } = [];

    // The sentences, by key; {placeholders} and [ optional parts ] are filled like TextTemplate does
    public Dictionary<string, string> Texts { get; set; } = new();

    public PromptPolicy Prompt { get; set; } = new();

    // The policy in use. Set once at start-up (Program) or by a test; reading it before then is a mistake.
    public static Policy Current { get; set; } = new();

    public string Text(string key, params (string Name, string? Value)[] values)
    {
        if (!Texts.TryGetValue(key, out var template))
            throw new InvalidOperationException($"the policy has no text \"{key}\" (Data/policy.json)");
        var row = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in values)
            row[name] = value;
        return TextTemplate.Render(template, row);
    }

    public string Default(string key) => Defaults.TryGetValue(key, out var value) ? value : "";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    // Throws InvalidOperationException with every problem found when the file cannot be used
    public static Policy Load(string file)
    {
        if (!File.Exists(file))
            throw new InvalidOperationException($"the policy file {file} does not exist: it holds the guard's rules and the application's wording, so it is required");
        Policy policy;
        try
        {
            policy = JsonSerializer.Deserialize<Policy>(File.ReadAllText(file), Json) ?? throw new InvalidOperationException("the file is empty");
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"{Path.GetFileName(file)} is not valid JSON: {ex.Message}");
        }

        var problems = policy.Problems();
        if (problems.Count > 0)
            throw new InvalidOperationException($"{Path.GetFileName(file)}: {string.Join("; ", problems)}");
        return policy;
    }

    public List<string> Problems()
    {
        var problems = new List<string>();
        foreach (var key in RequiredTexts.Where(k => !Texts.TryGetValue(k, out var t) || string.IsNullOrWhiteSpace(t)))
            problems.Add($"texts.{key} is missing");
        if (Guard.ForbiddenClaims.Count == 0)
            problems.Add("guard.forbiddenClaims is empty: the guard would let every sentence through");
        foreach (var pattern in Guard.ForbiddenClaims)
        {
            try
            {
                _ = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
            }
            catch (ArgumentException ex)
            {
                problems.Add($"guard.forbiddenClaims has an invalid regular expression ({pattern}): {ex.Message}");
            }
        }
        if (string.IsNullOrWhiteSpace(Guard.PassedOnLine) || string.IsNullOrWhiteSpace(Guard.NeutralLine))
            problems.Add("guard.passedOnLine and guard.neutralLine are required: they replace a sentence the guard stops");
        if (string.IsNullOrWhiteSpace(Guard.Refusal))
            problems.Add("guard.refusal is required: it tells a flow's author why a phrase was refused");
        problems.AddRange(Prompt.Problems());
        return problems;
    }
}

// Sentences that must never be spoken (each a regular expression), and what is said instead
public sealed class GuardPolicy
{
    public List<string> ForbiddenClaims { get; set; } = [];

    // What a caller says when they are leaving ("goodbye", "that's all"): regular expressions. When the caller's last words match and the model has not ended the call itself, the call is ended
    // after the reply (seen live: "Okay then. Goodbye." was answered with "Goodbye!" and the line stayed open until the caller said "Hello?").
    public List<string> CallerFarewell { get; set; } = [];

    // Said in place of a stopped sentence: when a request really was saved in this call / when nothing was
    public string PassedOnLine { get; set; } = "";
    public string NeutralLine { get; set; } = "";

    // Why a flow's own phrase was refused, for the person who wrote it
    public string Refusal { get; set; } = "";
}
