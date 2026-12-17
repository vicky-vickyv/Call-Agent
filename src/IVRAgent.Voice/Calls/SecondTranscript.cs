using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using IVRAgent.Application.Abstractions;
using IVRAgent.Application.Diagnostics;
using IVRAgent.Application.Options;

namespace IVRAgent.Voice.Calls;

// One stretch of speech of the second transcript: who (caller on the left channel, assistant on the right), from and to in seconds, the words and the recogniser's confidence
public sealed record SecondLine(string Who, double Start, double End, string Text, double? Confidence);

// Channels: how many channels Deepgram transcribed (it bills each one); Keyterms: whether key terms were sent (billed on top)
public sealed record SecondTranscriptResult(IReadOnlyList<SecondLine> Lines, double Seconds, string Model, long Ms, int Channels = 1, bool Keyterms = false)
{
    // What the transcript cost: the minutes of every channel at the model's price, and the key terms' price when they were sent
    public decimal Cost(PostCallSecondTranscriptOptions options) =>
        Math.Round((decimal)Seconds / 60m * Math.Max(1, Channels) * (options.PricePerMinuteUsd + (Keyterms ? options.KeytermPricePerMinuteUsd : 0m)), 5);
}

public interface ISecondTranscriber
{
    // The recording written out again by a batch speech recogniser, each channel on its own. A failure of the service throws (the job is tried again).
    Task<SecondTranscriptResult> TranscribeAsync(string wavPath, string tag, CancellationToken ct);
}

// Deepgram's batch API (POST /v1/listen) with a Nova model. The key goes in a header only; the audio is the stereo file the call recorder wrote.
public sealed class DeepgramSecondTranscriber : ISecondTranscriber
{
    public static readonly Uri BaseAddress = new("https://api.deepgram.com/");

    private readonly HttpClient _http;
    private readonly DeepgramOptions _deepgram;
    private readonly PostCallSecondTranscriptOptions _options;
    private readonly ILogger<DeepgramSecondTranscriber> _logger;

    public DeepgramSecondTranscriber(HttpClient http, IOptions<DeepgramOptions> deepgram, IOptions<AgentOptions> agent, ILogger<DeepgramSecondTranscriber> logger)
    {
        _http = http;
        _deepgram = deepgram.Value;
        _options = agent.Value.PostCall.SecondTranscript;
        _logger = logger;
    }

