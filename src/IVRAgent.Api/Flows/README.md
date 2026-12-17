# Flows: what the agent does, per business

One `<name>.flow.json` file per business flow. The C# code is the same for every business; **change a file
and the agent behaves differently, change a business and no code changes**. Files are watched: save one while the
app runs and the *next call* uses it (a call in progress keeps the version it started with).

A file with a mistake is **not** loaded: the last good version stays in use, the log says what is wrong
(`FLOWS <file> cannot be used: ...`), and so does `GET /api/setup/flows`.

## Which flow answers a call

* `Agent:DefaultFlow` in `appsettings.json` answers every call.
* `Agent:NumberFlows` maps one of *our* numbers to a flow: `{ "+15550100000": "tracking_desk" }`, so two numbers can be
  two businesses.
* A flow can hand the caller to another one (`handoffs`), carrying chosen details.

## The file

```jsonc
{
  "agent": "demo_request",                 // the name; must match the file name (demo_request.flow.json)
  "title": "Demo booking",                 // optional: the name people see on the dashboard; leave it out and the file name is written out ("Demo request")
  "description": "what this flow is for",
  "organization": "our company",                               // who the agent speaks for, as it says it
  "persona": {
    "role": "receptionist",                                  // "name" is optional: leave it out and the agent is called Agent:Name (appsettings.json)
    "greeting": "Spoken at once when the call connects",   // optional; {persona} says the agent's name ("Hi, I'm {persona}")
    "goodbye":  "Said to a silent caller / at the time limit", // optional
    "fallback": "Said when a reply failed",                  // optional
    "voice": "aura-2-thalia-en"                              // optional, fixed for the whole call
  },
  "knowledge": "Things this flow may say",                   // text (what the agent may say about the company; it says nothing beyond it); and/or "knowledgeFile"
  "knowledgeFile": "extra.knowledge.md",                     // a text file in this folder
  "capabilities": { "can": [ "..." ], "cannot": [ "..." ] }, // extra statements for the agent
  "fields": [                                                // empty list = answer questions, take messages only
    { "name": "phone", "label": "callback number", "required": true, "kind": "phone",   // text | phone | email
      "describe": "what it is", "hint": "an example of how to ask",
      "prefill": "{callerNumber}" }                             // optional: filled from what the call knows, so the caller is not asked (see below)
  ],
  "completion": {
    "kind": "demo_request",                // written into every saved request
    "label": "demo request",               // what the caller is asked for, as a phrase
    "confirmBefore": true,                 // true: read back + the caller's yes before saving
    "say": "Tell {name} that ...",         // an instruction for the older "tools" reply mode; {field} = what the caller said
    "readBackLead": "Let me read that back.", // spoken by the application before the details are read back (optional)
    "readBackClose": "Is that correct?",      // ... and after them (optional)
    "closing": "Thanks, {name}. Your demo request is in and the team will confirm the time. Goodbye.", // spoken once saved
    "endAfterSave": true                   // hang up after the closing words
  },
  "handoffs": [
    { "to": "tracking_desk", "when": "the caller wants a person (words like ...)", "carry": [ "name" ], "say": "..." }
  ],
  "rules": [ "One sentence of conduct each" ],
  "ruleSets": [                                  // rules that hold only in one state of the call (the prompt's conditions; "!" = must not hold)
    { "when": ["!hasRemembered"], "rules": [ "how to verify the caller" ] },   // before a verifying lookup verified the caller
    { "when": ["hasRemembered"], "rules": [ "how to answer" ] }               // after it: the passcode rules are gone, these appear
  ],
  "takesMessages": false,                        // default true; false: no message for the team is offered (no field, no tool), the prompt says what it can help with instead
  "limits": { "forbiddenClaims": [ "regular expressions ADDED to the built-in ones" ] }
}
```

## Data: queries, saving a row, messages (all data, one common executor)

