using System.Text.Json.Nodes;
using Nachos.Abstractions.Domain;
using Nachos.Core.Dreaming;
using Nachos.Core.Memory;
using Nachos.Core.Tests.Memory;
using Shouldly;

namespace Nachos.Core.Tests.Dreaming;

public sealed class DreamAgentContextTests
{
    private static readonly DateTimeOffset Instant = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);

    private static PeerCardRecord Card(string observer = "bob", string observed = "alice", string workspace = MemoryFixture.W) =>
        new(workspace, observer, observed, ["IDENTITY: goes by Ally", "INSTRUCTION: keep answers short"], Instant, PeerCardAuthor.Api);

    private static JsonObject Document(DreamAgentContext context) =>
        JsonNode.Parse(context.ToUserMessage())!.AsObject();

    [Fact]
    public void ContextNeverIncludesInvisibleMemory()
    {
        var visible = Document(DreamToolKit.Context(card: Card()));
        visible["peer_card"]!.AsArray().Select(entry => entry!.GetValue<string>())
            .ShouldBe(["IDENTITY: goes by Ally", "INSTRUCTION: keep answers short"]);

        // A card aggregates every session, so a session allowlist hides it (§11.8) and the context leaves it out.
        var restricted = DreamToolKit.Context(card: Card(), policy: VisibilityPolicy.Create(["S1"], null));
        restricted.CardEntries.ShouldBeNull();
        var document = restricted.ToUserMessage();
        JsonNode.Parse(document)!["peer_card"].ShouldBeNull();
        document.ShouldNotContain("Ally");

        // Another collection's card is never the observer's to read about this peer.
        Should.Throw<ArgumentException>(() => DreamToolKit.Context(card: Card(observer: "alice", observed: "bob")));
        Should.Throw<ArgumentException>(() => DreamToolKit.Context(card: Card(workspace: "other")));
    }

    [Fact]
    public void RebuildOmitsTheExistingCard()
    {
        var refresh = new DreamAgentContext(
            DreamToolKit.Request(type: DreamType.CardRefresh), Card(), VisibilityPolicy.Unrestricted);
        Document(refresh)["peer_card"]!.AsArray().Count.ShouldBe(2);
        Document(refresh)["rebuild"]!.GetValue<bool>().ShouldBeFalse();

        var rebuild = new DreamAgentContext(
            DreamToolKit.Request(type: DreamType.CardRefresh, rebuild: true), Card(), VisibilityPolicy.Unrestricted);

        rebuild.CardEntries.ShouldBeNull();
        var document = Document(rebuild);
        document["peer_card"].ShouldBeNull();
        document["rebuild"]!.GetValue<bool>().ShouldBeTrue();
        rebuild.ToUserMessage().ShouldNotContain("Ally");
    }
}
