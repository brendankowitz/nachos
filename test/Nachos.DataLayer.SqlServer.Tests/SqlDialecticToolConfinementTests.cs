using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Core.Dialectic;
using Nachos.Core.Dialectic.Tools;
using Nachos.Core.Memory;
using Nachos.Hosting;
using Nachos.Testing;
using Shouldly;

namespace Nachos.DataLayer.SqlServer.Tests;

/// <summary>
/// Each dialectic tool over SQL Server, read twice: once as bob about alice, and once with one of the two names replaced
/// by a peer whose name differs from it only in case. The second read returns nothing of the first's.
/// </summary>
[Collection(M2StoreContracts.Name)]
public sealed class SqlDialecticToolConfinementTests(SqlServerFixture fixture)
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Theory]
    [InlineData(DialecticToolNames.SearchMessages, """{"query":"zebra"}""", "Bob", "alice")]
    [InlineData(DialecticToolNames.GrepMessages, """{"text":"zebra"}""", "Bob", "alice")]
    [InlineData(DialecticToolNames.GetMessagesByDateRange, """{"after":"2026-01-01"}""", "Bob", "alice")]
    [InlineData(DialecticToolNames.SearchMessagesTemporal, """{"query":"zebra","after":"2026-01-01"}""", "Bob", "alice")]
    [InlineData(DialecticToolNames.SearchConclusions, """{"query":"alice likes zebras"}""", "bob", "Alice")]
    [InlineData(DialecticToolNames.GetReasoningChain, """{"conclusion_id":"$id"}""", "bob", "Alice")]
    [InlineData(DialecticToolNames.GetConclusionContext, """{"conclusion_id":"$id"}""", "bob", "Alice")]
    public async Task Tool_ReadsForThisPairOnly(string name, string arguments, string otherObserver, string otherObserved)
    {
        var database = await SqlTestDatabase.GetAsync(fixture, "m4-tool-confinement");
        var store = database.CreateStore(new FakeTimeProvider(new DateTimeOffset(2026, 10, 29, 9, 0, 0, TimeSpan.Zero)));
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection([]).Build());
        services.AddNachos(builder => builder.UseFakeAI());
        services.Replace(ServiceDescriptor.Singleton<IMemoryStore>(store));
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var scope = provider.CreateAsyncScope();

        var workspace = $"ws-{Guid.NewGuid():N}";
        await store.Workspaces.GetOrCreateAsync(workspace, null, null, Ct);
        foreach (var (session, first, second) in new[] { ("S1", "alice", "bob"), ("S2", "Alice", "Bob") })
        {
            await store.Sessions.GetOrCreateAsync(workspace, session, null, null,
                new Dictionary<string, SessionPeerConfig> { [first] = new(), [second] = new() }, Ct);
        }

        var message = (await store.Messages.AppendAsync(
            workspace, "S1", [new NewMessage("alice", "zebra is my favourite", 5, null, null)], null, [DeriveIntent.Derive], Ct)).Single();
        const string held = "alice likes zebras";
        var vector = await scope.ServiceProvider.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>()
            .GenerateVectorAsync(held, cancellationToken: Ct);
        var conclusion = (await store.Conclusions.InsertAsync(workspace,
            [new NewConclusion("bob", "alice", "S1", ConclusionLevel.Explicit, held, vector, [],
                new JsonObject { ["source_message_ids"] = new JsonArray(message.PublicId) })], Ct)).Single();
        var tool = scope.ServiceProvider.GetServices<IDialecticTool>().Single(candidate => candidate.Name == name);

        Task<ToolResult> ReadAsync(string observer, string observed) => tool.InvokeAsync(
            new DialecticToolContext(workspace, observer, observed, VisibilityPolicy.Unrestricted,
                new EvidenceCollector(null), new InputBudget(1_000_000)),
            JsonNode.Parse(arguments.Replace("$id", conclusion.PublicId, StringComparison.Ordinal))!.AsObject(), Ct);

        static string[] Read(ToolResult result) =>
            [.. result.Messages.Select(m => m.PublicId), .. result.Conclusions.Select(c => c.PublicId)];

        Read(await ReadAsync("bob", "alice")).ShouldNotBeEmpty();
        try
        {
            Read(await ReadAsync(otherObserver, otherObserved)).ShouldBeEmpty();
        }
        catch (ToolArgumentException) when (arguments.Contains("$id", StringComparison.Ordinal))
        {
            // The tools that take an id report a conclusion of another pair as missing.
        }
    }
}