A flow can say WHAT to read or write in a database; the code that does it is the same for every flow (`Voice/DataAccess`).

```jsonc
  "queries": [                                  // things the agent can LOOK UP while it talks (structured reply mode)
    {
      "name": "my_requests",                    // lower case letters, digits, _
      "describe": "the caller's earlier requests with their status, found by phone number",   // tells the model when to use it
      "connection": "Data",                     // a name in ConnectionStrings (default "Data")
      "sql": "SELECT TOP (5) Reason AS reason, Status AS status FROM dbo.AgentRequest WHERE Phone LIKE @phone AND CompanyId = 'x'",
      "args": [ { "name": "phone", "describe": "digits the caller gives", "like": true } ],   // what the MODEL supplies; like: matched with LIKE
      "maxRows": 5                              // 1 to 50
    }
  ],
  "completion": { ..., "save": {                // also write the saved request as ONE ROW of a table (submissions/ is still written first)
      "connection": "Data", "table": "dbo.AgentRequest",
      "columns": { "CustomerName": "{name}", "Phone": "{phone}", "Kind": "{kind}", "SubmissionId": "{requestId}", "CreatedAt": "{now}", "Source": "web" } } },
  "messages": { "passedOn": "...", "thanks": "Thanks.", "checking": "Let me check that for you.", "notFound": "..." },   // the few fixed sentences, in this flow's words (notFound: what the model is told when a lookup finds nothing)
  "endAfterMessage": true,                      // the call ends once a message for the team was taken and the passedOn line (put the goodbye in it) was said
```

* **Queries** are ONE read-only `SELECT` (checked when the flow loads: no `;`, comments, `INTO`, `EXEC`, `UPDATE` ... and checked again before it runs).
  Each `@name` is a value, bound as a PARAMETER and never put into the text, so what a caller says cannot change the query. It comes from: an
  argument the model supplies (`args`), a detail the flow collects (`@phone`), or the call (`@callerNumber`, `@calledNumber`, `@callSid`).
  A value that is missing is not guessed: the model is told to ask the caller. A name nothing can supply is refused at load time.
* **What happens in a call:** the model sets `lookup`, the caller hears "Let me check that for you" at once, the query runs while the model finishes,
  and the model answers from the rows only. No rows, or a database that fails: it says so and never guesses (and the error text never reaches it).
  A message left in the same answer is ignored: the caller must say yes first.
