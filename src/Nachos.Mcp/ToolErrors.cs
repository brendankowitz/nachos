using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Nachos.Abstractions;

namespace Nachos.Mcp;

/// <summary>Maps a failed tool call to an error result: a short code and, for the caller's own mistakes, the REST detail.</summary>
internal static partial class ToolErrors
{
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> Filter(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next) => async (request, cancellationToken) =>
    {
        try
        {
            return await next(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not McpProtocolException)
        {
            // The caller is gone or withdrew the call: there is no one to give a result to.
            cancellationToken.ThrowIfCancellationRequested();
            // With a status of a refusal and no HttpRequestError the answer came whole.
            if (error is HttpRequestException { HttpRequestError: not HttpRequestError.ConfigurationLimitExceeded } lost &&
                (lost.StatusCode is null or < HttpStatusCode.BadRequest || lost.HttpRequestError != HttpRequestError.Unknown))
            {
                Lost(Logger(request.Services!), request.Params.Name, lost.HttpRequestError, (int?)lost.StatusCode);
            }

            var advice = (request.MatchedPrimitive as McpServerTool)?.Metadata.OfType<IfUnansweredAttribute>().SingleOrDefault()?.Advice;
            if (Map(error, advice) is { } result)
            {
                return result;
            }

            Unexpected(Logger(request.Services!), request.Params.Name, Failures.Describe(error));
            return Internal(advice);
        }
    };

    private static ILogger Logger(IServiceProvider services) =>
        services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ToolErrors).FullName!);

    /// <summary>The result for an expected failure, or null for one that must be logged and hidden.</summary>
    /// <param name="error">The failure.</param>
    /// <param name="advice">For a tool that changes something, what to do when it is open whether the change was made.</param>
    private static CallToolResult? Map(Exception error, string? advice) => error switch
    {
        AuthException => ToolResult.Error("unauthorized", error.Message),
        NotFoundException => ToolResult.Error("not_found", error.Message),
        ConflictException => ToolResult.Error("conflict", error.Message),
        RequestValidationException validation => ToolResult.Error("invalid",
            string.Join("; ", validation.Errors.Select(e => $"{string.Join('.', e.Loc)}: {e.Msg}"))),
        NachosValidationException or IdempotencyKeyReusedException => ToolResult.Error("invalid", error.Message),
        HttpRequestException { HttpRequestError: HttpRequestError.ConfigurationLimitExceeded, StatusCode: HttpStatusCode.ServiceUnavailable } =>
            Unanswered("unavailable", "The server is busy with other large requests.", "Try again.", advice),
        HttpRequestException { HttpRequestError: HttpRequestError.ConfigurationLimitExceeded } => Unanswered("too_large",
            "The answer is too large.", "Ask for less if this tool has arguments that narrow it; the same call will fail again.", advice),
        // The server's own text stays out of every 5xx.
        ServiceUnavailableException or HttpRequestException { StatusCode: HttpStatusCode.ServiceUnavailable } =>
            Unanswered("unavailable", "A service this call depends on is unavailable.", "Try again later.", advice),
        // From Nachos when a model's reply is no answer (blank or filtered); from a gateway when Nachos gave it none.
        HttpRequestException { StatusCode: HttpStatusCode.BadGateway } => Unanswered("unavailable",
            "Nachos, or a service behind it, gave no usable answer.", "Try again; if the call asks a model a question, other words can help.", advice),
        // Refused, but an attempt before this one may have got through.
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } =>
            Unanswered("unavailable", "There are too many requests.", "Try again later.", advice),
        // The attempt's time limit, that of the whole call, and what the server or a gateway says of its own.
        HttpRequestException { InnerException: TimeoutException } or OperationCanceledException { InnerException: TimeoutException }
            or HttpRequestException { StatusCode: HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout } =>
            Unanswered("unavailable", "The answer did not come in time.", "Try again later.", advice),
        // Ids and search_query are the arguments that go in the URL.
        HttpRequestException { StatusCode: HttpStatusCode.RequestUriTooLong } => ToolResult.Error("invalid",
            "The arguments are too long together. Shorten search_query, or the ids if the tool has no search_query."),
        // With another HttpRequestError the reason of the refusal was lost, and the message is the client's own.
        HttpRequestException { StatusCode: >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError, HttpRequestError: HttpRequestError.Unknown } =>
            ToolResult.Error("invalid", error.Message),
        HttpRequestException { StatusCode: >= HttpStatusCode.InternalServerError } => Internal(advice),
        // No connection, one that broke, or a redirect, which is not followed.
        HttpRequestException => Unanswered("unavailable", "Nachos could not be reached, or its answer was lost.", "Try again later.", advice),
        // Thrown while binding: a missing argument or one of the wrong type (see ToolClient for response bodies).
        ArgumentException or JsonException =>
            ToolResult.Error("invalid", "An argument is missing or has the wrong form. Check the tool's input schema."),
        _ => null,
    };

    private static CallToolResult Internal(string? advice) => Unanswered("internal", "The call failed unexpectedly.", null, advice);

    /// <summary>
    /// A failure after which it is open whether the request had its effect. That matters only to a tool that changes something,
    /// whose caller must not be told to simply try again.
    /// </summary>
    private static CallToolResult Unanswered(string code, string failure, string? whenReading, string? advice) => ToolResult.Error(code,
        string.Join(' ', new[] { failure, advice is null ? whenReading : $"The change may have been made all the same. {advice}" }.OfType<string>()));

    // Names of our own and numbers only: the exception's text can name the server.
    [LoggerMessage(Level = LogLevel.Warning, Message = "The MCP tool {Tool} got no answer from Nachos: {Error}, status {Status}.")]
    private static partial void Lost(ILogger logger, string tool, HttpRequestError error, int? status);

    // Not the exception: its message can quote what was stored or sent.
    [LoggerMessage(Level = LogLevel.Error, Message = "The MCP tool {Tool} failed unexpectedly.{Failure}")]
    private static partial void Unexpected(ILogger logger, string tool, string failure);
}
