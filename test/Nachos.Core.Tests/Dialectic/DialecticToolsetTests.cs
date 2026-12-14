using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Nachos.Abstractions.Domain;
using Nachos.Core.Dialectic;
using Nachos.Core.Dialectic.Tools;
using Nachos.Core.Memory;
using Nachos.Core.Tests.Deriver;
using Nachos.Core.Tests.Memory;
using Nachos.Core.Tokens;
using Nachos.DataLayer.InMemory;
using Shouldly;

namespace Nachos.Core.Tests.Dialectic;

public sealed class DialecticToolsetTests
{
    private static readonly TiktokenTokenCounter Counter = new();

    private static IEnumerable<IDialecticTool> AllStubs() => DialecticToolNames.All.Select(name => new StubTool(name));

    private static string[] Names(IReadOnlyList<AIFunction> functions) => [.. functions.Select(f => f.Name)];

    [Fact]
    public void FiltersByLevelNames()
    {
        var toolset = new DialecticToolset(AllStubs(), Counter, new FlakyEmbeddingGenerator());

        Names(toolset.For(DialecticToolNames.Minimal, ToolKit.Context()))
            .ShouldBe([DialecticToolNames.SearchConclusions, DialecticToolNames.SearchMessages]);
        Names(toolset.For(DialecticToolNames.All, ToolKit.Context())).ShouldBe(DialecticToolNames.All);
        Names(toolset.For([DialecticToolNames.GrepMessages], ToolKit.Context())).ShouldBe([DialecticToolNames.GrepMessages]);
    }

    [Fact]
    public void Allowlist_DropsReasoningChain()
    {
        var toolset = new DialecticToolset(AllStubs(), Counter, new FlakyEmbeddingGenerator());

        Names(toolset.For(DialecticToolNames.All, ToolKit.Context(VisibilityPolicy.Create(["S1"], null))))
            .ShouldBe(DialecticToolNames.All.Where(n => n != DialecticToolNames.GetReasoningChain));
        Names(toolset.For(DialecticToolNames.All, ToolKit.Context())).ShouldContain(DialecticToolNames.GetReasoningChain);
    }

    [Fact]
    public void NoEmbeddingGenerator_DropsSearchConclusions()
    {
        var toolset = new DialecticToolset(AllStubs(), Counter);

        Names(toolset.For(DialecticToolNames.All, ToolKit.Context()))
            .ShouldBe(DialecticToolNames.All.Where(n => n != DialecticToolNames.SearchConclusions));
    }

    [Fact]
    public void OnlyDroppedTools_ReturnsEmptyList()
    {
        var withoutEmbeddings = new DialecticToolset(AllStubs(), Counter);
        var withEmbeddings = new DialecticToolset(AllStubs(), Counter, new FlakyEmbeddingGenerator());

        withoutEmbeddings.For([DialecticToolNames.SearchConclusions], ToolKit.Context()).ShouldBeEmpty();
        withEmbeddings.For([DialecticToolNames.GetReasoningChain], ToolKit.Context(VisibilityPolicy.Create(["S1"], null)))
            .ShouldBeEmpty();
        withEmbeddings.For([], ToolKit.Context()).ShouldBeEmpty();
    }

    [Fact]
    public void UnknownName_Throws()
    {
        Should.Throw<ArgumentException>(() => new DialecticToolset([new StubTool("delete_everything")], Counter))
            .Message.ShouldContain("delete_everything");
    }

    [Fact]
    public void DuplicateName_Throws()
    {
        Should.Throw<ArgumentException>(() => new DialecticToolset(
                [new StubTool(DialecticToolNames.SearchMessages), new StubTool(DialecticToolNames.SearchMessages)], Counter))
            .Message.ShouldContain(DialecticToolNames.SearchMessages);
    }

    [Fact]
    public void Registrations_AreScoped()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddNachos(builder => builder.UseInMemory());
        using var root = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

        Should.Throw<InvalidOperationException>(() => root.GetRequiredService<DialecticToolset>());
        Should.Throw<InvalidOperationException>(() => root.GetServices<IDialecticTool>().ToList());

