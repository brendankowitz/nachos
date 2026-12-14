using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Shouldly;
using Nachos.Testing;

namespace Nachos.Core.Tests.Llm;

public sealed class ScriptedChatClientTests
{
    private static readonly ChatMessage[] Prompt = [new(ChatRole.User, "hello")];

    private static ChatOptions WithTools() => new() { Tools = [AIFunctionFactory.Create(() => "x", "lookup")] };

    [Fact]
    public async Task ToolCall_IsFunctionCallContent()
    {
        var client = new ScriptedChatClient()
            .EnqueueToolCall("lookup", new JsonObject { ["query"] = "cats" })
            .EnqueueToolCalls(("first", new JsonObject()), ("second", new JsonObject { ["n"] = 2 }));

        var single = await client.GetResponseAsync(Prompt, WithTools(), CancellationToken.None);
        var several = await client.GetResponseAsync(Prompt, WithTools(), CancellationToken.None);

        var call = single.Messages.ShouldHaveSingleItem().Contents.ShouldHaveSingleItem().ShouldBeOfType<FunctionCallContent>();
        call.Name.ShouldBe("lookup");
        call.CallId.ShouldNotBeNullOrEmpty();
        call.Arguments!["query"].ShouldBeOfType<JsonElement>().GetString().ShouldBe("cats");
        var calls = several.Messages.ShouldHaveSingleItem().Contents.OfType<FunctionCallContent>().ToList();
        calls.Select(c => c.Name).ShouldBe(["first", "second"]);
        calls.Select(c => c.CallId).Distinct().Count().ShouldBe(2);
        call.CallId.ShouldNotBe(calls[0].CallId);
    }

    [Fact]
    public async Task ToolCallWithoutToolsOffered_Throws()
    {
        var client = new ScriptedChatClient().EnqueueToolCall("lookup", new JsonObject());

        await Should.ThrowAsync<InvalidOperationException>(
            () => client.GetResponseAsync(Prompt, new ChatOptions(), CancellationToken.None));

        client.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task CallWhileToolsOffered_AnswersWhenToolsNull()
    {
        var client = new ScriptedChatClient().CallWhileToolsOffered("lookup", new JsonObject { ["q"] = "x" }, "done");

        var withTools = await client.GetResponseAsync(Prompt, WithTools(), CancellationToken.None);
        var again = await client.GetResponseAsync(Prompt, WithTools(), CancellationToken.None);
        var withoutTools = await client.GetResponseAsync(Prompt, new ChatOptions { Tools = null }, CancellationToken.None);
        var noOptions = await client.GetResponseAsync(Prompt, cancellationToken: CancellationToken.None);

        withTools.Messages.Single().Contents.OfType<FunctionCallContent>().ShouldHaveSingleItem().Name.ShouldBe("lookup");
        again.Messages.Single().Contents.OfType<FunctionCallContent>().ShouldHaveSingleItem().Name.ShouldBe("lookup");
        withoutTools.Text.ShouldBe("done");
        noOptions.Text.ShouldBe("done");
        client.Requests.Count.ShouldBe(4);
    }

    [Fact]
    public async Task Stream_YieldsChunksInOrder()
    {
        var client = new ScriptedChatClient().EnqueueStream("one", "two", "three");

        var updates = await Collect(client.GetStreamingResponseAsync(Prompt, cancellationToken: CancellationToken.None));

        updates.Where(u => u.Text.Length > 0).Select(u => u.Text).ShouldBe(["one", "two", "three"]);
    }

    [Fact]
    public async Task EmptyStream_YieldsNothing()
    {
        var client = new ScriptedChatClient().EnqueueStream();

        var updates = await Collect(client.GetStreamingResponseAsync(Prompt, cancellationToken: CancellationToken.None));

        updates.ShouldBeEmpty();
        client.Requests.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task BlockUntilCancelled_ObservesToken()
    {
        var client = new ScriptedChatClient().EnqueueBlockUntilCancelled();
        using var cts = new CancellationTokenSource();

        var call = client.GetResponseAsync(Prompt, cancellationToken: cts.Token);
        client.CancellationObserved.IsCompleted.ShouldBeFalse();
        await cts.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => call);
        await client.CancellationObserved.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
    }

    [Fact]
    public async Task Responses_CarryDeterministicUsageAndModelId()
    {
        var given = new UsageDetails { InputTokenCount = 7, OutputTokenCount = 8 };
        var client = new ScriptedChatClient()
            .EnqueueText("answer")
            .EnqueueText("answer", given)
            .EnqueueToolCall("lookup", new JsonObject { ["q"] = "x" })
            .EnqueueStream("ab", "cde")
            .EnqueueStream()
            .EnqueueStream();
        var other = new ScriptedChatClient("other-model").EnqueueText("hi");

        var text = await client.GetResponseAsync(Prompt, cancellationToken: CancellationToken.None);
        var explicitUsage = await client.GetResponseAsync(Prompt, cancellationToken: CancellationToken.None);
        var tool = await client.GetResponseAsync(Prompt, WithTools(), CancellationToken.None);
        var streamed = await Collect(client.GetStreamingResponseAsync(Prompt, cancellationToken: CancellationToken.None));
        var aggregated = streamed.ToChatResponse();
        var empty = await Collect(client.GetStreamingResponseAsync(Prompt, cancellationToken: CancellationToken.None));
        var emptyAggregated = await client.GetResponseAsync(Prompt, cancellationToken: CancellationToken.None);

        text.ModelId.ShouldBe("scripted-model");
        text.Usage!.InputTokenCount.ShouldBe(5);
        text.Usage.OutputTokenCount.ShouldBe(6);
        explicitUsage.Usage.ShouldBeSameAs(given);
        explicitUsage.ModelId.ShouldBe("scripted-model");
        tool.ModelId.ShouldBe("scripted-model");
        tool.Usage!.InputTokenCount.ShouldBe(5);
        tool.Usage.OutputTokenCount.ShouldBe(new JsonObject { ["q"] = "x" }.ToJsonString().Length);
        streamed.Last().Contents.OfType<UsageContent>().ShouldHaveSingleItem();
        streamed.Where(u => u.Text.Length > 0).ShouldAllBe(u => u.ModelId == "scripted-model");
        aggregated.ModelId.ShouldBe("scripted-model");
        aggregated.Usage!.InputTokenCount.ShouldBe(5);
        aggregated.Usage.OutputTokenCount.ShouldBe(5);
        empty.ShouldBeEmpty();
        emptyAggregated.ModelId.ShouldBe("scripted-model");
        emptyAggregated.Usage!.InputTokenCount.ShouldBe(5);
        emptyAggregated.Usage.OutputTokenCount.ShouldBe(0);
        (await other.GetResponseAsync(Prompt, cancellationToken: CancellationToken.None)).ModelId.ShouldBe("other-model");
    }

    private static async Task<List<ChatResponseUpdate>> Collect(IAsyncEnumerable<ChatResponseUpdate> stream)
    {
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in stream)
        {
            updates.Add(update);
        }

        return updates;
    }
}
