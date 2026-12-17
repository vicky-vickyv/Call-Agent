using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using IVRAgent.Application.Abstractions;
using IVRAgent.Voice.Brain;
using IVRAgent.Voice.Engine.Key1;
using IVRAgent.Voice.Flows;
using IVRAgent.Voice.Llm;
using IVRAgent.Voice.Reports;

namespace IVRAgent.Voice.Engine.Key4;

using Row = IReadOnlyDictionary<string, string?>;

// Key 4, quotes, in one place: passcode, which lookup to make, what to say. The model says what was asked (Key4Understanding); the lookups are
// the quote flow file's own read-only queries, so who may see what is decided where it always was. Every figure comes from a row read here.
public sealed class Key4Flow(IDataAccess db, IChatStreamer model, IReadOnlyList<FlowQuery> queries, string passcode, string tag) : ICallFlow
{
    private const int MaxTries = 3;
    private const string TypeIt = "Please type your passcode on the keypad, then press the pound key.";
    private const string Trouble = "Sorry, I'm having trouble getting the quotes. Please ask me again in a moment.";
    private const string WhichQuote = "Which quote? Tell me its number.";
    private static readonly string[] Waits = ["Okay, one moment.", "Let me check that.", "One second.", "Let me look."];

    private string? _user, _name;
    private bool _verified, _takingMessage;
    private int _tries, _waits;
    private string _last = "", _askedBefore = "";
    private QuoteAsk _talking = new(About: "quotes"); // the last question, with its filters
    private int _quote;                               // the quote just talked about
    private IReadOnlyList<Row> _rows = [];            // the list being read, three at a time
    private IReadOnlyList<string> _lines = [];
    private int _page, _shown;                        // the three read last: from _page up to _shown
    private Func<CancellationToken, Task<string>>? _offer; // what "yes" gets
    private IReadOnlyList<string> _vendors = [];
    public IEnumerable<string> Keyterms => _vendors;   // vendor names, for the speech recognition
    public EngineRequest? Preview(string words) =>
        Ended || !_verified || _takingMessage || words.Length == 0 || IsKeys(words) || Reports?.Takes(words) == true ? null : Key4Understanding.Request(_askedBefore, _last, words);

    public bool Ended { get; private set; }
    public bool Verified => _verified;
    public bool Locked { get; private set; }          // three wrong passcodes: only a message can be left now
    private int _failures;                            // turns running in which the database or the model failed
    private bool _failed, _offeredAfterFailing;
    private string? _pageEnd;                         // the last line of the page this reply read, if it read one
    public int Saved { get; private set; }
    public Func<string, Task>? SayNow { get; set; }
    public Func<string, Task>? SayPart { get; set; }
    public Action<string>? Trail { get; set; }
    public ISubmissionStore? Messages { get; set; }
    // emailing a fixed report to a verified caller; without it (or without mail set up) nothing is offered
    public ReportTalk? Reports { get; set; }
    public TimeSpan RetryAfter { get; set; } = TimeSpan.FromMilliseconds(500);

    // On a call the number has already been checked: user is who it belongs to, null if nobody. The call has spoken the key's own line, which
    // asks a known caller for the passcode and invites anyone else to say their message.
    public void StartForUser(string? userId, string? firstName)
    {
        (_user, _name) = (string.IsNullOrWhiteSpace(userId) ? null : userId, firstName);
        _takingMessage = _user is null && Messages is not null;
        _last = _user is null ? "Tell me your message." : TypeIt;
    }

    // from the number alone, as the chat tester starts a call
    public async Task<string> StartAsync(string callerNumber, CancellationToken ct = default)
    {
        var found = await Run("recognise_caller", new() { ["callerNumber"] = callerNumber }, ct);
        var user = found.Count == 1 ? found[0]["user_id"] : null;
        var name = user is null ? null : (await Run("recognise_user", new() { ["known_sales_user_id"] = user }, ct)).FirstOrDefault()?["first_name"];
        StartForUser(user, name);
        return _last = user is null
            ? "Quote information is only given to a registered staff phone number. If you'd like me to pass a message to the team, tell me what it is."
            : TypeIt;
    }

