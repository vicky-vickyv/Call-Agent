

namespace IVRAgent.Application.Options;

// The one reply mode of the settings (Agent:ReplyMode). The older "tools" mode was removed on 9 Dec 2026; a flow may still choose "lean" (Flow.ReplyMode).
public static class ReplyModes
{
    public const string Structured = "structured";
}


// Bound from appsettings.json. The API keys are NOT set here: they come from user-secrets
// (Deepgram:ApiKey, OpenAI:ApiKey), which bind into the same sections.

public sealed class DeepgramOptions
{
    public const string Section = "Deepgram";

    public string? ApiKey { get; set; }
    public FluxSttOptions Stt { get; set; } = new();
    public AuraTtsOptions Tts { get; set; } = new();
}

// Deepgram Flux streaming speech to text (wss /v2/listen)
public sealed class FluxSttOptions
{
    public string Url   { get; set; } = "wss://api.deepgram.com/v2/listen";
    public string Model { get; set; } = "flux-general-en";

    // How sure Flux must be that the turn is over (Deepgram: 0.5-1.0, default 0.7; higher waits longer)
    public double EotThreshold { get; set; } = 0.7;

    // Flux says EagerEndOfTurn when the caller has PROBABLY finished, before it is sure (Deepgram: 0.3-0.9, never above
    // EotThreshold). The call then asks GPT at once and uses the answer if the turn really ended with the same words, which
    // takes GPT's thinking time (about a second) out of the caller's wait. Costs extra GPT requests for turns that go on.
    // 0 turns it off.
    public double EagerEotThreshold { get; set; } = 0.5;

    // Flux ends the turn after this much silence regardless (Deepgram: 500-60000, default 5000)
    public int EotTimeoutMs { get; set; } = 5000;

    // Audio goes to Flux in pieces this long (Deepgram: "80 ms strongly recommended")
    public int ChunkMs { get; set; } = 80;

    // Send at the speed a caller speaks, as a phone line does. Off only in unit tests.
    public bool PaceRealTime { get; set; } = true;

    // Silence sent after the speech, like a caller pausing, so Flux can end the turn by itself
    public int TrailingSilenceMs { get; set; } = 1500;

    public int ConnectTimeoutMs { get; set; } = 8000;

    // Longest wait for Flux's last events after all audio was sent
    public int FinalTimeoutMs { get; set; } = 10000;

    // Longest clip the test endpoint accepts (it is streamed in real time)
    public int MaxSeconds { get; set; } = 30;

    // On calls: Twilio frames (20 ms each) held while Flux is slow, 500 = 10 s; beyond that the oldest are dropped
    public int AudioBufferFrames { get; set; } = 500;

    // Words and phrases Flux is nudged towards (Deepgram key terms), sent when the call connects: the words callers use that it mishears. The names a call's own data
    // holds (a flow query's "keyterms") are added once the caller is verified. At most 100 in all.
    public List<string> Keyterms { get; set; } = [];
}

// Deepgram Aura text to speech: REST /v1/speak for the test endpoints, the streaming socket for calls
public sealed class AuraTtsOptions
{
    public string Model { get; set; } = "aura-2-thalia-en";

    // Old flows name OpenAI voices ("alloy"); they are mapped to the nearest Aura-2 voice. A flow can also name an
    // Aura model directly ("aura-2-thalia-en").
    public Dictionary<string, string> Voices { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["alloy"]   = "aura-2-thalia-en",
        ["echo"]    = "aura-2-apollo-en",
        ["fable"]   = "aura-2-draco-en",
        ["onyx"]    = "aura-2-orion-en",
        ["nova"]    = "aura-2-luna-en",
        ["shimmer"] = "aura-2-asteria-en",
    };

