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
using Microsoft.Extensions.DependencyInjection;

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
        services.AddSingleton<PostCallWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<PostCallWorker>());
        services.AddHostedService<RetentionSweeper>();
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
