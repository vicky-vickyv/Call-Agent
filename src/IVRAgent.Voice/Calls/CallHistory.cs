using System.Diagnostics;
using Microsoft.Extensions.Options;
using IVRAgent.Application.Options;
using IVRAgent.Application.Abstractions;
using IVRAgent.Application.Dashboard;

namespace IVRAgent.Voice.Calls;

// The row of dbo.CallHistory (Data/sql/05-call-history.sql) for one finished call: numbers and short words only. What the caller said stays in the
// call's own file and recording; the caller's and the called number are kept as they came (the dashboard and the API show them masked).
public static class CallHistoryRow
{
    // rates: what the services charge, for the estimated cost (null or incomplete: no estimate)
    public static IReadOnlyDictionary<string, object?> From(CallRecord r, CallRatesOptions? rates = null)
    {
        var requests = r.StepLog.Where(s => s.Step == "llm_request").ToList();
        int prompt = requests.Sum(s => s.PromptTokens ?? 0), cached = requests.Sum(s => s.CachedTokens ?? 0), completion = requests.Sum(s => s.CompletionTokens ?? 0);
        var spokenChars = r.TurnLog.Sum(t => t.SpokenChars);
        decimal? listenSeconds = r.Counters is { } heard ? Math.Round((decimal)heard.BytesIn / Voice.Audio.AudioFormat.Phone.BytesPerSecond, 1) : null;   // mu-law, 8000 one-byte samples a second

        var passed = r.Checkpoints.Count(c => c.State == CheckpointState.Passed);
        var failed = r.FirstFailed;
        var timings = r.Timings.Where(t => t.FirstAudioMs.HasValue).Select(t => t.FirstAudioMs!.Value).ToList();
        var greeting = r.Get(CallCheckpoints.FirstAudio);
        var counters = r.Counters;
        var collected = r.Collected;

        var row = new Dictionary<string, object?>
        {
            ["CallSid"] = Clip(r.CallSid, 64),
            ["Tag"] = Clip(r.Tag, 32),
            ["StartedAt"] = r.StartedAt,
            ["EndedAt"] = r.EndedAt,
            ["DurationSeconds"] = r.DurationSeconds is { } d ? (decimal)d : null,
            ["TwilioStatus"] = Clip(r.TwilioStatus, 30),
            ["TwilioDurationSeconds"] = r.TwilioDurationSeconds,
            ["TwilioError"] = Clip(r.TwilioError, 30),
            ["Direction"] = Clip(r.Direction, 20),
            ["Source"] = SourceOf(r),
            ["CallerNumber"] = Clip(r.From, 40),
            ["CalledNumber"] = Clip(r.To, 40),
            ["CallAs"] = Clip(r.WebPhone?.CallAs, 150),
            ["CallerKnown"] = collected?.CallerKnown ?? false,
            ["Verified"] = collected?.Verified ?? false,
            ["WrongTries"] = collected?.WrongTries ?? 0,
            ["Flow"] = Clip(r.Flow, 100),
            ["EndFlow"] = Clip(collected?.Flow ?? r.Flow, 100),
            ["Persona"] = Clip(r.Persona, 100),
            ["Organization"] = Clip(r.Organization, 150),
            ["EndReason"] = Clip(r.EndReason, 400),
            ["EndedBy"] = EndedBy(r.EndReason),
            ["ReachedUpTo"] = Clip(r.ReachedUpTo, 4),
            ["CheckpointsPassed"] = passed,
            ["FailedCheckpoint"] = failed is null ? null : Clip($"{failed.Id}: {failed.Detail}", 400),
            ["Problems"] = r.Problems.Count,
            ["Turns"] = counters?.Turns ?? 0,
            ["IgnoredTurns"] = counters?.IgnoredTurns ?? 0,
            ["Replies"] = counters?.Replies ?? 0,
            ["Failures"] = counters?.Failures ?? 0,
            ["KeysPressed"] = counters?.KeysPressed ?? 0,
            ["MenuChoice"] = MenuChoice(r),
            ["Lookups"] = r.Tools.Count(t => t.Name == "lookup"),
            ["HandOffs"] = r.Tools.Count(t => t.Name == "hand_off"),
            ["GuardReplaced"] = r.Guarded.Count,
            ["RequestSaved"] = collected?.RequestSubmitted ?? false,
            ["RequestId"] = Clip(collected?.RequestId, 64),
            ["GreetingStartMs"] = greeting is { State: CheckpointState.Passed, At: { } at } && r.StreamStartedAt is { } started ? (int)Math.Max(0, (at - started).TotalMilliseconds) : null,
            ["AvgFirstAudioMs"] = timings.Count == 0 ? null : (int)Math.Round(timings.Average()),
            ["MaxFirstAudioMs"] = timings.Count == 0 ? null : (int)timings.Max(),
            ["ReplySpeechSeconds"] = r.Timings.Count == 0 ? null : (decimal)Math.Round(r.Timings.Sum(t => t.SpeechSeconds), 1),
            ["FramesIn"] = counters?.FramesIn ?? 0,
            ["FramesOut"] = counters?.FramesOut ?? 0,
            ["BytesIn"] = counters?.BytesIn ?? 0,
            ["BytesOut"] = counters?.BytesOut ?? 0,
            ["RecordingFile"] = Clip(r.Recording?.File, 80),
            ["RecordingSeconds"] = r.Recording is { } rec ? (decimal)(rec.Seconds + r.MoreRecordings.Sum(m => m.Seconds)) : null,    // all streams of the call
            ["RecordingBytes"] = r.Recording is { } first ? first.Bytes + r.MoreRecordings.Sum(m => m.Bytes) : null,
            ["CallRecordFile"] = Clip(CallStore.FileSafe(r.CallSid) + ".json", 80),
            ["LlmRequests"] = requests.Count,
            ["LlmPromptTokens"] = prompt,
            ["LlmCachedTokens"] = cached,
            ["LlmCompletionTokens"] = completion,
            ["LlmMs"] = requests.Sum(s => s.DurationMs),
            ["LookupMs"] = r.StepLog.Where(s => s.Step == "lookup").Sum(s => s.DurationMs),
            ["TtsChars"] = spokenChars,
            ["ListenSeconds"] = listenSeconds,
            ["EstimatedCostUsd"] = Cost(rates, prompt, cached, completion, spokenChars, listenSeconds) is { } services ? services + TwilioCost(rates, r) : null,
        };
        // The model(s) the call's requests went to (Data/sql/10-call-models.sql adds the column; a database without it saves the row without this)
        if (requests.Select(s => s.Model).OfType<string>().Distinct().ToList() is { Count: > 0 } models)
            row["LlmModel"] = Clip(string.Join(", ", models), 100);
        // Only a call that was passed to a person has these columns (Data/sql/07-call-transfer.sql): a database without them still saves every other call
        if (r.Transfer is { } transfer)
        {
            row["TransferTarget"] = Clip(transfer.Label, 100);
            row["TransferOutcome"] = Clip(transfer.Outcome, 20);
            row["TransferSeconds"] = transfer.Seconds;
            row["TransferAtMs"] = transfer.AtMs;
        }
        return row;
    }