* **A time the application checks (`"system": "check_slot"`):** a query with `system` has no sql: the application answers it. `check_slot` takes the `day` (YYYY-MM-DD), the `time`
  (HH:MM, 24 hours) and, optionally, `said` (the caller's own words, which must be words the caller said) and answers from the calendar and the opening hours (`Agent:Calendar`): the time is
  accepted, or it says why not (it has passed, or it overlaps a meeting already on the calendar) and gives the nearest free times. Meetings are fixed slots of `SlotMinutes` (30) counted from midnight (9:00 to 9:30, 9:30 to 10:00 ...): a time that is not the start of a slot (9:15) is refused (`off_grid`) and the slots around it are offered. Beyond that the only rules are that the time has not passed and does not overlap a meeting already on the calendar: any day and any hour is accepted. The flow needs one field with `"slot": true`
  that ONLY this query sets (the model cannot save it) and `completion.closingScheduled`: what the caller hears once the meeting is on the calendar (`{when}` = the time, as the calendar says it);
  it is the one phrase allowed to say "scheduled", spoken only after the calendar accepted the event. If the calendar cannot be reached the caller hears the ordinary `closing` (the request is in,
  the team confirms) and the background sync keeps trying; with no calendar the caller's own words are kept as the time. A caller who gives no exact time (a part of the day, "whenever", "as soon as possible", only a day) is never taken at their word and never guessed for: the model calls `check_slot` with the `part` (morning, afternoon, evening, any) and no `time`, the application answers with the nearest free times inside it, and the model offers them ("I have ..., ... or ...: which suits you?") until the caller picks one, which is then checked like any exact time. With the calendar down the caller's words are kept only with an exact time, else a definite one is asked for. The saved row can use `{slot_start_utc}`, `{slot_end_utc}`,
  `{slot_zone}`, `{slot_said}` and `{sync_status}` (`pending` when there is a checked time for the calendar, else `none`).
* **Words for the ears (`"keyterms": "project"`):** a query can name a column of its rows whose values the speech recogniser (Deepgram Flux) is told to listen for, from the
  moment the query has answered (the names in the caller's own data, which it would otherwise hear as common words). The fixed words callers use are
  `Deepgram:Stt:Keyterms` in the local settings. Flux holds at most 100 in all; the log says how many, never which.
* **Save** values are text with `{placeholders}`: a field of the flow, or `{kind} {flow} {requestId} {callSid} {callerNumber} {calledNumber} {now}`.
  A value that is one placeholder with nothing behind it is written as NULL. Table and columns must be plain names. A database that is down loses nothing: the file in `submissions/` is already written and the log says so.
* **Verifying a caller (a company name and a passcode):** a query can `remember` columns of its result: `"remember": { "company_id": "company_id" }`.
  When it finds exactly ONE row those values are kept for the rest of the call (also across a hand-off), and any other query of the flow can use
  `@company_id`; until then such a query is not run and the model is told to verify first. An argument with `"kind": "digits"` (or `phone`, `email`,
  `text`) must be something the caller really said in their last two turns, so the model cannot make a passcode up. A verifying query that misses
  `maxAttempts` times (default 3) is closed for the call, and the model is told never to say which detail was wrong or to hint at a passcode.
  Store passcodes as salted hashes (`dbo.CallerAccess`, `Data/sql/08-caller-access.sql`) and compare in the query: `a.PassHash = HASHBYTES('SHA2_256', CONCAT(CONVERT(varchar(36), a.Salt), @passcode))`.
  Put totals in the query (`GROUP BY ROLLUP(...)`) so the model reads a number instead of adding up.
  Two verifying queries (say, one for a caller who is on file and one for a new caller) can share one set of tries with the same `"attemptGroup": "verify"`.
* **Recognising a caller by the number that called:** a query with `"know": { "known_company_id": "company_id" }` runs ONCE, when the call starts, on the call's own values A LATER recognising query of the same flow may use a value an earlier one found (`@known_user_id`: the first finds a user from the number, the second reads that user's name from another `connection`); if the first finds nothing the second is not run.
  (`@callerNumber`, `@calledNumber`, `@callSid`): no question to the caller, no model. When it finds exactly ONE row, each column is *known* for the rest of the call
  under that name, and other queries can use `@known_company_id`. Known is NOT verified: the prompt says the number is on file and that the caller is still unverified, a query
  that needs `@company_id` still waits for a verifying query to succeed, and a known name must not look like a remembered one (the check refuses it). The query is never
  offered to the model as a lookup. No row, several rows, a call without a number (a web phone call) or a database that is down: the caller is simply unknown, and the
  flow's rules say what to ask then. The shipped flows read the numbers from the application's own list of callers, `dbo.CallerAccess` of the Call Agent database (`Data/sql/08-caller-access.sql` and `15-caller-access-realm.sql`): each number, its realm and the user it belongs to in that realm's database.
* **Wording is not here:** the sentences the application itself speaks, the prompt's text and the guard's forbidden claims are in `Data/policy.json`. A flow can override a few (`persona.greeting`, `completion.closing`, `messages`, `limits`) and only ADD forbidden claims.
* `{callerNumber}` is the number that called (a web phone call has none, unless `Twilio:WebPhoneCallerNumber` stands in for it while you try the app). **Privacy:** a query that looks up by a number the caller SAYS lets anyone ask about any number; use it for low-stakes status only until callers are verified.

## Query templates the AI only fills (`replyMode: "lean"`)

`tracking_desk` uses it. **The rule:** the AI never writes or assembles a query, and no copy of a caller's data is made. Each query of the flow is a template we wrote; the AI names
one (each is a tool) and gives values; the application checks every value, binds it as a SQL parameter, runs the template live and works out the arithmetic of the answer.

* **`"lean"`**: `prompt` (parts with `"when"`: `known`, `verified`, `locked`, `!` = must not hold; placeholders `{persona}`, `{organization}`, `{today}`, a known or remembered value,
  `{rows:query}` and `{count:query}` = the rows of a query in the verification's `onVerified`), `verified` (what the model is told with a verification that succeeded; the result also
  carries `overview_line`, the typedAnswer line), `maxRounds` (default 4; the last round has no tools, so it must answer), `maxMessages` (default 400: the whole call, with its lookups and
  their results). A lean flow has no fields, no `rules` and no `followUp`: its prompt is all the model reads.
* **The kinds of value an argument takes** (a slot), beside `like` and `kind`: `"choices": [...]` (one of these), `"min"` / `"max"` (a whole number), `"words": 12` (up to that many words, each its
  own parameter `@name_1` ... `@name_12`, without its plural ending, escaped for LIKE), `"since": true` (7 days, 30 days, 90 days, this month, this year: the application works out the date). A value outside its slot is
  refused and nothing runs. An argument with a `default` is optional. A value the query does not name is dropped. `@user_id`, `@known_...` never come from the AI.
* **What the application adds to a result:** `total_rows` (the `total` column: how many in all), `ratios` (`{ "pct_started": { "part": "started", "of": "equipment", "percent": true } }`),
  `compare` (two arguments and the column that names a row: the difference of every figure), `named` (`{ "project": "project_names" }`: a value in none of those names is not theirs; the
  result says so and gives the names they have), dates and months in words. Nothing is summed over the rows shown: totals are the template's own SQL.
* `looked_for` is in every result (what the rows are about: the values given, or "all of theirs"). `"show": 3`: a list gives the model at most that many rows, different ones, as examples. With `"showNext": true` the rows are paged by their different names (first column): the model gets `show` of them, and when its last question offered the others and the caller agrees ("yes", "next", "tell me the others"), the application gives the next ones with no new lookup and no model choice (wording: policy templateNext*); `maxRows` may then be up to 5000. `"split": "query"`: how
  all its matches are split (a query with `"offer": false`, run with the same values), so the examples are not taken for the whole. `compare.sum`: the columns
  that may be added up (two projects `together`). `lean.messagesWhen`: when a message for the team may be taken (`["!verified"]`).
* **The caller's word and the data's name** (`NameMatch`): an argument with `"names": "equipment_categories"` takes the caller's own word; the application finds the name(s) of that list query it stands for
  (the same, its short form, `alsoCalled` of the list, a part, the closest in spelling) and the SQL gets `"|A|B|"`: `CHARINDEX('|' + col + '|', @name) > 0`. Not clear: nothing runs and the caller is asked. On a `words` argument,
  `"kinds"` is a list too: words that are a kind become that argument, or `@<name>_kinds`. Query settings: `also` (other rows that only hold the word), `nearest` (a list whose closest names are offered when words find
  nothing), `whole` (columns of all the rows together, given once), `keytermsShort` (short forms for the ears). Words that say nothing of the kind ("units") are `genericWords` in policy.json.
* `"offer": false`: not a tool (a list only the prompt and `named` use).
* Kept from the other mode: a typed passcode is answered by the system with the `typedAnswer` line, "let me check that", the claim guard, the figure check, a message for the team ends the
  call with the flow's line (`endAfterMessage`), a call is never ended without a goodbye. All of it is checked when the file loads.
* **Tests:** `Key1TemplateTests` (the rule, the slots, the call), `Key1TemplateDatabaseTests` (every template against raw rows counted apart, the speed, nothing of another company),
  `Key1QuestionBankTests` (the questions on the real model, twice, before and after a change).

## The one rule that cannot be configured away

The **model** can never book, schedule, confirm or reserve anything. It takes a *request*, saves it under `submissions/`, and a person follows up. The only exception is the
application itself: once the calendar (`Agent:Calendar`) has accepted a checked time, the flow's `completion.closingScheduled` line says so (that line is trusted, the model's words never are). So:

