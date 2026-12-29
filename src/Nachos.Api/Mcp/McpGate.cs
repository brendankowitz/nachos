using System.Buffers;
using System.Net;
using System.Text.Json;
using Nachos.Abstractions;
using Nachos.Api.Auth;
using Nachos.Api.Errors;

namespace Nachos.Api.Mcp;

/// <summary>What a request to <c>/mcp</c> must pass before the MCP server sees it.</summary>
internal static class McpGate
{
    internal const string Path = "/mcp";
    internal const int MaxBodyBytes = 2 * 1024 * 1024;

    public static void UseMcpGate(this WebApplication app, bool authEnabled)
    {
        // Nachos:Mcp:AllowedOrigins only stops this gate from refusing a request that names one of these origins. It is not CORS:
        // no CORS header is sent, and a preflight, which carries no credential, gets the same 401 as any other request without
        // one. So a page in a browser cannot call /mcp from another origin; other clients that send an Origin can.
        var allowedOrigins = (app.Configuration.GetSection("Nachos:Mcp:AllowedOrigins").Get<string[]>() ?? [])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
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

            await BufferBodyAsync(context);
            context.RequestServices.GetRequiredService<McpCaller>().Capture(request.Headers);
            try
            {
                await next(context);
            }
            catch (JsonException error) when (!context.Response.HasStarted)
            {
                // The SDK reads the parameters of initialize before it can answer over MCP.
                throw new BadHttpRequestException("The MCP request is not valid.", StatusCodes.Status400BadRequest, error);
            }
        });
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
    private static async Task BufferBodyAsync(HttpContext context)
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
    }

    private static BadHttpRequestException BodyTooLarge() =>
        new($"The MCP request body must not exceed {MaxBodyBytes} bytes.", StatusCodes.Status413PayloadTooLarge);
}
