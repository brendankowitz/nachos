using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Api.Json;

namespace Nachos.Api.Endpoints;

/// <summary><c>POST P/chat</c>: one JSON answer, or Server-Sent Events when the body sets <c>stream</c> (§9.1, D6).</summary>
internal static partial class ChatEndpoints
{
    private static readonly object OptionsKey = new();

    // The repository's strict JSON setting (FilterParser, WireJson) at the HTTP body's own depth.
    private static readonly JsonDocumentOptions Strict = new() { AllowDuplicateProperties = false, MaxDepth = 1000 };

    public static void MapChatEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/v3/workspaces/{workspace_id}/peers/{peer_id}/chat",
            async (string workspace_id, string peer_id, HttpContext http, INachosClient client, ILoggerFactory loggers) =>
            {
                var options = await ReadOptionsAsync(http);
                if (!options.Stream)
                {
                    return (IResult)TypedResults.Ok(await client.ChatAsync(workspace_id, peer_id, options, http.RequestAborted));
                }

                await StreamAsync(http, client.StreamChatAsync(workspace_id, peer_id, options, http.RequestAborted),
                    loggers.CreateLogger(typeof(ChatEndpoints).FullName!));
                return Results.Empty;
            })
            .Accepts<DialecticOptions>("application/json")
            .Produces<DialecticResponse>(StatusCodes.Status200OK, "application/json")
            // A second Produces for the same status replaces the first media type, so the frames are added alongside it.
            .AddOpenApiOperationTransformer(DescribeFramesAsync)
            .WithDescription("With stream: true the answer is Server-Sent Events: one data: frame per content delta, then a " +
                "terminal frame {\"done\":true} carrying the evidence when include_evidence is set. Every error before the " +
                "first frame is a normal JSON error; a failure after it aborts the connection without a terminal frame. " +
                "Any scope value is a 422 until scopes land (M6). Under a peer-scoped key, the key's peer must be peer_id " +
                "and an active member of session_id and of every session in the filters allowlist; otherwise the answer is " +
                "401. A session-scoped key is 401. Not retried by the Nachos client.");
    }

    // Each SSE data: frame is one DialecticStreamFrame. A schema created by an operation transformer is inlined unless it
    // is registered, so the frame is added as a component and referenced like every other response body.
    private static async Task DescribeFramesAsync(OpenApiOperation operation, OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken)
    {
        var document = context.Document!;
        document.AddComponent(nameof(DialecticStreamFrame),
            await context.GetOrCreateSchemaAsync(typeof(DialecticStreamFrame), null, cancellationToken));
        operation.Responses!["200"].Content!["text/event-stream"] = new OpenApiMediaType
        {
            Schema = new OpenApiSchemaReference(nameof(DialecticStreamFrame), document),
        };
    }

    /// <summary>
    /// The request body as the route binds it, parsed once per request and memoized: authorization reads it through this
    /// same method, so the values it checks are exactly the ones the route acts on.
    /// </summary>
    /// <exception cref="RequestValidationException">
    /// The body is not a JSON object, repeats a property name (at the root or inside a member, located at that member), or
    /// a member does not bind.
    /// </exception>
    public static async Task<DialecticOptions> ReadOptionsAsync(HttpContext http)
    {
        if (http.Items.TryGetValue(OptionsKey, out var read))
        {
            return (DialecticOptions)read!;
        }

        var buffer = new MemoryStream();
        http.Response.RegisterForDispose(buffer);
        await http.Request.Body.CopyToAsync(buffer, http.RequestAborted);
        http.Request.Body = buffer;
        buffer.Position = 0;
        DialecticOptions options;
        try
        {
            using var body = await RequestBody.ReadAsync(http.Request);
            options = Bind(body);
        }
        finally
        {
            buffer.Position = 0;
        }

        http.Items[OptionsKey] = options;
        return options;
    }

    private static DialecticOptions Bind(RequestBody body)
    {
        // The default parse accepts a repeated name, and a JsonObject bound from one throws when first read, so repeats are
        // rejected here. The framework's duplicate-property error carries no path, so the location is the member.
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (var property in body.Root.EnumerateObject())
        {
            var name = property.Name;
            if (!seen.Add(name))
            {
                throw RequestBody.Invalid(["body", name], "Duplicate property name.", "value_error");
            }

            try
            {
                using var _ = JsonDocument.Parse(property.Value.GetRawText(), Strict);
            }
            catch (JsonException error)
            {
                throw new RequestValidationException(
                    [new ValidationError(["body", name], "Duplicate property name.", "value_error")], error);
            }
        }

        return body.As(NachosJsonContext.Default.DialecticOptions);
    }

    /// <summary>
    /// Writes <paramref name="frames"/> as Server-Sent Events. Nothing is written until the first frame exists, so every
    /// earlier failure reaches the exception handler as a normal JSON error. A later failure cannot change the status any
    /// more: it is logged and the connection is aborted, so the client sees a truncated stream with no terminal frame.
    /// </summary>
    private static async Task StreamAsync(HttpContext http, IAsyncEnumerable<DialecticStreamFrame> frames, ILogger logger)
    {
        var ct = http.RequestAborted;
        await using var enumerator = frames.GetAsyncEnumerator(ct);
        if (!await enumerator.MoveNextAsync())
        {
            throw new InvalidOperationException("The chat stream ended without a terminal frame.");
        }

        var response = http.Response;
        response.ContentType = "text/event-stream";
        response.Headers.CacheControl = "no-cache";
        http.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        try
        {
            do
            {
                var json = JsonSerializer.SerializeToUtf8Bytes(enumerator.Current, NachosJsonContext.Default.DialecticStreamFrame);
                byte[] frame = [.. "data: "u8, .. json, .. "\n\n"u8];
                await response.Body.WriteAsync(frame, ct);
                await response.Body.FlushAsync(ct);
            }
            while (await enumerator.MoveNextAsync());
        }
        catch (Exception error)
        {
            if (!ct.IsCancellationRequested)
            {
                StreamFailed(logger, error);
            }

            http.Abort();
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "A chat stream failed after its first frame; the connection was aborted.")]
    private static partial void StreamFailed(ILogger logger, Exception exception);
}