    // The Aura model for a flow's voice: an Aura model name as it is, an OpenAI name mapped, nothing or anything else
    // the default (usedDefault says the name was not understood)
    public string ResolveVoice(string? voice, out bool usedDefault)
    {
        usedDefault = false;
        if (string.IsNullOrWhiteSpace(voice))
            return Model;

        var name = voice.Trim();
        if (name.StartsWith("aura", StringComparison.OrdinalIgnoreCase))
            return name.ToLowerInvariant();
        if (Voices.TryGetValue(name, out var mapped))
            return mapped;

        usedDefault = true;
        return Model;
    }

    // Deepgram rejects more than 2000 characters in one request
    public int MaxChars { get; set; } = 2000;

    // ── the streaming socket used on calls (wss /v1/speak) ───────────────────
    // Deepgram's limits per connection: 20 Flush messages and 2400 characters per minute, and the voice and
    // audio format are fixed when it opens. One connection serves a whole call, so it is opened before the
    // greeting (cold 1.0-1.6 s, warm 0.3 s to first audio, measured in the earlier project).
    public string StreamUrl { get; set; } = "wss://api.deepgram.com/v1/speak";
    public int ConnectTimeoutMs { get; set; } = 8000;

    // Longest wait for the next audio frame once text has been flushed (audio is already being made)
    public int FrameTimeoutMs { get; set; } = 10000;

    // Longest wait for the next sentence from GPT while nothing is outstanding at Deepgram
    public int WaitForTextMs { get; set; } = 30000;

    // Flush after the first sentence so it starts playing while GPT is still writing the rest, then flush the
    // rest at the end: two flushes per reply, well inside the limit of 20 a minute
    public bool FlushAfterFirstSentence { get; set; } = true;

    // A little under Deepgram's limits: a connection near its budget is replaced between replies instead of
    // stalling a reply on the limit
    public int FlushesPerMinute { get; set; } = 18;

    // Counts are given to the voice as words (SpokenFigures): it reads 2525 as "twenty five twenty five" and 911 as "nine one one"
    public bool FiguresAsWords { get; set; }

    // Words whose number is a name and stays as it is ("quote 2977")
    public List<string> NumberNames { get; set; } = [];

    public int CharsPerMinute { get; set; } = 2200;
}

// Agent:BargeIn: when the caller's speech stops the agent while it speaks. Off: speech is ignored while the agent speaks (a key still stops it).
public sealed class BargeInOptions
{
    public bool Enabled { get; set; } = true;

    // The agent's audio must have been going out this long before speech can cut it: the first moment of a reply is where a line's echo and the
    // tail of the caller's own last words land
    public int ArmDelayMs { get; set; } = 800;

    // The words must be at least this sure (Flux's mean word confidence); noise comes through as a word or two at a low confidence
    public double MinConfidence { get; set; } = 0.6;

    // Fewer words than this cut the agent only when every one of them is in InterruptWords ("stop", "wait"): a lone stray word does not
    public int MinWords { get; set; } = 2;

    // The words that cut the agent on their own (the settings' list; empty: a single word never cuts). Backchannels such as "yeah" or "okay"
    // belong NOT in it: a caller saying them while they listen is not asking the agent to stop.
    public List<string> InterruptWords { get; set; } = [];

    // Sounds that are not words of a sentence ("um", "uh", "hmm"): left out before the words are counted, so "um, uh" is no barge-in
    public List<string> FillerWords { get; set; } = [];

    // What a caller says to show they are listening ("okay", "yeah", "uh huh", "got it", "thank you"): words that are ALL from this list never
    // cut the agent, however many there are. One other word with them ("okay but wait") and the words are judged as usual.
    public List<string> Backchannels { get; set; } = [];

    // A run of at least this many words that the agent itself is saying is its own voice coming back down the line, not the caller
    public int EchoMinWords { get; set; } = 3;

    // Words the caller says while the agent speaks that do not stop it are kept, not dropped: they are added to the caller's next turn, or answered once the agent has
    // finished when the caller says nothing more. Seen live on 26 Nov: the caller said "John" while the agent was still asking, the words were dropped, and the agent asked
    // for the name again. Its own voice coming back, fillers and "yeah"/"okay" are never kept.
    public bool KeepWordsSaidOver { get; set; }