    public async Task<string> HandleAsync(string words, CancellationToken ct = default)
    {
        words = words.Trim();
        var heard = IsKeys(words) ? "[keypad]" : passcode.Length > 0 ? words.Replace(passcode, "[passcode]") : words;
        QuoteAsk? understood = null;
        _pageEnd = null;
        _failed = false;
        string said;
        try
        {
            said = await Reply(words, a => understood = a, ct);
        }
        catch (LookupFailedException)
        {
            said = Failed(Trouble);
        }
        if (!_failed)
            _failures = 0;
        Trail?.Invoke(JsonSerializer.Serialize(new { at = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"), call = tag, desk = "quotes", heard, understood, said }));
        _last = said;
        if (SayPart is not null)
            await SayPart(said);
        return said;
    }

    // "yes", and also "yes, read me some" or "read the next ones": more words that still only take what was offered
    private const string Yes = @"(yes|yeah|yep|sure|ok|okay)( please)?";
    // "show me the next" often loses its first word when it is said over the agent
    private const string ReadOn = @"((((please )?(read|tell|give|show) )?(me )?(the )?next( ones?| few| three)?)|(please )?(read|tell|give|show)( me)?( out)?( some| them| those| more| the rest)( of them| out)?|more|go on)( please)?";
    private const string TakesIt = $@"^({Yes}([ ,.]+{ReadOn})?|{ReadOn})\W*$";

    private static bool IsKeys(string words) => words.TrimEnd('#') is { Length: > 0 } keys && keys.All(char.IsAsciiDigit);

    private async Task<string> Reply(string words, Action<QuoteAsk> note, CancellationToken ct)
    {
        bool Is(string pattern) => Regex.IsMatch(words, pattern, RegexOptions.IgnoreCase);

        if (Ended)
            return "Goodbye.";
        if (_takingMessage)
        {
            if (IsKeys(words))
                return "Please say your message.";
            if (Is(@"^(no|nope|never ?mind|cancel|nothing)( thanks| thank you)?\W*$") || Locked && Is(@"^(no[ ,.]*)?(that's all|bye|goodbye)\W*$"))
            {
                _takingMessage = false;
                return _user is null || Locked ? End("No problem. Thanks for calling. Goodbye.") : "No problem. What else would you like to know?";
            }
            if (Is(@"^(yes|yeah|sure|ok|okay)( please)?\W*$"))
                return "Sure, go ahead with your message.";
            return Keep(words);
        }
        if (_offeredAfterFailing)
        {
            _offeredAfterFailing = false;
            if (Is(KeepsFailing.Yes))
                return GoAhead();
            if (Is(KeepsFailing.No))
                return "No problem. You can ask me again, or call back a little later.";
        }
        if (Messages is not null && Is(@"\b(leave|take|send)\b[^.?!]{0,20}\bmessage\b"))
            return GoAhead();
        if (_user is null)
            return End("Quote information is only given to a registered staff phone number. Goodbye.");
        if (Is(@"\b(repeat|say that again|come again|pardon)\b") && _last.Length > 0)
            return _last;
        if (!_verified)
            return await Verify(words, ct);

        if (Reports is not null && await Reports.HandleAsync(words, _user, ct) is { } mailed)
        {
            _offer = null;   // a yes or no after this is about the report, not about an earlier offer
            return mailed;
        }

        // what the call already holds needs no model
        if (_offer is { } offered && Is(TakesIt))
        {
            _offer = null;
            return await offered(ct);
        }
        if (_offer is not null && Is(@"^(no|nope|no thanks|no thank you)\W*$"))
        {
            _offer = null;
            return "No problem. What else would you like to know?";
        }
        if (_rows.Count > 0 && Regex.Match(words, @"^(tell me (more )?about |what about |and )?the (first|second|third|last)( one)?( please)?\W*$", RegexOptions.IgnoreCase) is { Success: true } which)
        {
            // counted among the three just read, not from the start of the list
            var at = which.Groups[3].Value.ToLowerInvariant() switch { "first" => _page, "second" => _page + 1, "third" => _page + 2, _ => _shown - 1 };
            return at >= 0 && at < _shown && int.TryParse(_rows[at].GetValueOrDefault("quote"), out var picked) ? await One(picked, ct) : "I didn't read out that many.";
        }
        if (_quote > 0 && Is(@"^(and )?(who|which vendors?) (has |have )?quoted( on)?( it| that| that one| this)?\W*$"))
            return await VendorsFor(_quote, ct);
        // when a vendor's quote was sent or accepted is told with the vendors of the quote
        if (_quote > 0 && Is(@"^(and )?when (was|is|did) (it|that|that one|this one|the quote)( get)? (accepted|sent|approved|completed)\W*$"))
            return await VendorsFor(_quote, ct);

        // "one moment" only when something is going to be looked up, not before a greeting or a goodbye
        if (SayNow is not null && Is(@"\b(how|what|which|when|who|list|show|tell|give|read|any|anything|is there|are there|do we)\b") && !Is(@"\bhow are you\b|\bbye\b"))
            await SayNow(Waits[_waits++ % Waits.Length]);
        QuoteAsk ask;
        try
        {
            ask = await Key4Understanding.ReadAsync(model, _askedBefore, _last, words, tag, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return Failed("Sorry, I didn't catch that. Could you say it again?");
        }
        note(ask);
        _askedBefore = words;
        _offer = null;
        // the model sometimes calls a question small talk although it picked out what it is about ("what has that vendor quoted?")
        if (ask.Intent == "chat" && (ask.Number > 0 || ask.Vendor.Length + ask.Client.Length + ask.Equipment.Length + ask.Status.Length > 0))
            ask = ask with { Intent = ask.Number > 0 ? "detail" : "list" };

        switch (ask.Intent)
        {
            case "bye": return End("Thanks for calling. Goodbye.");
            case "price" when Messages is not null:
                _offer = _ => Task.FromResult(GoAhead());
                return OffTopic.NoPrices;
            case "price": return "I don't have any prices.";
            case "change": return "I can only read the quotes. I can't change or send anything.";
            case "message" when Messages is not null: return ask.Message.Length > 0 ? Keep(ask.Message) : GoAhead();
            // something Key 4 cannot help with: a message for the team is offered, and "yes" takes it
            case "chat" when Messages is not null && OffTopic.IsAsking(words):
                _offer = _ => Task.FromResult(GoAhead());
                return OffTopic.Offer;
            case "chat": return "I can tell you about the quotes and the vendors' quotes for them. What would you like to know?";
        }
        // "how many of those are accepted": "those" keeps what was asked about before
        if (Is(@"\b(those|them|these)\b"))
            ask = ask with
            {
                About = ask.About.Length > 0 ? ask.About : _talking.About,
                // "break them down by status" is about all the statuses, not the one just talked about
                Status = ask.Status.Length > 0 || ask.Intent == "breakdown" ? ask.Status : _talking.Status,
                Client = ask.Client.Length > 0 ? ask.Client : _talking.Client,
                Equipment = ask.Equipment.Length > 0 ? ask.Equipment : _talking.Equipment,
                Vendor = ask.Vendor.Length > 0 ? ask.Vendor : _talking.Vendor,
            };
        if (ask.About.Length == 0)
            ask = ask with { About = _talking.About };
        _talking = ask;
        return await Answer(words, ask, ct);
    }

    private async Task<string> Answer(string words, QuoteAsk ask, CancellationToken ct)
    {
        // "how many are not accepted?" is everything but that status, never that status
        if (ask.Number == 0 && Regex.Match(words, NotIn, RegexOptions.IgnoreCase) is { Success: true } not)
            return await AllBut(not.Groups["status"].Value.ToLowerInvariant(), ask, ct);
        var number = ask.Number > 0 ? ask.Number
            : ask.Intent is "detail" or "who_quoted" && Regex.IsMatch(words, @"\b(it|its|that|this)\b", RegexOptions.IgnoreCase) ? _quote : 0;
        if (number > 0)
            return ask.Intent == "who_quoted" || ask.About == "vendor_quotes" ? await VendorsFor(number, ct) : await One(number, ct);
        if (ask.Intent is "who_quoted" or "detail" && ask.Vendor.Length + ask.Client.Length + ask.Equipment.Length + ask.Status.Length == 0)
            return WhichQuote;

        if (ask.Intent == "count" && ask.Vendor.Length == 0 && Regex.IsMatch(words, NoVendor, RegexOptions.IgnoreCase))
            ask = ask with { Intent = "without_vendor" };
        if (ask.Intent == "without_vendor")
        {
            var s = await Summary(ct);
            return $"There are {s["without_vendor"]} vendor quotes with no vendor assigned yet, and {s["quotes_without_vendor_quote"]} quotes that have no vendor quote at all.";
        }
        if (ask.Vendor.Length > 0)
            return await VendorQuotes("vendor_quotes_by_vendor", ask, ct);
        if (ask.Intent == "top_vendors")
        {
            if (ask.Status.Length > 0)
                return await VendorsWith(ask.Status, ct);
            var top = await Mine("vendor_summary", [], ct);
            return top.Count == 0 ? "No vendor has quoted yet."
                : $"The vendors with the most vendor quotes are {Join(top.Take(3).Select(r => $"{r["vendor"]} with {r["vendor_quotes"]}"))}.";
        }
        var filtered = ask.Client.Length + ask.Equipment.Length > 0;
        if (filtered && ask.Intent == "breakdown")
            return await BreakdownOf(ask, ct);
        if (ask.About == "vendor_quotes" && !filtered)
        {
            if (ask.Status.Length > 0 || ask.Intent is "list" or "newest")
                return await VendorQuotes("vendor_quotes_by_status", ask, ct);
            if (ask.Intent == "breakdown")
                return await Breakdown("vendor_quote_status_counts", "vendor_quote_status", "vendor_quotes", "vendor quotes", ct);
            return await Counts(ct);
        }
        if (filtered || ask.Status.Length > 0)
            return await Quotes(ask, ct);
        return ask.Intent switch
        {
            "breakdown" => await Breakdown("quote_status_counts", "quote_status", "quotes", "active quotes", ct),
            "list" or "newest" => await Newest(ct),
            _ => await Counts(ct),
        };
    }

    // ---- answers ----

    // "how many vendor quotes have no vendor assigned?" is the count of those with no vendor, whatever way the model read it
    private const string NoVendor = @"\b(no|without|zero|nobody)\s+(a\s+)?vendors?\b|\bunassigned\b|\bnot\s+(yet\s+)?assigned\b";

    private const string NotIn =
        @"((\bnot\b|\bnever\b|n't\b)( (yet|been|being|get|got|gotten|marked|as))* |\bun)(?<status>accepted|approved|sent|submitted|completed|created)\b";

    // everything that is not in one status: how many, and what they are instead
    private async Task<string> AllBut(string status, QuoteAsk ask, CancellationToken ct)
    {
        // accepted, approved, sent and completed are what happens to a vendor's quote; submitted is only ever a quote's own
        var vendors = status is "accepted" or "approved" or "sent" or "completed" || status == "created" && ask.About == "vendor_quotes";
        _talking = new QuoteAsk(About: vendors ? "vendor_quotes" : "quotes");
        if (vendors && ask.Vendor.Length > 0)
        {
            var all = await Mine("vendor_quotes_by_vendor", new() { ["vendor"] = ask.Vendor, ["status"] = "" }, ct);
            if (all.Count == 0)
                return $"I found no vendor quotes from {ask.Vendor}.";
            var those = await Mine("vendor_quotes_by_vendor", new() { ["vendor"] = ask.Vendor, ["status"] = status }, ct);
            var of = int.Parse(all[0]["matches"]!);
            return $"{of - (those.Count == 0 ? 0 : int.Parse(those[0]["matches"]!))} of the {of} vendor quotes from {all[0]["vendor"]} are not {status}.";
        }
        var column = vendors ? "vendor_quote_status" : "quote_status";
        var count = vendors ? "vendor_quotes" : "quotes";
        var what = vendors ? "vendor quotes" : "active quotes";
        var rows = await Mine(vendors ? "vendor_quote_status_counts" : "quote_status_counts", [], ct);
        if (rows.Count == 0)
            return $"There are no {what}.";
        var total = int.Parse(rows[0][count]!);   // the first row is the total
        var others = rows.Skip(1).Where(r => Status(r[column]) != status).ToList();
        var left = others.Sum(r => int.Parse(r[count]!));
        var each = Join(others.Select(r => $"{r[count]} {(r[column] == "no status on file" ? "with no status" : Status(r[column]))}"));
        // these counts are of everything: one client's or one piece of equipment's cannot be taken from them
        var whole = ask.Client.Length + ask.Equipment.Length > 0 ? "I can only tell that across all of them. " : "";
        return left == 0 ? $"{whole}All {total} {what} are {status}." : $"{whole}{left} of the {total} {what} are not {status}: {each}.";
    }

    private async Task<string> Verify(string words, CancellationToken ct)
    {
        if (!IsKeys(words))
            return Regex.IsMatch(words, @"(\d\W*){4}|\b((zero|oh|one|two|three|four|five|six|seven|eight|nine)\b\W*){4}", RegexOptions.IgnoreCase)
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
            return "Sorry, that passcode didn't match, so I can't share any quotes on this call. If you'd like to leave a message for the team, tell me what it is.";
        }
        var s = await Summary(ct);
        _verified = true;
        try
        {
            _vendors = (await Mine("vendor_summary", [], ct)).Select(r => r["vendor"]).OfType<string>().ToList();
        }
        catch (LookupFailedException)
        {
            // only a hint for the speech recognition: the call goes on without it
        }
        return $"You're verified{(string.IsNullOrWhiteSpace(_name) ? "" : $", {_name}")}. There are {s["quotes"]} active quotes and {s["vendor_quotes"]} vendor quotes. What would you like to know?";
    }

    private async Task<Row> Summary(CancellationToken ct) =>
        (await Mine("quotes_summary", [], ct)).FirstOrDefault() ?? throw new LookupFailedException("no summary for this user");

    private async Task<string> Counts(CancellationToken ct)
    {
        var s = await Summary(ct);
        _offer = Newest;
        return $"There are {s["quotes"]} active quotes and {s["vendor_quotes"]} vendor quotes. Want to hear the newest quotes?";
    }

    private async Task<string> Breakdown(string query, string status, string count, string what, CancellationToken ct)
    {
        var rows = await Mine(query, [], ct);
        if (rows.Count == 0)
            return $"There are no {what}.";
        // the first row is the total
        return $"Of {rows[0][count]} {what}: {Join(rows.Skip(1).Select(r => $"{r[count]} {(r[status] == "no status on file" ? "with no status" : Status(r[status]))}"))}.";
    }

    // one client's (or one piece of equipment's) quotes by status: each status there is, counted with the same lookup
    private async Task<string> BreakdownOf(QuoteAsk ask, CancellationToken ct)
    {
        var whose = Whose(ask);
        var counts = new List<(int Count, string Status)>();
        foreach (var stored in (await Mine("quote_status_counts", [], ct)).Skip(1).Select(r => r["quote_status"]!))
        {
            var rows = await Mine("quotes_by_status", new() { ["status"] = stored, ["client"] = ask.Client, ["search"] = ask.Equipment }, ct);
            if (rows.Count > 0)
                counts.Add((int.Parse(rows[0]["matches"]!), stored == "no status on file" ? "with no status" : Status(stored)));
        }
        var total = counts.Sum(c => c.Count);
        return total == 0 ? $"I found no quotes{whose}."
            : $"Of {total} quote{(total == 1 ? "" : "s")}{whose}: {Join(counts.Select(c => $"{c.Count} {c.Status}"))}.";
    }

    private static string Whose(QuoteAsk ask) => $"{(ask.Client.Length > 0 ? $" for {ask.Client}" : "")}{(ask.Equipment.Length > 0 ? $" about {ask.Equipment}" : "")}";

    private async Task<string> Newest(CancellationToken ct)
    {
        var rows = await Mine("quotes_recent", [], ct);
        return rows.Count == 0 ? "There are no quotes." : List(rows, rows.Select(QuoteLine), "Here are the newest quotes.", "The first");
    }

    private async Task<string> Quotes(QuoteAsk ask, CancellationToken ct)
    {
        var rows = await Mine("quotes_by_status", new() { ["status"] = ask.Status, ["client"] = ask.Client, ["search"] = ask.Equipment }, ct);
        var what = $"{(ask.Status.Length > 0 ? ask.Status.ToLowerInvariant() + " " : "")}quote";
        var whose = Whose(ask);
        if (rows.Count == 0)
        {
            // "accepted quotes" are usually the vendors': say that instead of only "none"
            if (ask.Status.Length > 0 && whose.Length == 0)
            {
                var vendors = await Mine("vendor_quotes_by_status", new() { ["status"] = ask.Status, ["vendor"] = "" }, ct);
                if (vendors.Count > 0)
                    return await VendorQuotes("vendor_quotes_by_status", ask with { About = "vendor_quotes" }, ct);
            }
            return $"I found no {what}s{whose}.";
        }
        var total = int.Parse(rows[0]["matches"]!);
        var counted = $"There {(total == 1 ? $"is 1 {what}" : $"are {total} {what}s")}{whose}.";
        if (ask.Intent == "count" && total > 1)
        {
            (_rows, _page, _shown) = (rows, 0, 0);
            _offer = _ => Task.FromResult(List(rows, rows.Select(QuoteLine), "", "The first"));
            return $"{counted} Shall I read some of them out?";
        }
        if (total == 1 && int.TryParse(rows[0]["quote"], out var only))
            _quote = only;
        return List(rows, rows.Select(QuoteLine), counted, "The first");
    }

    private async Task<string> VendorQuotes(string query, QuoteAsk ask, CancellationToken ct)
    {
        var rows = await Mine(query, new() { ["vendor"] = ask.Vendor, ["status"] = ask.Status }, ct);
        var what = $"{(ask.Status.Length > 0 ? ask.Status.ToLowerInvariant() + " " : "")}vendor quote";
        var whose = ask.Vendor.Length > 0 ? $" from {ask.Vendor}" : "";
        if (rows.Count == 0)
            return $"I found no {what}s{whose}.";
        var total = int.Parse(rows[0]["matches"]!);
        if (ask.Vendor.Length > 0)
            whose = $" from {rows[0]["vendor"]}";
        var counted = $"There {(total == 1 ? $"is 1 {what}" : $"are {total} {what}s")}{whose}.";
        var lines = rows.Select(r => ask.Vendor.Length > 0 ? $"on quote {r["quote"]}, {Status(r["vendor_quote_status"])}" : $"{r["vendor"]}, on quote {r["quote"]}").ToList();
        if (ask.Intent == "count" && total > 1)
        {
            (_rows, _page, _shown) = (rows, 0, 0);
            _offer = _ => Task.FromResult(List(rows, lines, "", "The first"));
            return $"{counted} Shall I read some of them out?";
        }
        return List(rows, lines, counted, "The first");
    }

    private async Task<string> VendorsWith(string status, CancellationToken ct)
    {
        var rows = await Mine("vendors_by_status", new() { ["status"] = status }, ct);
        return rows.Count == 0 ? $"No vendor quote is {status.ToLowerInvariant()}."
            : $"The {status.ToLowerInvariant()} vendor quotes are from {Join(rows.Take(5).Select(r => $"{r["vendor"]} with {r["vendor_quotes"]}"))}.";
    }

    private async Task<string> One(int number, CancellationToken ct)
    {
        var row = (await Mine("quote_by_id", new() { ["quote_id"] = number.ToString(CultureInfo.InvariantCulture) }, ct)).FirstOrDefault();
        if (row is null)
        {
            _quote = 0;   // "who quoted it?" must not answer for the quote before
            return $"I couldn't find quote {number}.";
        }
        _quote = number;
        _talking = new QuoteAsk(About: "quotes");
        var about = new List<string>();
        if (Has(row, "client")) about.Add($"for {row["client"]}");
        if (Has(row, "equipment")) about.Add($"about {row["equipment"]}");
        if (Has(row, "service_type")) about.Add($"service type {row["service_type"]}");
        if (Has(row, "location")) about.Add($"at {row["location"]}");
        var vendors = int.TryParse(row["vendor_quotes"], out var n) ? n : 0;
        var status = row["quote_status"] == "no status on file" ? "has no status" : $"is {Status(row["quote_status"])}";
        var said = $"Quote {number} {status}{(Has(row, "quote_date") ? $", dated {Date(row["quote_date"])}" : "")}."
            + (about.Count > 0 ? $" It's {string.Join(", ", about)}." : "");
        if (vendors == 0)
            return $"{said} No vendor has quoted on it yet.";
        _offer = t => VendorsFor(number, t);
        return $"{said} It has {vendors} vendor quote{(vendors == 1 ? "" : "s")}. Want to hear who quoted?";
    }

    private async Task<string> VendorsFor(int number, CancellationToken ct)
    {
        var id = new Dictionary<string, string?> { ["quote_id"] = number.ToString(CultureInfo.InvariantCulture) };
        var rows = await Mine("vendor_quotes_for_quote", id, ct);
        _quote = number;
        if (rows.Count == 0)
            return (await Mine("quote_by_id", id, ct)).Count == 0 ? $"I couldn't find quote {number}." : $"No vendor has quoted on quote {number} yet.";
        var each = rows.Select(r => $"{r["vendor"]}, {Status(r["vendor_quote_status"])}"
            + (Has(r, "accepted") ? $" on {Date(r["accepted"])}"
                : Has(r, "sent") ? $"{(Status(r["vendor_quote_status"]) == "sent" ? "" : ", sent")} on {Date(r["sent"])}" : ""));
        return $"Quote {number} has {rows.Count} vendor quote{(rows.Count == 1 ? "" : "s")}: {string.Join("; ", each)}.";
    }

    // three at a time; "yes" reads the next three of what was read
    private string List(IReadOnlyList<Row> rows, IEnumerable<string> lines, string intro, string first)
    {
        (_rows, _lines, _page, _shown) = (rows, lines.ToList(), 0, 0);
        return Page(intro, first);
    }

    private string Page(string intro, string lead)
    {
        var next = _lines.Skip(_shown).Take(3).ToList();
        (_page, _shown) = (_shown, _shown + next.Count);
        var more = _shown < _lines.Count;
        var few = next.Count switch { 1 => "one is", 2 => "two are", _ => "three are" };
        var heading = more || lead == "The next" ? $"{lead} {few}" : next.Count == 1 ? "It is" : "They are";
        _pageEnd = next.LastOrDefault();
        if (more)
            _offer = _ => Task.FromResult(Page("", "The next"));
        return $"{(intro.Length > 0 ? intro + " " : "")}{heading}: {string.Join("; ", next)}.{(more ? " Want the next ones?" : NotRead())}";
    }

    // spoken over before the last line of a page was reached: "next" or "yes" reads that page again, not the one after it or the first
    public void CutOff(string? heard = null)
    {
        if (_pageEnd is not { } last || heard is not null && heard.Contains(last[..Math.Min(14, last.Length)], StringComparison.OrdinalIgnoreCase))
            return;
        var from = _page;
        _offer = _ =>
        {
            _shown = from;
            return Task.FromResult(Page("", from == 0 ? "The first" : "The next"));
        };
    }

    // a lookup reads at most ten: at the end of them the caller is told how many are left and how to get to them
    private string NotRead()
    {
        if (_rows.Count == 0 || !int.TryParse(_rows[0].GetValueOrDefault("matches"), out var total) || total <= _lines.Count)
            return "";
        var narrow = _rows[0].ContainsKey("vendor_quote_status") ? "a vendor or a status" : "a client or a piece of equipment";
        var left = total - _lines.Count;
        return $" There {(left == 1 ? "is 1 more" : $"are {left} more")}, but that's as far as I can read. Tell me {narrow} and I'll narrow it down.";
    }

    private static string QuoteLine(Row r) =>
        $"quote {r["quote"]}, {(r["quote_status"] == "no status on file" ? "no status" : Status(r["quote_status"]))}"
        + (Has(r, "client") ? $", for {r["client"]}" : "") + (Has(r, "equipment") ? $", {r["equipment"]}" : "");

    // "Quote Accepted" is said "accepted"
    private static string Status(string? stored) => Regex.Replace(stored ?? "", @"^quote\s+", "", RegexOptions.IgnoreCase).ToLowerInvariant();
    private static bool Has(Row r, string column) => !string.IsNullOrWhiteSpace(r.GetValueOrDefault(column));
    private static string Date(string? s) => DateTime.TryParse(s, CultureInfo.InvariantCulture, out var d) ? d.ToString("MMMM d, yyyy", CultureInfo.InvariantCulture) : "an unknown date";
    private static string Join(IEnumerable<string> items) => items.ToList() is var l && l.Count > 1 ? $"{string.Join(", ", l[..^1])} and {l[^1]}" : l.FirstOrDefault() ?? "";

    // ---- messages ----

    // what to say when something failed: the second time running, a message is offered
    private string Failed(string first)
    {
        _failed = true;
        if (++_failures < 2 || Messages is null)
            return first;
        _offeredAfterFailing = true;
        return KeepsFailing.Offer;
    }

    private string GoAhead()
    {
        _takingMessage = true;
        return "Sure, go ahead with your message.";
    }

    // the quote flow ends the call once a message is taken
    private string Keep(string message)
    {
        _takingMessage = false;
        try
        {
            Messages!.Save("message", "quotes_desk", tag, new Dictionary<string, string>(), passcode.Length > 0 ? message.Replace(passcode, "[passcode]") : message);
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

    // ---- lookups ----

    // a lookup made for the verified user: the query itself checks that they are active
    private Task<IReadOnlyList<Row>> Mine(string name, Dictionary<string, string?> values, CancellationToken ct)
    {
        values["sales_user_id"] = _user;
        return Run(name, values, ct);
    }

    // names written all in capitals are said in normal case
    private static Row Spoken(Row row)
    {
        var said = new Dictionary<string, string?>(row, StringComparer.OrdinalIgnoreCase);
        foreach (var column in (string[])["client", "vendor", "equipment", "service_type", "location"])
            if (said.GetValueOrDefault(column) is { Length: > 0 } name)
                said[column] = SpokenNames.NormalCase(name);
        return said;
    }

    // one of the flow file's queries; a failed one is tried again twice
    private async Task<IReadOnlyList<Row>> Run(string name, Dictionary<string, string?> values, CancellationToken ct)
    {
        var query = queries.FirstOrDefault(q => q.Name == name) ?? throw new LookupFailedException($"the quote flow has no query {name}");
        var like = query.Args.Where(a => a.Like).Select(a => a.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var arg in query.Args)
            values.TryAdd(arg.Name, "");
        for (var attempt = 1; ; attempt++)
        {
            string? error;
            try
            {
                var result = await db.QueryAsync(new DataQuery(name, query.Connection, query.Sql, query.MaxRows, 10, like), values, tag, ct);
                if (result.Ok)
                    return result.Rows.Select(Spoken).ToList();
                error = result.Error;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                error = ex.Message;
            }
            if (attempt >= 3)
                throw new LookupFailedException($"Key 4 lookup {name} failed: {error}");
            await Task.Delay(RetryAfter, ct);
        }
    }
}
