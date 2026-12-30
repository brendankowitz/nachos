using Nachos.Abstractions;
using System.Net;
using System.Text.Json.Nodes;
using Nachos.Core.Dialectic.Tools;
using Nachos.Core.Llm;
using Nachos.Testing;
using Shouldly;

namespace Nachos.Core.Tests.Dialectic;

/// <summary>Review Focus 5, through the real <see cref="NachosChatClients"/> pipeline over a primary and a fallback link.</summary>
public sealed class DialecticPinTests
{
    private static readonly JsonObject Tea = new() { ["q"] = "tea" };

    [Fact]
    public async Task FallbackWinsTurn1_EveryLaterCallOnThatLink()
    {
        using var f = Fixture(out var primary, out var fallback);
        await ReadyAsync(f);
        primary.EnqueueFailure(Busy());
        fallback.EnqueueToolCall(DialecticToolNames.SearchMessages, Tea)
            .EnqueueToolCall(DialecticToolNames.SearchMessages, Tea)
            .EnqueueStream("alice ", "drinks tea");

        var frames = await f.StreamAsync(DialecticFixture.Ask(level: "medium"));

        frames.Select(frame => frame.Delta?.Content).ShouldBe(["alice ", "drinks tea", null]);
        primary.Requests.ShouldHaveSingleItem();
        fallback.Requests.Count.ShouldBe(3);
        fallback.Requests[^1].Options!.Tools.ShouldBeNull();
    }

    [Fact]
    public async Task StructuredCorrection_SameLink()
    {
        using var f = Fixture(out var primary, out var fallback);
        await ReadyAsync(f);
        primary.EnqueueFailure(Busy());
        fallback.EnqueueText("early").EnqueueText("""{"drink":7}""").EnqueueText("""{"drink":"tea"}""");

        var answer = await f.AnswerAsync(DialecticFixture.Ask(level: "low", responseFormat: DialecticFixture.DrinkSchema()));

        answer.Content.ShouldBe("""{"drink":"tea"}""");
        primary.Requests.ShouldHaveSingleItem();
        fallback.Requests.Count.ShouldBe(3);
        fallback.Requests[2].Messages[^1].Text.ShouldContain("drink");
    }

    [Fact]
    public async Task StreamedStructured_NoFrameBeforeValidation()
    {
        using var f = Fixture(out var primary, out var fallback);
        await ReadyAsync(f);
        primary.EnqueueFailure(Busy());
        fallback.EnqueueText("early").EnqueueStream("""{"drink":""", "7}").EnqueueStream("""{"drink":""", "\"tea\"}");
        var (request, format) = DialecticFixture.Read(DialecticFixture.Ask(level: "low", responseFormat: DialecticFixture.DrinkSchema()));
        var frames = new List<(int CallsBefore, Nachos.Abstractions.Contracts.DialecticStreamFrame Frame)>();

        await foreach (var frame in f.CreateService().StreamAsync(request, format, CancellationToken.None))
        {
            frames.Add((fallback.Requests.Count, frame));
        }

        // The invalid answer and its correction were both made before the first frame was sent.
        frames.Select(entry => entry.CallsBefore).ShouldBe([3, 3]);
        frames[0].Frame.Delta!.Content.ShouldBe("""{"drink":"tea"}""");
        frames[1].Frame.Done.ShouldBeTrue();
        primary.Requests.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task EmptySynthesisStream_IsAModelFailure_AndNoFallback()
    {
        using var f = Fixture(out var primary, out var fallback);
        await ReadyAsync(f);
        primary.EnqueueToolCall(DialecticToolNames.SearchMessages, Tea).EnqueueStream();

        // The link answered, with nothing: a failure of the request, not one to fall back from.
        await Should.ThrowAsync<ModelAnswerException>(() => f.StreamAsync(DialecticFixture.Ask(level: "minimal")));

        primary.Requests.Count.ShouldBe(2);
        fallback.Requests.ShouldBeEmpty();
    }

    private static HttpRequestException Busy() => new("busy", null, HttpStatusCode.TooManyRequests);

    private static DialecticFixture Fixture(out ScriptedChatClient primary, out ScriptedChatClient fallback)
    {
        var f = new DialecticFixture();
        primary = new ScriptedChatClient("model-a");
        fallback = new ScriptedChatClient("model-b");
        f.Models["a"] = primary;
        f.Models["b"] = fallback;
        f.Llm.Profiles["default"] = new ModelProfile { Model = "a", Fallback = "backup" };
        f.Llm.Profiles["backup"] = new ModelProfile { Model = "b" };
        f.Tools.Add(new StubTool(DialecticToolNames.SearchMessages));
        return f;
    }

    private static async Task ReadyAsync(DialecticFixture f)
    {
        await f.SeedAsync();
        await f.Memory.AddAsync("likes tea");
    }
}
