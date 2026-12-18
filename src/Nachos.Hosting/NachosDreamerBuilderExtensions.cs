using Nachos.Core.Dreaming;
using Nachos.Hosting;

namespace Microsoft.Extensions.DependencyInjection;

public static class NachosDreamerBuilderExtensions
{
    /// <summary>
    /// Runs the dream scheduler in this host (<see cref="DreamScheduler"/>, one instance serving as the hosted service and as the
    /// <see cref="IDreamTrigger"/> the deriver pokes). <see cref="DreamOptions"/> bind from <c>Dream</c> and are validated at
    /// host start. Calling it again is harmless.
    /// </summary>
    public static NachosBuilder AddDreamer(this NachosBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddOptions<DreamOptions>()
            .BindConfiguration("Dream")
            .Validate(o => o.MinNewExplicit >= 1, "Dream:MinNewExplicit must be positive.")
            .Validate(
                o => o.IdleMinutes is >= 1 and <= DreamOptions.IdleMinutesLimit,
                $"Dream:IdleMinutes must be from 1 to {DreamOptions.IdleMinutesLimit}.")
            .Validate(
                o => o.MinIntervalHours is >= 1 and <= DreamOptions.MinIntervalHoursLimit,
                $"Dream:MinIntervalHours must be from 1 to {DreamOptions.MinIntervalHoursLimit}.")
            .Validate(
                o => o.ScanIntervalSeconds is >= 1 and <= DreamOptions.ScanIntervalSecondsLimit,
                $"Dream:ScanIntervalSeconds must be from 1 to {DreamOptions.ScanIntervalSecondsLimit}.")
            .Validate(
                o => o.CandidateBatchSize is >= 1 and <= DreamOptions.MaxCandidateBatchSize,
                $"Dream:CandidateBatchSize must be from 1 to {DreamOptions.MaxCandidateBatchSize}.")
            .Validate(
                o => o.MaxToolRounds is >= 1 and <= DreamOptions.ToolRoundsLimit,
                $"Dream:MaxToolRounds must be from 1 to {DreamOptions.ToolRoundsLimit}.")
            .Validate(
                o => o.MaxInputTokens >= 1 && o.MaxDeletionsPerSpecialist >= 1,
                "Dream:MaxInputTokens and Dream:MaxDeletionsPerSpecialist must be positive.")
            .ValidateOnStart();
        DreamSchedulerRegistration.AddDreamScheduler(builder.Services);
        return builder;
    }
}
