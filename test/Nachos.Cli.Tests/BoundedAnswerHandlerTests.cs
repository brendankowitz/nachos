using System.Net;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;
using Shouldly;

namespace Nachos.Cli.Tests;

public sealed class BoundedAnswerHandlerTests
{
    private sealed class ResetStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new IOException("secret-text");
    }

    private sealed class Refusing : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StreamContent(new ResetStream()) });
    }

    // Without it the tools would take the refusal for one that the server explained.
    [Fact]
    public async Task AConnectionThatIsReset_WhileTheBodyIsRead_HasAnHttpRequestError()
    {
        using var client = new HttpClient(new BoundedAnswerHandler(Options.Create(new McpServerOptions { ToolCollection = [] })) { InnerHandler = new Refusing() });

        var error = await Should.ThrowAsync<HttpRequestException>(() => client.GetAsync("http://localhost/"));

        error.HttpRequestError.ShouldBe(HttpRequestError.ResponseEnded);
        error.ToString().ShouldNotContain("secret-text");
    }
}
