using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using IVRAgent.Application.Abstractions;
using IVRAgent.Application.Options;

namespace IVRAgent.Voice.Calls;

// The last stage: the price Twilio really charged. A call's price is worked out some minutes after it ends, so the stage waits for it (up to the post-call wait). It adds up the
// call, the calls made from it (the leg to a person) and, on the dev phone, the browser's call, writes the total to TwilioPriceUsd (Data/sql/20-twilio-price.sql) and corrects the
// call's EstimatedCostUsd: the estimate for those minutes goes, Twilio's price takes its place. Everything else in the estimate stays. Nothing here can fail a call or another stage;
// a price that never comes leaves the estimate as it was. Reading Twilio's call records costs nothing.
public sealed class TwilioPriceStage : IPostCallStage
{
    public static readonly TimeSpan Retry = TimeSpan.FromSeconds(30);

    private readonly CallStore _calls;
    private readonly ITwilioCalls _twilio;
    private readonly IDataAccess _data;
    private readonly CallHistoryOptions _history;
    private readonly ILogger<TwilioPriceStage> _logger;

    public TwilioPriceStage(CallStore calls, ITwilioCalls twilio, IDataAccess data, IOptions<AgentOptions> options, ILogger<TwilioPriceStage> logger)
    {
        _calls = calls;
        _twilio = twilio;
        _data = data;
        _history = options.Value.CallHistory;
        _logger = logger;
    }

    public string Name => PostCallStageNames.TwilioPrice;
    public bool Enabled => _history.Enabled && SqlGuard.IsTableName(_history.Table) && _twilio.Ready;

    public async Task<PostCallStageResult> RunAsync(PostCallStageContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var sid = context.Job.CallSid;
        var tag = CallTrace.Tag(sid);
        if (!Enabled)
            return Skipped("the call history or the Twilio account is not set");
        var saved = _calls.ReadSaved(sid);
        if (saved.Record is not { } record)
            return Skipped("the call's record is not there: " + saved.Problem);

        var table = SqlGuard.QuoteTable(_history.Table);
        var row = await _data.QueryAsync(new DataQuery("twilio price row", _history.Connection, $"SELECT EstimatedCostUsd, TwilioPriceUsd FROM {table} WHERE CallSid = @sid", 1, 5),
            new Dictionary<string, string?> { ["sid"] = sid }, tag, ct);
        if (!row.Ok)
        {
            if (row.Error?.Contains("TwilioPriceUsd", StringComparison.OrdinalIgnoreCase) == true)
                return Skipped("the column TwilioPriceUsd is not there (run Data/sql/20-twilio-price.sql)");
            throw new InvalidOperationException("the call history row could not be read: " + row.Error);
        }
        if (row.Rows.Count == 0)
            return Skipped("the call has no row in the call history");
        if (!string.IsNullOrEmpty(row.Rows[0].GetValueOrDefault("TwilioPriceUsd")))
            return Skipped("the price is already there");
        decimal? estimated = decimal.TryParse(row.Rows[0].GetValueOrDefault("EstimatedCostUsd"), NumberStyles.Number, CultureInfo.InvariantCulture, out var e) ? e : null;

        var calls = new List<string> { sid };
        if (record.WebPhone?.BrowserCallSid is { Length: > 0 } browser)
            calls.Add(browser);
        var price = await _twilio.PriceAsync(calls, tag, ct);
        if (price is null)
        {
            if (!context.WaitExpired)
                return PostCallStageResult.Wait("Twilio's price for the call", Retry);
            _logger.LogWarning("POSTCALL [{Tag}] Twilio gave no price for the call: the estimate stays", tag);
            return Skipped("Twilio gave no price in time: the estimate stays");
        }

        var actual = Math.Round(price.Total, 5);
        var set = new Dictionary<string, object?> { ["TwilioPriceUsd"] = actual };
        decimal? corrected = null;
        if (estimated is { } before)
        {
            var parts = CallHistoryRow.TwilioParts(_history.Rates, record);
            corrected = Math.Max(0, Math.Round(before - parts.Voice + actual, 5));
            set["EstimatedCostUsd"] = corrected;
        }
        // only a row with no price yet: a second run changes nothing
        var done = await _data.UpdateWhereAsync(_history.Connection, _history.Table, set, new Dictionary<string, object?> { ["CallSid"] = sid, ["TwilioPriceUsd"] = null }, tag, ct);
        if (!done.Ok)
            throw new InvalidOperationException("the price could not be saved: " + done.Error);
        _logger.LogInformation("POSTCALL [{Tag}] Twilio price {Price} USD for {Calls} call(s); estimate {Before} -> {After}", tag, actual, price.Calls, estimated, corrected);
        return PostCallStageResult.Done(new JsonObject { ["v"] = 1, ["twilioPriceUsd"] = actual, ["calls"] = price.Calls, ["estimateBefore"] = estimated, ["estimateAfter"] = corrected }.ToJsonString());
    }

    private static PostCallStageResult Skipped(string why) =>
        PostCallStageResult.Skipped(new JsonObject { ["v"] = 1, ["skipped"] = why }.ToJsonString());
}