    // How fast the voice speaks, in characters a second (measured on 284 replies of the local calls: 16.2): when a reply is cut, only the part
    // the caller can have heard by then is kept in the conversation, so the model never believes it said what the caller never heard. 0: all of it.
    public double CharsPerSecond { get; set; } = 16;

    // The greeting can be cut too. Off by default: it carries the line that says the call is recorded, which every caller must hear.
    public bool DuringGreeting { get; set; }
}

// Recording of calls (appsettings "Agent:Recording"): one stereo WAV per call, caller on the left and agent on the right
public sealed class RecordingOptions
{
    public bool Enabled { get; set; } = true;

    // Relative to the project folder; never under wwwroot (recordings are served only by /api/calls/{id}/recording)
    public string Folder { get; set; } = "recordings";

    // Said before the greeting when a call is being recorded; empty says nothing. Many places require telling people.
    public string? ConsentLine { get; set; }

    // Recordings older than this are deleted (at start-up and when a recording starts); 0 keeps them for ever
    public int RetentionDays { get; set; } = 30;

    // Twilio also records the WHOLE call, from the answer to the hang-up, on two channels (the caller; and whoever the caller hears: the agent, or the person a call is
    // passed to). It is the only recording with the part of a call that was passed to a person. Only when Enabled is on too; off: only our own recording, as before.
    public bool WholeCall { get; set; }

    // Off (the default): our own recording of a call is deleted once Twilio's recording of the whole call is kept AND placed on the call's timeline, when the call's after-call
    // work is finished (the second transcript and the review read ours first). The two hold the same audio when nothing was passed to a person: half the disk. On: both are kept.
    public bool KeepOwnWhenWhole { get; set; }
}

// How the agent behaves on a call (appsettings "Agent")
public sealed class AgentOptions
{
    public const string Section = "Agent";

    public RecordingOptions Recording { get; set; } = new();

    public CalendarOptions Calendar { get; set; } = new();

    public LeadsOptions Leads { get; set; } = new();

    // What the agent is called on every call ("Nova"): the name of each flow that sets no persona.name, and what {persona} in a flow's lines becomes. Changing it reloads the
    // flows, so the next call uses it. Empty: the policy's default name (Data/policy.json, "defaults")
    public string Name { get; set; } = "";

    // Spoken as soon as the call connects, without asking GPT
    public string? Greeting { get; set; }

    // Said before hanging up on an idle caller or at the time limit
    public string? Goodbye { get; set; }

    // Said when GPT or the voice failed for one reply
    public string? FallbackText { get; set; }

    // Who the agent is, what it knows and what it collects lives in FLOWS: one JSON file per business flow in this
    // folder (relative to the project folder), loaded and checked by FlowStore and edited without a restart
    public string FlowsFolder { get; set; } = "Flows";



    // The flow a call gets when nothing says otherwise
    public string DefaultFlow { get; set; } = "default";

    // Which flow answers which of our numbers: { "+15550100000": "tracking_desk" }. A number not listed gets DefaultFlow.
    public Dictionary<string, string> NumberFlows { get; set; } = new();

    // The flow named for a called number in NumberFlows, or null (the default flow answers). Numbers are compared as
    // their digits, so "+1 555 010 0000" and "+15550100000" are the same number.
    public string? FlowForNumber(string? calledNumber)
    {
        var wanted = Digits(calledNumber);
        if (wanted.Length == 0)
            return null;
        foreach (var (number, flow) in NumberFlows)
            if (Digits(number) == wanted && !string.IsNullOrWhiteSpace(flow))
                return flow.Trim();
        return null;
    }

    private static string Digits(string? number) => new((number ?? "").Where(char.IsAsciiDigit).ToArray());

    // Where a menu option with "transfer": "<name>" can pass the caller to a person (see Transfers.cs). The numbers belong in appsettings.{Environment}.json (or env vars) only.
    public Dictionary<string, TransferOptions> Transfers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // The flow that takes the caller's details when nobody can be rung, or nobody answers (appsettings.json names it). Empty: the caller is told and hears the menu again.
    public string CallbackFlow { get; set; } = "";

