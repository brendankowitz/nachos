using System.ClientModel;
using Azure;
using Nachos.Abstractions;

namespace Nachos.Evals;

/// <summary>
/// The failures of one model call that a run records and carries on from: a provider that failed or gave nothing usable,
/// or a judge reply that cannot be read. Only the category is recorded, never the provider's text.
/// </summary>
internal static class EvalFailure
{
    /// <summary>
    /// The share of a run's answers, or of its conclusion judgments, that may fail before the run exits as failed: past it,
    /// the figures left are not a measure of the run. The results are written either way.
    /// </summary>
    public const double MaxFailedShare = 0.10;

    public const string ProviderUnavailable = "provider-unavailable";
    public const string ProviderError = "provider-error";
    public const string Authentication = "authentication";
    public const string UnusableAnswer = "unusable-answer";
    public const string UnreadableJudgeReply = "unreadable-judge-reply";

    /// <summary>
    /// The category to record <paramref name="ex"/> under; null when it is not a model call's failure. A client that retries
    /// wraps its attempts, so what is not a failure itself is looked through to what it wraps, the last attempt first.
    /// </summary>
    public static string? Category(Exception ex, CancellationToken ct) => ex switch
    {
        ModelAnswerException => UnusableAnswer,
        ServiceUnavailableException or HttpRequestException or TimeoutException => ProviderUnavailable,
        _ when IsProviderTimeout(ex, ct) => ProviderUnavailable,
        ClientResultException or RequestFailedException => ProviderError,
        _ when IsAzureAuthenticationFailure(ex) => Authentication,
        AggregateException many => many.InnerExceptions.Reverse().Select(inner => Category(inner, ct))
            .FirstOrDefault(category => category is not null),
        _ => ex.InnerException is { } inner ? Category(inner, ct) : null,
    };

    /// <summary>Whether the failed share is too large for the run's figures to mean anything.</summary>
    public static bool TooMany(int failed, int total) => failed > total * MaxFailedShare;

    /// <summary>
    /// A cancellation the run did not ask for: how HttpClient, under the SDKs' pipelines, reports a provider call that timed
    /// out (a <see cref="TaskCanceledException"/>, not a <see cref="TimeoutException"/>). One the caller asked for is not a
    /// failure, and propagates.
    /// </summary>
    public static bool IsProviderTimeout(Exception ex, CancellationToken ct) =>
        ex is OperationCanceledException && !ct.IsCancellationRequested;

    /// <summary>
    /// <c>Azure.Identity.AuthenticationFailedException</c>, or <c>CredentialUnavailableException</c> derived from it.
    /// Azure.Identity and newer Azure.Core each define the type, and a credential throws its own assembly's, so it is
    /// matched by name.
    /// </summary>
    public static bool IsAzureAuthenticationFailure(Exception ex)
    {
        for (var type = ex.GetType(); type is not null; type = type.BaseType)
        {
            if (type.FullName == "Azure.Identity.AuthenticationFailedException")
            {
                return true;
            }
        }

        return false;
    }
}
