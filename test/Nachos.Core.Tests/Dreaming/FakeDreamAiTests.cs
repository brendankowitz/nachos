using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Nachos.Core.Deriver;
using Nachos.Core.Dialectic;
using Nachos.Core.Dreaming;
using Nachos.Core.Llm;
using Nachos.Core.Summarizer;
using Nachos.Core.Tests.Memory;
using Shouldly;

namespace Nachos.Core.Tests.Dreaming;

/// <summary>D13: fake-AI mode answers the three dream agents, so a dream completes without a provider.</summary>
public sealed class FakeDreamAiTests
{
    [Fact]
    public async Task FakeAnswersEachDreamAgentWithoutToolCalls()
    {
        foreach (var agent in DreamAgentLoop.Agents)
        {
            using var kit = new DreamLoopKit { Model = new FakeChatClient() };

            // Through the real loop, with the agent's embedded prompt and a tool offered: one call, no tool call.
            (await kit.RunAsync(agent)).ShouldBe("no changes", agent);
            kit.Echoed.ShouldBeEmpty();

            using var fake = new FakeChatClient();
            var options = AgentCallTags.CreateOptions(agent, MemoryFixture.W, DreamAgentLoop.Prompt(agent));
            options.Tools = [kit.EchoTool()];
            var response = await fake.GetResponseAsync([new ChatMessage(ChatRole.User, kit.Context.ToUserMessage())], options);
            response.Messages.SelectMany(message => message.Contents).OfType<FunctionCallContent>().ShouldBeEmpty();
            response.Text.ShouldBe("no changes");
            response.ModelId.ShouldBe(FakeChatClient.ModelId);
        }
    }

    [Fact]
    public async Task FakeStillRejectsUnknownAgents()
    {
        // (guard) The fake answers only the agents it names; anything else needs a real chat client.
        using var fake = new FakeChatClient();
        foreach (var agent in new[] { "dream", "dream-unknown", "DREAM-DEDUCTION" })
        {
            var error = await Should.ThrowAsync<NotSupportedException>(() => fake.GetResponseAsync(
                [new ChatMessage(ChatRole.User, new JsonObject().ToJsonString())], AgentCallTags.CreateOptions(agent, MemoryFixture.W)));
            error.Message.ShouldContain("UseFakeAI");
            error.Message.ShouldContain(DeriverService.AgentName);
            error.Message.ShouldContain(SummarizerService.AgentName);
            error.Message.ShouldContain(DialecticService.AgentName);
        }

        await Should.ThrowAsync<NotSupportedException>(() =>
            fake.GetResponseAsync([new ChatMessage(ChatRole.User, "{}")], new ChatOptions()));
    }
}
