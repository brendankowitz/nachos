using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Core.Configuration;
using Nachos.Core.Dialectic;
using Nachos.Core.Dialectic.Tools;
using Nachos.Core.Memory;
using Nachos.Core.Search;
using Nachos.Core.Tests.Deriver;
using Nachos.Core.Tests.Memory;
using Nachos.Core.Tokens;
using Nachos.DataLayer.InMemory;
using Nachos.Testing;
using Shouldly;

namespace Nachos.Core.Tests.Dialectic;

/// <summary>The five message-reading tools (D8) and their registration.</summary>
public sealed class MessageToolTests
{
    [Fact]
    public async Task SearchMessages_FindsVisibleMessagesBestFirst()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var tea = await f.PostAsync("alice", "green tea in the morning");
        await f.PostAsync("alice", "black coffee at noon");
        var teaToo = await f.PostAsync("alice", "more tea, and tea again", session: "S2");

        var result = await MessageToolKit.InvokeAsync(MessageToolKit.SearchMessages(f), new() { ["query"] = "tea" });

        result.Conclusions.ShouldBeEmpty();
        MessageToolKit.Ids(result).ShouldBe([teaToo.PublicId, tea.PublicId], ignoreOrder: true);
        (await MessageToolKit.InvokeAsync(MessageToolKit.SearchMessages(f), new() { ["query"] = "tea", ["limit"] = 1 }))
            .Messages.Count.ShouldBe(1);
        // A message matching both query terms ranks ahead of one matching one.
        MessageToolKit.Ids(await MessageToolKit.InvokeAsync(MessageToolKit.SearchMessages(f), new() { ["query"] = "green tea" }))
            .ShouldBe([tea.PublicId, teaToo.PublicId]);
    }

    [Fact]
    public async Task SearchMessages_WithoutEmbeddingGenerator_IsLexicalAndStillFinds()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var tea = await f.PostAsync("alice", "green tea in the morning");
        await f.PostAsync("alice", "black coffee at noon");
        var teaToo = await f.PostAsync("alice", "more tea, and tea again", session: "S2");
        var lexical = new SearchMessagesTool(new HybridSearchService(f.Store, Options.Create(new NachosOptions())));
        var embedded = f.Embeddings.Calls;

        var result = await MessageToolKit.InvokeAsync(lexical, new() { ["query"] = "green tea" });

        MessageToolKit.Ids(result).ShouldBe([tea.PublicId, teaToo.PublicId]);
        f.Embeddings.Calls.ShouldBe(embedded, "without a generator nothing is embedded");
    }

    [Fact]
    public async Task Grep_FindsSubstring_NewestFirst()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var older = await f.PostAsync("alice", "I like Tea");
        await f.PostAsync("alice", "coffee only");
        var newer = await f.PostAsync("bob", "steatite tea set", session: "S2");

        var grep = MessageToolKit.GrepMessages(f);

        MessageToolKit.Ids(await MessageToolKit.InvokeAsync(grep, new() { ["text"] = "TEA" })).ShouldBe([newer.PublicId, older.PublicId]);
        MessageToolKit.Ids(await MessageToolKit.InvokeAsync(grep, new() { ["text"] = "tea", ["limit"] = 1 })).ShouldBe([newer.PublicId]);
    }

    [Fact]
    public async Task Grep_IsLiteralAndCaseInsensitive()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var percent = await f.PostAsync("alice", "100% sure");
        await f.PostAsync("alice", "1000 sure");
        var underscore = await f.PostAsync("alice", "a_b c");
        await f.PostAsync("alice", "axb c");
        var brackets = await f.PostAsync("alice", "[x] marks the spot");
        await f.PostAsync("alice", "x marks the spot");
        await f.PostAsync("alice", "a.b and a*b");

        var grep = MessageToolKit.GrepMessages(f);

        MessageToolKit.Ids(await MessageToolKit.InvokeAsync(grep, new() { ["text"] = "100%" })).ShouldBe([percent.PublicId]);
        MessageToolKit.Ids(await MessageToolKit.InvokeAsync(grep, new() { ["text"] = "A_B" })).ShouldBe([underscore.PublicId]);
        MessageToolKit.Ids(await MessageToolKit.InvokeAsync(grep, new() { ["text"] = "[X]" })).ShouldBe([brackets.PublicId]);
        (await MessageToolKit.InvokeAsync(grep, new() { ["text"] = "a.*b" })).Messages.ShouldBeEmpty();
    }

    [Fact]
    public async Task DateRange_ReturnsTheWindow()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var m1 = await f.PostAsync("alice", "one");
        var m2 = await f.PostAsync("alice", "two");
        var m3 = await f.PostAsync("bob", "three", session: "S2");
        var m4 = await f.PostAsync("alice", "four");
        var range = MessageToolKit.DateRange(f);

        MessageToolKit.Ids(await MessageToolKit.InvokeAsync(range, new() { ["after"] = Iso(m2), ["before"] = Iso(m4) }))
            .ShouldBe([m2.PublicId, m3.PublicId], "after is inclusive, before exclusive, oldest first by default");
        MessageToolKit.Ids(await MessageToolKit.InvokeAsync(range,
                new() { ["after"] = Iso(m2), ["before"] = Iso(m4), ["newest_first"] = true }))
            .ShouldBe([m3.PublicId, m2.PublicId]);
        MessageToolKit.Ids(await MessageToolKit.InvokeAsync(range, new() { ["after"] = Iso(m3) })).ShouldBe([m3.PublicId, m4.PublicId]);
        MessageToolKit.Ids(await MessageToolKit.InvokeAsync(range, new() { ["before"] = Iso(m2) })).ShouldBe([m1.PublicId]);
        MessageToolKit.Ids(await MessageToolKit.InvokeAsync(range, new() { ["before"] = Iso(m4), ["limit"] = 2, ["newest_first"] = true }))
            .ShouldBe([m3.PublicId, m2.PublicId]);
        // A date alone is UTC midnight; a date-time without an offset is UTC, as in filters.
        MessageToolKit.Ids(await MessageToolKit.InvokeAsync(range, new() { ["after"] = "2026-10-29" })).Length.ShouldBe(4);
        MessageToolKit.Ids(await MessageToolKit.InvokeAsync(range,
                new() { ["after"] = m2.CreatedAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture) }))
            .ShouldBe([m2.PublicId, m3.PublicId, m4.PublicId]);
    }

    [Fact]
    public async Task DateRange_RequiresOneBound()
    {
        using var f = await new MemoryFixture().SeedAsync();
        await f.PostAsync("alice", "one");
        var range = MessageToolKit.DateRange(f);

        JsonObject[] invalid =
        [
            [],
            new() { ["limit"] = 5 },
            new() { ["after"] = null, ["before"] = null },
            new() { ["after"] = "yesterday" },
            new() { ["after"] = "10/29/2026" },
            new() { ["after"] = 20261029 },
            new() { ["before"] = "2026-10-29T09:00:00+0100" },
            new() { ["after"] = "2026-10-30", ["before"] = "2026-10-29" },
            new() { ["after"] = "2026-10-29", ["before"] = "2026-10-29" },
            new() { ["after"] = "2026-10-29", ["newest_first"] = "yes" },
            new() { ["after"] = "2026-10-29", ["limit"] = 0 },
            new() { ["after"] = "2026-10-29", ["limit"] = 26 },
            new() { ["after"] = "2026-10-29", ["query"] = "tea" },
        ];
        foreach (var arguments in invalid)
        {
            await Should.ThrowAsync<ToolArgumentException>(() => MessageToolKit.InvokeAsync(range, arguments), arguments.ToJsonString());
        }

        var error = await Should.ThrowAsync<ToolArgumentException>(() => MessageToolKit.InvokeAsync(range, []));
        error.Message.ShouldContain("after");
        error.Message.ShouldContain("before");
    }

    [Fact]
    public async Task Temporal_CombinesQueryAndWindow()
    {
        using var f = await new MemoryFixture().SeedAsync();
        await f.PostAsync("alice", "tea early");
        var from = await f.PostAsync("alice", "tea in the window");
        await f.PostAsync("alice", "coffee in the window");
        var until = await f.PostAsync("alice", "tea late");
        var temporal = MessageToolKit.Temporal(f);

        MessageToolKit.Ids(await MessageToolKit.InvokeAsync(temporal,
                new() { ["query"] = "tea", ["after"] = Iso(from), ["before"] = Iso(until) }))
            .ShouldBe([from.PublicId]);
        MessageToolKit.Ids(await MessageToolKit.InvokeAsync(temporal, new() { ["query"] = "tea", ["after"] = Iso(from) }))
            .ShouldBe([from.PublicId, until.PublicId], ignoreOrder: true);
        JsonObject[] invalid =
        [
            new() { ["query"] = "tea" },
            new() { ["after"] = Iso(from) },
            new() { ["query"] = "", ["after"] = Iso(from) },
            new() { ["query"] = "tea", ["after"] = Iso(until), ["before"] = Iso(from) },
            new() { ["query"] = "tea", ["after"] = "soon" },
            new() { ["query"] = "tea", ["after"] = Iso(from), ["newest_first"] = true },
        ];
        foreach (var arguments in invalid)
        {
            await Should.ThrowAsync<ToolArgumentException>(() => MessageToolKit.InvokeAsync(temporal, arguments), arguments.ToJsonString());
        }
    }

    [Fact]
    public async Task ConclusionContext_WindowAroundSources()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var s1 = new List<MessageRecord>();
        for (var i = 1; i <= 7; i++)
        {
            s1.Add(await f.PostAsync("alice", $"s1 message {i}"));
        }

        var s2 = new List<MessageRecord>();
        for (var i = 1; i <= 3; i++)
        {
            s2.Add(await f.PostAsync("alice", $"s2 message {i}", session: "S2"));
        }

        var conclusion = await MessageToolKit.ConcludeAsync(f, "alice counts messages", [s1[3].PublicId, s2[0].PublicId]);
        var tool = MessageToolKit.ConclusionContext(f);

        var result = await MessageToolKit.InvokeAsync(tool, new() { ["conclusion_id"] = conclusion.PublicId, ["radius"] = 1 });

        result.Conclusions.ShouldHaveSingleItem().PublicId.ShouldBe(conclusion.PublicId);
        MessageToolKit.Ids(result).ShouldBe([s1[2].PublicId, s1[3].PublicId, s1[4].PublicId, s2[0].PublicId, s2[1].PublicId]);
        MessageToolKit.Ids(await MessageToolKit.InvokeAsync(tool, new() { ["conclusion_id"] = conclusion.PublicId, ["radius"] = 0 }))
            .ShouldBe([s1[3].PublicId, s2[0].PublicId]);
        MessageToolKit.Ids(await MessageToolKit.InvokeAsync(tool, new() { ["conclusion_id"] = conclusion.PublicId }))
            .ShouldBe([.. s1.Skip(1).Take(5).Select(m => m.PublicId), .. s2.Select(m => m.PublicId)], "radius defaults to 2");

        // Overlapping windows list each message once; here both windows are in one session, so the list is in Seq order.
        var twoSources = await MessageToolKit.ConcludeAsync(f, "alice counts again", [s1[1].PublicId, s1[2].PublicId]);
        MessageToolKit.Ids(await MessageToolKit.InvokeAsync(tool, new() { ["conclusion_id"] = twoSources.PublicId, ["radius"] = 1 }))
            .ShouldBe([s1[0].PublicId, s1[1].PublicId, s1[2].PublicId, s1[3].PublicId]);
    }

    [Fact]
    public async Task ConclusionContext_WindowsListedPerSource_NotMergedByTime()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var before = await f.PostAsync("alice", "an S2 message before the first source", session: "S2");
        var first = await f.PostAsync("alice", "the first source, in S1");
        var second = await f.PostAsync("alice", "the second source, in S2", session: "S2");
        var conclusion = await MessageToolKit.ConcludeAsync(f, "alice talks in two sessions", [second.PublicId, first.PublicId]);

        var result = await MessageToolKit.InvokeAsync(MessageToolKit.ConclusionContext(f),
            new() { ["conclusion_id"] = conclusion.PublicId, ["radius"] = 1 });

        // Sources oldest first, each followed by its window in Seq order: the second source's window starts before the first source.
        MessageToolKit.Ids(result).ShouldBe([first.PublicId, before.PublicId, second.PublicId]);
        before.CreatedAt.ShouldBeLessThan(first.CreatedAt);
    }

    [Fact]
    public async Task ConclusionContext_ApiConclusionWithoutSources_ReturnsConclusionOnly()
    {
        using var f = await new MemoryFixture().SeedAsync();
        await f.PostAsync("alice", "a message the conclusion does not cite");
        var created = (await f.Service.CreateConclusionsAsync(MemoryFixture.W, [new ConclusionCreate("likes tea", "bob", "alice", "S1")]))
            .ShouldHaveSingleItem();

        var result = await MessageToolKit.InvokeAsync(MessageToolKit.ConclusionContext(f), new() { ["conclusion_id"] = created.Id });

        result.Conclusions.ShouldHaveSingleItem().PublicId.ShouldBe(created.Id);
        result.Messages.ShouldBeEmpty();
    }

    [Fact]
    public async Task ConclusionContext_SourcesCappedAtFive()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var messages = new List<MessageRecord>();
        for (var i = 0; i < 7; i++)
        {
            messages.Add(await f.PostAsync("alice", $"source {i}", session: i % 2 == 0 ? "S1" : "S2"));
        }

        var conclusion = await MessageToolKit.ConcludeAsync(f, "alice talks a lot", [.. messages.Select(m => m.PublicId)]);

        var result = await MessageToolKit.InvokeAsync(MessageToolKit.ConclusionContext(f),
            new() { ["conclusion_id"] = conclusion.PublicId, ["radius"] = 0 });

        MessageToolKit.Ids(result).ShouldBe([.. messages.Take(5).Select(m => m.PublicId)], ignoreOrder: true);
    }

    [Fact]
    public async Task ConclusionContext_OtherCollectionOrMissing_IsArgumentError()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var aboutBob = await f.AddAsync("bob likes tea", observer: "alice", observed: "bob");
        var tool = MessageToolKit.ConclusionContext(f);

        var other = await Should.ThrowAsync<ToolArgumentException>(
            () => MessageToolKit.InvokeAsync(tool, new() { ["conclusion_id"] = aboutBob.PublicId }));
        var missing = await Should.ThrowAsync<ToolArgumentException>(
            () => MessageToolKit.InvokeAsync(tool, new() { ["conclusion_id"] = "nope" }));

        other.Message.ShouldBe($"No conclusion '{aboutBob.PublicId}' is available.");
        missing.Message.ShouldBe("No conclusion 'nope' is available.");
        JsonObject[] invalid =
        [
            [],
            new() { ["conclusion_id"] = "" },
            new() { ["conclusion_id"] = aboutBob.PublicId, ["radius"] = -1 },
            new() { ["conclusion_id"] = aboutBob.PublicId, ["radius"] = 6 },
            new() { ["conclusion_id"] = aboutBob.PublicId, ["depth"] = 1 },
        ];
        foreach (var arguments in invalid)
        {
            await Should.ThrowAsync<ToolArgumentException>(() => MessageToolKit.InvokeAsync(tool, arguments), arguments.ToJsonString());
        }
    }

    [Fact]
    public async Task SearchAndGrep_ArgumentsValidated()
    {
        using var f = await new MemoryFixture().SeedAsync();
        (IDialecticTool Tool, string Text, int Max)[] cases =
            [(MessageToolKit.SearchMessages(f), "query", 1_000), (MessageToolKit.GrepMessages(f), "text", 200)];
        foreach (var (tool, text, max) in cases)
        {
            JsonObject[] invalid =
            [
                [],
                new() { [text] = "" },
                new() { [text] = new string('a', max + 1) },
                new() { [text] = 5 },
                new() { [text] = "tea", ["limit"] = 0 },
                new() { [text] = "tea", ["limit"] = 26 },
                new() { [text] = "tea", ["limit"] = 2.5 },
                new() { [text] = "tea", ["top_k"] = 5 },
            ];
            foreach (var arguments in invalid)
            {
                await Should.ThrowAsync<ToolArgumentException>(() => MessageToolKit.InvokeAsync(tool, arguments), $"{tool.Name} {arguments.ToJsonString()}");
            }

            (await MessageToolKit.InvokeAsync(tool, new() { [text] = new string('a', max), ["limit"] = 25 })).Messages.ShouldBeEmpty();
        }
    }

    [Fact]
    public void AllSevenRegistered()
    {
        using var host = new DialecticHost();
        using var scope = host.Services.CreateScope();

        var tools = scope.ServiceProvider.GetServices<IDialecticTool>().ToList();
        var toolset = scope.ServiceProvider.GetRequiredService<DialecticToolset>();

        tools.Select(t => t.Name).ShouldBe(DialecticToolNames.All, ignoreOrder: true);
        toolset.For(DialecticToolNames.All, ToolKit.Context()).Select(t => t.Name).ShouldBe(DialecticToolNames.All);
    }

    [Fact]
    public void StartupFloor_AllSeven_WithinMinimumBudget()
    {
        using var host = new DialecticHost();
        using var scope = host.Services.CreateScope();
        var tools = scope.ServiceProvider.GetServices<IDialecticTool>().ToList();
        tools.Count.ShouldBe(DialecticToolNames.All.Count);
        var options = new NachosOptions();
        options.Deriver.MaxCustomInstructionsTokens.ShouldBe(2_000);

        var floor = DialecticService.MinimumInputTokens(scope.ServiceProvider.GetRequiredService<ITokenCounter>(), tools, options);

        floor.ShouldBeLessThanOrEqualTo(10_000, "the documented minimum of Nachos:Dialectic:MaxInputTokens must validate");
    }

    [Fact]
    public async Task Minimal_RegisteredToolsAreTheTwo()
    {
        using var host = new DialecticHost();
        await host.SeedAsync();
        host.Chat.EnqueueText("answer").EnqueueText("answer");
        using var scope = host.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<NachosService>();

        await service.ChatAsync(MemoryFixture.W, "bob", new DialecticOptions("What does alice drink?", "minimal", Target: "alice"));
        await service.ChatAsync(MemoryFixture.W, "bob", new DialecticOptions("What does alice drink?", "low", Target: "alice"));

        DialecticFixture.ToolNames(host.Chat.Requests[0])
            .ShouldBe([DialecticToolNames.SearchConclusions, DialecticToolNames.SearchMessages]);
        DialecticFixture.ToolNames(host.Chat.Requests[1]).ShouldBe(DialecticToolNames.All);
    }

    private static string Iso(MessageRecord message) => message.CreatedAt.ToString("O", CultureInfo.InvariantCulture);
}