    // The flow that takes the call back when the person it was passed to has talked to the caller and hung up: it asks whether that call gave them what they wanted. Empty: the call just ends.
    public string AfterTransferFlow { get; set; } = "";

    // Where a message taken on a call (take_message) is also written as one row, besides its file in submissions/.
    // Null or no table: the file only.
    public FlowSaveOptions? MessageSave { get; set; }

    // How long a call's history row waits for the result of a transfer (the person may talk to the caller for a long time)
    public int TransferWaitMs { get; set; } = 3_600_000;

    // The transfer a menu option names, or null
    public TransferOptions? TransferFor(string? name) =>
        string.IsNullOrWhiteSpace(name) ? null : Transfers.FirstOrDefault(t => t.Key.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase)).Value;

    // Whether any transfer can ring a phone: only then does the call's TwiML ask Twilio what to do after the audio stream
    public bool AnyTransferReady => Transfers.Values.Any(t => t.Ready);

    // "Let me check that for you" before a lookup: said once in a call (true), or before every lookup (false)
    public bool CheckingOncePerCall { get; set; } = true;

    // The main menu, when the caller speaks instead of pressing a key, is answered by the new engine (Voice/Engine/FrontDesk.cs). false: as before.
    public bool NewMenu { get; set; }

    // Key 2, booking a demo, on phone calls is answered by the new engine (Voice/Engine/Key2) instead of the flow file's prompt. false: as before.
    // (Keys 1 and 4 are always answered by the new engine.)
    public bool NewKey2 { get; set; }

    // The same for Key 3 after the transfer: taking a call back request, and asking how the call with the team went (Voice/Engine/Key3)
    public bool NewKey3 { get; set; }


    // The lines said before a lookup ("checking" in the policy or a flow's messages, several apart by "|") in a shuffled order, never the same one twice in a row
    // (false: in the order they are written)
    public bool ShuffleChecking { get; set; }

    // Said only when the caller has already waited this long for the reply: a quick answer needs none (0: always)
    public int CheckingAfterMs { get; set; }

    // After a reply with such a line, this many replies with a lookup go without one (0: none has to)
    public int CheckingRest { get; set; }

    // Quiet sent before a reply's first word when the voice starts at once (the quiet it already begins with is counted): a line waking up from silence loses the first moment. 0: none
    public int LeadInMs { get; set; }

    // The greeting waits at most this long, from the start of the call, for the caller's own audio to arrive: until then their side of the line is not open and the first words are lost. 0: never
    public int GreetingWaitMs { get; set; }

    // How many times one call may be handed from one flow to another
    public int MaxHandoffs { get; set; } = 3;

    // Where requests and messages taken on calls are saved (one JSON file each), relative to the project folder
    public string SubmissionsFolder { get; set; } = "submissions";

    // Only "structured" exists (StructuredReply.cs); kept so existing settings still load. The data desks choose "lean" in their flow file.
    public string ReplyMode { get; set; } = ReplyModes.Structured;

    // Where each call's record (transcript, checkpoints, collected data, timings) is kept as <CallSid>.json,
    // relative to the project folder, and how many of the newest are read back into memory at start-up
    // ("call-records", not "calls": on Windows that would be the source folder Calls/)
    public string CallsFolder { get; set; } = "call-records";
    public int MaxCallsInMemory { get; set; } = 200;
    // Optional retention for call-record JSON (contains transcripts and collected details). Zero keeps the existing indefinite retention.
    public int CallRecordRetentionDays { get; set; } = 0;
    // The record file is written by a background writer, not on the call's own loop: a call never waits for the disk (false: written at once, as before)
    public bool SaveRecordsInBackground { get; set; } = true;

    // How long stored data is kept (Agent:Retention): the rules are data; recordings and call-record files have their own settings above
    public RetentionOptions Retention { get; set; } = new();

    // How many times in one reply GPT may call tools and be given their results before it must answer
    public int MaxToolRounds { get; set; } = 4;

    // Messages (caller and agent) kept as context for GPT; older ones are dropped
    public int MaxHistoryMessages { get; set; } = 12;


    // A folder for the turn trace (Brain/TurnTrace.cs): one JSON line per caller turn with what the model was given and gave back, every lookup
    // with its values and rows, and the state before and after. Empty: no trace. It holds the caller's data: only a folder the team controls.
    public string TraceFolder { get; set; } = "";

    // A turn whose words Flux is less sure about than this is ignored (the log says so)
    public double MinConfidence { get; set; } = 0.45;

    // Short sentences are held back and joined with the next, so the voice does not speak "Sure." alone
    public int SentenceMinChars { get; set; } = 12;

    // After the agent's audio should have finished, speech is still ignored for this long: its own echo
    public int EchoTailMs { get; set; } = 400;

    // The greeting waits for the lookup that recognises the caller by their number (it takes about 20 ms) for at most this long, then goes without it
    public int RecognitionWaitMs { get; set; } = 1500;

    // A recognising lookup that fails or takes longer than RecognitionTryMs is tried again, RecognitionTries times in all
    public int RecognitionTries { get; set; } = 3;
    public int RecognitionTryMs { get; set; } = 1000;

    // A reply (and a menu key pressed early) waits for the lookup that recognises the caller for at most this long (a caller who speaks before it is done)
    public int ReplyRecognitionWaitMs { get; set; } = 3000;

    // The client databases the caller's number is checked in when the call starts: the "realm" of a flow's recognising queries ("Projects", "Sales").
    // A realm not listed is not checked, so its callers are not known (its keys are not offered). Empty: every realm is checked.
    public List<string> RecognizeNumberFrom { get; set; } = [];

    // The passcode every caller verifies with for now, one for all the client databases: a verifying query compares with @sharedPasscode.
    // Set per environment (appsettings.<Environment>.json). Empty: nobody can verify with it.
    public string Passcode { get; set; } = "";

    // How many digits a typed passcode has: an entry of another length is not checked and costs no try (a stray key, a slow typist cut by the pause)
    public int PasscodeLength { get; set; } = 6;

    // When the call ends, the session waits this long for Twilio's close frame to arrive before it closes the connection
    public int CloseWaitMs { get; set; } = 1500;

    // How long the application waits for each service it calls over the web, before it gives up on one request
    public TimeoutsOptions Timeouts { get; set; } = new();

    // Keys pressed on the phone keypad make an ENTRY ("1234#"): it ends at the #, or when no key has come for this long
    public int KeypadPauseMs { get; set; } = 2500;

    // A flow with a keypad menu: a LONE key waits only this long for another one before it counts as a menu key (a passcode being typed
    // has its keys closer together than this; a typed entry of several keys, or one ended with #, is never a menu key)
    public int KeypadMenuPauseMs { get; set; } = 700;

    // A finished entry stops the agent when it is speaking and is answered at once: a key is never an echo of the agent's own voice, unlike
    // speech, which is ignored while the agent speaks. false: the entry is ignored while the agent speaks.
    public bool KeypadInterrupts { get; set; } = true;

    // When the caller's speech stops the agent while it speaks (Voice/Session/BargeIn.cs)
    public BargeInOptions BargeIn { get; set; } = new();

    // A caller who says nothing for this long is asked whether they are still there, twice; after the same quiet a third time the call ends. 0: not asked.
    public int StillThereMs { get; set; } = 10000;
    public string StillThereLine { get; set; } = "Are you still there?";
    public string StillThereAgainLine { get; set; } = "Sorry, I didn't hear anything. Are you still there?";
    public string SilentGoodbyeLine { get; set; } = "I still can't hear you, so I'll end the call now. Please call again any time. Goodbye.";

    // Hang up (after a goodbye) when the caller has said nothing for this long, and at this total length
    public int IdleHangupMs { get; set; } = 60000;
    public int MaxCallMs { get; set; } = 600000;

    // Calls running at once; more are refused (503) before they cost anything
    public int MaxConcurrentCalls { get; set; } = 5;

    // Replies in a row that may fail before the call is ended
    public int MaxReplyFailures { get; set; } = 2;

    // One row per finished call in a table (Data/sql/05-call-history.sql), for a listing and a dashboard
    public CallHistoryOptions CallHistory { get; set; } = new();

    // The work done for a call after it has ended (Data/sql/11-post-call-jobs.sql): jobs in the database and a worker that runs them
    public PostCallOptions PostCall { get; set; } = new();

    // After a service says its credit is used up, new calls are answered with a polite decline and a hang-up for this long; the first call after it
    // tries the service again (and the flag is cleared by the first reply that works)
    public int OutOfCreditHoldMs { get; set; } = 60000;

    // Audio goes to Twilio in pieces this long (200 ms of mu-law 8 kHz)
    public int OutChunkMs { get; set; } = 200;
}

