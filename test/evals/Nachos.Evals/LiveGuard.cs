using Microsoft.Extensions.Configuration;

namespace Nachos.Evals;

/// <summary>
/// The gate in front of live mode, checked before anything is built, so a refused run makes no network call. Only
/// <c>evals-live.yml</c>, running in the owner-approved <c>azure-live</c> environment, sets the approval; agents never do.
/// </summary>
internal static class LiveGuard
{
    public const string ApprovalVariable = "NACHOS_EVALS_LIVE_APPROVED";
    public const string ApprovalValue = "azure-live";

    private static readonly string[] RequiredSettings = ["AzureOpenAI:Endpoint", "AzureOpenAI:ChatDeployment", "AzureOpenAI:EmbeddingDeployment"];

    /// <summary>Every reason live mode must not start; empty when it may. Each check stands on its own.</summary>
    /// <param name="approval">The value of <see cref="ApprovalVariable"/>, which must equal <see cref="ApprovalValue"/> exactly.</param>
    public static IReadOnlyList<string> Refusals(string? approval, IConfiguration configuration)
    {
        var refusals = new List<string>();
        if (!string.Equals(approval, ApprovalValue, StringComparison.Ordinal))
        {
            refusals.Add($"{ApprovalVariable} is not '{ApprovalValue}': live runs go through the owner-gated evals-live.yml workflow only.");
        }

        foreach (var setting in RequiredSettings)
        {
            if (string.IsNullOrWhiteSpace(configuration[setting]))
            {
                refusals.Add($"{setting} is not set.");
            }
        }

        return refusals;
    }
}
