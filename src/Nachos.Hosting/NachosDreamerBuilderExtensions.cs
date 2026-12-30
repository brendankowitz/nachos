using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Nachos.Abstractions.Domain;
using Nachos.Core.Dreaming;
using Nachos.Core.Llm;
using Nachos.Core.Tokens;
using Nachos.Core.Worker;
using Nachos.Hosting;

namespace Microsoft.Extensions.DependencyInjection;

public static class NachosDreamerBuilderExtensions
{
    /// <summary>
    /// Runs dreams in this host: the dream scheduler (<see cref="DreamScheduler"/>, one instance serving as the hosted service
    /// and as the <see cref="IDreamTrigger"/> the deriver pokes) and the <see cref="DreamHandler"/> that runs leased dream
    /// items, dispatching each to the <see cref="IDreamRun"/> keyed by its <see cref="DreamType"/> (<see cref="OmniDream"/>
    /// for <see cref="DreamType.Omni"/>, <see cref="CardRefreshDream"/> for <see cref="DreamType.CardRefresh"/>). The dream
    /// agents need a chat client (<c>UseChatClient</c>, <c>UseAzureOpenAI</c> or <c>UseFakeAI</c>). <see cref="DreamOptions"/>
    /// bind from <c>Dream</c> and are validated at host start, like <see cref="ReconcilerOptions.DreamHistoryRetention"/> from
    /// <c>Reconciler</c>. Calling it again is harmless.
    /// </summary>
    public static NachosBuilder AddDreamer(this NachosBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddOptions<DreamOptions>()
            .BindConfiguration("Dream")
            .Validate(o => o.MinNewExplicit >= 1, "Dream:MinNewExplicit must be positive.")
            .Validate(o => o.IdleMinutes >= 1, "Dream:IdleMinutes must be positive.")
            .Validate(
                o => o.MinIntervalHours >= 1 && o.MinIntervalHours <= TimeSpan.MaxValue.TotalHours,
                $"Dream:MinIntervalHours must be from 1 to {(long)TimeSpan.MaxValue.TotalHours}, the longest TimeSpan in hours.")
            .Validate(
                o => o.ScanIntervalSeconds is >= 1 and <= DreamOptions.MaxScanIntervalSeconds,
                $"Dream:ScanIntervalSeconds must be from 1 to {DreamOptions.MaxScanIntervalSeconds}, so that its longest failure wait fits the timer.")
            .Validate(
                o => o.CandidateBatchSize is >= 1 and <= DreamOptions.MaxCandidateBatchSize,
                $"Dream:CandidateBatchSize must be from 1 to {DreamOptions.MaxCandidateBatchSize}.")
            .Validate(
                o => o.MaxToolRounds is >= 1 and <= DreamOptions.ToolRoundsLimit,
                $"Dream:MaxToolRounds must be from 1 to {DreamOptions.ToolRoundsLimit}.")
            .Validate(
                o => o.MaxToolCallsPerRound is >= 1 and <= DreamOptions.ToolCallsPerRoundLimit,
                $"Dream:MaxToolCallsPerRound must be from 1 to {DreamOptions.ToolCallsPerRoundLimit}.")
            .Validate(
                o => o.MaxInputTokens >= 1 && o.MaxDeletionsPerSpecialist >= 1,
                "Dream:MaxInputTokens and Dream:MaxDeletionsPerSpecialist must be positive.")
            .Validate(o => o.MaxTargetsPerReplacement >= 1, "Dream:MaxTargetsPerReplacement must be positive.")
            .Validate(o => o.MaxCardRemovalsPerRun >= 1, "Dream:MaxCardRemovalsPerRun must be positive.")
            .ValidateOnStart();
        // Dreams read this one reconciler option when they commit, so a host that only dreams binds and validates it too.
        builder.Services.AddOptions<ReconcilerOptions>()
            .BindConfiguration("Reconciler")
            .Validate(o => o.DreamHistoryRetention >= TimeSpan.Zero, "Reconciler:DreamHistoryRetention must not be negative.")
            .ValidateOnStart();
        DreamSchedulerRegistration.AddDreamScheduler(builder.Services);
        // A factory, so the chat model is resolved when a dream first runs instead of being required by start-up validation:
        // a host that keeps these registrations without a chat model (an API host whose work handlers, DreamHandler among
        // them, were removed) still starts. A worker host needs the chat model anyway, for the Deriver it registers.
        builder.Services.TryAddSingleton(provider => new DreamAgentLoop(
            provider.GetRequiredService<NachosChatClients>(),
            provider.GetRequiredService<ITokenCounter>(),
            provider.GetRequiredService<IOptions<DreamOptions>>()));
        builder.Services.TryAddScoped<DreamToolset>();
        builder.Services.TryAddScoped<DeductionSpecialist>();
        builder.Services.TryAddScoped<InductionSpecialist>();
        builder.Services.TryAddScoped<CardRefreshSpecialist>();
        builder.Services.TryAddKeyedScoped<IDreamRun, OmniDream>(DreamType.Omni);
        builder.Services.TryAddKeyedScoped<IDreamRun, CardRefreshDream>(DreamType.CardRefresh);
        builder.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IWorkHandler, DreamHandler>());
        return builder;
    }
}
