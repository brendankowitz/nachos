using System.Net;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Options;

namespace Nachos.Api.Mcp;

/// <summary>
/// Sends a client request through this API's own pipeline, in process, as the caller of the current <c>/mcp</c> request. So a
/// tool call is authenticated, authorized, validated and answered by the same code as the REST request it stands for.
/// </summary>
internal sealed class InProcessHandler(
    InProcessPipeline pipeline, IServiceScopeFactory scopes, McpCaller caller, IOptions<KestrelServerOptions> server)
    : HttpMessageHandler
{
    /// <summary>
    /// The most bytes one inner response may have, so that a tool call holds a bounded amount of memory. It must hold the
    /// largest ordinary session context, about 12.6 MB; the rest is margin.
    /// </summary>
    internal const int MaxResponseBytes = 16 * 1024 * 1024;

    // These requests do not pass through the server, so its limits are applied here, for the same outcome as over REST.
    private readonly KestrelServerLimits _limits = server.Value.Limits;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if ($"{request.Method} {request.RequestUri!.PathAndQuery} HTTP/1.1\r\n".Length > _limits.MaxRequestLineSize)
        {
            return Refused(request, HttpStatusCode.RequestUriTooLong);
        }

        PathString path;
        try
        {
            path = PathString.FromUriComponent(request.RequestUri);
        }
        catch (InvalidOperationException)
        {
            // An escaped NUL, which the server refuses too.
            return Refused(request, HttpStatusCode.BadRequest);
        }

        // Routing matches this decoded path as it is, so under /v3 no spelling of another path, /mcp above all, can be reached.
        if (!path.StartsWithSegments("/v3", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Only /v3 routes can be called in process.");
        }

        await using var scope = scopes.CreateAsyncScope();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // Built directly: IHttpContextFactory would replace the outer request's context in IHttpContextAccessor.
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider, RequestAborted = stop.Token };
        var inner = context.Request;
        inner.Protocol = HttpProtocol.Http11;
        inner.Method = request.Method.Method;
        inner.Scheme = Uri.UriSchemeHttp;
        inner.Host = new HostString("localhost");
        inner.Path = path;
        inner.QueryString = QueryString.FromUriComponent(request.RequestUri);
        foreach (var (name, values) in request.Headers)
        {
            inner.Headers[name] = values.ToArray();
        }

        inner.Headers.Authorization = caller.Authorization;
        inner.Headers.TraceParent = caller.TraceParent;
        inner.Headers.TraceState = caller.TraceState;
        if (request.Content is { } content)
        {
            foreach (var (name, values) in content.Headers)
            {
                inner.Headers[name] = values.ToArray();
            }

            inner.ContentLength = content.Headers.ContentLength;
            inner.Body = await content.ReadAsStreamAsync(cancellationToken);
        }

        if (HeadersLength(inner.Headers) > _limits.MaxRequestHeadersTotalSize)
        {
            return Refused(request, HttpStatusCode.RequestHeaderFieldsTooLarge);
        }

        var body = new LimitedResponseBody(MaxResponseBytes, stop);
        context.Response.Body = body;
        try
        {
            await pipeline.InvokeAsync(context);
            // The pipeline ends an aborted request quietly, without a usable response.
            cancellationToken.ThrowIfCancellationRequested();
            if (!body.Exceeded)
            {
                await context.Response.CompleteAsync();
            }
        }
        catch (Exception) when (body.Exceeded)
        {
            // Whatever the pipeline made of the stop, the outcome is the one below.
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (body.Exceeded)
        {
            // What HttpClient reports for its own response limit, so the client passes it on as such.
            throw new HttpRequestException(HttpRequestError.ConfigurationLimitExceeded, "The response is too large.");
        }

        return Response(request, context.Response, body);
    }

    private static HttpResponseMessage Response(HttpRequestMessage request, HttpResponse inner, MemoryStream body)
    {
        body.Position = 0;
        var response = new HttpResponseMessage((HttpStatusCode)inner.StatusCode)
        {
            RequestMessage = request,
            Content = new StreamContent(body),
        };
        foreach (var (name, values) in inner.Headers)
        {
            if (!response.Headers.TryAddWithoutValidation(name, (IEnumerable<string?>)values))
            {
                response.Content.Headers.TryAddWithoutValidation(name, (IEnumerable<string?>)values);
            }
        }

        return response;
    }

    private static HttpResponseMessage Refused(HttpRequestMessage request, HttpStatusCode status) =>
        new(status) { RequestMessage = request };

    private static int HeadersLength(IHeaderDictionary headers) =>
        headers.Sum(header => header.Value.Sum(value => $"{header.Key}: {value}\r\n".Length));
}