// The calendar the meetings are put on (Agent:Calendar, in appsettings.{Environment}.json or env vars: the ids, the key file and the table names are host-specific, not shared defaults).
// Off until Enabled is true and the calendar, the key file and the tables are set.
public sealed class TimeoutsOptions
{
    public int SpeechSeconds { get; set; } = 30;          // Deepgram text to speech
    public int ChatSeconds { get; set; } = 30;            // OpenAI, for the conversation
    public int CalendarSeconds { get; set; } = 30;        // the calendar's web client; CalendarOptions.TimeoutSeconds is the wait for one answer inside it
    public int TwilioCheckSeconds { get; set; } = 10;     // reading the account and the number's webhooks
    public int DashboardChatSeconds { get; set; } = 4;    // the dashboard's own check of the chat service
}

// The dashboard's follow-up board (Agent:Leads, in appsettings.{Environment}.json): the call a person marked as new, contacted or done, one row per call
// (Sql/17-lead-followup.sql). LeadTable and RequestTable are the customer and the request (Sql/19-leads.sql). Each table's name is data, never a name
// in the code; none: that part is not available. LeadFollowUp stays until the new tables have been checked.
public sealed class LeadsOptions
{
    public string Connection { get; set; } = "Data";   // a name in ConnectionStrings
    public string Table { get; set; } = "";
    public string LeadTable { get; set; } = "";
    public string RequestTable { get; set; } = "";
}