    // What the call cost by the rates of the settings, in dollars; null unless every rate is set. Cached tokens are charged at their own rate, the rest of the prompt at the input rate.
    public static decimal? Cost(CallRatesOptions? rates, int prompt, int cached, int completion, int voiceChars, decimal? listenSeconds)
    {
        if (rates is not { Complete: true } || listenSeconds is null)
            return null;
        var cost = (prompt - cached) * rates.LlmInputPerMillionTokens!.Value / 1_000_000m
                   + cached * rates.LlmCachedPerMillionTokens!.Value / 1_000_000m
                   + completion * rates.LlmOutputPerMillionTokens!.Value / 1_000_000m
                   + voiceChars * rates.VoicePerMillionChars!.Value / 1_000_000m
                   + listenSeconds.Value / 60m * (rates.ListenPerMinute!.Value + (rates.ListenKeytermsPerMinute ?? 0));
        return Math.Round(cost, 5);
    }

    // The characters of a reply the voice is paid for: none when its audio was kept from before; for a reply that was cut off (it has no result),
    // the text that had been sent to the voice
    public static int VoiceChars(bool fromCache, int? spoken, string sent) => fromCache ? 0 : spoken ?? sent.Length;

    // What Twilio charges for the call, in dollars: each part is billed by the started minute, and a part with no rate set is not counted
    public static decimal TwilioCost(CallRatesOptions? rates, CallRecord r) => TwilioParts(rates, r).Total;

