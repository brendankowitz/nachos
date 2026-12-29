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
            if (Map(error) is { } result)
            {
                return result;
            }

            Unexpected(request.Services!.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ToolErrors).FullName!),
                request.Params.Name, error);
            return Internal();
        }
    };

    /// <summary>The result for an expected failure, or null for one that must be logged and hidden.</summary>
    private static CallToolResult? Map(Exception error) => error switch
    {
        AuthException => ToolResult.Error("unauthorized", error.Message),
        NotFoundException => ToolResult.Error("not_found", error.Message),
        ConflictException => ToolResult.Error("conflict", error.Message),
        RequestValidationException validation => ToolResult.Error("invalid",
            string.Join("; ", validation.Errors.Select(e => $"{string.Join('.', e.Loc)}: {e.Msg}"))),
        NachosValidationException or IdempotencyKeyReusedException => ToolResult.Error("invalid", error.Message),
        HttpRequestException { HttpRequestError: HttpRequestError.ConfigurationLimitExceeded, StatusCode: HttpStatusCode.ServiceUnavailable } =>
            ToolResult.Error("unavailable", "The server is busy with other large requests. Try again."),
        HttpRequestException { HttpRequestError: HttpRequestError.ConfigurationLimitExceeded } => ToolResult.Error("too_large",
            "The answer is too large. Ask for less if this tool has arguments that narrow it; the same call will fail again."),
        // The server's own text stays out of every 5xx.
        ServiceUnavailableException or HttpRequestException { StatusCode: HttpStatusCode.ServiceUnavailable } =>
            ToolResult.Error("unavailable", "A service this call depends on is unavailable. Try again later."),
        HttpRequestException { StatusCode: >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError } =>
            ToolResult.Error("invalid", error.Message),
        HttpRequestException { StatusCode: >= HttpStatusCode.InternalServerError } => Internal(),
        // Thrown while binding: a missing argument or one of the wrong type (see ToolClient for response bodies).
        ArgumentException or JsonException =>
            ToolResult.Error("invalid", "An argument is missing or has the wrong form. Check the tool's input schema."),
        _ => null,
    };

    private static CallToolResult Internal() => ToolResult.Error("internal", "The call failed unexpectedly.");

    [LoggerMessage(Level = LogLevel.Error, Message = "The MCP tool {Tool} failed unexpectedly.")]
    private static partial void Unexpected(ILogger logger, string tool, Exception exception);
}
