using IVRAgent.Application.Abstractions;
using IVRAgent.Application.Dashboard;
using IVRAgent.Application.Options;
using IVRAgent.Application.Runtime;
using IVRAgent.Voice.Brain;
using IVRAgent.Voice.Calls;
using IVRAgent.Voice.Dashboard;
using IVRAgent.Voice.Flows;
using IVRAgent.Voice.Knowledge;
using IVRAgent.Voice.Listen;
using IVRAgent.Voice.Llm;
using IVRAgent.Voice.Phone;
using IVRAgent.Voice.Session;
using IVRAgent.Voice.Speak;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace IVRAgent.Voice;

public static class DependencyInjection
{
    public static IServiceCollection AddVoiceRuntime(this IServiceCollection services)
    {
        services.AddSingleton<IFluxSocketFactory, ClientWebSocketFluxSocketFactory>();
        services.AddSingleton<FluxStt>();
        services.AddSingleton<IAuraSocketFactory, ClientWebSocketAuraSocketFactory>();
        services.AddTransient<IChatStreamer>(sp => sp.GetRequiredService<OpenAiChat>());
        services.AddSingleton<ISubmissionStore, FileSubmissionStore>();
        services.AddSingleton<FlowStore>();
        services.AddSingleton<IFlowLookup>(sp => sp.GetRequiredService<FlowStore>());
        services.AddSingleton<RecordingStore>();
        services.AddSingleton<CallStore>();
        services.AddSingleton<PostCallJobs>();
        services.AddSingleton<IPostCallStage, InputsStage>();
        services.AddSingleton<PostCallInstructionsFile>();
        services.AddSingleton<CallReviewer>();
        services.AddSingleton<PostCallRunner>();
        services.AddSingleton<ReviewGate>();
        services.AddSingleton<IPostCallStage, WholeRecordingStage>();
        services.AddSingleton<IPostCallStage, SecondTranscriptStage>();
        services.AddSingleton<IPostCallStage, AnalysisStage>();
        services.AddSingleton<IPostCallStage, TwilioPriceStage>();
        services.AddSingleton<PostCallWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<PostCallWorker>());
        services.AddHostedService<RetentionSweeper>();
        services.AddSingleton(sp =>
        {
            // the fixed reports of Data/reports.json; a file that is missing or wrong switches them off, it does not stop the app
            var file = Path.Combine(sp.GetRequiredService<IHostEnvironment>().ContentRootPath, "Data", "reports.json");
            try
            {
                return Reports.ReportCatalog.Load(file);
            }
            catch (Exception ex)
            {
                sp.GetRequiredService<ILogger<Reports.ReportCatalog>>().LogError("REPORTS are off: {File} cannot be used: {Error}", file, ex.Message);
                return Reports.ReportCatalog.Empty;
            }
        });
        // the look of every mail (Data/mail); it carries the agent's name
        services.AddSingleton(sp =>
        {
            var agent = sp.GetRequiredService<IOptionsMonitor<AgentOptions>>();
            var mail = sp.GetRequiredService<IOptionsMonitor<MailOptions>>();
            return new Mail.MailLayout(Path.Combine(sp.GetRequiredService<IHostEnvironment>().ContentRootPath, "Data", "mail"),
                () => agent.CurrentValue.Name is { Length: > 0 } name ? name : mail.CurrentValue.Accounts.Values.Select(a => a.FromName).FirstOrDefault(n => n.Length > 0) ?? "");
        });
        services.AddSingleton<Reports.ReportMail>();
        services.AddSingleton(sp =>
        {
            // what can be reported (Data/issues.json), treated like the reports file
            var file = Path.Combine(sp.GetRequiredService<IHostEnvironment>().ContentRootPath, "Data", "issues.json");
            try
            {
                return Issues.IssueCatalog.Load(file);
            }
            catch (Exception ex)
            {
                sp.GetRequiredService<ILogger<Issues.IssueCatalog>>().LogError("ISSUES are off: {File} cannot be used: {Error}", file, ex.Message);
                return Issues.IssueCatalog.Empty;
            }
        });
        services.AddSingleton(sp =>
        {
            var configuration = sp.GetRequiredService<IConfiguration>();
            return new Issues.IssueDesk(sp.GetRequiredService<IDataAccess>(), sp.GetRequiredService<IMailSender>(), sp.GetRequiredService<IOptionsMonitor<MailOptions>>(),
                sp.GetRequiredService<Issues.IssueCatalog>(), name => !string.IsNullOrWhiteSpace(configuration.GetConnectionString(name)),
                sp.GetRequiredService<ILogger<Issues.IssueDesk>>(), sp.GetRequiredService<Mail.MailLayout>());
        });
        services.AddHostedService<Reports.ReportMailWorker>();
        services.AddSingleton<CallHistoryWriter>();
        services.AddSingleton<SpeechCache>();   // fixed-line audio shared across calls
        services.AddSingleton<CallSessionFactory>();
        services.AddSingleton<CallLimiter>();
        services.AddSingleton<TransferNotes>();
        services.AddSingleton<ServiceCredit>();
        services.AddSingleton<WebPhoneHandover>();
        services.AddSingleton<ICallReadStore, CallReadStoreAdapter>();
        services.AddSingleton<IRecordingReadStore, RecordingReadStoreAdapter>();
        services.AddSingleton<IFlowReadStore, FlowReadStoreAdapter>();
        return services;
    }
}