    // The parts of that estimate. Voice is what Twilio's own price for the call(s) replaces once it is known (the number, the browser leg of the dev phone, the leg to a person);
    // the media stream and the recording are not in a call's price, so they stay estimates
    public sealed record TwilioCostParts(decimal Number, decimal Browser, decimal Stream, decimal Recording, decimal Transfer)
    {
        public decimal Voice => Number + Browser + Transfer;
        public decimal Total => Math.Round(Voice + Stream + Recording, 5);
    }

    public static TwilioCostParts TwilioParts(CallRatesOptions? rates, CallRecord r)
    {
        if (rates is null)
            return new(0, 0, 0, 0, 0);
        static decimal Minutes(double? seconds) => seconds is > 0 ? (decimal)Math.Ceiling(seconds.Value / 60) : 0;
        var call = Minutes(r.TwilioDurationSeconds ?? r.DurationSeconds);
        // a dev phone call has a browser leg; one that goes through our number pays for the number too
        var number = r.WebPhone is null || r.WebPhone.Route == "number" ? rates.PhonePerMinute ?? 0 : 0;
        var browser = r.WebPhone is null ? 0 : rates.DevPhonePerMinute ?? 0;
        var recorded = r.WholeRecording is { Status: not (WholeCallRecording.Absent or WholeCallRecording.Failed) } whole ? Minutes(whole.Seconds ?? r.TwilioDurationSeconds ?? r.DurationSeconds) : 0;
        return new(call * number, call * browser, Minutes(r.DurationSeconds) * (rates.MediaStreamPerMinute ?? 0), recorded * (rates.RecordingPerMinute ?? 0),
            Minutes(r.Transfer?.Seconds) * (rates.TransferPerMinute ?? 0));
    }

