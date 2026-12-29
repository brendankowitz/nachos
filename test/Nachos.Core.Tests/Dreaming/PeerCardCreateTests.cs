using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Nachos.Abstractions.Domain;
using Nachos.Core.Dreaming;
using Nachos.Testing;
using Shouldly;

namespace Nachos.Core.Tests.Dreaming;

/// <summary>
/// <c>peer_card.create</c> in dreams (spec §11.2 Q8, parent D-43): resolved for the workspace over the deployment default when the
/// dream runs, unset meaning true. When false, the omni specialists are not offered <c>update_peer_card</c> and the omni dream
/// otherwise runs as it would; a card refresh runs no model and is cancelled as disabled. Either way the card is unchanged.
/// </summary>
public sealed class PeerCardCreateTests
{
    private static readonly string[] DeductionTools =
    [
        DreamToolNames.GetRecentConclusions,
        DreamToolNames.SearchConclusions,
        DreamToolNames.SearchMessages,
        DreamToolNames.CreateDeductiveConclusions,
        DreamToolNames.DeleteConclusions,
    ];

    private static readonly string[] InductionTools =
    [
        DreamToolNames.GetRecentConclusions,
        DreamToolNames.SearchConclusions,
        DreamToolNames.SearchMessages,
        DreamToolNames.CreateInductiveConclusions,
    ];

