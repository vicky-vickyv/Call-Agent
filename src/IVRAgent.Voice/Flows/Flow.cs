using System.Text.Json;

namespace IVRAgent.Voice.Flows;

// A FLOW is everything about one agent that is not code: who it is, what it knows, what it
// collects, how a request is completed, where it hands callers over, which words it must never say.
// One JSON file per flow in the Flows folder (see FlowStore). The C# brain is the same for every
// business: change the file and the agent behaves differently, change a business and you change no code.
//
// "JSON = what the agent does, C# = how it runs": the rule of the original architecture.

// One detail the agent collects. Kind decides how it is checked: "phone", "email" or "text".
public sealed class FlowField
{
    public string Name { get; set; } = "";
    public string Label { get; set; } = "";

    // What this detail is, for the model: "the caller's full name", "the day and time they would like the demo"
    public string? Describe { get; set; }

    // An example of how to ask for it. Only a hint: the model asks in its own words.
    public string? Hint { get; set; }

    public bool Required { get; set; }
    public string Kind { get; set; } = "text";

    // A value the call already knows, so the caller is not asked for it: text with {placeholders} of what the recognition found ({known_first_name} ...) and of the call
    // ({callerNumber}). Filled in as soon as every placeholder has a value, saved like a detail the caller gave, and so read back to them before the request is saved:
    // the caller can correct it. It is the number's owner on file, not proof of who is calling, so use it only for details the caller would confirm anyway.
    public string? Prefill { get; set; }

    // The time of a meeting: this detail is set only by the system query check_slot, when the application accepts the day and time (a free time on the calendar, inside the hours);
    // the model cannot save it (it would be a time nobody checked), and it is read back to the caller like the others.
    public bool Slot { get; set; }

    // Said instead of the whole read-back when this detail changed after it: a sentence with {field} placeholders ("So we'll call you on {phone}."). Empty: everything is read again
    public string? ReadBackChanged { get; set; }
}

// The queries the application answers itself (FlowQuery.System)
public static class SystemQueries
{
    public const string CheckSlot = "check_slot";

    // What check_slot takes from the model: an ISO day and a 24-hour time (the application, not the model, says whether that is bookable), or, when the caller gave no exact time, a part of the
    // day (morning, afternoon, evening, any) and maybe the day, for free times to offer; and optionally the caller's own words
    public static readonly IReadOnlyList<string> CheckSlotArgs = ["day", "time", "part"];

    public static bool IsKnown(string? name) => string.Equals(name, CheckSlot, StringComparison.OrdinalIgnoreCase);
}

public sealed class FlowPersona
{
    // What the agent is called. Empty: the policy's default name (Data/policy.json, "defaults")
    public string Name { get; set; } = "";
    // What the agent is called in the prompt ("receptionist"). Empty: the policy's default role
    public string Role { get; set; } = "";

    // Spoken at once when the call connects (no GPT call). Null: the Agent settings' greeting.
    public string? Greeting { get; set; }

    // Greetings for a caller the call RECOGNISED (by their number, see FlowQuery.Know), best first. Each can use the values the recognition found:
    //   "greetingKnown": [ "Hi {known_first_name} from {known_company_name}, I'm {persona}.", "Hi, thanks for calling, {known_company_name}. I'm {persona}." ]
    // The first one whose {values} are ALL known is spoken, so a company's main number (no first name) skips the first and a call that is not
    // recognised gets "greeting". Spoken before the caller has said who they are, so use only what you are willing to say to whoever holds that phone.
    public List<string> GreetingKnown { get; set; } = [];

    // The caller's name for the dashboard, for a caller the call RECOGNISED: the first of these whose values are all known (a [ ] part is optional), best first:
    //   "callerName": [ "{known_first_name}[ {known_last_name}]", "{known_sales_first_name}" ]
    // It is worked out once the recognition has run and kept in the call's record (the greeting says the first name aloud anyway). Nothing is said with it.
    public List<string> CallerName { get; set; } = [];

    // Said before hanging up on a silent caller or at the time limit; and when a reply fails. Null: the Agent settings'.
    public string? Goodbye { get; set; }
    public string? Fallback { get; set; }

    // An Aura voice ("aura-2-thalia-en"), or an old OpenAI voice name that is mapped to one. Null: the default voice.
    // The voice is chosen when the call starts and stays for the whole call, also across a hand-off.
    public string? Voice { get; set; }
}