    // The rows of dbo.CallTurn: one per reply of the agent, with what its steps add up to
    public static List<IReadOnlyDictionary<string, object?>> Turns(CallRecord r) =>
        r.TurnLog.OrderBy(t => t.Turn).Select(t =>
        {
            var steps = r.StepLog.Where(s => s.Turn == t.Turn).ToList();
            var requests = steps.Where(s => s.Step == "llm_request").ToList();
            var lookups = steps.Where(s => s.Step == "lookup").ToList();
            return (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
            {
                ["CallSid"] = Clip(r.CallSid, 64),
                ["Turn"] = t.Turn,
                ["StartedBy"] = Clip(t.Trigger, 20),
                ["Kind"] = Clip(t.ReplyKind, 20),
                ["Outcome"] = Clip(t.Outcome, 20),
                ["StartedAtMs"] = t.StartedAtMs,
                ["SttConfidence"] = t.SttConfidence is { } c ? (decimal)c : null,
                ["CallerChars"] = t.CallerChars,
                ["Interrupted"] = t.Interrupted,
                ["Rounds"] = t.Rounds,
                ["LlmRequests"] = requests.Count,
                ["LlmFirstTextMs"] = requests.FirstOrDefault()?.FirstTextMs is { } first ? (int)first : null,
                ["LlmMs"] = (int)requests.Sum(s => s.DurationMs),
                ["PromptTokens"] = requests.Sum(s => s.PromptTokens ?? 0),
                ["CachedTokens"] = requests.Sum(s => s.CachedTokens ?? 0),
                ["CompletionTokens"] = requests.Sum(s => s.CompletionTokens ?? 0),
                ["ToolCalls"] = t.ToolCalls,
                ["Lookups"] = t.Lookups,
                ["LookupMs"] = (int)lookups.Sum(s => s.DurationMs),
                ["Guarded"] = t.Guarded,
                ["FirstTextMs"] = (int?)t.FirstTextMs,
                ["FirstSentenceMs"] = (int?)t.FirstSentenceMs,
                ["FirstAudioMs"] = (int?)t.FirstAudioMs,
                ["PlayedMs"] = (int?)t.PlayedMs,
                ["SpokenChars"] = t.SpokenChars,
                ["SpeechSeconds"] = (decimal)t.SpeechSeconds,
                ["Failure"] = Clip(t.Failure, 300),
            };
        }).ToList();

    private static readonly string[] StepOrder = ["end_of_turn", "llm_request", "lookup", "first_text", "first_sentence", "first_audio", "played", "ignored"];

    // The rows of dbo.CallStep: the steps of each reply in the order they began, each with the time since the step before it ended
    public static List<IReadOnlyDictionary<string, object?>> Steps(CallRecord r)
    {
        var rows = new List<IReadOnlyDictionary<string, object?>>();
        foreach (var turn in r.StepLog.GroupBy(s => s.Turn).OrderBy(g => g.Key))
        {
            var ordered = turn.OrderBy(s => s.StartMs).ThenBy(s => Array.IndexOf(StepOrder, s.Step) is var i and >= 0 ? i : StepOrder.Length).ToList();
            long? previousEnd = null;
            for (var i = 0; i < ordered.Count; i++)
            {
                var step = ordered[i];
                rows.Add(new Dictionary<string, object?>
                {
                    ["CallSid"] = Clip(r.CallSid, 64),
                    ["Turn"] = step.Turn,
                    ["Seq"] = i + 1,
                    ["Step"] = Clip(step.Step, 30),
                    ["StartMs"] = step.StartMs,
                    ["DurationMs"] = (int)step.DurationMs,
                    ["GapMs"] = previousEnd is { } end ? (int)Math.Max(0, step.StartMs - end) : null,
                    ["Detail"] = Clip(step.Detail, 200),
                    ["FirstTextMs"] = (int?)step.FirstTextMs,
                    ["PromptTokens"] = step.PromptTokens,
                    ["CachedTokens"] = step.CachedTokens,
                    ["CompletionTokens"] = step.CompletionTokens,
                    ["RowsFound"] = step.Rows,
                    ["Model"] = Clip(step.Model, 60),   // llm_request: the model that answered (Data/sql/10-call-models.sql)
                });
                previousEnd = Math.Max(previousEnd ?? 0, step.StartMs + step.DurationMs);
            }
        }
        return rows;
    }

    // Where the call came from: a real phone, or the dev phone by one of its two routes
    public static string SourceOf(CallRecord r) => r.WebPhone is null ? "phone"
        : r.WebPhone.Route == "number" ? "dev phone, through our number" : "dev phone, straight to the agent";

    // The one-word kind of an end reason, for counting (the reason itself stays in EndReason)
    public static string EndedBy(string? reason)
    {
        var text = (reason ?? "").ToLowerInvariant();
        return text switch
        {
            _ when text.Length == 0 => "other",
            _ when text.StartsWith("declined") => "declined",
            _ when text.StartsWith("transferred") => "transferred",
            _ when text.Contains("out of credit") => "credit",
            _ when text.Contains("caller hung up") => "caller",
            _ when text.Contains("agent ended") => "agent",
            _ when text.Contains("silent") => "silence",
            _ when text.Contains("time limit") => "time limit",
            _ when text.Contains("replies keep failing") => "failed replies",
            _ when text.StartsWith("could not start") => "could not start",
            _ when text.StartsWith("speech recognition ended") => "speech recognition",
            _ when text.StartsWith("the audio stream failed") => "audio stream",
            _ when text.StartsWith("cancelled") || text.StartsWith("unknown: the app stopped") => "app stopped",
            _ => "other",
        };
    }

    // The meaning of the first menu key the caller pressed ("project details"), from the transcript's note "menu: project details"
    private static string? MenuChoice(CallRecord r)
    {
        var note = r.Transcript.FirstOrDefault(t => t.Note is not null && t.Note.StartsWith("menu: ", StringComparison.Ordinal))?.Note;
        return note is null ? null : Clip(note["menu: ".Length..], 60);
    }

    private static string? Clip(string? text, int max) => text is null ? null : text.Length <= max ? text : text[..max];
}

// Saves the row once a call has ended. It waits a moment for Twilio's final status of the call (it arrives just after the call ends), then writes with the
// common executor. A failure is logged and never touches a call. Agent:CallHistory: Enabled, Connection, Table, WaitForTwilioMs.
public sealed class CallHistoryWriter
{
    private readonly CallStore _calls;
    private readonly IDataAccess _data;
    private readonly AgentOptions _agent;
    private readonly CallHistoryOptions _options;
    private readonly ILogger _logger;
    private readonly RecordingStore? _recordings;
    private readonly PostCallJobs? _jobs;
    private readonly ILeadCapture? _leads;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _scheduled = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _fromStartup = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _columns = new(StringComparer.OrdinalIgnoreCase);   // "table|column": whether it exists

