using System.Text.Json;
using System.Text.RegularExpressions;
using IVRAgent.Application.Abstractions;
using IVRAgent.Voice.Brain;
using IVRAgent.Voice.Issues;

namespace IVRAgent.Voice.Engine.Key5;

// one app the caller can report a problem with: how it is named, the words that mean it, the caller's id there and the talk that takes the problem
public sealed record SupportApp(string Name, string Said, string UserId, IssueTalk Talk);

// Key 5, app support: passcode, which app (only when the caller uses more than one), then the problem and how serious it is, and a mail to the support
// team. It works from the words alone, with no model. A caller no app knows can only leave a message.
public sealed class Key5Flow(IReadOnlyList<SupportApp> apps, string passcode, string tag) : ICallFlow
{
    private const int MaxTries = 3;
    private const string TypeIt = "Please type your passcode on the keypad, then press the pound key.";
    private bool _verified, _takingMessage;
    private int _tries, _misses;
    private SupportApp? _app;
    private string _last = TypeIt;

    public int Apps => apps.Count;
    public bool Ended { get; private set; }
    public bool Verified => _verified;
    public bool Locked { get; private set; }
    public int Saved { get; private set; }
    public Func<string, Task>? SayNow { get; set; }
    public Func<string, Task>? SayPart { get; set; }
    public Action<string>? Trail { get; set; }
    public ISubmissionStore? Messages { get; set; }
    public IEnumerable<string> Keyterms { get; set; } = [];   // the words of a problem report, for the speech recognition

    // the call has spoken the key's own line, which asks a known caller for the passcode and invites anyone else to say a message
    public void Start()
    {
        _takingMessage = apps.Count == 0 && Messages is not null;
        _last = apps.Count == 0 ? "Tell me your message." : TypeIt;
    }

    public async Task<string> HandleAsync(string words, CancellationToken ct = default)
    {
        words = words.Trim();
        var heard = IsKeys(words) ? "[keypad]" : passcode.Length > 0 ? words.Replace(passcode, "[passcode]") : words;
        string said;
        try
        {
            said = await Reply(words, ct);
        }
        catch (Key1.LookupFailedException)
        {
            said = "Sorry, I'm having trouble with that just now. Please say it again in a moment.";
        }
        Trail?.Invoke(JsonSerializer.Serialize(new { at = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"), call = tag, key = 5, heard, said }));
        _last = said;
        if (SayPart is not null)
            await SayPart(said);
        return said;
    }

    private static bool IsKeys(string words) => words.TrimEnd('#') is { Length: > 0 } keys && keys.All(char.IsAsciiDigit);
    private static bool Is(string words, string pattern) => Regex.IsMatch(words, pattern, RegexOptions.IgnoreCase);

    private async Task<string> Reply(string words, CancellationToken ct)
    {
        if (Ended)
            return "Goodbye.";
        if (_takingMessage)
        {
            if (IsKeys(words))
                return "Please say your message.";
            if (Is(words, @"^(no|nope|never ?mind|cancel|nothing)( thanks| thank you)?\W*$"))
                return End("No problem. Thanks for calling. Goodbye.");
            if (Is(words, @"^(yes|yeah|sure|ok|okay)( please)?\W*$"))
                return "Sure, go ahead with your message.";
            return Keep(words);
        }
        if (apps.Count == 0)
            return End("App support is only given to a registered phone number. Goodbye.");
        if (!_verified)
            return await Verify(words, ct);
        if (Is(words, @"\b(repeat|say (that|it) again|come again|pardon)\b"))
            return _last;

        if (_app is { Talk.Active: true } going)
            return await going.Talk.HandleAsync(words, going.UserId, [], null, ct) ?? End("Thanks for calling. Goodbye.");
        if (_app?.Talk.Again(words) is { } number)
            return number;

        if (Is(words, @"^\W*(no|nope|nothing|that'?s all|that is all|cancel)\b|\b(bye|goodbye|hang up)\b") && !IsKeys(words))
            return End("Thanks for calling. Goodbye.");
        if (Messages is not null && Is(words, @"\b(leave|take|send)\b[^.?!]{0,20}\bmessage\b"))
        {
            _takingMessage = true;
            return "Sure, go ahead with your message.";
        }

        // which app: the only one, or the one named now; when neither, ask
        var named = apps.FirstOrDefault(a => Is(words, $@"\b({a.Said})\b"));
        var app = named ?? (apps.Count == 1 ? apps[0] : null);
        if (app is null)
        {
            if (++_misses >= MaxTries)
                return End("Sorry, I couldn't tell which app it is. Please call again. Goodbye.");
            return Which();
        }
        (_app, _misses) = (app, 0);
        return await app.Talk.StartAsync(app.UserId, ct);
    }

    private string Which() => $"Which app is it about: {string.Join(" or ", apps.Select(a => a.Name))}?";

    private async Task<string> Verify(string words, CancellationToken ct)
    {
        if (!IsKeys(words))
            return Is(words, @"(\d\W*){4}|\b((zero|oh|one|two|three|four|five|six|seven|eight|nine)\b\W*){4}")
                ? "For your security, please don't say the passcode aloud. Type it on the keypad, then press the pound key."
                : $"I need your passcode first. {TypeIt}";
        var keys = words.TrimEnd('#');
        if (passcode.Length > 0 && keys.Length != passcode.Length)
            return $"Please type your {passcode.Length}-digit passcode, then press the pound key.";
        if (passcode.Length == 0 || keys != passcode)
        {
            if (++_tries < MaxTries)
                return "That passcode didn't match. Please try again.";
            if (Messages is null)
                return End("Sorry, that passcode didn't match. Goodbye.");
            Locked = _takingMessage = true;
            return "Sorry, that passcode didn't match. If you'd like to leave a message for the team, tell me what it is.";
        }
        _verified = true;
        if (apps.Count > 1)
            return $"You're verified. {Which()}";
        _app = apps[0];
        return $"You're verified. {await _app.Talk.StartAsync(_app.UserId, ct)}";
    }

    private string Keep(string message)
    {
        try
        {
            Messages!.Save("message", "app_support", tag, new Dictionary<string, string>(), passcode.Length > 0 ? message.Replace(passcode, "[passcode]") : message);
        }
        catch (Exception)
        {
            return End("Sorry, I couldn't save your message. Goodbye.");
        }
        Saved++;
        return End("Thanks, I've passed your message to the team. Goodbye.");
    }

    private string End(string line)
    {
        Ended = true;
        return line;
    }
}