        using var first = root.CreateScope();
        using var second = root.CreateScope();
        var toolset = first.ServiceProvider.GetRequiredService<DialecticToolset>();
        first.ServiceProvider.GetRequiredService<DialecticToolset>().ShouldBeSameAs(toolset);
        second.ServiceProvider.GetRequiredService<DialecticToolset>().ShouldNotBeSameAs(toolset);

        var tools = first.ServiceProvider.GetServices<IDialecticTool>().ToList();
        tools.Select(t => t.Name).ShouldBe([DialecticToolNames.SearchConclusions, DialecticToolNames.GetReasoningChain], ignoreOrder: true);
        first.ServiceProvider.GetServices<IDialecticTool>().ShouldBe(tools);
        var others = second.ServiceProvider.GetServices<IDialecticTool>().ToList();
        others.Count.ShouldBe(tools.Count);
        others.ShouldAllBe(other => tools.All(tool => !ReferenceEquals(tool, other)));
    }
}

/// <summary>A tool that reads nothing: it records its arguments and returns what the test gives it.</summary>
internal sealed class StubTool(string name, Func<JsonObject, CancellationToken, ToolResult>? invoke = null) : IDialecticTool
{
    public string Name => name;

    public string Description => $"Stands in for {name} in tests.";

    public JsonElement ParametersSchema { get; } =
        JsonElement.Parse("""{"type":"object","properties":{"q":{"type":"string"}},"additionalProperties":false}""");

    public List<JsonObject> Received { get; } = [];

    public Task<ToolResult> InvokeAsync(DialecticToolContext context, JsonObject arguments, CancellationToken ct)
    {
        Received.Add(arguments);
        return Task.FromResult(invoke?.Invoke(arguments, ct) ?? new ToolResult([], []));
    }
}

/// <summary>Contexts and rows shared by the dialectic tool tests.</summary>
internal static class ToolKit
{
    public static readonly DateTimeOffset Instant = new(2026, 10, 29, 9, 0, 0, TimeSpan.Zero);

    /// <summary>A request context in which bob reads what he knows about alice.</summary>
    public static DialecticToolContext Context(VisibilityPolicy? policy = null, int budget = 1_000_000, string? traceId = null) =>
        new(MemoryFixture.W, "bob", "alice", policy ?? VisibilityPolicy.Unrestricted, new EvidenceCollector(traceId),
            new InputBudget(budget));

    public static ConclusionRecord Conclusion(
        string id,
        string content = "likes tea",
        IReadOnlyList<string>? sourceIds = null,
        ConclusionLevel level = ConclusionLevel.Explicit,
        string? session = "S1") =>
        new(id, MemoryFixture.W, "bob", "alice", session, level, content, 1, sourceIds ?? [],
            new JsonObject { ["source_message_ids"] = new JsonArray("m-secret") }, Instant);

    public static MessageRecord Message(string id, string content = "hello") =>
        new(id, MemoryFixture.W, "S1", "alice", 7, content, 5, new JsonObject { ["private"] = "metadata-secret" }, Instant);

    public static ProjectedConclusion Projected(ConclusionRecord record) => new(record, record.SourceIds);

    /// <summary>A bound tool's result: the compact JSON text the adapter sends, parsed.</summary>
    public static JsonObject Parse(object? result) => JsonNode.Parse(result.ShouldBeOfType<string>())!.AsObject();

    /// <summary>The ids of the rows under <paramref name="key"/> in a rendered tool result.</summary>
    public static string[] Ids(object? result, string key) =>
        [.. Parse(result)[key]!.AsArray().Select(row => row!["id"]!.GetValue<string>())];

    /// <summary>Stores a conclusion with the given premises, as the Deriver will in M5.</summary>
    public static async Task<ConclusionRecord> InsertAsync(
        this MemoryFixture fixture,
        string content,
        IReadOnlyList<string>? sourceIds = null,
        string observer = "bob",
        string observed = "alice",
        string? session = "S1",
        ConclusionLevel level = ConclusionLevel.Deductive)
    {
        var vector = await fixture.Embeddings.GenerateVectorAsync(content);
        var created = await fixture.Store.Conclusions.InsertAsync(MemoryFixture.W,
            [new NewConclusion(observer, observed, session, level, content, vector, sourceIds ?? [], null)], CancellationToken.None);
        fixture.Clock.Advance(TimeSpan.FromMinutes(1));
        return created.Single();
    }
}