    // Columns added by a later script (Data/sql/10-call-models.sql): a database that does not have them yet still gets every row, without them
    private static readonly string[] LaterColumns = ["LlmModel", "Model"];

    // jobs: when the post-call jobs are on (Agent:PostCall), the call's first job is made together with its row
    public CallHistoryWriter(CallStore calls, IDataAccess data, IOptions<AgentOptions> options, ILogger<CallHistoryWriter> logger, RecordingStore? recordings = null, PostCallJobs? jobs = null, ILeadCapture? leads = null)
    {
        _jobs = jobs;
        _leads = leads;
        _calls = calls;
        _data = data;
        _agent = options.Value;
        _options = _agent.CallHistory;
        _logger = logger;
        _recordings = recordings;
        _calls.CallEnded += sid => _ = Schedule(sid);   // every call that ends gets its row, whichever way it ended (a hang up, a decline at the door ...)

        // the calls a restart cut off (or that ended just before it, before their row was in): their rows are saved now
        var pending = _calls.PendingHistory();
        if (pending.Count > 0 && _options.Enabled && !string.IsNullOrWhiteSpace(_options.Table))
        {
            _logger.LogInformation("CALLS {Count} call(s) ended without a call history row (a restart came first): saving them now", pending.Count);
            foreach (var sid in pending)
            {
                _fromStartup[sid] = true;
                _ = Schedule(sid);
            }
        }
    }

    // The saves started for the calls found at start-up (for tests)
    public IReadOnlyCollection<string> StartupSaves => _fromStartup.Keys.ToList();

    // In the background: the call that has just ended is saved when Twilio has reported it, or after WaitForTwilioMs. The task is for tests.
    public Task Schedule(string? callSid)
    {
        if (!_options.Enabled || string.IsNullOrWhiteSpace(_options.Table) || string.IsNullOrWhiteSpace(callSid))
            return Task.CompletedTask;
        var sid = callSid.Trim();
        if (!_scheduled.TryAdd(sid, true))
            return Task.CompletedTask;   // once per call, however often it is told to
        return Task.Run(async () =>
        {
            try
            {
                await SaveAsync(sid, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "CALLS [{Sid}] the call history could not be saved", sid);
            }
        });
    }