public sealed class CalendarOptions
{
    public bool Enabled { get; set; }

    // The calendar's id (Google Calendar: Settings and sharing > Integrate calendar). It is shared with the service account of the key file, with the right to make changes.
    public string CalendarId { get; set; } = "";

    // The service account's key file: a path outside shared defaults (host-specific). Never printed, never logged.
    public string KeyFile { get; set; } = "";

    // The zone an event shows its time in (an IANA name)
    public string TimeZone { get; set; } = "UTC";

    // Where the meetings are (Data/sql/09-meetings.sql): a connection name, the table of meetings and the table of what happened to each
    public string Connection { get; set; } = "Data";
    public string Table { get; set; } = "";
    public string EventTable { get; set; } = "";

    // A meeting whose time was agreed but that is not on the calendar yet is tried again every SyncEverySeconds, up to MaxSyncAttempts times
    public int SyncEverySeconds { get; set; } = 60;
    public int MaxSyncAttempts { get; set; } = 5;

    // Longest wait for the calendar's answer
    public int TimeoutSeconds { get; set; } = 10;

    // A caller waits at most this long for the meeting to be put on the calendar; after it the request is kept as pending and the background sync goes on
    public int BookWithinSeconds { get; set; } = 5;

    // After a round of the background sync that failed unexpectedly, it waits this long before the next one
    public int RetryAfterErrorSeconds { get; set; } = 30;

