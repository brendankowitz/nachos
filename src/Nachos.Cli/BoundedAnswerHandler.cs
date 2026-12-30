using System.Net;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;
using Nachos.Client;
using Nachos.Mcp;

namespace Nachos.Cli;

/// <summary>
/// Bounds what the MCP server reads of an answer to <see cref="ToolClient.MaxResponseBytes"/>. Of the answer to a tool that
/// changes something it keeps the <see cref="AnswerOutline"/>, as the API's own MCP endpoint does. It wraps the body and does not
/// read it, so the <see cref="RetryHandler"/> above still sees the status before a failure of the body.
/// </summary>
internal sealed class BoundedAnswerHandler(IOptions<McpServerOptions> server) : DelegatingHandler
{
    private readonly HashSet<(string Method, string Template)> _changing =
    [
        .. server.Value.ToolCollection!.Where(tool => tool.ProtocolTool.Annotations is not { ReadOnlyHint: true })
            .SelectMany(tool => tool.Metadata.OfType<RestRouteAttribute>()).Select(route => (route.Method, route.Template)),
    ];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);
        var changes = request.Options.TryGetValue(RetryHandler.RouteTemplate, out var template) &&
            _changing.Contains((request.Method.Method, template));
        response.Content = new BoundedContent(response.Content, changes);
        return response;
    }

    private sealed class BoundedContent : HttpContent
    {
        private readonly HttpContent _answer;
        private readonly bool _outlined;

        public BoundedContent(HttpContent answer, bool outlined)
        {
            (_answer, _outlined) = (answer, outlined);
            foreach (var (name, values) in answer.Headers.NonValidated)
            {
                // The length of what is kept can be another one.
                if (!name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    Headers.TryAddWithoutValidation(name, values);
                }
            }
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            using var kept = new MemoryStream();
            Stream target = _outlined ? new AnswerOutline(kept) : kept;
            var chunk = new byte[64 * 1024];
            var total = 0L;
            try
            {
                using var body = await _answer.ReadAsStreamAsync(cancellationToken);
                int read;
                while ((read = await body.ReadAsync(chunk, cancellationToken)) > 0)
                {
                    target.Write(chunk, 0, read);
                    total += kept.Length;
                    if (total > ToolClient.MaxResponseBytes)
                    {
                        // As HttpClient reports its own limit, so it is not tried again and the tools know it.
                        throw new HttpRequestException(HttpRequestError.ConfigurationLimitExceeded, "The response is too large.");
                    }

                    await stream.WriteAsync(kept.GetBuffer().AsMemory(0, (int)kept.Length), cancellationToken);
                    kept.SetLength(0);
                }
            }
            catch (IOException)
            {
                // With a reason of its own, by which the tools tell a lost body from a refusal that the server explained.
                throw new HttpRequestException(HttpRequestError.ResponseEnded, "The response ended early.");
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _answer.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
