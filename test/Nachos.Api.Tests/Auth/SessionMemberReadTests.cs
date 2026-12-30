using System.Text.Json;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Shouldly;

namespace Nachos.Api.Tests.Auth;

/// <summary>
/// A member's key reads the whole session, what was sent before its peer joined included, for as long as the peer is a
/// member (spec §9.2). Peer p2 joins session s1 after p1's two messages and the summary of the first.
/// </summary>
public sealed class SessionMemberReadTests
{
    private const string S = "/v3/workspaces/A/sessions/s1";
    private const string Summary = "p1 named the first codeword";

    /// <param name="route">Below the session; <c>{id}</c> is the first message.</param>
    /// <param name="expected">All sent before p2 joined.</param>
    [Theory]
    [InlineData("GET", "/context", null, Summary, "marigold")]
    [InlineData("GET", "/summaries", null, Summary)]
    [InlineData("POST", "/search", """{"query":"heliotrope"}""", "heliotrope")]
    [InlineData("POST", "/messages/list", "{}", "heliotrope", "marigold")]
    [InlineData("GET", "/messages/{id}", null, "heliotrope")]
    public async Task PeerKey_ReadsWhatWasSentBeforeItsPeerJoined_UntilThePeerLeaves(
        string method, string route, string? body, params string[] expected)
    {
        using var host = new AuthHost();
        var first = await SeedAsync(host);
        var path = S + route.Replace("{id}", first, StringComparison.Ordinal);
        var key = AuthHost.Key("nonmember");
        await host.Send(method, path, body, key, 401);

        await JoinAsync(host);
        var read = (await host.Send(method, path, body, key, 200)).GetRawText();
        expected.ShouldAllBe(text => read.Contains(text));

        await host.Send("DELETE", S + "/peers", """["p2"]""", AuthHost.Key("workspace"), 200);
        await host.Send(method, path, body, key, 401);
    }

    /// <summary>The perspective picks whose representation is added. It does not narrow the messages or the summary.</summary>
    [Fact]
    public async Task PeerPerspective_DoesNotFilterMessagesOrSummary()
    {
        using var host = new AuthHost();
        await SeedAsync(host);
        await JoinAsync(host);

        var context = await host.Send("GET", S + "/context?peer_target=p1&peer_perspective=p2", null, AuthHost.Key("nonmember"), 200);

        context.GetProperty("summary").GetProperty("content").GetString().ShouldBe(Summary);
        context.GetProperty("messages").EnumerateArray().Select(message => message.GetProperty("content").GetString())
            .ShouldBe(["codeword marigold"]);
    }

    /// <summary>The peer's own search keeps to its membership window, unlike the session's.</summary>
    [Fact]
    public async Task PeerSearch_LeavesOutWhatWasSentBeforeThePeerJoined()
    {
        using var host = new AuthHost();
        await SeedAsync(host);
        await JoinAsync(host);
        await SayAsync(host, "codeword periwinkle");

        var found = await host.Send(
            "POST", "/v3/workspaces/A/peers/p2/search", """{"query":"codeword"}""", AuthHost.Key("nonmember"), 200);

        found.EnumerateArray().Select(message => message.GetProperty("content").GetString()).ShouldBe(["codeword periwinkle"]);
    }

    /// <returns>The id of the first message, which the summary covers.</returns>
    private static async Task<string> SeedAsync(AuthHost host)
    {
        await host.Seed();
        // The worker makes summaries, so this one is saved through the store.
        var first = (await host.Store.Messages.AppendAsync(
            "A", "s1", new MessageAppend([new NewMessage("p1", "codeword heliotrope", 3, null, null)], Summary: new SummaryIntent(1, 1)), default)).Single();
        var policy = new Dictionary<WorkTaskType, WorkBatchPolicy> { [WorkTaskType.Summary] = WorkBatchPolicy.Immediate };
        var lease = (await host.Store.WorkQueue.TryAcquireAsync("test", policy, TimeSpan.FromMinutes(5), default)).ShouldNotBeNull();
        await host.Store.Summaries.SaveAsync(
            lease, "A", "s1", [new NewSummary(SummaryKind.Short, Summary, first.PublicId, first.Seq, 6)], default);
        await SayAsync(host, "codeword marigold");
        return first.PublicId;
    }

    private static Task<JsonElement> SayAsync(AuthHost host, string content) => host.Send(
        "POST", S + "/messages", $$"""{"messages":[{"peer_id":"p1","content":"{{content}}"}]}""", AuthHost.Key("workspace"), 201);

    private static Task<JsonElement> JoinAsync(AuthHost host) =>
        host.Send("POST", S + "/peers", """{"p2":{}}""", AuthHost.Key("workspace"), 200);
}