* every fixed phrase in a flow (`greeting`, `goodbye`, `fallback`, `completion.say`, hand-off `say`, the limits' lines)
  is checked when the file loads, and a file that claims or promises a booking is **refused**
  ("I've booked...", "I'll book...", "you're all set", "your demo is confirmed", ...);
* everything GPT writes goes through the same check before it is spoken (`ClaimGuard`);
* the prompt always says what the agent cannot do.

The check catches phrases that **claim or promise** a booking. It cannot judge every phrase that merely *suggests* the
agent can look at a calendar ("let's find a time for you" was in the original `meeting_scheduler` greeting and is a
good example), so read the wording of a new flow with that in mind. What GPT writes is always checked on top.

`limits.forbiddenClaims` can only *add* patterns. When the application one day has a real booking tool, that is a code
change, and the first place that may say "booked" is that tool's result.

## What a saved detail must be

A detail is saved only if the caller said it in their last two turns (checked in code, `Grounding`): a phone number's digits
must be in what they said, an email must be the address they spelled, and a text detail must reuse most of their meaningful
words, with every number in it one they said ("Tuesday 9 AM" is refused when they said "Tuesday morning"). A value that
ends with "?" is never saved. So write field `describe` and `hint` texts that ask for what the caller says ("the day and
time they would like"), not for something the agent has to work out. Hand-offs are for the start of the call: once a
request has been saved the call cannot move to another flow.

## Keypad menu and greeting a known caller

* **A keypad menu** (`"menu"`): spoken right after the greeting, in the same first reply, so a caller can press a key instead of speaking:
  `"menu": { "say": "Press 1 for ... Press 0 to hear this again.", "repeatKey": "0", "notOnMenu": "...", "options": [ { "key": "1", "label": "project details", "flow": "tracking_desk", "ask": "I'd like my project details." }, { "key": "2", "label": "book a demo", "flow": "demo_request", "say": "Sure, let's set up a demo request." } ] }`.
  **Details the call already knows (`prefill`):** a field may say `"prefill": "{known_first_name}"`, `"{known_company_name}"` (anything a query of the flow finds with `know`) or
  `"{callerNumber}"` / `"{calledNumber}"`. When every placeholder has a value (after the recognising query ran, or when a menu key switches to this flow) the field is saved like a
  detail the caller gave, so the agent does not ask for it and reads it back with the rest before the request is saved: the caller can correct it. A value that fails the
  field's checks (a number too short) is simply asked. It is the owner of the number on file, not proof of who is calling: use it for details the caller would confirm anyway.
  A flow that can be the first of a call (the callback flow) needs its own recognising query. Shipped: `demo_request` and `callback_request` (the flow of `Agent:CallbackFlow`,
  which takes the caller's details when nobody could take the call passed on by key 3).
  **Passing the call to a person:** an option with `"transfer": "marketing"` (a NAME from `Agent:Transfers` in the local settings file, never a phone number) and a `"say"` line
  ("Connecting you ..."): the line is said, the audio stream is closed and Twilio rings the number of that transfer (`Number`, `Label`, `RingSeconds`, `CallerId`, and optional
  `OpenFrom`/`OpenTo`/`OpenDays`/`TimeZone`); the caller hears ringing until the person answers, and the person talks to the caller without the agent. No valid number,
  outside the hours, or nobody answers (no-answer, busy, failed): the caller hears the policy line `transferNobody` and the flow named in `Agent:CallbackFlow` takes their details.
  The call's TwiML asks Twilio what to do after the stream (`/twiml/after-stream`) only when some transfer has a valid number. The call history row of such a call is written when the
  ring's result arrives (`EndedBy` = transferred, `TransferTarget` is the label, never the number).
  Only a LONE key counts as a menu key (it acts after `Agent:KeypadMenuPauseMs`, 700 ms, with no other key); several keys, or keys ended with `#`, are typed text
  (a passcode): the model gets `[keypad] 1234` and the digits are never logged. An option can switch to another `flow` (it must exist) and then either have the caller
  taken to have said something (`ask`: the model answers as the NEW flow, so that flow's rules decide what is asked next, for example the passcode only for a number
  on file) or have the system say a line (`say`, followed by the new flow's first question when it collects details, with no model call). Without `flow`: `ask` or `say` alone.
  **`sayKnown`** is the same line for a caller the number is on file for: `[optional parts]` and `{known_first_name}`-style placeholders (any `know` key of a query) filled from what the call knows;
  `say` is for everyone else. Key 1 of the shipped flow uses both, so the passcode question costs no model request.
  **A choice that is SAID** instead of pressed (the model hands off to a flow a menu option leads to) gets that option's own line, as the whole reply with no second
  request, when the new flow has a `typedAnswer` not yet passed and no required detail still missing; the hand-off's `say` is then not used. Otherwise the hand-off goes on as usual.
  **`typedAnswer`** (a flow-level setting): `{ "query": "verify_passcode", "argument": "passcode", "say": "..." }`. Keys typed alone (digits only) while the caller is not yet verified run that verifying query
  with the keys as the argument, in the system, and when it verifies the caller hears `say` at once (no request to the model, first audio about 0.4 s after the last key). `say` may use `{name}`
  (known or remembered), `{query.column}` (first row of a lookup fetched with `onVerified`), `{query.column:one|many}` (the number with its noun: "1 project", "4 projects") and `[optional parts]`.
  A wrong entry costs a try as usual and the model words the answer, in one request, from the result it is handed; a line that cannot be filled, a locked check, an unknown number or an
  already verified caller leave the entry to the model. Checked at load time. **`saidInstead`** (optional): the answer is taken from the keypad only. A caller who says it (as many digits as `Agent:PasscodeLength`, fewer than 10) hears this line with no model request, the words are replaced before the model, the log and the transcript see them, and the verifying query refuses a value that was not typed. The audio recording still holds what was said. Without it a spoken answer goes through the model.
  A key stops the agent when it is speaking (`Agent:KeypadInterrupts`). What is kept across a switch: the call's lookups (a recognised number, a verified company).
  `GET /api/setup/flows` shows each flow's menu. The shipped `front_desk` flow (the default) is only a menu and two hand-offs: key 1 / "my project details" goes to
  `tracking_desk`, key 2 / "I want a demo" to `demo_request` (a demo REQUEST: the team confirms the time; saved as a row of `dbo.Meeting`, kind `demo`; the call-back flow saves kind `bd_callback`).
* **Greeting a caller the call recognised** (`persona.greetingKnown`): a list of greetings, best first, that can use the values a recognising query found (`"know"`):
  `"greetingKnown": [ "Hi {known_first_name} from {known_company_name}, I'm Nova.", "Hi, thanks for calling, {known_company_name}. I'm Nova." ]`. The first one whose values are ALL
  known is spoken, so a company's main number (no first name) skips the first; a number that is not on file, a call with no number, a slow lookup (`Agent:RecognitionWaitMs`,
  1500) or a database that is down gets the plain `greeting`. The lookup starts with the call, so the flow the call STARTS in needs the query (`front_desk` has it); what it finds
  stays known in every flow the caller is sent to. Checked at load: only values a query of the flow finds, and the claim guard. The log says `greeting for a known caller`, never the
  name or the company. It is spoken before the caller says who they are: use only what you are willing to say to whoever holds that phone.