    public async Task<SecondTranscriptResult> TranscribeAsync(string wavPath, string tag, CancellationToken ct)
    {
        var key = _deepgram.ApiKey?.Trim();
        if (string.IsNullOrEmpty(key))
            throw new VoiceServiceException("Deepgram", "Deepgram:ApiKey missing");

        var query = new List<string>
        {
            "model=" + Uri.EscapeDataString(_options.Model), "language=" + Uri.EscapeDataString(_options.Language),
            "multichannel=true", "punctuate=true", "smart_format=true", "utterances=true",
        };
        var keyterms = _deepgram.Stt.Keyterms.Where(k => !string.IsNullOrWhiteSpace(k)).Take(100).Select(k => "keyterm=" + Uri.EscapeDataString(k.Trim())).ToList();
        query.AddRange(keyterms);   // the terms the live recogniser is given

        await using var file = new FileStream(wavPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var request = new HttpRequestMessage(HttpMethod.Post, "v1/listen?" + string.Join("&", query)) { Content = new StreamContent(file) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        request.Headers.Authorization = new AuthenticationHeaderValue("Token", key);

        var watch = Stopwatch.StartNew();
        try
        {
            using var response = await _http.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                var reason = ServicePing.Redact(ServicePing.ErrorMessage(body), key) ?? response.StatusCode.ToString();
                _logger.LogWarning("POSTCALL [{Tag}] the second transcript FAILED {Status} in {Ms} ms: {Reason}", tag, (int)response.StatusCode, watch.ElapsedMilliseconds, reason);
                throw new VoiceServiceException("Deepgram", reason, (int)response.StatusCode);
            }
            var result = Parse(body, _options.Model, watch.ElapsedMilliseconds) with { Keyterms = keyterms.Count > 0 };
            _logger.LogInformation("POSTCALL [{Tag}] second transcript: {Lines} lines of {Seconds} s in {Ms} ms", tag, result.Lines.Count, result.Seconds, result.Ms);
            return result;
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new VoiceServiceException("Deepgram", $"the second transcript timed out after {_http.Timeout.TotalSeconds:0} s");
        }
    }

    // Public for the tests: Deepgram's answer as lines (utterances) in time order
    public static SecondTranscriptResult Parse(string body, string model, long ms)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var seconds = root.TryGetProperty("metadata", out var meta) && meta.TryGetProperty("duration", out var d) ? Math.Round(d.GetDouble(), 1) : 0;
        var channels = meta.ValueKind == JsonValueKind.Object && meta.TryGetProperty("channels", out var ch) && ch.TryGetInt32(out var n) && n > 0 ? n
            : root.TryGetProperty("results", out var r) && r.TryGetProperty("channels", out var list) && list.ValueKind == JsonValueKind.Array ? Math.Max(1, list.GetArrayLength()) : 1;
        var lines = new List<SecondLine>();
        if (root.TryGetProperty("results", out var results) && results.TryGetProperty("utterances", out var utterances))
            foreach (var u in utterances.EnumerateArray())
            {
                var text = u.TryGetProperty("transcript", out var t) ? t.GetString()?.Trim() ?? "" : "";
                if (text.Length == 0)
                    continue;
                lines.Add(new SecondLine(u.TryGetProperty("channel", out var c) && c.GetInt32() == 0 ? "caller" : "assistant",
                    Math.Round(u.GetProperty("start").GetDouble(), 2), Math.Round(u.GetProperty("end").GetDouble(), 2), text,
                    u.TryGetProperty("confidence", out var conf) ? Math.Round(conf.GetDouble(), 3) : null));
            }
        return new SecondTranscriptResult(lines.OrderBy(l => l.Start).ToList(), seconds, model, ms, channels);
    }

    // c: 0 the caller, 1 the assistant, 2 the person the call was passed to (only in a transcript of the whole call)
    public static string ToJson(IEnumerable<SecondLine> lines) => new JsonArray(lines.Select(l => (JsonNode?)new JsonObject
    {
        ["c"] = l.Who == "caller" ? 0 : l.Who == "person" ? 2 : 1, ["s"] = l.Start, ["e"] = l.End, ["t"] = l.Text, ["f"] = l.Confidence,
    }).ToArray()).ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    public static IReadOnlyList<SecondLine> FromJson(string json)
    {
        var lines = new List<SecondLine>();
        foreach (var u in JsonNode.Parse(json) as JsonArray ?? [])
            if (u is JsonObject o && o["t"]?.GetValue<string>() is { } text)
                lines.Add(new SecondLine(o["c"]?.GetValue<int>() switch { 0 => "caller", 2 => "person", _ => "assistant" }, o["s"]?.GetValue<double>() ?? 0, o["e"]?.GetValue<double>() ?? 0, text,
                    o["f"] is JsonValue f && f.TryGetValue<double>(out var conf) ? conf : null));
        return lines;
    }
}

// The stage after the inputs check: a second transcript of the recording, saved in its own table. It is made only for calls worth a review that have a recording and where the live
// recogniser may have misheard: the call saved details, or a caller turn was recognised with low confidence (or every call, if the setting says so). A call that does not need one is
// skipped without ending the chain: the review still follows.
public sealed class SecondTranscriptStage : IPostCallStage
{
    private static readonly JsonSerializerOptions Compact = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private readonly CallStore _calls;
    private readonly RecordingStore _recordings;
    private readonly ReviewGate _gate;
    private readonly ISecondTranscriber _transcriber;
    private readonly PostCallJobs _jobs;
    private readonly IDataAccess _data;
    private readonly PostCallSecondTranscriptOptions _options;
    private readonly ILogger<SecondTranscriptStage> _logger;

