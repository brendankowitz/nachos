using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.WebUtilities;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Api.Json;
using Nachos.Core.Llm;

namespace Nachos.Api.Errors;

internal sealed partial class NachosExceptionHandler(ILogger<NachosExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken cancellationToken)
    {
        if (context.RequestAborted.IsCancellationRequested)
        {
            // Nothing can be written. Handled all the same: the framework logs an unhandled exception whole, message
            // included.
            ServerFailure(logger, FailureTypes.Of(exception), FailureTypes.StatusOf(exception), FailureTypes.FramesOf(exception));
            return true;
        }
        var status = exception switch
        {
            NotFoundException => 404,
            ConflictException => 409,
            RequestValidationException or NachosValidationException or IdempotencyKeyReusedException => 422,
            AuthException => 401,
            ModelAnswerException => 502,
            ServiceUnavailableException => 503,
            BadHttpRequestException badRequest => badRequest.StatusCode,
            _ => 500,
        };
        context.Response.StatusCode = status;
        var title = ReasonPhrases.GetReasonPhrase(status);
        if (exception is RequestValidationException validation)
        {
            await context.Response.WriteAsJsonAsync(
                new ValidationErrorResponse(validation.Errors, "about:blank", title, status),
                NachosJsonContext.Default.ValidationErrorResponse, cancellationToken: cancellationToken);
        }
        else
        {
            if (status == 500)
            {
                ServerFailure(logger, FailureTypes.Of(exception), FailureTypes.StatusOf(exception), FailureTypes.FramesOf(exception));
            }
            else if (status == 502)
            {
                UnusableModelAnswer(logger, FailureTypes.Of(exception), FailureTypes.StatusOf(exception));
            }
            else if (status == 503)
            {
                ServiceUnavailable(logger, FailureTypes.Of(exception), FailureTypes.StatusOf(exception));
                if (exception is ServiceUnavailableException { RetryAfter: { } retryAfter })
                {
                    context.Response.Headers.RetryAfter =
                        ((long)Math.Ceiling(retryAfter.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
                }
            }
            var detail = status switch
            {
                500 => "An unexpected error occurred.",
                502 => "The model returned no usable answer.",
                _ => exception.Message,
            };
            var type = exception is IdempotencyKeyReusedException ? ProblemTypes.IdempotencyKeyReused : "about:blank";
            await context.Response.WriteAsJsonAsync(new ErrorResponse(detail, type, title, status),
                NachosJsonContext.Default.ErrorResponse, cancellationToken: cancellationToken);
        }
        return true;
    }

    public static Task WriteStatusAsync(HttpContext context, int status) =>
        context.Response.WriteAsJsonAsync(
            new ErrorResponse(ReasonPhrases.GetReasonPhrase(status), "about:blank", ReasonPhrases.GetReasonPhrase(status), status),
            NachosJsonContext.Default.ErrorResponse, cancellationToken: context.RequestAborted);

    // Not the exception: a model provider's message can echo what it was sent, and any request may reach a provider.
    [LoggerMessage(Level = LogLevel.Error,
        Message = "Unhandled Nachos request failure. Failure: {Failure}; provider status: {Status}.\n{Frames}")]
    private static partial void ServerFailure(ILogger logger, string failure, string status, string frames);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "A Nachos request failed because the model's reply was no answer. Failure: {Failure}; provider status: {Status}.")]
    private static partial void UnusableModelAnswer(ILogger logger, string failure, string status);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "A Nachos request failed because a service it depends on is unavailable. Failure: {Failure}; provider status: {Status}.")]
    private static partial void ServiceUnavailable(ILogger logger, string failure, string status);
}
