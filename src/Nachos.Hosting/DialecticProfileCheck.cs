using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Nachos.Core.Configuration;
using Nachos.Core.Dialectic;
using Nachos.Core.Llm;

namespace Nachos.Hosting;

/// <summary>
/// Stops startup when a <c>Nachos:Dialectic:Levels:{Level}:Profile</c>, or a profile it falls back to, is not configured,
/// which would otherwise fail every chat at that level. A host without a chat model uses no profile and is not checked.
/// </summary>
internal sealed class DialecticProfileCheck(IServiceProvider services, IOptions<NachosOptions> options) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (services.GetService<NachosChatClients>() is not { } clients)
        {
            return Task.CompletedTask;
        }

        var errors = new List<string>();
        foreach (var level in Enum.GetValues<ReasoningLevel>())
        {
            if (options.Value.Dialectic.Levels.For(level)?.Profile is not { } profile)
            {
                continue;
            }

            try
            {
                clients.CheckProfile(profile);
            }
            catch (InvalidOperationException error)
            {
                errors.Add($"Nachos:Dialectic:Levels:{level}:Profile: {error.Message}");
            }
        }

        return errors.Count == 0
            ? Task.CompletedTask
            : throw new OptionsValidationException(Options.DefaultName, typeof(NachosOptions), errors);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