    public SecondTranscriptStage(CallStore calls, RecordingStore recordings, ReviewGate gate, ISecondTranscriber transcriber, PostCallJobs jobs, IDataAccess data,
        IOptions<AgentOptions> options, ILogger<SecondTranscriptStage> logger)
    {
        _calls = calls;
        _recordings = recordings;
        _gate = gate;
        _transcriber = transcriber;
        _jobs = jobs;
        _data = data;
        _options = options.Value.PostCall.SecondTranscript;
        _logger = logger;
    }

    public string Name => PostCallStageNames.SecondTranscript;
    public string? Next => PostCallStageNames.Analysis;
    public bool Enabled => _options.Enabled && SqlGuard.IsTableName(_options.Table);

    public async Task<PostCallStageResult> RunAsync(PostCallStageContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var sid = context.Job.CallSid;
        var tag = CallTrace.Tag(sid);
        if (!Enabled)
            return Skipped("the second transcript is switched off or has no table (Agent:PostCall:SecondTranscript)", false);

        if (await ExistsAsync(sid, tag, ct) == true)
            return Skipped("the call already has a second transcript", false);

        var saved = _calls.ReadSaved(sid);
        if (saved.Record is not { } record)
            return Skipped("the call's record is not there: " + saved.Problem, true);
        if (_gate.WhyNot(record) is { } why)
            return Skipped(why, true);   // not worth a review, so not worth the stages that follow either

        var need = Need(record);
        if (need is null)
            return Skipped("the live transcript is not in doubt: the call saved no details and every caller turn was recognised with confidence", false);

        // the recording of the whole call when Twilio's is kept and was placed on the call's timeline (it holds the part with a person too); else our own, as it always was
        var whole = WholeFile(record);
        List<(string Path, double StartsAt)> files = whole is { } w ? new() { (w.Path, 0.0) } : StreamFiles(record);
        if (files.Count == 0)
            return Skipped("there is no recording to transcribe", false);

        var transcript = await TranscribeAsync(files, tag, ct);
        ct.ThrowIfCancellationRequested();
        if (whole is { } kept)   // the file's times are the file's own: put them on the call's timeline, and say which lines are the person's
            transcript = transcript with { Lines = WholeCallTimeline.OnCallTimeline(transcript.Lines, kept.Segments, kept.Offset) };

        var cost = transcript.Cost(_options);   // every channel's minutes: Deepgram bills multichannel audio per channel
        var row = new Dictionary<string, object?>
        {
            ["CallSid"] = sid, ["Source"] = "deepgram", ["Model"] = transcript.Model.Length <= 40 ? transcript.Model : transcript.Model[..40], ["Why"] = need,
            ["AudioSeconds"] = (decimal)transcript.Seconds, ["Lines"] = transcript.Lines.Count, ["Utterances"] = DeepgramSecondTranscriber.ToJson(transcript.Lines),
            ["CostUsd"] = cost, ["LatencyMs"] = (int)Math.Min(int.MaxValue, transcript.Ms),
        };
        var insert = await _data.InsertAsync(_jobs.Connection, _options.Table, row, tag, ct);
        if (!insert.Ok)
        {
            if (await ExistsAsync(sid, tag, ct) == true)
                return Skipped("the call already has a second transcript", false);
            throw new InvalidOperationException("the second transcript could not be saved: " + insert.Error);
        }

        var person = transcript.Lines.Count(l => l.Who == "person");
        _logger.LogInformation("POSTCALL [{Tag}] second transcript saved: {Lines} lines{Person}, {Cost} USD ({Why})", tag, transcript.Lines.Count,
            whole is null ? "" : $" of the whole call ({person} of the person's)", cost.ToString(Inv), need);
        return PostCallStageResult.Done(new JsonObject
        {
            ["v"] = 1, ["lines"] = transcript.Lines.Count, ["seconds"] = transcript.Seconds, ["why"] = need, ["costUsd"] = cost, ["ms"] = transcript.Ms,
            ["source"] = whole is null ? "recording" : "whole call", ["personLines"] = person,
        }.ToJsonString(Compact));
    }

