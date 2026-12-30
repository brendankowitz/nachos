using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Nachos.Core.Configuration;
using Nachos.Core.Deriver;
using Nachos.Core.Dialectic;
using Nachos.Core.Dreaming;
using Nachos.Core.Llm;
using Nachos.Core.Summarizer;

namespace Nachos.Hosting;

/// <summary>
/// Stops startup when a <c>Nachos:Dialectic:Levels:{Level}:Profile</c> or an <c>Llm:Agents:{agent}</c> entry of the
/// dialectic, deriver, summarizer or a dream specialist, or a profile it falls back to, is not configured, which would otherwise fail every
/// call that uses it. A host without a chat model uses no profile and is not checked.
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
        foreach (var agent in (string[])
            [DialecticService.AgentName, DeriverService.AgentName, SummarizerService.AgentName, .. DreamAgentLoop.Agents])
        {
            Check($"Llm:Agents:{agent}", () => clients.CheckAgent(agent));
        }

        foreach (var level in Enum.GetValues<ReasoningLevel>())
        {
            if (options.Value.Dialectic.Levels.For(level)?.Profile is not { } profile)
            {
                continue;
            }

            Check($"Nachos:Dialectic:Levels:{level}:Profile", () => clients.CheckProfile(profile));
        }

        return errors.Count == 0
            ? Task.CompletedTask
            : throw new OptionsValidationException(Options.DefaultName, typeof(NachosOptions), errors);

        void Check(string setting, Action check)
        {
            try
            {
                check();
            }
            catch (InvalidOperationException error)
            {
                errors.Add($"{setting}: {error.Message}");
            }
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
