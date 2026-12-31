using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace Nachos.Api.Tests;

public sealed class UploadEndpointTests : ApiTest
{
    private const string Upload = M + "/upload";

    private readonly Logs _logs = new();

    protected override HttpClient CreateClient() => Factory
        .WithWebHostBuilder(builder => builder.ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(_logs)))
        .CreateClient();

    [Fact]
    public async Task AFileBecomesMessagesOfTheSession_InOrder_WithItsFields()
    {
        await SeedSession();
        var first = new string('a', 20_000) + "\n\n";
        var text = first + new string('b', 20_000);

        var messages = await Send(
            Form(text, ("peer_id", "alice"), ("metadata", """{"source":"notes"}"""), ("created_at", "2026-01-02T03:04:05Z")));

        messages.GetArrayLength().ShouldBe(2);
        messages[0].GetProperty("content").GetString().ShouldBe(first);
        messages[1].GetProperty("content").GetString().ShouldBe(new string('b', 20_000));
        foreach (var message in messages.EnumerateArray())
        {
            message.GetProperty("peer_id").GetString().ShouldBe("alice");
            message.GetProperty("metadata").GetProperty("source").GetString().ShouldBe("notes");
            message.GetProperty("created_at").GetDateTimeOffset().ShouldBe(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero));
        }

        (await Post(M + "/list")).GetProperty("total").GetInt32().ShouldBe(2);
    }

    [Fact]
    public async Task WhatIsRecordedAboutTheFileIsInNoAnswerAndNoLog()
    {
        await SeedSession();
        var form = new MultipartFormDataContent { { new StringContent("alice"), "peer_id" } };
        var file = new ByteArrayContent("a grey heron"u8.ToArray());
        file.Headers.ContentType = MediaTypeHeaderValue.Parse("text/x-origin-marker");
        form.Add(file, "file", "name-marker.txt");

        var uploaded = await Send(form, key: "k");
        var id = uploaded[0].GetProperty("id").GetString();

        JsonElement[] answers =
        [
            uploaded,
            await Post(M + "/list"),
            await Send(HttpMethod.Get, $"{M}/{id}"),
            await Post(S + "/search", """{"query":"heron"}"""),
            await Send(HttpMethod.Get, S + "/context"),
        ];
        foreach (var answer in answers)
        {
            var text = answer.GetRawText();
            text.ShouldContain("heron");
            foreach (var recorded in new[] { "marker", "internal", "file_name", "content_type" })
            {
                text.ShouldNotContain(recorded);
            }
        }

        var logs = _logs.Lines.ToArray();
        logs.ShouldNotBeEmpty();
        logs.ShouldNotContain(line => line.Contains("marker", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ARepeatWithTheSameKeyReplays_AndAnotherFileUnderItIsRefused()
    {
        await SeedSession();
        var first = await Send(Form("one", ("peer_id", "alice")), key: "k");

        var again = await Send(Form("one", ("peer_id", "alice")), key: "k");
        await Send(Form("two", ("peer_id", "alice")), key: "k", status: 422);

        again.GetRawText().ShouldBe(first.GetRawText());
        (await Post(M + "/list")).GetProperty("total").GetInt32().ShouldBe(1);
    }

    [Theory]
    [InlineData("peer_id", "bob")]
    [InlineData("metadata", "{}")]
    [InlineData("configuration", "{}")]
    [InlineData("created_at", "2026-01-02T03:04:05Z")]
    public async Task AKeyHeldByAnUploadIsRefusedForAnotherField(string field, string value)
    {
        await SeedSession();
        await Send(Form("one", ("peer_id", "alice")), key: "k");

        var other = field == "peer_id" ? Form("one", (field, value)) : Form("one", ("peer_id", "alice"), (field, value));
        await Send(other, key: "k", status: 422);
        await Send(Form("one", "text/markdown", ("peer_id", "alice")), key: "k", status: 422);

        (await Post(M + "/list")).GetProperty("total").GetInt32().ShouldBe(1);
    }

    [Fact]
    public async Task AKeyHeldByAPostedBatchIsRefusedForAnUpload()
    {
        await SeedSession();
        using (var request = new HttpRequestMessage(HttpMethod.Post, M)
        {
            Content = new StringContent("""{"messages":[{"content":"one","peer_id":"alice"}]}""", Encoding.UTF8, "application/json"),
        })
        {
            request.Headers.Add("Idempotency-Key", "posted");
            using var response = await Client.SendAsync(request);
            ((int)response.StatusCode).ShouldBe(201);
        }

        await Send(Form("one", ("peer_id", "alice")), key: "posted", status: 422);
    }

    [Fact]
    public async Task MetadataOfAtMost8KiBOfUtf8IsAccepted_AndOneByteMoreIsA422ThatNamesTheLimit()
    {
        await SeedSession();
        // {"k":"…"} is 8 bytes around the value; each é is two.
        var largest = $$"""{"k":"{{new string('é', (8192 - 8) / 2)}}"}""";
        Encoding.UTF8.GetByteCount(largest).ShouldBe(8192);

        await Send(Form("one", ("peer_id", "alice"), ("metadata", largest)));
        var problem = await Send(Form("one", ("peer_id", "alice"), ("metadata", largest + " ")), status: 422);

        problem.GetProperty("detail")[0].GetProperty("loc")[1].GetString().ShouldBe("metadata");
        problem.GetProperty("detail")[0].GetProperty("msg").GetString()!.ShouldContain("8192 bytes");
        (await Post(M + "/list")).GetProperty("total").GetInt32().ShouldBe(1);
    }

    [Theory]
    [InlineData("metadata", "[1]", "metadata")]
    [InlineData("configuration", "nope", "configuration")]
    [InlineData("created_at", "yesterday", "messages")]
    [InlineData("other", "x", "body")]
    public async Task ABadFieldIsA422_AndNothingIsStored(string field, string value, string location)
    {
        await SeedSession();

        var problem = await Send(Form("one", ("peer_id", "alice"), (field, value)), status: 422);

        problem.GetProperty("detail")[0].GetProperty("loc").EnumerateArray()
            .Select(part => part.ToString()).ShouldContain(location);
        (await Post(M + "/list")).GetProperty("total").GetInt32().ShouldBe(0);
    }

    [Fact]
    public async Task AMissingFileOrPeer_ARepeatedField_AnotherContentType_AndABodyThatIsNoFormAre422()
    {
        await SeedSession();

        await Send(Form(null, ("peer_id", "alice")), status: 422);
        await Send(Form("one"), status: 422);
        await Send(Form("one", ("peer_id", "alice"), ("peer_id", "bob")), status: 422);
        await Send(Form("one", "application/pdf", ("peer_id", "alice")), status: 422);
        await Post(Upload, "{}", 422);
        await Send(new ByteArrayContent("--nothing"u8.ToArray())
        {
            Headers = { ContentType = MediaTypeHeaderValue.Parse("multipart/form-data; boundary=b") },
        }, status: 422);
    }

    [Fact]
    public async Task ABodyOverTheLimitIs413_WithAndWithoutALength()
    {
        await SeedSession();
        var large = new string('a', (5 * 1024 * 1024) + (65 * 1024));

        await Send(Form(large, ("peer_id", "alice")), status: 413);

        using var chunked = new HttpRequestMessage(HttpMethod.Post, Upload) { Content = Form(large, ("peer_id", "alice")) };
        chunked.Headers.TransferEncodingChunked = true;
        using var response = await Client.SendAsync(chunked);
        ((int)response.StatusCode).ShouldBe(413);
    }

    [Fact]
    public async Task AFileOverFiveMebibytesInABodyWithinTheLimitIs422()
    {
        await SeedSession();

        await Send(Form(new string('a', (5 * 1024 * 1024) + 1), ("peer_id", "alice")), status: 422);
    }

    [Fact]
    public async Task AMissingSessionIs404() => await Send(Form("one", ("peer_id", "alice")), status: 404);

    private sealed class Logs : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            Lines.Enqueue(state.ToString() ?? "");
            return null;
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Enqueue(formatter(state, exception) + exception);

        public void Dispose()
        {
        }
    }

    private static MultipartFormDataContent Form(string? file, params (string Name, string Value)[] fields) =>
        Form(file, "text/plain; charset=utf-8", fields);

    private static MultipartFormDataContent Form(string? file, string contentType, params (string Name, string Value)[] fields)
    {
        var form = new MultipartFormDataContent();
        if (file is not null)
        {
            var content = new ByteArrayContent(Encoding.UTF8.GetBytes(file));
            content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
            form.Add(content, "file", "notes.txt");
        }

        foreach (var (name, value) in fields)
        {
            form.Add(new StringContent(value), name);
        }

        return form;
    }

    private async Task<JsonElement> Send(HttpContent content, string? key = null, int status = 201)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Upload) { Content = content };
        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }

        using var response = await Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        ((int)response.StatusCode).ShouldBe(status, text);
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }
}