/// <summary>
/// The hosting registration (<c>AddNachos</c>, in-memory) with an offline embedding generator and a scripted chat model,
/// so a test sees the tools a real host offers.
/// </summary>
internal sealed class DialecticHost : IDisposable
{
    private readonly ServiceProvider _provider;

    public DialecticHost()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        // Registered directly, not with UseEmbeddingGenerator, whose startup check would hold every request until a host runs it.
        services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new FlakyEmbeddingGenerator());
        services.AddNachos(builder =>
        {
            builder.UseInMemory();
            builder.UseChatClient((_, _) => Chat);
        });
        _provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
    }

    public ScriptedChatClient Chat { get; } = new();

    public IServiceProvider Services => _provider;

    /// <summary>Workspace W with alice and bob in S1, bob observing.</summary>
    public async Task SeedAsync()
    {
        using var scope = _provider.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IMemoryStore>();
        await store.Workspaces.GetOrCreateAsync(MemoryFixture.W, null, null, default);
        await store.Sessions.GetOrCreateAsync(MemoryFixture.W, "S1", null, null,
            new Dictionary<string, SessionPeerConfig> { ["alice"] = new(), ["bob"] = new(ObserveOthers: true) }, default);
    }

    public void Dispose() => _provider.Dispose();
}

/// <summary>The real message tools over a <see cref="MemoryFixture"/>, and how the tests call them.</summary>
internal static class MessageToolKit
{
    public static SearchMessagesTool SearchMessages(MemoryFixture f) => new(f.Search);

