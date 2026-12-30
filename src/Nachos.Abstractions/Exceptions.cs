using Nachos.Abstractions.Contracts;

namespace Nachos.Abstractions;

/// <summary>Base of every domain error. The API layer maps each subtype to an HTTP status.</summary>
public abstract class NachosException : Exception
{
    protected NachosException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>The addressed resource does not exist (404).</summary>
public sealed class NotFoundException : NachosException
{
    public NotFoundException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>The request conflicts with current state (409).</summary>
public sealed class ConflictException : NachosException
{
    public ConflictException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>A domain rule rejected the input (422 with <c>{"detail":"..."}</c>).</summary>
public sealed class NachosValidationException : NachosException
{
    public NachosValidationException(string detail, Exception? innerException = null)
        : base(detail, innerException)
    {
        Detail = detail;
    }

    public string Detail { get; }
}

/// <summary>The request shape is invalid (422 with the HTTPValidationError body).</summary>
public sealed class RequestValidationException : NachosException
{
    public RequestValidationException(IReadOnlyList<ValidationError> errors, Exception? innerException = null)
        : base("Request validation failed.", innerException)
    {
        Errors = errors;
    }

    public IReadOnlyList<ValidationError> Errors { get; }

    /// <summary>
    /// The 422 for a documented option whose feature this version lacks, located at <paramref name="location"/>; its
    /// last element names the option. Rejecting fails closed where ignoring would change the meaning of the request.
    /// </summary>
    public static RequestValidationException Unsupported(IReadOnlyList<object> location) =>
        new([new ValidationError(location, location[^1] + " is not supported in this Nachos version", "unsupported")]);
}

/// <summary>Authentication or scope failure (401).</summary>
public sealed class AuthException : NachosException
{
    public AuthException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// A service the request depends on is missing or unavailable, such as the embedding model a semantic read needs (503).
/// The message says what is missing.
/// </summary>
public sealed class ServiceUnavailableException : NachosException
{
    /// <param name="retryAfter">
    /// When the service is expected back (sent as <c>Retry-After</c>); null when it is missing rather than briefly down,
    /// so retrying soon will not help.
    /// </param>
    public ServiceUnavailableException(string message, Exception? innerException = null, TimeSpan? retryAfter = null)
        : base(message, innerException)
    {
        RetryAfter = retryAfter;
    }

    public TimeSpan? RetryAfter { get; }
}

/// <summary>
/// The model replied, but not with an answer that can be returned: filtered, blank, or a structured answer cut short (502).
/// The message holds no model text.
/// </summary>
public sealed class ModelAnswerException : NachosException
{
    public ModelAnswerException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// An Idempotency-Key was reused with a different request (422). Its problem <c>type</c> is
/// <see cref="ProblemTypes.IdempotencyKeyReused"/>.
/// </summary>
public sealed class IdempotencyKeyReusedException : NachosException
{
    public IdempotencyKeyReusedException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Thrown by a store when an <see cref="Domain.IdempotencyWrite"/> key already has an unexpired record.
/// Callers use it to detect a lost race and replay the stored response; it is never surfaced over HTTP.
/// </summary>
public sealed class IdempotencyDuplicateException : NachosException
{
    public IdempotencyDuplicateException(string key, Exception? innerException = null)
        : base($"Idempotency key '{key}' already exists.", innerException)
    {
        Key = key;
    }

    public string Key { get; }
}

/// <summary>
/// Thrown by a write made under a <see cref="Domain.WorkLease"/> that is no longer held: it was completed, failed or released, or
/// another owner reclaimed the unit after it expired. Nothing was written. Never surfaced over HTTP.
/// </summary>
public sealed class LeaseLostException : NachosException
{
    public LeaseLostException(string workUnitKey, Exception? innerException = null)
        : base($"The lease on work unit '{workUnitKey}' is no longer held; nothing was written.", innerException)
    {
        WorkUnitKey = workUnitKey;
    }

    public string WorkUnitKey { get; }
}
