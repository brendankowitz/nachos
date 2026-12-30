using Microsoft.Extensions.Configuration;

namespace Nachos.Evals;

/// <summary>
/// The gate in front of live mode, checked before anything is built, so a refused run makes no network call. Only
/// <c>evals-live.yml</c>, running in the owner-approved <c>azure-live</c> environment, sets the approval; agents never do.
/// A run gets past it only as <see cref="LiveSettings.Approve"/>, whose settings are the only way the runner selects Azure.
/// </summary>
internal static class LiveGuard
{
    public const string ApprovalVariable = "NACHOS_EVALS_LIVE_APPROVED";
    public const string ApprovalValue = "azure-live";
    public const string EndpointSetting = "AzureOpenAI:Endpoint";
    public const string ChatDeploymentSetting = "AzureOpenAI:ChatDeployment";
    public const string EmbeddingDeploymentSetting = "AzureOpenAI:EmbeddingDeployment";

    private static readonly string[] RequiredSettings = [EndpointSetting, ChatDeploymentSetting, EmbeddingDeploymentSetting];

    /// <summary>Every reason live mode must not start; empty when it may. Each check stands on its own.</summary>
    /// <param name="approval">The value of <see cref="ApprovalVariable"/>, which must equal <see cref="ApprovalValue"/> exactly.</param>
    public static IReadOnlyList<string> Refusals(string? approval, IConfiguration configuration)
    {
        var refusals = new List<string>();
        // Separate messages, so a run that never read the variable cannot pass for one that read a wrong value. The value
        // itself is not echoed: it is what the gate protects.
        if (string.IsNullOrEmpty(approval))
        {
            refusals.Add($"{ApprovalVariable} is not set: live runs go through the owner-gated evals-live.yml workflow only.");
        }
        else if (!string.Equals(approval, ApprovalValue, StringComparison.Ordinal))
        {
            refusals.Add($"{ApprovalVariable} is set but is not the approval value: live runs go through the owner-gated evals-live.yml workflow only.");
        }

        foreach (var setting in RequiredSettings)
        {
            if (string.IsNullOrWhiteSpace(configuration[setting]))
            {
                refusals.Add($"{setting} is not set.");
            }
        }

        if (configuration[EndpointSetting] is { } endpoint && !string.IsNullOrWhiteSpace(endpoint) && Endpoint(endpoint) is null)
        {
            refusals.Add($"{EndpointSetting} '{endpoint}' is not an absolute https URI.");
        }

        return refusals;
    }

    /// <summary>The endpoint as an absolute https URI, or null when it is not one.</summary>
    public static Uri? Endpoint(string endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? uri : null;
}