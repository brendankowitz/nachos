using System.Net;

namespace Nachos.Api.Mcp;

/// <summary>
/// Sends a client request through this API's own pipeline, in process, as the caller of the current <c>/mcp</c> request. So a
/// tool call is authenticated, authorized, validated and answered by the same code as the REST request it stands for.
/// </summary>
internal sealed class InProcessHandler(InProcessPipeline pipeline, IServiceScopeFactory scopes, McpCaller caller)
    : HttpMessageHandler
{
    /// <summary>The most characters of URL and headers one request may have; Kestrel's default header limit, which these requests bypass.</summary>
    internal const int MaxHeadCharacters = 32 * 1024;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = PathString.FromUriComponent(request.RequestUri!);
        // Routing matches this decoded path as it is, so under /v3 no spelling of another path, /mcp above all, can be reached.
        if (!path.StartsWithSegments("/v3", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Only /v3 routes can be called in process.");
        }

        await using var scope = scopes.CreateAsyncScope();
        // Built directly: IHttpContextFactory would replace the outer request's context in IHttpContextAccessor.
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider, RequestAborted = cancellationToken };
        var inner = context.Request;
        inner.Protocol = HttpProtocol.Http11;
        inner.Method = request.Method.Method;
        inner.Scheme = Uri.UriSchemeHttp;
        inner.Host = new HostString("localhost");
        inner.Path = path;
        inner.QueryString = QueryString.FromUriComponent(request.RequestUri!);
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

        if (HeadLength(request.RequestUri!, inner.Headers) > MaxHeadCharacters)
        {
            return new HttpResponseMessage(HttpStatusCode.RequestHeaderFieldsTooLarge) { RequestMessage = request };
        }

        var body = new MemoryStream();
        context.Response.Body = body;
        await pipeline.InvokeAsync(context);
        // The pipeline ends an aborted request quietly, without a usable response.
        cancellationToken.ThrowIfCancellationRequested();
        await context.Response.CompleteAsync();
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

    private static int HeadLength(Uri uri, IHeaderDictionary headers) =>
        uri.PathAndQuery.Length + headers.Sum(header => header.Value.Sum(value => header.Key.Length + (value?.Length ?? 0)));
}