public sealed class FlowCapabilities
{
    // What the agent may do, beyond the standard things (answer from the company information, take the request,
    // take a message, hand over). Shown to the model as plain statements.
    public List<string> Can { get; set; } = [];

    // What it cannot do, on top of the fixed rule that it cannot book, schedule, confirm or reserve anything.
    public List<string> Cannot { get; set; } = [];
}

// What "done" means: the request is saved (a person follows up), never booked
public sealed class FlowCompletion
{
    // The kind written into every saved request: "demo_request", "callback_request", "lead"
    public string Kind { get; set; } = "";

    // What the caller is asked for, as a phrase: "demo request", "callback request"
    public string Label { get; set; } = "";

    // true: the details are read back and the caller must say yes before anything is saved.
    // false: saved as soon as every required detail is known (for low-stakes requests).
    public bool ConfirmBefore { get; set; } = true;

    // What the agent tells the caller once it is saved, as an INSTRUCTION to the model ("Tell {name} that ..."); used in the
    // "tools" reply mode. {field} is replaced by what the caller said.
    public string? Say { get; set; }

    // The words the application itself speaks in the "structured" reply mode (the model is not asked to write them):
    //   readBackLead   before the details are read back ("Let me read that back to you.")
    //   readBackClose  after them ("Is that correct?")
    //   closing        once the request is saved ("Thanks, {name}. Your demo request is in and the team will confirm the time. Goodbye.")
    // {field} is replaced by what the caller said. Null: a plain default. Checked for booking claims like every fixed phrase.
    public string? ReadBackLead { get; set; }
    public string? ReadBackClose { get; set; }

    // The details read back as ONE sentence a person would say ("So that's {name} from {company}, for {when}, and we'll call you on {phone}."), with each {field} as it is
    // spoken (a phone number in its groups). Every placeholder must be a field. Null: each detail with its label ("Full name: ... Company: ..."), which sounded like a form.
    // With it, the first read-back has no lead ("Let me read that back to you."): the sentence says it.
    public string? ReadBack { get; set; }
    public string? Closing { get; set; }

    // Instead of the closing, once a checked time is on the calendar (a flow with a "slot" field): the one place the agent says a time is scheduled, spoken only after the
    // calendar accepted the event. {when} is the time as the calendar says it ("Friday 6 November at 3 pm India time"). When the calendar did not accept it in time, the closing above is said.
    public string? ClosingScheduled { get; set; }

    // Hang up after the closing words (the original flows ended the call after saving)
    public bool EndAfterSave { get; set; }

    // Also write the saved request as ONE ROW of a database table (the JSON file in submissions/ is always written first). Null: file only.
    public FlowSave? Save { get; set; }
}

// Where a saved request is written, as data: the table and which value goes into which column. The code that does it is common.
//   "columns": { "CustomerName": "{name}", "Phone": "{phone}", "Kind": "{kind}", "CreatedAt": "{now}", "Status": "new" }
// A value is text with {placeholders}: a field of the flow, or {kind} {flow} {requestId} {callSid} {callerNumber} {calledNumber} {now}, or a value a query of the
// flow knows or remembers ({known_user_id}): empty (NULL when it is the whole value) when the call did not find it.
// A value that is just one placeholder with nothing behind it (an optional detail not given) is written as NULL.
public sealed class FlowSave
{
    // The name of a connection in the settings (ConnectionStrings:<name>)
    public string Connection { get; set; } = "Data";
    public string Table { get; set; } = "";
    public Dictionary<string, string> Columns { get; set; } = new();
}

// One thing the agent can look up while it talks, written as a read-only query. The caller asks, the agent runs it with the values it
// has (what the caller said, what the call knows) and answers from the rows. Same executor for every query of every flow.
public sealed class FlowQuery
{
    public string Name { get; set; } = "";

    // What it finds, for the model: "the caller's earlier requests with their status"
    public string Describe { get; set; } = "";

    // The name of a connection in the settings (ConnectionStrings:<name>)
    public string Connection { get; set; } = "Data";

    // ONE read-only SELECT. @name = a value: an argument below, a detail the flow collects (@phone), or the call's own
    // (@callerNumber, @calledNumber, @callSid). Values are bound as parameters, never put into the text.
    public string Sql { get; set; } = "";

