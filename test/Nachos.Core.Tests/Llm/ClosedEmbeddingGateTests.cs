using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Core.Llm;
using Nachos.Testing;
using Shouldly;

namespace Nachos.Core.Tests.Llm;

/// <summary>
/// The gate stays closed while the embedding model cannot be checked against the database's stamp. A worker waits for it;
/// a request must answer instead.
/// </summary>
public sealed class ClosedEmbeddingGateTests : IAsyncLifetime
{
    private const string W = "W";

    private readonly ServiceProvider _provider;
    private readonly IServiceScope _scope;

    public ClosedEmbeddingGateTests()
    {
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Llm:Profiles:default:Model"] = "scripted" })
            .Build());
        services.AddNachos(builder => builder.UseInMemory()
            .UseChatClient((_, _) => new ScriptedChatClient().EnqueueText("unused"))
            .UseEmbeddingGenerator(_ => new DeterministicEmbeddingGenerator(), _ => EmbeddingChunking.Cl100kBase()));
        _provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        _scope = _provider.CreateScope();
    }

    private NachosService Service => _scope.ServiceProvider.GetRequiredService<NachosService>();

    public async Task InitializeAsync()
    {
        await Service.GetOrCreateWorkspaceAsync(W);
        await Service.GetOrCreateSessionAsync(W, "S");
        await Service.GetOrCreatePeerAsync(W, "alice");
        _provider.GetRequiredService<EmbeddingSpaceGate>().Close();
    }

    public async Task DisposeAsync()
    {
        _scope.Dispose();
        await _provider.DisposeAsync();
    }

    [Theory]
    [InlineData("search")]
    [InlineData("representation")]
    [InlineData("conclusions/query")]
    [InlineData("chat")]
    public async Task AReadThatNeedsAnEmbedding_IsServiceUnavailableAtOnce(string route)
    {
        Task Call(CancellationToken ct) => route switch
        {
            "search" => Service.SearchWorkspaceAsync(W, new WorkspaceMessageSearchOptions("tea"), ct),
            "representation" => Service.GetRepresentationAsync(W, "alice", new PeerRepresentationGet(SearchQuery: "tea"), ct),
            "conclusions/query" => Service.QueryConclusionsAsync(W, new ConclusionQuery("tea"), ct),
            _ => Service.ChatAsync(W, "alice", new DialecticOptions("tea"), ct),
        };
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var error = await Should.ThrowAsync<ServiceUnavailableException>(() => Call(patience.Token));

        error.RetryAfter.ShouldBe(TimeSpan.FromSeconds(5));
        patience.IsCancellationRequested.ShouldBeFalse();
    }

    [Fact]
    public async Task CreatingAConclusion_SucceedsAndLeavesItPending()
    {
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var created = await Service.CreateConclusionsAsync(W, [new ConclusionCreate("likes tea", "alice", "alice", null)], patience.Token);

        created.ShouldHaveSingleItem();
        patience.IsCancellationRequested.ShouldBeFalse();
        var store = _scope.ServiceProvider.GetRequiredService<IMemoryStore>();
        (await store.Embeddings.CountPendingAsync(PendingEmbeddingKind.Conclusion, default)).ShouldBe(1);
    }
}