    public async Task<bool> SaveAsync(string callSid, CancellationToken ct)
    {
        var waited = Stopwatch.StartNew();
        var settled = Stopwatch.StartNew();   // since nothing but Twilio's final status is awaited
        CallRecord? record;
        while (true)
        {
            if (_calls.WasDeleted(callSid))
            {
                _logger.LogInformation("CALLS [{Sid}] not saved: an operator deleted this call", callSid);
                return false;
            }
            record = _calls.Snapshot(callSid);
            if (record is null)
                return false;
            // a call passed to a person goes on after the stream ended: its row waits for the ring's result (Twilio's DialCallStatus), up to TransferWaitMs
            // and, when nobody was reached and the agent took over again, for the end of that second stream; never once Twilio has said the whole call is over
            var twilioDone = CallRecord.IsFinalStatus(record.TwilioStatus);   // "in-progress" and the like are not the end of the call
            var transferring = !twilioDone && waited.ElapsedMilliseconds < _agent.TransferWaitMs
                && record.Transfer is { } transfer && (transfer.Outcome is null || (transfer.Resumes && record.StreamsEnded < 2));
            if (transferring)
                settled.Restart();
            else if (twilioDone || settled.ElapsedMilliseconds >= _options.WaitForTwilioMs)
                break;
            await Task.Delay(100, ct);
        }
        if (_calls.WasDeleted(record.CallSid))
        {
            _logger.LogInformation("CALLS [{Tag}] not saved: an operator deleted this call", record.Tag);
            return false;
        }
        if (record.EndedAt is null)
        {
            _logger.LogWarning("CALLS [{Tag}] the call has not ended: its history row is not saved", record.Tag);
            return false;
        }

        // a call found at start-up may have got its row just before the restart (the record had not been told yet): never a second row
        if (_fromStartup.ContainsKey(record.CallSid) && await HasRowAsync(record, ct))
        {
            var kept = false;
            await _calls.WithHistoryAsync(async () =>
            {
                if (_calls.WasDeleted(record.CallSid))
                    return 0;
                _logger.LogInformation("CALLS [{Tag}] already has its row in {Table}", record.Tag, _options.Table);
                _calls.HistorySaved(record.CallSid);
                if (_jobs is { Active: true })
                    await _jobs.EnsureAsync(record.CallSid, ct);   // the restart may have come between the row and its job
                kept = true;
                return 0;
            }, ct);
            if (kept && record.Collected?.RequestSubmitted == true)
                await SyncLeadAsync(record.CallSid, ct);
            return kept;
        }
        // a call a restart cut off has no recording in its record, but the recording was finished at start-up (RecordingStore.Maintain): it is named
        if (record.Recording is null && _recordings?.Describe(record.CallSid) is { } recording)
        {
            record.Recording = recording;
            _calls.Update(record.CallSid, r => r.Recording ??= recording);
        }

        if (_calls.WasDeleted(record.CallSid))
        {
            _logger.LogInformation("CALLS [{Tag}] not saved: an operator deleted this call", record.Tag);
            return false;
        }
        var row = await WithKnownColumnsAsync(_options.Table, CallHistoryRow.From(record, _options.Rates), record.Tag, ct);
        var saved = false;
        await _calls.WithHistoryAsync(async () =>
        {
            if (_calls.WasDeleted(record.CallSid))
            {
                _logger.LogInformation("CALLS [{Tag}] not saved: an operator deleted this call", record.Tag);
                return 0;
            }
            var result = await InsertRowAsync(record, row, ct);
            if (!result.Ok)
            {
                _logger.LogError("CALLS [{Tag}] the call history row was not saved in {Table}: {Error}", record.Tag, _options.Table, result.Error);
                return 0;
            }
            _logger.LogInformation("CALLS [{Tag}] saved in {Table}: {EndedBy}, {Seconds} s", record.Tag, _options.Table, CallHistoryRow.EndedBy(record.EndReason), record.DurationSeconds);
            _calls.HistorySaved(record.CallSid);
            // the replies and steps of the call: with the row above, or not at all for a table that is not named. A failure here never takes the call's row back.
            await SaveRowsAsync(_options.TurnTable, CallHistoryRow.Turns(record), "replies", record.Tag, ct);
            await SaveRowsAsync(_options.StepTable, CallHistoryRow.Steps(record), "steps", record.Tag, ct);
            saved = true;
            return 0;
        }, ct);
        if (saved && record.Collected?.RequestSubmitted == true)
            await SyncLeadAsync(record.CallSid, ct);
        return saved;
    }

    // A saved request becomes a lead. A failure here does not take the call's row back.
    private async Task SyncLeadAsync(string callSid, CancellationToken ct)
    {
        if (_leads is not { Enabled: true })
            return;
        try
        {
            await _leads.SyncCallAsync(callSid, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "CALLS [{Sid}] the lead was not updated", CallTrace.Tag(callSid));
        }
    }