    // What the model must supply (the others come from the call or the details already collected)
    public List<FlowQueryArg> Args { get; set; } = [];

    // The most rows the agent is given (1 to 50)
    public int MaxRows { get; set; } = 5;

    // A lookup that VERIFIES the caller (a company name and a passcode, say): when it finds exactly ONE row, these values are remembered
    // for the rest of the call, each one a column of that row: "remember": { "company_id": "company_id" }. Any other query of the flow
    // can then use @company_id, and until the caller has been verified such a query is not run (the model is told to verify first).
    // The caller is never told which part was wrong, and after maxAttempts misses the verification is closed for the call.
    public Dictionary<string, string> Remember { get; set; } = new();
    public int MaxAttempts { get; set; } = 3;

    // Wrong attempts of the verifying queries that name the same group are counted together, so that a second way of verifying does not
    // give a second set of tries. Empty: the query counts on its own.
    public string? AttemptGroup { get; set; }

    // Only for a verifying query: the names of other queries to run AT ONCE when it verifies the caller, with the values it remembered (a verified company_id, say).
    // Their rows go to the model in the same result as the verification and stay in its prompt for the rest of the call, so it can answer in the next
    // request instead of asking for each lookup in a round of its own. Only queries that take no argument from the model: "onVerified": [ "company_summary" ]
    public List<string> OnVerified { get; set; } = [];

    // A lookup that RECOGNISES the caller from the call itself (the number that called), run once when the call starts, with no question to
    // the caller and no model: "know": { "known_company_id": "company_id" }. When it finds exactly ONE row, each column is known for the rest
    // of the call under that name, and other queries can use @known_company_id. A LATER query with "know" can use it too (the first finds a user from the number,
    // the second reads that user's name from another database). It is NOT verification: the model is told the number is on
    // file and that the caller is still unverified, and a query that needs a verified caller still waits for a verifying query to succeed.
    // A query with "know" is never offered to the model as a lookup.
    public Dictionary<string, string> Know { get; set; } = new();
    public bool IsRecognition => Know.Count > 0;

    // Only for a query with "know": the client database it checks the number for ("Projects", "Sales"). It runs only when the settings list that name
    // (Agent:RecognizeNumberFrom; an empty list runs every one). The queries of one realm run in order (a later one can use what an earlier one found);
    // different realms run at the same time. The queries with no realm are one realm too (always run).
    public string? Realm { get; set; }

    // The column of this query's rows whose values the speech recogniser is told to listen for ("keyterms": "project": the names of the caller's projects), from the
    // moment the query has answered, for the rest of the call. Callers say these names and the recogniser would otherwise hear common words in their place.
    public string? Keyterms { get; set; }

    // With "keyterms": the short forms of the names too ("ATS" of "Automatic Transfer Switch")
    public bool KeytermsShort { get; set; }

    // With "keyterms": the parts of each name a caller says on its own too: the name in brackets and each word that is not a common one ("Bitfarms" of
    // "Keel Infrastructure Grant Node (Bitfarms)"). Seen live: only the full names were sent, and "Bitfarms" was heard as "Bitcoin", "bit form" and "big phones".
    public bool KeytermsParts { get; set; }

    // What the call is ABOUT: when this lookup finds something, the value of one of its arguments is kept for the rest of the call under a name, and shown to the model as "in hand":
    // "holds": { "quote_in_hand": "quote_id" } (the quote the caller asked about). "it", "that one" and "back to that one" then mean it, even after other lookups and lists in between;
    // the model cannot lose it or pick another one. The next lookup that finds something with this argument replaces it. Only a plain lookup holds (not a verifying or recognising one).
    public Dictionary<string, string> Holds { get; set; } = new();

    // A query the application answers itself, with no sql: "system": "check_slot" (SystemQueries). The model asks for it like any lookup, with its arguments, and the answer
    // is the application's: the calendar's, not the model's. A flow that books a time needs one (and a field with "slot": true).
    public string? System { get; set; }
    public bool IsSystem => !string.IsNullOrWhiteSpace(System);

    // A list lookup that shows only the first rows says in this column how many match in all ("total": "matches"): the result gives that figure beside "found", so
    // the model says it and not the number of rows it sees.
    public string? Total { get; set; }

