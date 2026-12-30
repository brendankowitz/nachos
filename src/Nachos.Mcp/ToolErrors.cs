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
            var advice = (request.MatchedPrimitive as McpServerTool)?.Metadata.OfType<IfUnansweredAttribute>().SingleOrDefault()?.Advice;
            if (Map(error, advice) is { } result)
            {
                return result;
            }

            Unexpected(request.Services!.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ToolErrors).FullName!),
                request.Params.Name, error);
            return Internal(advice);
        }
    };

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
        // Only a model's reply that is no answer: blank or filtered.
        HttpRequestException { StatusCode: HttpStatusCode.BadGateway } =>
            Unanswered("unavailable", "The model gave no usable answer.", "Try again, or word the request differently.", advice),
        HttpRequestException { StatusCode: >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError } =>
            ToolResult.Error("invalid", error.Message),
        HttpRequestException { StatusCode: >= HttpStatusCode.InternalServerError } => Internal(advice),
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

    [LoggerMessage(Level = LogLevel.Error, Message = "The MCP tool {Tool} failed unexpectedly.")]
    private static partial void Unexpected(ILogger logger, string tool, Exception exception);
}