    [Fact]
    public async Task OmniWithoutCreateOffersNoCardToolAndSucceeds()
    {
        await using var host = new DreamHost();
        var (before, name) = await ArrangeAsync(host, DreamHost.Omni(), workspaceCreate: false);
        // Each specialist tries to write the card anyway: it is told the tool is not offered, then answers.
        host.Chat
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard, DreamArgs.CardCiting(name.PublicId, "IDENTITY: Alice").Removing(name.PublicId, "IDENTITY: Al"))
            .EnqueueText("nothing to deduce")
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard, DreamArgs.CardCiting(name.PublicId, "IDENTITY: Alice", "ATTRIBUTE: Drinks tea"))
            .EnqueueText("nothing to induce");
        using var probe = TelemetryProbe.Start();

        await host.HandleAsync(await host.LeaseAsync());

        host.Agents().ShouldBe(
            [DreamAgentLoop.DeductionAgent, DreamAgentLoop.DeductionAgent, DreamAgentLoop.InductionAgent, DreamAgentLoop.InductionAgent]);
        ToolsOf(host.Chat.Requests[0]).ShouldBe(DeductionTools);
        ToolsOf(host.Chat.Requests[2]).ShouldBe(InductionTools);
        ResultOf(host.Chat.Requests[1]).ShouldContain("\"error\"", customMessage: "deduction was not offered update_peer_card");
        ResultOf(host.Chat.Requests[1]).ShouldContain("unknown tool", customMessage: "deduction returned the canonical unknown-tool answer");
        ResultOf(host.Chat.Requests[3]).ShouldContain("\"error\"", customMessage: "induction was not offered update_peer_card");
        ResultOf(host.Chat.Requests[3]).ShouldContain("unknown tool", customMessage: "induction returned the canonical unknown-tool answer");
        await ShouldBeUnchangedAsync(host, before);
        var item = host.Item();
        item.State.ShouldBe(DreamItemState.Succeeded);
        item.Error.ShouldBeNull("not partial, not cancelled");
        item.PartialReasons.ShouldBeEmpty();
        item.PhasesDone.ShouldBe([DreamPhase.Deduction, DreamPhase.Induction]);
        probe.Outcomes.ShouldBe([("omni", "succeeded")]);
    }

    [Theory]
    [InlineData(DreamTrigger.Manual, false)]
    [InlineData(DreamTrigger.Manual, true)]
    [InlineData(DreamTrigger.Deletion, false)]
    public async Task CardRefreshWithoutCreateIsCancelledDisabled(DreamTrigger trigger, bool rebuild)
    {
        await using var host = new DreamHost();
        var (before, name) = await ArrangeAsync(host, DreamHost.Refresh(trigger, rebuild), workspaceCreate: false);
        // What a model would do if one were called.
        host.Chat.EnqueueToolCall(DreamToolNames.UpdatePeerCard, DreamArgs.CardCiting(name.PublicId, "IDENTITY: Alice").Removing(name.PublicId, "IDENTITY: Al")).EnqueueText("renamed her");
        using var probe = TelemetryProbe.Start();

        await host.HandleAsync(await host.LeaseAsync());

        AssertCancelledDisabled(host, probe);
        await ShouldBeUnchangedAsync(host, before);
    }

    [Fact]
    public async Task CardRefreshFollowsTheDeploymentDefault()
    {
        await using var host = new DreamHost(nachos: options => options.PeerCard = new(Create: false));
        var (before, name) = await ArrangeAsync(host, DreamHost.Refresh(DreamTrigger.Manual), workspaceCreate: null);
        host.Chat.EnqueueToolCall(DreamToolNames.UpdatePeerCard, DreamArgs.CardCiting(name.PublicId, "IDENTITY: Alice").Removing(name.PublicId, "IDENTITY: Al")).EnqueueText("renamed her");
        using var probe = TelemetryProbe.Start();

        await host.HandleAsync(await host.LeaseAsync());

        AssertCancelledDisabled(host, probe);
        await ShouldBeUnchangedAsync(host, before);
    }

    [Fact]
    public async Task WorkspaceCreateOverridesTheDeploymentDefault()
    {
        // (guard) The workspace's create=true wins over a deployment default of false.
        await using var host = new DreamHost(nachos: options => options.PeerCard = new(Create: false));
        var (_, name) = await ArrangeAsync(host, DreamHost.Refresh(DreamTrigger.Manual), workspaceCreate: true);
        host.Chat.EnqueueToolCall(DreamToolNames.UpdatePeerCard, DreamArgs.CardCiting(name.PublicId, "IDENTITY: Alice").Removing(name.PublicId, "IDENTITY: Al")).EnqueueText("renamed her");
        using var probe = TelemetryProbe.Start();

        await host.HandleAsync(await host.LeaseAsync());

        AssertCardWrittenByRefresh(host, probe, await host.CardAsync());
    }

    [Fact]
    public async Task UnsetCreateLetsCardRefreshWriteTheCard()
    {
        // (guard) No workspace value and no deployment value: create defaults to true.
        await using var host = new DreamHost();
        var (_, name) = await ArrangeAsync(host, DreamHost.Refresh(DreamTrigger.Manual), workspaceCreate: null);
        host.Chat.EnqueueToolCall(DreamToolNames.UpdatePeerCard, DreamArgs.CardCiting(name.PublicId, "IDENTITY: Alice").Removing(name.PublicId, "IDENTITY: Al")).EnqueueText("renamed her");
        using var probe = TelemetryProbe.Start();

        await host.HandleAsync(await host.LeaseAsync());

        AssertCardWrittenByRefresh(host, probe, await host.CardAsync());
    }

    [Fact]
    public async Task UnsetCreateOffersOmniTheCardTool()
    {
        // (guard) No workspace value and no deployment value: both specialists are offered update_peer_card.
        await using var host = new DreamHost();
        var (_, name) = await ArrangeAsync(host, DreamHost.Omni(), workspaceCreate: null);
        host.Chat
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard, DreamArgs.CardCiting(name.PublicId, "IDENTITY: Alice").Removing(name.PublicId, "IDENTITY: Al"))
            .EnqueueText("added her name")
            .EnqueueText("nothing to induce");

        await host.HandleAsync(await host.LeaseAsync());

        ToolsOf(host.Chat.Requests[0]).ShouldBe([.. DeductionTools, DreamToolNames.UpdatePeerCard]);
        ToolsOf(host.Chat.Requests[2]).ShouldBe([.. InductionTools, DreamToolNames.UpdatePeerCard]);
        var card = (await host.CardAsync()).ShouldNotBeNull();
        card.Entries.ShouldBe(["IDENTITY: Alice"]);
        card.UpdatedBy.ShouldBe(PeerCardAuthor.Dream);
        host.Item().Error.ShouldBeNull();
    }

    /// <summary>
    /// Two explicit conclusions of bob about alice, the card <c>IDENTITY: Al</c> written through the API, workspace W's
    /// <c>peer_card.create</c> when <paramref name="workspaceCreate"/> is set, then <paramref name="request"/> scheduled; the
    /// clock then moves on, so a later card write is visible in <see cref="PeerCardRecord.UpdatedAt"/>.
    /// </summary>
    /// <returns>The card as written, and the conclusion that alice is called Alice.</returns>
    private static async Task<(PeerCardRecord Card, ConclusionRecord Name)> ArrangeAsync(
        DreamHost host, DreamRequest request, bool? workspaceCreate)
    {
        await host.SeedAsync();
        await host.DeriveAsync("alice likes tea");
        var name = await host.DeriveAsync("alice is called Alice");
        await host.Store.PeerCards.SetAsync(
            DreamHost.W, DreamHost.Observer, DreamHost.Observed, ["IDENTITY: Al"], PeerCardAuthor.Api, CancellationToken.None);
        if (workspaceCreate is { } create)
        {
            await host.Store.Workspaces.UpdateAsync(
                DreamHost.W, null, new JsonObject { ["peer_card"] = new JsonObject { ["create"] = create } }, CancellationToken.None);
        }

        (await host.ScheduleAsync(request)).ShouldBe(DreamScheduleResult.Scheduled);
        var card = (await host.CardAsync()).ShouldNotBeNull();
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        return (card, name);
    }

    private static void AssertCancelledDisabled(DreamHost host, TelemetryProbe probe)
    {
        host.Chat.Requests.ShouldBeEmpty("a card refresh that may not write the card calls no model");
        var item = host.Item(DreamType.CardRefresh);
        item.State.ShouldBe(DreamItemState.Succeeded);
        item.Error.ShouldBe(DreamOutcomes.CancelledDisabled);
        probe.Outcomes.ShouldBe([("card_refresh", "cancelled")]);
    }

    private static void AssertCardWrittenByRefresh(DreamHost host, TelemetryProbe probe, PeerCardRecord? card)
    {
        host.Agents().ShouldBe([DreamAgentLoop.CardRefreshAgent, DreamAgentLoop.CardRefreshAgent]);
        card.ShouldNotBeNull().Entries.ShouldBe(["IDENTITY: Alice"]);
        card.UpdatedBy.ShouldBe(PeerCardAuthor.Dream);
        host.Item(DreamType.CardRefresh).Error.ShouldBeNull();
        probe.Outcomes.ShouldBe([("card_refresh", "succeeded")]);
    }

    /// <summary>The live card is still <paramref name="before"/>: the same entries, written when and by whom it was.</summary>
    private static async Task ShouldBeUnchangedAsync(DreamHost host, PeerCardRecord before)
    {
        var card = (await host.CardAsync()).ShouldNotBeNull();
        card.Entries.ShouldBe(before.Entries);
        (card.UpdatedAt, card.UpdatedBy).ShouldBe((before.UpdatedAt, before.UpdatedBy), "the card was not written");
    }

    private static IReadOnlyList<string> ToolsOf(ChatRequest request) => [.. request.Options!.Tools!.Select(tool => tool.Name)];

    /// <summary>The result of the single tool call the previous reply made, as <paramref name="request"/> carries it back.</summary>
    private static string ResultOf(ChatRequest request) =>
        (string)request.Messages[^1].Contents.OfType<FunctionResultContent>().ShouldHaveSingleItem().Result!;
}