    // The lean mode: the rows are one per own thing of this argument ("everyOne": "project", an argument in "named"). When the caller gave none of them, every one they
    // have is in the rows: one with no row gets a row with 0 in each figure. Seen 3 Dec 2026: "level one in each project" left out the project that has none.
    public string? EveryOne { get; set; }

    // The lean mode: each row in words, made by the application and given as "say": {column}, or {column:many|one|zero} where # in "many" is the value.
    // [column: text] is said only when that column's figure is above 0. Seen 3 Dec 2026: "tell me about Riverbend" left out the pieces started and not started,
    // 3 times in 3, though the row had them.
    public string? SayRow { get; set; }

    // What this lookup does NOT cover, given to the model with its result ("limitations")
    public string? Limitations { get; set; }

    // The lean mode: an argument that names one of the caller's OWN things, and the query that lists them all in its first column: "named": { "project": "project_names" }.
    // A value that is in none of those names is not theirs: the result says so (not_theirs) and gives the names they have (their_choices). Without it an empty result
    // could mean "no such project" or "that project has none", and the model would have to guess. The list takes no argument from the model.
    public Dictionary<string, string> Named { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // The lean mode: columns (and ratios) that say the same on every row because they are of ALL the rows: "whole": [ "pieces_matched", "pieces_in_all" ]. They are given once, under
    // "whole", beside the rows. Seen in a chat: the 252 of two kinds together stood on the row of one of them, and was said as that one's.
    public List<string> Whole { get; set; } = [];

    // The lean mode: a LIST's rows are only examples, so the model is given at most this many of them (the total is always given). Seen in the bank: given 10 of 270 rows, all of one
    // project, it said that project "has 10 of them". 0: all the rows the template gave.
    public int Show { get; set; }

    // The lean mode: the column that tells one row from another of the same name (a piece's tag). Rows that share a name carry it as "detail", and so does a single piece, so it is
    // said with its name and not as only the shared name (9 Dec 2026).
    public string? Identifies { get; set; }

    // The lean mode: a query of the flow (its arguments are among this one's, not offered to the model) that says how a LIST's matches are split, run with the same values: its rows
    // come with the list as "split". Seen in the bank: all 462 matches were in one project, the three examples said so, and the agent added another project itself.
    public string? Split { get; set; }

    // The lean mode: the rows are named by this argument ("also": "category"). When the caller's words turned out to be a kind (an argument's "kinds"), the other rows that only hold the
    // words are given beside the answer ("also"), each with its own count, so the kinds' figures stay theirs.
    public string? Also { get; set; }

    // The lean mode: a list query whose names the caller's words are compared with when they find nothing at all: the closest are given ("closest_names"), to ask which was meant
    public string? Nearest { get; set; }

    // Only for a list of names: what callers also call some of them, where no part or short form of the name says it: "alsoCalled": { "Computer Room Air Conditioner": ["AC"] }
    public Dictionary<string, List<string>> AlsoCalled { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // The lean mode: false = not offered to the model as a tool (a list only the prompt and "named" use)
    public bool Offer { get; set; } = true;

}

public sealed class FlowQueryArg
{
    public string Name { get; set; } = "";
    public string Describe { get; set; } = "";

    // Matched with LIKE: the words may appear anywhere in the column
    public bool Like { get; set; }

    // An OPTIONAL argument: when the model gives no value, this one is used (usually "": with "like" it matches everything, so the argument is a filter that narrows only when it is
    // given). Without it, an argument the model leaves out is asked of the caller. Not for anything secret.
    public string? Default { get; set; }

    // The lean mode, what kind of value a template's argument (a SLOT) takes; the model's tool says so and the application checks it:
    //   "choices": ["most", "least"]      one of these (any case); the SQL gets the choice as written here
    //   "min": 1, "max": 10               a whole number in that range
    //   "words": 3                        up to that many words; each is its own parameter, @name_1 ... @name_3 ("" when not given), with % _ [ escaped for LIKE
    //   "since": true                     a period ("7 days", "30 days", "90 days", "this month", "this year"): the SQL gets the first day of it (yyyy-MM-dd); the application
    //                                     works the date out, not the model
    public List<string> Choices { get; set; } = [];
    public int? Min { get; set; }
    public int? Max { get; set; }
    public int Words { get; set; }
    public bool Since { get; set; }
    public bool System { get; set; }   // set by the application only: it is not offered to the model

    //   "names": "equipment_categories"   one of the names that list query of the flow gives (its first column), however the caller says it: the application finds the name(s)
    //                                     (NameMatch) and the SQL gets them between bars, "|One name|Another|" ("" when not given): CHARINDEX('|' + column + '|', @name) > 0
    public string? Names { get; set; }

    // With "words": the words may be the everyday name of a KIND ("UPS", "switches"): "kinds" is the list query with the names of the kinds. When they are, the query's own argument with
    // "names" of the same list takes the value instead (when it was not given); else the SQL gets the names as @<name>_kinds ("" when they are no kind).
    public string? Kinds { get; set; }

    public static readonly IReadOnlyList<string> Periods = ["7 days", "30 days", "90 days", "this month", "this year"];

    // What the value must be, checked in code against what the caller really said in their last two turns (like a saved detail):
    // "digits" (a passcode, an order number), "phone", "email" or "text". Empty: not checked. A value the caller did not say is not
    // used: the model is told to ask. Use it for anything secret, so the model cannot make a passcode up.
    public string? Kind { get; set; }
}

// Hand the caller to another flow: its fields, rules and knowledge take over, chosen details are carried across
public sealed class FlowHandoff
{
    public string To { get; set; } = "";

    // When to do it, in words ("the caller wants a product demo or trial, or says things like show me")
    public string When { get; set; } = "";

    // Details copied to the other flow (they must be fields of both)
    public List<string> Carry { get; set; } = [];

    // What the agent tells the caller about it
    public string? Say { get; set; }
}

// The keypad menu of a flow: spoken right after the greeting, and the caller can press a key instead of speaking. Data, like the rest of a flow:
//   "menu": { "say": "Press 1 for your project details. Press 2 to book a demo. Press 0 to hear this again.", "repeatKey": "0",
//             "options": [ { "key": "1", "label": "project details", "flow": "tracking_desk", "ask": "I'd like my project details." },
//                          { "key": "2", "label": "book a demo", "flow": "demo_request", "say": "Sure, let's set up a demo request." } ] }
// A key press is a SINGLE key (an entry of several keys, or one ended with #, is typed text: a passcode, say). An option can switch to another
// flow ("flow") and then either have the caller taken to have said something ("ask": the model answers as the new flow, so its rules decide what
// is asked next) or have the system say a line ("say", followed by the new flow's first question when it collects details). Without "flow": "ask"
// (answered like speech) or "say" (a fixed line) alone.
public sealed class FlowMenu
{
    // The whole menu, as spoken (after the greeting, and again on the repeat key)
    public string Say { get; set; } = "";

    // The key that says the menu again ("" : none)
    public string RepeatKey { get; set; } = "";

    // Said, with the menu, for a key that is not on it. Empty: the policy's line.
    public string NotOnMenu { get; set; } = "";

    // The menu for a caller the number told us about, best first: the first whose "known" values the call ALL has is spoken instead of "say"
    // (which is then the menu for a number that is not on file). Each lists only the keys that caller can use:
    //   "sayFor": [ { "known": ["known_user_id", "known_sales_user_id"], "say": "Press 1 ..., 4 ..." }, { "known": ["known_user_id"], "say": "Press 1 ..." } ]
    // Every key still works when pressed; this only decides what is offered.
    public List<FlowMenuSay> SayFor { get; set; } = [];

    public List<FlowMenuOption> Options { get; set; } = [];

    // The menu as this caller hears it: the first "sayFor" whose known values are all there, else "say"
    public string SayTo(IReadOnlyDictionary<string, string> known)
    {
        foreach (var variant in SayFor)
            if (variant.Known.Count > 0 && !string.IsNullOrWhiteSpace(variant.Say)
                && variant.Known.All(k => known.TryGetValue(k, out var value) && !string.IsNullOrWhiteSpace(value)))
                return variant.Say.Trim();
        return Say.Trim();
    }
}

public sealed class FlowMenuSay
{
    // Values a recognising query finds ("know" keys): all of them must be known for this menu to be spoken
    public List<string> Known { get; set; } = [];
    public string Say { get; set; } = "";
}

// What the system does with a typed entry while the caller is not yet verified: runs the verifying query with the keys as the argument and, when it verifies, says "say".
// "say": {name} (known or remembered), {query.column} (the first row a lookup of the call found, e.g. one fetched at the verification), {query.column:one|many}
// (the number with its noun: "1 project", "4 projects"), [ optional parts ]. A wrong entry is worded by the model from the same result.
public sealed class FlowTypedAnswer
{
    public string Query { get; set; } = "";
    public string Argument { get; set; } = "";
    public string Say { get; set; } = "";
    // Set: the answer is taken from the keypad ONLY. A caller who SAYS it hears this line instead (no request to the model), the words are not kept,
    // and the verifying query never runs with a value that was not typed. Empty: it may be said too.
    public string? SaidInstead { get; set; }
}

public sealed class FlowMenuOption
{
    // One key: 0-9 or * (# ends an entry, so it cannot be an option)
    public string Key { get; set; } = "";

    // What the key does, in a few words, for the model ("project details")
    public string Label { get; set; } = "";

    // Switch to this flow (it must exist)
    public string? Flow { get; set; }

    // What the caller is taken to have said, answered by the model (of the new flow, when there is one)
    public string? Ask { get; set; }

    // A line the system says at once (with "flow": then the new flow's first question, if it collects details)
    public string? Say { get; set; }

    // The same line for a caller the number already told us about; {placeholders} are what the call knows (known_first_name ...), [ optional parts ] need all theirs.
    // Without it, "say" is used for everyone.
    public string? SayKnown { get; set; }

    // The value ("know" key) the caller must be known by for "sayKnown": the number is on file in THIS key's database ("known_user_id").
    // Empty: any value the call knows will do (a caller known only to another database would hear this key's sayKnown).
    public string? KnownBy { get; set; }

    // Pass the caller to a person: the NAME of a transfer in the settings (Agent:Transfers), never a number. "say" is what the caller hears first ("Connecting you ..."),
    // then the line rings the person's phone. Nobody to ring (no number, outside hours, no answer): the caller is told and the callback flow takes their details.
    public string? Transfer { get; set; }
}

public sealed class FlowLimits
{
    // Extra regular expressions for sentences that must never be spoken, ADDED to the built-in ones. The built-in
    // ones (no claiming or promising a booking, scheduling, confirmation or reservation) cannot be switched off:
    // this application has no way to book anything.
    public List<string> ForbiddenClaims { get; set; } = [];

    // Said in place of a sentence the guard replaced
    // (empty: the policy's own lines)
    public string PassedOnLine { get; set; } = "";
    public string NeutralLine { get; set; } = "";
}

public sealed class Flow
{
    // The flow's name: also how hand-offs and settings refer to it. Lower case letters, digits, _ and -.
    public string Agent { get; set; } = "";

    // The identity values (known by the number, or remembered by a verification) this flow's MODEL may read, by name: "aiSees": ["known_first_name"].
    // Every other value reaches the model only as "yes" (it is there), never as itself; queries and saves get the real value from the application.
    public List<string> AiSees { get; set; } = [];
    public string Description { get; set; } = "";

    // The name people see for this flow on the dashboard ("Project details"); the file's name (tracking_desk) is only for the system. Null: the name, written out.
    public string? Title { get; set; }

    // Who the agent speaks for, as it says it ("our company"; a name only when the agent may say it)
    public string Organization { get; set; } = "";

    public FlowPersona Persona { get; set; } = new();

    // What the agent may say about the company.
    // The agent says nothing about the company beyond this.
    public string Knowledge { get; set; } = "";

    public FlowCapabilities Capabilities { get; set; } = new();

    // Empty: the agent only answers, takes messages and hands over (no request is collected)
    public List<FlowField> Fields { get; set; } = [];
    public FlowCompletion Completion { get; set; } = new();
    public List<FlowHandoff> Handoffs { get; set; } = [];

    // The keypad menu spoken after the greeting (null: none, and every entry of keys is typed text)
    public FlowMenu? Menu { get; set; }

    // A typed entry (keys) that is the one thing the flow waits for, checked and answered by the system without a request to the model (null: the model handles it)
    public FlowTypedAnswer? TypedAnswer { get; set; }

    // Extra rules of conduct and tone, one sentence each
    public List<string> Rules { get; set; } = [];

    public FlowLimits Limits { get; set; } = new();

    // Things the agent can look up in a database (see FlowQuery). Used in the "structured" reply mode.
    public List<FlowQuery> Queries { get; set; } = [];



    // The few fixed sentences of the application, in this flow's own words (each is optional; the plain default is used otherwise):
    //   passedOn  after a message was left for the team ("I've passed your message to the team, and someone will get back to you.")
    //   thanks    before the next question when the model saved a detail and said nothing ("Thanks.")
    //   checking  said at once when a lookup starts ("Let me check that for you."); "" to say nothing
    //   notFound  what the model is told when a lookup finds nothing (the policy's lookupNotFound allows offering a message; a flow whose callers are verified, where
    //             "no vendor quotes" is an answer, says otherwise: a rule in the prompt did not beat the instruction that came with the result)
    public Dictionary<string, string> Messages { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // true: the call ends once a message for the team was taken and its "passedOn" line said (a flow whose only job is to ask one question and take a message)
    public bool EndAfterMessage { get; set; }

    // false: the flow takes no message for the team (a front desk that only sends the caller on). The model is then not offered the message at all (no field, no
    // tool) and its prompt says what it can help with instead of "offer to take a message". Telling it "never take a message" while the field was there did not hold:
    // asked about the weather, it put "I can help with project details, quotes or a demo" into a message, and the caller heard "I've passed your message to the team".
    public bool TakesMessages { get; set; } = true;

    // The messages a flow may change; the others are the policy's own
    public static readonly IReadOnlyDictionary<string, string> MessageKeys = new Dictionary<string, string>
    {
        ["passedOn"] = "messagePassedOn",
        ["thanks"] = "thanks",
        ["checking"] = "checking",
        ["notFound"] = "lookupNotFound",
    };

    public string Message(string key) =>
        Messages.TryGetValue(key, out var text) ? text : Policy.Policy.Current.Text(MessageKeys[key]);

    public IReadOnlyList<string> RequiredFields => Fields.Where(f => f.Required).Select(f => f.Name).ToList();

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    // Throws JsonException with the reason when the file is not a valid flow
    public static Flow Parse(string json) => Parse(json, null);

    // agentName: the name a flow that sets none is given (Agent:Name)
    public static Flow Parse(string json, string? agentName)
    {
        var flow = JsonSerializer.Deserialize<Flow>(json, Json) ?? throw new JsonException("the file is empty");

        // what a flow that says nothing gets is data too (Agent:Name, else Data/policy.json, "defaults"), never a word of the code
        var policy = Policy.Policy.Current;
        if (string.IsNullOrWhiteSpace(flow.Persona.Name))
            flow.Persona.Name = string.IsNullOrWhiteSpace(agentName) ? policy.Default("persona") : agentName.Trim();
        // "Hi, I'm {persona}": the greetings and the persona's lines say the name, so a new name needs no change to the flow
        var persona = flow.Persona;
        persona.Greeting = WithName(persona.Greeting, persona.Name);
        persona.Goodbye = WithName(persona.Goodbye, persona.Name);
        persona.Fallback = WithName(persona.Fallback, persona.Name);
        persona.GreetingKnown = persona.GreetingKnown.Select(g => WithName(g, persona.Name)!).ToList();
        if (string.IsNullOrWhiteSpace(flow.Completion.Kind))
            flow.Completion.Kind = policy.Default("kind");
        if (string.IsNullOrWhiteSpace(flow.Completion.Label))
            flow.Completion.Label = policy.Default("label");
        return flow;
    }

    private static string? WithName(string? text, string name) => text?.Replace("{persona}", name, StringComparison.OrdinalIgnoreCase);

}

// "{name}" in a line of a flow becomes what the caller said
public static partial class FlowText
{
    [System.Text.RegularExpressions.GeneratedRegex(@"\{([^{}]*)\}")]
    private static partial System.Text.RegularExpressions.Regex Placeholder();

    public static string Fill(string text, IReadOnlyDictionary<string, string> known) =>
        Placeholder().Replace(text, m => known.TryGetValue(m.Groups[1].Value, out var value) ? value : "(not given)");

    // The names of a text's {placeholders}
    public static IEnumerable<string> Names(string text) => Placeholder().Matches(text).Select(m => m.Groups[1].Value);
}