    // The call's row. With the post-call jobs on and in the same database, its first job is saved in the SAME transaction, so a call has both or neither. If that does not work
    // (the jobs' table is missing, say) the row is saved alone, so that a call never loses its history to the jobs, and the job is made on its own or, failing that, by the
    // worker's sweep.
    private async Task<InsertResult> InsertRowAsync(CallRecord record, IReadOnlyDictionary<string, object?> row, CancellationToken ct)
    {
        if (_jobs is not { Active: true } jobs)
            return await _data.InsertAsync(_options.Connection, _options.Table, row, record.Tag, ct);

        if (_data.SupportsAtomicInserts && jobs.SharesTransactionWith(_options.Connection))
        {
            var together = await _data.InsertAtomicAsync(_options.Connection, [new RowInsert(_options.Table, row), new RowInsert(jobs.Table, jobs.NewRow(record.CallSid))], record.Tag, ct);
            if (together.Ok)
            {
                _logger.LogInformation("POSTCALL [{Tag}] {Stage} job made with the call's row ({Environment})", record.Tag, PostCallStageNames.Inputs, jobs.Environment);
                jobs.NotifyCreated();
                return together;
            }
            _logger.LogWarning("CALLS [{Tag}] the call's row and its post-call job could not be saved together ({Error}): the row is saved alone", record.Tag, together.Error);
        }

        var saved = await _data.InsertAsync(_options.Connection, _options.Table, row, record.Tag, ct);
        if (saved.Ok)
            await jobs.EnsureAsync(record.CallSid, ct);   // not in the same transaction: a failure here is left to the worker's sweep
        return saved;
    }

    // Whether the call history already has a row for the call (a lookup that fails says no: the insert then reports what is wrong)
    private async Task<bool> HasRowAsync(CallRecord record, CancellationToken ct)
    {
        if (!SqlGuard.IsTableName(_options.Table))
            return false;
        var found = await _data.QueryAsync(new DataQuery("call history row", _options.Connection,
            $"SELECT TOP (1) CallSid FROM {SqlGuard.QuoteTable(_options.Table)} WHERE CallSid = @sid", 1, 5),
            new Dictionary<string, string?> { ["sid"] = record.CallSid }, record.Tag, ct);
        return found.Ok && found.Rows.Count > 0;
    }

    // The row without the later columns its table does not have (each asked once; a lookup that fails keeps the column, and the insert says what is wrong)
    private async Task<IReadOnlyDictionary<string, object?>> WithKnownColumnsAsync(string table, IReadOnlyDictionary<string, object?> row, string tag, CancellationToken ct)
    {
        List<string>? missing = null;
        foreach (var column in LaterColumns.Where(row.ContainsKey))
            if (await HasColumnAsync(table, column, tag, ct) == false)
                (missing ??= []).Add(column);
        return missing is null ? row : row.Where(c => !missing.Contains(c.Key)).ToDictionary(c => c.Key, c => c.Value);
    }

    // Whether the table has the column; null when the database could not say
    private async Task<bool?> HasColumnAsync(string table, string column, string tag, CancellationToken ct)
    {
        var key = table + "|" + column;
        if (_columns.TryGetValue(key, out var known))
            return known;
        if (!SqlGuard.IsTableName(table))
            return null;
        var found = await _data.QueryAsync(new DataQuery("call history column", _options.Connection, "SELECT COL_LENGTH(@table, @column) AS Length", 1, 5),
            new Dictionary<string, string?> { ["table"] = table, ["column"] = column }, tag, ct);
        if (!found.Ok)
            return null;
        var exists = found.Rows.Count > 0 && !string.IsNullOrEmpty(found.Rows[0].Values.FirstOrDefault());
        if (!exists)
            _logger.LogInformation("CALLS {Table} has no column {Column} yet (Data/sql/10-call-models.sql adds it): rows are saved without it", table, column);
        _columns[key] = exists;
        return exists;
    }

    private async Task SaveRowsAsync(string table, List<IReadOnlyDictionary<string, object?>> rows, string what, string tag, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(table) || rows.Count == 0)
            return;
        var known = new List<IReadOnlyDictionary<string, object?>>(rows.Count);
        foreach (var row in rows)
            known.Add(await WithKnownColumnsAsync(table, row, tag, ct));
        rows = known;
        var saved = await _data.InsertManyAsync(_options.Connection, table, rows, tag, ct);
        if (saved.Ok)
            _logger.LogInformation("CALLS [{Tag}] saved {Count} {What} in {Table}", tag, rows.Count, what, table);
        else
            _logger.LogError("CALLS [{Tag}] the {What} of the call were not saved in {Table}: {Error}", tag, what, table, saved.Error);
    }
}
