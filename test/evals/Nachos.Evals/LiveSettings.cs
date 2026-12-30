using Microsoft.Extensions.Configuration;

namespace Nachos.Evals;

/// <summary>
/// A live run's Azure OpenAI settings, which exist only once <see cref="LiveGuard"/> passed: the approval and every setting.
/// The runner selects the live AI from these alone, so no code path reaches Azure without both checks.
/// </summary>
internal sealed class LiveSettings
{
    private LiveSettings(Uri endpoint, string chatDeployment, string embeddingDeployment)
    {
        Endpoint = endpoint;
        ChatDeployment = chatDeployment;
        EmbeddingDeployment = embeddingDeployment;
    }

    public Uri Endpoint { get; }

    public string ChatDeployment { get; }

    public string EmbeddingDeployment { get; }

    /// <summary>The approved settings; null, with every reason in <paramref name="refusals"/>, when live mode must not start.</summary>
    /// <param name="approval">The value of <see cref="LiveGuard.ApprovalVariable"/>.</param>
    public static LiveSettings? Approve(string? approval, IConfiguration configuration, out IReadOnlyList<string> refusals)
    {
        refusals = LiveGuard.Refusals(approval, configuration);
        return refusals.Count > 0
            ? null
            : new LiveSettings(
                LiveGuard.Endpoint(configuration[LiveGuard.EndpointSetting]!)!,
                configuration[LiveGuard.ChatDeploymentSetting]!,
                configuration[LiveGuard.EmbeddingDeploymentSetting]!);
    }
}