    public static GrepMessagesTool GrepMessages(MemoryFixture f) => new(f.Search);

    public static GetMessagesByDateRangeTool DateRange(MemoryFixture f) => new(f.Search);

    public static SearchMessagesTemporalTool Temporal(MemoryFixture f) => new(f.Search);

    public static GetConclusionContextTool ConclusionContext(MemoryFixture f) => new(f.Conclusions, f.Search);

    /// <summary>bob's read of what he knows about alice, under <paramref name="policy"/>.</summary>
    public static Task<ToolResult> InvokeAsync(IDialecticTool tool, JsonObject arguments, VisibilityPolicy? policy = null) =>
        tool.InvokeAsync(ToolKit.Context(policy), arguments, CancellationToken.None);

    public static string[] Ids(ToolResult result) => [.. result.Messages.Select(m => m.PublicId)];

    public static string[] Contents(ToolResult result) => [.. result.Messages.Select(m => m.Content)];

    /// <summary>
    /// Stores a conclusion bob holds about alice citing <paramref name="sourceMessageIds"/>, as the Deriver records them.
    /// </summary>
    public static async Task<ConclusionRecord> ConcludeAsync(
        MemoryFixture f,
        string content,
        IReadOnlyList<string> sourceMessageIds,
        string? session = "S1",
        ConclusionLevel level = ConclusionLevel.Explicit,
        IReadOnlyList<string>? sourceIds = null)
    {
        var vector = await f.Embeddings.GenerateVectorAsync(content);
        var metadata = new JsonObject
        {
            ["source_message_ids"] = new JsonArray([.. sourceMessageIds.Select(id => JsonValue.Create(id))]),
        };
        var created = await f.Store.Conclusions.InsertAsync(MemoryFixture.W,
            [new NewConclusion("bob", "alice", session, level, content, vector, sourceIds ?? [], metadata)], CancellationToken.None);
        f.Clock.Advance(TimeSpan.FromMinutes(1));
        return created.Single();
    }
}