    // The only rules for a meeting's time are that it is not in the past and does not overlap another meeting on the calendar: any day and any hour is accepted. SlotMinutes is the
    // length of a meeting. When free times are OFFERED (a refused time, or a caller who gave no exact time) they are on the grid of that length, every day of the week, from OfferFrom to
    // OfferTo (in TimeZone), looked for up to OfferDaysAhead days ahead.
    public int SlotMinutes { get; set; } = 30;
    public string OfferFrom { get; set; } = "09:00";
    public string OfferTo { get; set; } = "18:00";
    public int OfferDaysAhead { get; set; } = 30;

    // Where "morning", "afternoon" and "evening" fall inside the offer hours: the morning ends and the afternoon ends at these times, the evening runs to OfferTo. A caller who gives only a
    // part of the day (or no time at all) is offered free times inside it, never guessed for.
    public string MorningEnds { get; set; } = "12:00";
    public string AfternoonEnds { get; set; } = "16:00";

    // How the zone is said to a caller ("India time"); empty: it is not said
    public string TimeZoneName { get; set; } = "";
}

public sealed class CallHistoryOptions
{
    public bool Enabled { get; set; } = true;
    public string Connection { get; set; } = "Data";   // a name in ConnectionStrings
    public string Table { get; set; } = "";   // set in appsettings.Development.json: the table is data, never a name in the code; none: nothing is written

    // The rows of each reply and each step of a call (Data/sql/06-call-turns-and-steps.sql). None: those rows are not written.
    public string TurnTable { get; set; } = "";
    public string StepTable { get; set; } = "";

    // What the services charge, for the estimated cost of a call. Every rate must be set for an estimate; the usage columns are the facts either way.
    public CallRatesOptions Rates { get; set; } = new();

    // The row is saved when Twilio has reported the call finished (a moment after it ends), or after this long
    public int WaitForTwilioMs { get; set; } = 4000;
}

// Agent:Retention. No rules, nothing is ever deleted by this. Rows that other tables hang on (a call's turns, steps, jobs, reviews) go with their parent when the database says so.
// How long a kind of stored data is kept: the rows of Table whose DateColumn is older than Days days are deleted (UTC).
public sealed class RetentionRule
{
    public string Name { get; set; } = "";
    public string Table { get; set; } = "";
    public string DateColumn { get; set; } = "";
    public int Days { get; set; }
}

// Agent:Retention. No rules, nothing is ever deleted by this. Rows that other tables hang on go with their parent when the database says so.
public sealed class RetentionOptions
{
    public bool Enabled { get; set; } = true;
    public int RunEveryHours { get; set; } = 24;
    public int StartAfterMinutes { get; set; } = 2;
    public int BatchSize { get; set; } = 500;
    public int MaxBatchesPerRule { get; set; } = 200;
    public bool DryRun { get; set; }
    public List<RetentionRule> Rules { get; set; } = [];
}

// Agent:PostCall. No Table, no jobs (the table is data, set in appsettings.{Environment}.json or env vars). Times are seconds unless the name says otherwise.
public sealed class PostCallOptions
{
    public bool Enabled { get; set; } = true;
    public string Connection { get; set; } = "";
    public string Table { get; set; } = "";
    public string Environment { get; set; } = "";
    public int PollSeconds { get; set; } = 15;
    public int BatchSize { get; set; } = 10;
    public int LeaseSeconds { get; set; } = 300;
    public int RenewEveryMs { get; set; }
    public int MaxAttempts { get; set; } = 5;
    public int BackoffSeconds { get; set; } = 30;
    public int BackoffFactor { get; set; } = 4;
    public int BackoffMaxSeconds { get; set; } = 3600;
    public int WaitRetrySeconds { get; set; } = 15;
    public int MaxInputWaitMinutes { get; set; } = 10;
    public DateTimeOffset? BackfillFromUtc { get; set; }
    public int BackfillMaxAgeHours { get; set; } = 48;
    public int BackfillEveryMinutes { get; set; } = 10;
    public int BackfillBatchSize { get; set; } = 200;
    public PostCallAnalysisOptions Analysis { get; set; } = new();
    public PostCallSecondTranscriptOptions SecondTranscript { get; set; } = new();
}

