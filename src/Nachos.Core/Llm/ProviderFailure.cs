using System.ClientModel;
using System.Net;
using System.Text.Json;

namespace Nachos.Core.Llm;

/// <summary>Classifies exceptions from a model provider (chat or embeddings), looking through inner exceptions.</summary>
internal static class ProviderFailure
{
    /// <summary>
    /// True for a failure that retrying later can fix: HTTP 408, 429 or 5xx, a connection error (an
    /// <see cref="HttpRequestException"/> without a status), a <see cref="TimeoutException"/>, or a
    /// <see cref="TaskCanceledException"/> that <paramref name="callerToken"/> did not cause (an HTTP timeout).
    /// </summary>
    public static bool IsTransient(Exception exception, CancellationToken callerToken)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (callerToken.IsCancellationRequested)
        {
            return false;
        }

        for (var current = exception; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                case ClientResultException { Status: > 0 } clientResult:
                    return IsTransientStatus(clientResult.Status);
                case HttpRequestException { StatusCode: { } status }:
                    return IsTransientStatus((int)status);
                case HttpRequestException:
                case TimeoutException:
                case TaskCanceledException:
                    return true;
            }
        }

        return false;
    }

    /// <summary>
    /// True when the provider refused the prompt itself: HTTP 400 whose body carries the error code Azure OpenAI documents
    /// for its content filter, <c>content_filter</c>. A body without that code, or one that cannot be read, is not.
    /// </summary>
    public static bool IsContentFilterRejection(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is ClientResultException { Status: (int)HttpStatusCode.BadRequest } refused)
            {
                return ErrorCode(refused) == "content_filter";
            }
        }

        return false;
    }

    private static string? ErrorCode(ClientResultException refused)
    {
        if (refused.GetRawResponse() is not { } response)
        {
            return null;
        }

        try
        {
            using var body = JsonDocument.Parse(response.Content.ToMemory());
            return body.RootElement.ValueKind == JsonValueKind.Object
                && body.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
                && error.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String
                    ? code.GetString()
                    : null;
        }
        catch (Exception unreadable) when (unreadable is JsonException or InvalidOperationException)
        {
            // Not JSON, or a body the client did not buffer.
            return null;
        }
    }

    /// <summary>
    /// True when an embedding provider refused the request for what it contains: HTTP 400 (which includes content-filter
    /// refusals and inputs over the model's limit), 413 or 422. A setting the model does not support is refused the same
    /// way, so a refusal is of the input only if the generator embeds something else (<see cref="EmbeddingRequests.ProbeText"/>).
    /// A timeout, cancellation or connection error around such a status is not a refusal, and an
    /// <see cref="AggregateException"/> is one only when every exception in it is.
    /// </summary>
    public static bool IsInputRefusal(Exception exception) =>
        !IsAuthorizationFailure(exception) && exception switch
        {
            AggregateException several => several.InnerExceptions.Count > 0 && several.InnerExceptions.All(IsInputRefusal),
            ClientResultException { Status: > 0 } clientResult => IsRefusalStatus(clientResult.Status),
            HttpRequestException { StatusCode: { } status } => IsRefusalStatus((int)status),
            HttpRequestException or TimeoutException or OperationCanceledException => false,
            { InnerException: { } inner } => IsInputRefusal(inner),
            _ => false,
        };

    /// <summary>The HTTP status of the first exception in the chain that carries one, or null.</summary>
    public static int? StatusOf(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        for (var current = exception; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                case ClientResultException { Status: > 0 } clientResult:
                    return clientResult.Status;
                case HttpRequestException { StatusCode: { } status }:
                    return (int)status;
            }
        }

        return null;
    }

    /// <summary>
    /// True for HTTP 401 or 403, or an <c>Azure.Identity.AuthenticationFailedException</c> (a token could not be acquired),
    /// anywhere in the chain. Usually a misconfiguration, so not <see cref="IsTransient"/>; but a new role assignment
    /// also fails this way for minutes until it propagates.
    /// </summary>
    public static bool IsAuthorizationFailure(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (StatusOf(exception) is (int)HttpStatusCode.Unauthorized or (int)HttpStatusCode.Forbidden)
        {
            return true;
        }

        for (var current = exception; current is not null; current = current.InnerException)
        {
            // Matched by name, so Core takes no Azure.Identity dependency; base types cover its subclasses.
            for (var type = current.GetType(); type is not null; type = type.BaseType)
            {
                if (type.FullName == "Azure.Identity.AuthenticationFailedException")
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsRefusalStatus(int status) =>
        status is (int)HttpStatusCode.BadRequest or (int)HttpStatusCode.RequestEntityTooLarge or (int)HttpStatusCode.UnprocessableEntity;

    private static bool IsTransientStatus(int status) =>
        status is (int)HttpStatusCode.RequestTimeout or (int)HttpStatusCode.TooManyRequests or >= 500;
}
