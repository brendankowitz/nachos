using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Core.Configuration;
using Nachos.Core.Llm;
using Nachos.Core.Memory;
using Nachos.Core.Search;
using Nachos.DataLayer.InMemory;
using Nachos.Testing;
using Shouldly;

namespace Nachos.Core.Tests.Search;

/// <summary>
/// A query of only white space has nothing to search for. It is accepted, and nothing is embedded for it: ten thousand
/// wide spaces are twice as many tokens as an embedding model takes.
/// </summary>
public sealed class BlankSearchQueryTests : IAsyncLifetime, IDisposable
{
    private const string W = "W";
    private static readonly string Blank = new('\u2003', 10_000);

    private readonly TokenLimitedEmbeddingGenerator _generator = new(EmbeddingChunking.DefaultMaxTokens);
    private readonly ScriptedChatClient _chat = new ScriptedChatClient().EnqueueText("tea");
    private readonly ServiceProvider _provider;
    private readonly IServiceScope _scope;

    public BlankSearchQueryTests()
    {
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Llm:Profiles:default:Model"] = "scripted" })
            .Build());
        services.AddNachos(builder => builder.UseInMemory()
            .UseChatClient((_, _) => _chat)
            .UseEmbeddingGenerator(_ => _generator, _ => EmbeddingChunking.Cl100kBase()));
        // The query is in the chat's input document, where its escaped spaces alone would use up the default budget and
        // leave no room for a prefetched row.
        services.Configure<NachosOptions>(options => options.Dialectic.MaxInputTokens = 200_000);
        _provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        _scope = _provider.CreateScope();
    }

    private NachosService Service => _scope.ServiceProvider.GetRequiredService<NachosService>();

    public async Task InitializeAsync()
    {
        await Service.GetOrCreateWorkspaceAsync(W);
        await Service.GetOrCreatePeerAsync(W, "alice");
        await Service.GetOrCreateSessionAsync(W, "S1");
        await Service.CreateMessagesAsync(W, "S1", [new MessageCreate("I like lemons", "alice")]);
        await Service.CreateConclusionsAsync(W, [new ConclusionCreate("alice likes lemons", "alice", "alice", null)]);
        _generator.Inputs.Clear();
    }

    public void Dispose() => _generator.Dispose();

    public async Task DisposeAsync()
    {
        _scope.Dispose();
        await _provider.DisposeAsync();
    }

    [Fact]
    public async Task MessageSearchAndConclusionQuery_ReturnNoRows()
    {
        (await Service.SearchWorkspaceAsync(W, new WorkspaceMessageSearchOptions(Blank))).ShouldBeEmpty();
        (await Service.QueryConclusionsAsync(W, new ConclusionQuery(Blank))).ShouldBeEmpty();

        _generator.Inputs.ShouldBeEmpty();
    }

    [Fact]
    public async Task TheRepresentationRoutes_AnswerAsWithoutASearchQuery()
    {
        var representation = await Service.GetRepresentationAsync(W, "alice", new PeerRepresentationGet(SearchQuery: Blank));
        var peer = await Service.GetPeerContextAsync(W, "alice", new PeerContextQuery(SearchQuery: Blank));
        var session = await Service.GetSessionContextAsync(W, "S1", new SessionContextQuery(PeerTarget: "alice", SearchQuery: Blank));

        representation.ShouldBe(await Service.GetRepresentationAsync(W, "alice", new PeerRepresentationGet()));
        representation.Representation.ShouldContain("alice likes lemons");
        peer.Representation.ShouldBe(representation.Representation);
        session.PeerRepresentation.ShouldNotBeNull().ShouldContain("alice likes lemons");
        _generator.Inputs.ShouldBeEmpty();
    }

    [Fact]
    public async Task ABlankQuery_DoesNotHideAMissingWorkspace()
    {
        await Should.ThrowAsync<NotFoundException>(() => Service.SearchWorkspaceAsync("nope", new WorkspaceMessageSearchOptions(Blank)));
        await Should.ThrowAsync<NotFoundException>(() => Service.QueryConclusionsAsync("nope", new ConclusionQuery(Blank)));
    }

    [Fact]
    public async Task AQueryWithoutWords_AndNoEmbeddingGenerator_DoesNotHideAMissingWorkspace()
    {
        var store = new InMemoryMemoryStore(TimeProvider.System);
        var search = new HybridSearchService(store, Microsoft.Extensions.Options.Options.Create(new NachosOptions()));

        await Should.ThrowAsync<NotFoundException>(() => search.SearchAsync(
            new MessageSearchRequest("nope", new MessageSearchScope.Workspace(), null), "!!!", 10, VisibilityPolicy.Unrestricted, default));
    }

    [Fact]
    public async Task WithoutAnEmbeddingGenerator_ABlankQueryIsStillAnswered()
    {
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddNachos(builder => builder.UseInMemory());
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        using var scope = provider.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<NachosService>();
        await service.GetOrCreateWorkspaceAsync(W);
        await service.GetOrCreatePeerAsync(W, "alice");

        (await service.QueryConclusionsAsync(W, new ConclusionQuery(Blank))).ShouldBeEmpty();
        (await service.GetRepresentationAsync(W, "alice", new PeerRepresentationGet(SearchQuery: Blank)))
            .ShouldBe(await service.GetRepresentationAsync(W, "alice", new PeerRepresentationGet()));
    }

    [Fact]
    public async Task ChatsPrefetch_ReadsAsWithoutASearchQuery()
    {
        await Service.ChatAsync(W, "alice", new DialecticOptions(Blank));

        _chat.Requests.ShouldHaveSingleItem().Messages.First(m => m.Role == ChatRole.User).Text.ShouldContain("alice likes lemons");
        _generator.Inputs.ShouldBeEmpty();
    }
}
