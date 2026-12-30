using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Nachos.Core.Configuration;
using Nachos.Core.Dialectic;
using Nachos.Core.Dialectic.Tools;
using Nachos.Core.Tokens;

namespace Nachos.Hosting;

/// <summary>
/// Stops startup when <c>Nachos:Dialectic:MaxInputTokens</c> is below its floor (D22,
/// <see cref="DialecticService.MinimumInputTokens"/>): below it, a request whose custom instructions and own text are
/// within their limits could still fail to fit.
/// </summary>
/// <remarks>
/// A hosted service rather than an options validator: it runs after options validation, and the tools it measures are
/// resolved through services that read the options, which a validator would re-enter. The tools are scoped, so they are
/// resolved from one scope of their own.
/// </remarks>
internal sealed class DialecticInputFloorCheck(
    IServiceScopeFactory scopes, ITokenCounter tokenCounter, IOptions<NachosOptions> options) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;
        long floor;
        await using (var scope = scopes.CreateAsyncScope())
        {
            floor = DialecticService.MinimumInputTokens(
                tokenCounter, [.. scope.ServiceProvider.GetServices<IDialecticTool>()], settings);
        }

        if (settings.Dialectic.MaxInputTokens < floor)
        {
            throw new OptionsValidationException(Options.DefaultName, typeof(NachosOptions),
            [
                string.Create(CultureInfo.InvariantCulture,
                    $"Nachos:Dialectic:MaxInputTokens is {settings.Dialectic.MaxInputTokens}, below its floor of {floor} tokens: the largest fixed dialectic request over every reasoning level, plus twice Nachos:Deriver:MaxCustomInstructionsTokens ({settings.Deriver.MaxCustomInstructionsTokens}) and 1,000 tokens for the request's own text. Raise Nachos:Dialectic:MaxInputTokens or lower Nachos:Deriver:MaxCustomInstructionsTokens."),
            ]);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
