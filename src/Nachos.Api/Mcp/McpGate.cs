using System.Buffers;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Net.Http.Headers;
using Nachos.Abstractions;
using Nachos.Api.Auth;
using Nachos.Api.Errors;

namespace Nachos.Api.Mcp;

/// <summary>What a request to <c>/mcp</c> must pass before the MCP server sees it.</summary>
internal static partial class McpGate
{
    internal const string Path = "/mcp";
    internal const int MaxBodyBytes = 2 * 1024 * 1024;

    public static void UseMcpGate(this WebApplication app, bool authEnabled)
    {
        // Nachos:Mcp:AllowedOrigins only stops this gate from refusing a request that names one of these origins. It is not CORS:
        // no CORS header is sent, and a preflight, which carries no credential, gets a 401 when authentication is on and is
        // refused without CORS headers when it is off. So a page in a browser cannot call /mcp from another origin; other
        // clients that send an Origin can.
        var allowedOrigins = (app.Configuration.GetSection("Nachos:Mcp:AllowedOrigins").Get<string[]>() ?? [])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(McpGate).FullName!);
        app.Use(async (context, next) =>
        {
            var path = new PathString(Uri.UnescapeDataString(context.Request.Path.Value ?? ""));
            if (!path.StartsWithSegments(Path, StringComparison.OrdinalIgnoreCase))
            {
                await next(context);
                return;
            }

            if (authEnabled && context.User is not NachosPrincipal)
            {
                throw new AuthException("Authentication is required.");
            }

            // Browsers name the calling page in Origin. Without a credential to check, the Host must also be this machine,
            // or a page whose own name was pointed at this machine would pass as same-origin.
            var request = context.Request;
            if (request.Headers.Origin.Any(origin => !allowedOrigins.Contains(origin ?? "")) ||
                (!authEnabled && !IsLoopback(request.Host)))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await NachosExceptionHandler.WriteStatusAsync(context, StatusCodes.Status403Forbidden);
                return;
            }

            if (HttpMethods.IsPost(request.Method))
            {
                if (!IsUtf8Json(request))
                {
                    throw new BadHttpRequestException("The MCP request body must be application/json in UTF-8.",
                        StatusCodes.Status415UnsupportedMediaType);
                }

                // The charset has been checked, and the framework does not know every valid way to write it.
                request.ContentType = "application/json";
            }

            var body = await BufferBodyAsync(context);
            context.RequestServices.GetRequiredService<McpCaller>().Capture(request.Headers);
            try
            {
                await next(context);
            }
            catch (Exception error) when (!context.Response.HasStarted && IsCallersMistake(error, body))
            {
                // The SDK reads the parameters of initialize, and what a newer protocol repeats in headers, before it can answer
                // over MCP. Its type and place are logged; the exception itself goes no further, because its message can quote
                // the request.
                Refused(logger, error.GetType().FullName!, error.StackTrace);
                throw new BadHttpRequestException("The MCP request is not valid.", StatusCodes.Status400BadRequest);
            }
        });
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "An MCP request was refused as not valid after {ExceptionType}.\n{StackTrace}")]
    private static partial void Refused(ILogger logger, string exceptionType, string? stackTrace);

    // JSON is exchanged as UTF-8 (RFC 8259, section 8.1), and the checks below read the body as that.
    private static bool IsUtf8Json(HttpRequest request) =>
        request.HasJsonContentType() && MediaTypeHeaderValue.TryParse(request.ContentType, out var type) &&
        (!type.Charset.HasValue || HeaderUtilities.RemoveQuotes(type.Charset).Equals("utf-8", StringComparison.OrdinalIgnoreCase));

    // Server faults have the last two types too, hence the look at the request. A look that fails has met a body it cannot
    // read, which is the caller's mistake as well. It must not fail in the filter above, where a failure counts as "no".
    private static bool IsCallersMistake(Exception error, MemoryStream body)
    {
        try
        {
            return error switch
            {
                JsonException => true,
                InvalidOperationException => HasNameThatIsNotText(body) || HasTextThatCannotBeRead(body),
                ArgumentException => RepeatsAMember(body),
                _ => false,
            };
        }
        catch (Exception)
        {
            return true;
        }
    }

    // The SDK has read this body as JSON already, so a repeated member is all that can make it invalid here.
    private static bool RepeatsAMember(MemoryStream body)
    {
        try
        {
            using var json = JsonDocument.Parse(Text(body), new JsonDocumentOptions { AllowDuplicateProperties = false });
            return false;
        }
        catch (JsonException)
        {
            return true;
        }
    }

    // Without the byte order mark, which the SDK skips and JsonDocument does not.
    private static ReadOnlyMemory<byte> Text(MemoryStream body)
    {
        var bytes = body.GetBuffer().AsMemory(0, (int)body.Length);
        return bytes.Span.StartsWith(Encoding.UTF8.Preamble) ? bytes[Encoding.UTF8.Preamble.Length..] : bytes;
    }

    private static bool HasNameThatIsNotText(MemoryStream body)
    {
        using var json = JsonDocument.Parse(Text(body));
        return json.RootElement.ValueKind == JsonValueKind.Object &&
            json.RootElement.TryGetProperty("params", out var parameters) && parameters.ValueKind == JsonValueKind.Object &&
            (IsNotText("name") || IsNotText("uri"));

        bool IsNotText(string member) =>
            parameters.TryGetProperty(member, out var value) && value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null);
    }

    // Text that is not well formed, as an escape or as bytes, passes the parser and fails when it is read.
    private static bool HasTextThatCannotBeRead(MemoryStream body)
    {
        using var json = JsonDocument.Parse(Text(body));
        try
        {
            ReadText(json.RootElement);
            return false;
        }
        catch (InvalidOperationException)
        {
            return true;
        }

        static void ReadText(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.String:
                    _ = element.GetString();
                    break;
                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray())
                    {
                        ReadText(item);
                    }

                    break;
                case JsonValueKind.Object:
                    foreach (var member in element.EnumerateObject())
                    {
                        _ = member.Name;
                        ReadText(member.Value);
                    }

                    break;
            }
        }
    }

    // The whole value must be a loopback name or address and a port, because the parsers skip what follows a valid start.
    private static bool IsLoopback(HostString host)
    {
        var name = host.Port is { } port && host.Value!.EndsWith($":{port}", StringComparison.Ordinal)
            ? host.Value[..^$":{port}".Length]
            : host.Value ?? "";
        return name.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            (IPAddress.TryParse(name, out var address) && IPAddress.IsLoopback(address) &&
                (name == address.ToString() || name == $"[{address}]"));
    }

    // Counted here, not left to the server's size feature: a body without Content-Length is limited too, and so is one on a
    // host that has no such feature (TestServer).
    private static async Task<MemoryStream> BufferBodyAsync(HttpContext context)
    {
        if (context.Request.ContentLength > MaxBodyBytes)
        {
            throw BodyTooLarge();
        }

        var buffer = new MemoryStream();
        context.Response.RegisterForDispose(buffer);
        var chunk = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            int read;
            while ((read = await context.Request.Body.ReadAsync(chunk, context.RequestAborted)) > 0)
            {
                if (buffer.Length + read > MaxBodyBytes)
                {
                    throw BodyTooLarge();
                }

                buffer.Write(chunk, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk, clearArray: true);
        }

        buffer.Position = 0;
        context.Request.Body = buffer;
        return buffer;
    }

    private static BadHttpRequestException BodyTooLarge() =>
        new($"The MCP request body must not exceed {MaxBodyBytes} bytes.", StatusCodes.Status413PayloadTooLarge);
}
