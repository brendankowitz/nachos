using System.Buffers;
using System.Collections.Frozen;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Api.Errors;
using Nachos.Api.Json;
using Nachos.Core;
using Nachos.Core.Dialectic;
using Nachos.Core.Dialectic.StructuredOutput;
using Nachos.Core.Llm;

namespace Nachos.Api.Endpoints;

/// <summary><c>POST P/chat</c>: one JSON answer, or Server-Sent Events when the body sets <c>stream</c> (§9.1, D6).</summary>
internal static partial class ChatEndpoints
{
    private const int MaxUnknownMemberCharacters = 64;
    private static readonly object ChatKey = new();
    private static readonly FrozenSet<string> Members = NachosJsonContext.Default.DialecticOptions.Properties
        .Select(property => property.Name).ToFrozenSet(StringComparer.Ordinal);
    private const int MaxBodyBytes = 2 * 1024 * 1024;

    public static void MapChatEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/v3/workspaces/{workspace_id}/peers/{peer_id}/chat",
            async (string workspace_id, string peer_id, HttpContext http, INachosClient client, ILoggerFactory loggers) =>
            {
                var chat = await ReadChatAsync(http);
                var options = chat.Options;
                var ct = http.RequestAborted;
                // Replacement clients keep the normal interface path. The built-in service can consume the
                // admission result that peer authorization already prepared for this request.
                var service = client as NachosService;
                var prepared = service is null ? null : chat.Prepare(workspace_id, peer_id, ct);
                if (!options.Stream)
                {
                    var answer = service is not null
                        ? await service.ExecuteChatAsync(prepared!, ct)
                        : await client.ChatAsync(workspace_id, peer_id, options, ct);
                    return (IResult)TypedResults.Ok(answer);
                }

                var frames = service is not null
                    ? service.ExecuteChatStreamAsync(prepared!, ct)
                    : client.StreamChatAsync(workspace_id, peer_id, options, ct);
                await StreamAsync(http, frames, loggers.CreateLogger(typeof(ChatEndpoints).FullName!));
                return Results.Empty;
            })
            .WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes))
            .Accepts<DialecticOptions>("application/json")
            .Produces<DialecticResponse>(StatusCodes.Status200OK, "application/json")
            // A second Produces for the same status replaces the first media type, so the frames are added alongside it.
            .AddOpenApiOperationTransformer(DescribeFramesAsync)
            .WithDescription("With stream: true the answer is Server-Sent Events: one data: frame per content delta, then a " +
                "terminal frame {\"done\":true} carrying the evidence when include_evidence is set. Every error before the " +
                "first frame is a normal JSON error; a failure after it aborts the connection without a terminal frame. " +
                "scope is a scope id or a list of them, needs a workspace or admin key and cannot be combined with session_id or " +
                "filters. Under a peer-scoped key, the key's peer must be peer_id " +
                "and an active member of session_id and of every session in the filters allowlist; otherwise the answer is " +
                "401. A session-scoped key is 401. Unlike Honcho, a body member this operation does not define is a 422. " +
                "A model that is throttled, unreachable or too slow is a 503 with Retry-After; a reply that is no answer " +
                "(filtered, blank, or a structured answer cut short) is a 502. A prompt the model provider's content filter " +
                "refuses is a 422. " +
                "Not retried by the Nachos client.");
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
    /// <exception cref="BadHttpRequestException">The HTTP body exceeds 2 MiB (413).</exception>
    /// <exception cref="RequestValidationException">
    /// The body is not a JSON object, repeats a property name or holds one that cannot be decoded (at the root, or inside
    /// a member, located at that member), <c>filters</c> exceeds 64 KiB or <c>response_format</c> exceeds 256 KiB,
    /// the allowlist exceeds 100 entries, or a member does not bind.
    /// </exception>
    public static async Task<BoundChat> ReadChatAsync(HttpContext http)
    {
        if (http.Items.TryGetValue(ChatKey, out var read))
        {
            return (BoundChat)read!;
        }

        if (http.Request.ContentLength > MaxBodyBytes)
        {
            throw BodyTooLarge();
        }

        var buffer = new MemoryStream();
        http.Response.RegisterForDispose(buffer);
        // Routing applies the server feature before authorization. Also enforce the limit when a host lacks a
        // writable size feature (including TestServer), without relying on Content-Length being supplied.
        var chunk = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            while (true)
            {
                var room = MaxBodyBytes - (int)buffer.Length;
                var readBytes = await http.Request.Body.ReadAsync(chunk.AsMemory(0, Math.Min(chunk.Length, room + 1)),
                    http.RequestAborted);
                if (readBytes == 0) break;
                if (readBytes > room) throw BodyTooLarge();
                buffer.Write(chunk, 0, readBytes);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk, clearArray: true);
        }

        http.Request.Body = buffer;
        buffer.Position = 0;
        BoundChat chat;
        try
        {
            using var body = await RequestBody.ReadAsync(http.Request);
            chat = Bind(body);
        }
        finally
        {
            buffer.Position = 0;
        }

        http.Items[ChatKey] = chat;
        return chat;
    }

    private static BadHttpRequestException BodyTooLarge() =>
        new($"The chat body must not exceed {MaxBodyBytes} bytes.", StatusCodes.Status413PayloadTooLarge);

    private static BoundChat Bind(RequestBody body)
    {
        // The default parse accepts a repeated name, and a JsonObject bound from one throws when first read; names also
        // decode lazily, so a lone surrogate escape (\uD800) in a nested name would throw wherever it was first read. Every
        // nested name is decoded and compared here instead, located at the root member that holds it. RequestBody has
        // already decoded the root names.
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (var property in body.Root.EnumerateObject())
        {
            var name = property.Name;
            if (!seen.Add(name))
            {
                throw Duplicate(name);
            }
        }

        // An unknown member may be a restriction that would not be applied (a misspelt session_id), so it is refused.
        if (seen.FirstOrDefault(name => !Members.Contains(name)) is { } unknown)
        {
            throw RequestBody.Invalid(["body", Cut(unknown)], "Unknown member.", "extra_forbidden");
        }

        if (body.Root.TryGetProperty("filters", out var filters))
        {
            SessionAllowlist.CheckRaw(filters);
        }
        int? sourceBytes = null;
        if (body.Root.TryGetProperty("response_format", out var format))
        {
            var bytes = JsonMarshal.GetRawUtf8Value(format).Length;
            ResponseFormatSchema.CheckSourceSize(bytes);
            sourceBytes = bytes;
        }

        foreach (var property in body.Root.EnumerateObject())
        {
            CheckNames(property.Value, property.Name);
        }

        return new(body.As(NachosJsonContext.Default.DialecticOptions), sourceBytes);
    }

    // Authorization and the routed action run in order, and share this object only within the current HttpContext.
    internal sealed class BoundChat(DialecticOptions options, int? responseFormatSourceBytes)
    {
        private PreparedChat? _prepared;

        public DialecticOptions Options { get; } = options;

        public PreparedChat Prepare(string workspace, string peer, CancellationToken ct) =>
            _prepared ??= DialecticRequestReader.Prepare(workspace, peer, Options, responseFormatSourceBytes, ct);
    }

    // Recursion is bounded by the body's parse depth (RequestBody, 1000).
    private static void CheckNames(JsonElement value, string member)
    {
        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
            {
                CheckNames(item, member);
            }
        }
        else if (value.ValueKind == JsonValueKind.Object)
        {
            HashSet<string> seen = new(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                string name;
                try
                {
                    name = property.Name;
                }
                catch (InvalidOperationException error)
                {
                    throw new RequestValidationException(
                        [new ValidationError(["body", member], "Invalid JSON property name.", "json_invalid")], error);
                }

                if (!seen.Add(name))
                {
                    throw Duplicate(member);
                }

                CheckNames(property.Value, member);
            }
        }
    }

    private static string Cut(string name)
    {
        if (name.Length <= MaxUnknownMemberCharacters)
        {
            return name;
        }

        var length = char.IsHighSurrogate(name[MaxUnknownMemberCharacters - 1])
            ? MaxUnknownMemberCharacters - 1
            : MaxUnknownMemberCharacters;
        return name[..length];
    }

    private static RequestValidationException Duplicate(string member) =>
        RequestBody.Invalid(["body", member], "Duplicate property name.", "value_error");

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
                StreamFailed(logger, FailureTypes.Of(error), FailureTypes.StatusOf(error));
            }

            http.Abort();
        }
    }

    [LoggerMessage(Level = LogLevel.Error,
        Message = "A chat stream failed after its first frame; the connection was aborted. Failure: {Failure}; provider status: {Status}.")]
    private static partial void StreamFailed(ILogger logger, string failure, string status);
}