    // Our own recordings of the call, each with where its stream started in the call (seconds): the first stream's, and the later streams' of a call that was passed to a person who was
    // not reached and then came back to the assistant (a record that did not note where a later stream started leaves that stream out: its lines could not be put on the call's clock).
    // Only files that are there.
    private List<(string Path, double StartsAt)> StreamFiles(CallRecord record)
    {
        var files = new List<(string, double)>();
        if (record.Recording?.File is { } first && System.IO.Path.Combine(_recordings.Folder, System.IO.Path.GetFileName(first)) is var firstPath && File.Exists(firstPath))
            files.Add((firstPath, 0));
        foreach (var more in record.MoreRecordings.Where(m => m.StartsAtMs > 0))
            if (System.IO.Path.Combine(_recordings.Folder, System.IO.Path.GetFileName(more.File)) is var path && File.Exists(path))
                files.Add((path, more.StartsAtMs / 1000.0));
        return files;
    }

    // Each file written out by the recogniser, its lines moved to where its stream started in the call; one result, as one file would give (the minutes and the time are the sums)
    private async Task<SecondTranscriptResult> TranscribeAsync(List<(string Path, double StartsAt)> files, string tag, CancellationToken ct)
    {
        SecondTranscriptResult? total = null;
        foreach (var (path, startsAt) in files)
        {
            var part = await _transcriber.TranscribeAsync(path, tag, ct);
            if (startsAt > 0)
                part = part with { Lines = part.Lines.Select(l => l with { Start = Math.Round(l.Start + startsAt, 2), End = Math.Round(l.End + startsAt, 2) }).ToList() };
            total = total is null ? part : total with
            {
                Lines = total.Lines.Concat(part.Lines).OrderBy(l => l.Start).ToList(), Seconds = Math.Round(total.Seconds + part.Seconds, 1), Ms = total.Ms + part.Ms,
                Channels = Math.Max(total.Channels, part.Channels), Keyterms = total.Keyterms || part.Keyterms,
            };
        }
        return total!;
    }

    // Twilio's recording of the whole call, when it is kept and was placed on the call's timeline: its path, where the call's time zero is in it, and who is heard when
    private (string Path, long Offset, IReadOnlyList<CallSegment> Segments)? WholeFile(CallRecord record)
    {
        if (record.WholeRecording is not { Status: WholeCallRecording.Downloaded, File: { } name, OffsetMs: { } offset } whole)
            return null;
        var path = System.IO.Path.Combine(_recordings.Folder, System.IO.Path.GetFileName(name));
        return File.Exists(path) ? (path, offset, whole.Segments) : null;
    }

    // Why the live transcript may be wrong (null: it is not in doubt). Public for the tests.
    public string? Need(CallRecord record)
    {
        if (_options.Always)
            return "every call";
        if (record.Transfer is { Outcome: "completed" } && record.WholeRecording is { Status: WholeCallRecording.Downloaded })
            return "the call was passed to a person: their part has no live transcript";
        if (record.Collected is { Known.Count: > 0 })
            return "the call saved details";
        var unsure = record.TurnLog.Count(t => t.SttConfidence is { } c && c < _options.MinConfidence);
        return unsure > 0 ? $"{unsure} caller turn(s) recognised with confidence under {_options.MinConfidence.ToString("0.##", Inv)}" : null;
    }

    private async Task<bool?> ExistsAsync(string sid, string tag, CancellationToken ct)
    {
        var found = await _data.QueryAsync(new DataQuery("second transcript exists", _jobs.Connection,
            $"SELECT TOP (1) CallSid FROM {SqlGuard.QuoteTable(_options.Table)} WHERE CallSid = @sid", 1, 5), new Dictionary<string, string?> { ["sid"] = sid }, tag, ct);
        return found.Ok ? found.Rows.Count > 0 : null;
    }

    private static PostCallStageResult Skipped(string why, bool endsChain) =>
        PostCallStageResult.Skipped(new JsonObject { ["v"] = 1, ["skipped"] = why }.ToJsonString(Compact), endsChain);
}