public sealed class PostCallSecondTranscriptOptions
{
    public bool Enabled { get; set; } = true;
    public string Table { get; set; } = "";
    public string Model { get; set; } = "nova-3";
    public string Language { get; set; } = "en";
    public int TimeoutSeconds { get; set; } = 120;
    public double MinConfidence { get; set; } = 0.8;
    public bool Always { get; set; }
    public decimal PricePerMinuteUsd { get; set; } = 0.0043m;
    public decimal KeytermPricePerMinuteUsd { get; set; } = 0.0013m;
}

public sealed class PostCallAnalysisOptions
{
    public bool Enabled { get; set; } = true;
    public string Table { get; set; } = "";
    public string IssueTable { get; set; } = "";
    public string View { get; set; } = "";
    public string File { get; set; } = "Data/post-call.json";
    public string Model { get; set; } = "";
    public int MaxOutputTokens { get; set; } = 3500;
    public string ReasoningEffort { get; set; } = "";   // none, low, medium or high: how much the review model thinks before it answers; empty: the model's default
    public int TimeoutSeconds { get; set; } = 120;
    public double MinCallSeconds { get; set; } = 8;
    public bool ReviewDevPhoneCalls { get; set; }
    public decimal DailyBudgetUsd { get; set; }
}

public sealed class CallRatesOptions
{
    public decimal? LlmInputPerMillionTokens { get; set; }
    public decimal? LlmCachedPerMillionTokens { get; set; }
    public decimal? LlmOutputPerMillionTokens { get; set; }
    public decimal? VoicePerMillionChars { get; set; }
    public decimal? ListenPerMinute { get; set; }
    public decimal? ListenKeytermsPerMinute { get; set; }   // Deepgram's extra charge for listening for our own names

    // Twilio, per started minute. Left out: that part is not counted.
    public decimal? PhonePerMinute { get; set; }          // a call coming in to our number
    public decimal? DevPhonePerMinute { get; set; }       // the browser leg of a dev phone call
    public decimal? MediaStreamPerMinute { get; set; }    // the audio sent to the agent
    public decimal? RecordingPerMinute { get; set; }      // Twilio's recording of the whole call
    public decimal? TransferPerMinute { get; set; }       // the second call, to the person the caller is passed to

    public bool Complete => LlmInputPerMillionTokens.HasValue && LlmCachedPerMillionTokens.HasValue && LlmOutputPerMillionTokens.HasValue && VoicePerMillionChars.HasValue && ListenPerMinute.HasValue;
}

// Same shape as a flow completion.save: where take_message also writes one DB row (Agent:MessageSave).
public sealed class FlowSaveOptions
{
    public string Connection { get; set; } = "Data";
    public string Table { get; set; } = "";
    public Dictionary<string, string> Columns { get; set; } = new();
}

public sealed class OpenAiOptions
{
    public const string Section = "OpenAI";

    public string? ApiKey { get; set; }
    public string Model { get; set; } = "gpt-4o-mini";

    public int MaxTokens { get; set; } = 120;
    public double Temperature { get; set; } = 0.6;
}

// A Deepgram or OpenAI call that failed, with a reason safe to show and log (no keys).
public sealed partial class VoiceServiceException(string service, string message, int? status = null)
    : Exception($"{service}: {message}")
{
    public string Service { get; } = service;
    public int? Status { get; } = status;
    public string Reason { get; } = message;

    // The service refused because the account has no credit left (not a passing error: every call fails until someone pays).
    // 402 is "payment required"; OpenAI says it with a 429 and a message about credit, quota or billing, and a websocket refusal carries no status, only words.
    public bool OutOfCredit => Status switch
    {
        402 => true,
        null or 429 => CreditWords().IsMatch(Reason),
        _ => false,
    };

    [System.Text.RegularExpressions.GeneratedRegex(@"credit|quota|billing|payment required|insufficient funds|\b402\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex CreditWords();
}
