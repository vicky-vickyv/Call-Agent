using System.Net.Http.Headers;
using IVRAgent.Application.Dashboard;
using IVRAgent.Application.Options;
using IVRAgent.Application.Runtime;
using IVRAgent.Infrastructure.Diagnostics;
using Microsoft.Extensions.Options;

namespace IVRAgent.Infrastructure.Dashboard;

public sealed class DashboardHealthMonitor : IDashboardHealthMonitor
{
    private readonly TwilioPing _twilio;
    private readonly IDashboardHistoryReader _history;
    private readonly HttpClient _openAiHttp;
    private readonly OpenAiOptions _openAi;
    private readonly ServiceCredit _credit;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTimeOffset _checkedAt;
    private DashboardHealthSnapshot? _cached;

    public DashboardHealthMonitor(TwilioPing twilio, IDashboardHistoryReader history, IHttpClientFactory clients,
        IOptions<OpenAiOptions> openAi, ServiceCredit credit)
    {
        _twilio = twilio;
        _history = history;
        _openAiHttp = clients.CreateClient("DashboardOpenAI");
        _openAi = openAi.Value;
        _credit = credit;
    }

    public async Task<DashboardHealthSnapshot> GetAsync(CancellationToken ct)
    {
        if (_cached is not null && DateTimeOffset.UtcNow - _checkedAt < TimeSpan.FromSeconds(30)) return _cached;
        await _gate.WaitAsync(ct);
        try
        {
            if (_cached is not null && DateTimeOffset.UtcNow - _checkedAt < TimeSpan.FromSeconds(30)) return _cached;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            var twilioTask = CheckTwilioAsync(timeout.Token);
            var openAiTask = CheckOpenAiAsync(timeout.Token);
            var databaseTask = CheckDatabaseAsync(timeout.Token);
            await Task.WhenAll(twilioTask, openAiTask, databaseTask);
            _cached = new DashboardHealthSnapshot(DateTimeOffset.UtcNow, await twilioTask, await openAiTask, await databaseTask,
                "unknown", "The application does not expose independent Media Stream health.");
            _checkedAt = DateTimeOffset.UtcNow;
            return _cached;
        }
        finally { _gate.Release(); }
    }

    private async Task<HealthItem> CheckTwilioAsync(CancellationToken ct)
    {
        try { var r = await _twilio.PingAsync(ct); return new(r.Ok ? "online" : "offline", r.Ok ? "Account and webhook configuration verified" : "Connectivity check failed"); }
        catch (OperationCanceledException) { return new("offline", "Connectivity check timed out."); }
    }

    private async Task<HealthItem> CheckOpenAiAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_openAi.ApiKey)) return new("unavailable", "API key is not configured.");
        _credit.IsOut(out var outOfCredit);
        if (outOfCredit.Equals("OpenAI", StringComparison.OrdinalIgnoreCase)) return new("degraded", "A recent voice request reported a service or quota issue.");
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "v1/models");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _openAi.ApiKey.Trim());
            using var response = await _openAiHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            return response.IsSuccessStatusCode ? new("online", "OpenAI API accepted the configured credential.") : new("offline", $"OpenAI health check returned HTTP {(int)response.StatusCode}.");
        }
        catch (OperationCanceledException) { return new("offline", "Connectivity check timed out."); }
        catch (HttpRequestException) { return new("offline", "OpenAI API could not be reached."); }
    }

    private async Task<HealthItem> CheckDatabaseAsync(CancellationToken ct)
    {
        try { var ok = await _history.PingAsync(ct); return ok ? new("online", "Database health query succeeded.") : new("offline", "Database query failed or history is not configured."); }
        catch (OperationCanceledException) { return new("offline", "Database health check timed out."); }
    }
}
