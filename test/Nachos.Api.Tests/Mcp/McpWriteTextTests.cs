using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol.Client;
using ModelContextProtocol.Server;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Work;
using Nachos.Api.Tests.Auth;
using Nachos.Core.Deletion;
using Nachos.Core.Dreaming;
using Nachos.Core.Memory;
using Nachos.Core.Validation;
using Nachos.Mcp;
using Shouldly;

namespace Nachos.Api.Tests.Mcp;

/// <summary>
/// A model knows a tool only by its texts. So the limits, the defaults and the lasting effects that the texts of a tool that
/// changes something promise are looked up here beside the calls that show them. Not every sentence is: what a model does later,
/// in the background, is only followed to the queue and to the tools that model has.
/// </summary>
public sealed class McpWriteTextTests
{
    private static async Task<JsonElement> Call(AuthHost host, string tool, string arguments, string identity = "admin")
    {
        var (_, _, body) = await host.Post(AuthHost.Key(identity),
            McpHost.Rpc("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = JsonNode.Parse(arguments) }));
        return JsonElement.Parse(body[body.IndexOf('{', StringComparison.Ordinal)..]).GetProperty("result");
    }

    private static async Task<JsonElement> Ok(AuthHost host, string tool, string arguments)
    {
        var result = await Call(host, tool, arguments);
        IsError(result).ShouldBeFalse($"{tool} {arguments}: {result}");
        return result.GetProperty("structuredContent");
    }

    private static bool IsError(JsonElement result) => result.TryGetProperty("isError", out var error) && error.GetBoolean();

    private static string Text(AuthHost host, string tool) => host.Tools().Single(t => t.ProtocolTool.Name == tool).ProtocolTool.Description!;

    private static string Advice(AuthHost host, string tool) =>
        host.Tools().Single(t => t.ProtocolTool.Name == tool).Metadata.OfType<IfUnansweredAttribute>().Single().Advice;

    /// <summary>The schema of an argument, or of a member of the entries of a list: "messages.content".</summary>
    private static JsonElement Schema(AuthHost host, string tool, string argument)
    {
        var schema = host.Tools().Single(t => t.ProtocolTool.Name == tool).ProtocolTool.InputSchema;
        foreach (var name in argument.Split('.'))
        {
            schema = (schema.TryGetProperty("items", out var entry) ? entry : schema).GetProperty("properties").GetProperty(name);
        }

        return schema;
    }

    private static string Text(AuthHost host, string tool, string argument) => Schema(host, tool, argument).GetProperty("description").GetString()!;

    /// <summary>The next work of this type that is due.</summary>
    private static Task<WorkLease?> Next(AuthHost host, WorkTaskType type) => host.Store.WorkQueue.TryAcquireAsync("test",
        new Dictionary<WorkTaskType, WorkBatchPolicy> { [type] = WorkBatchPolicy.Immediate }, TimeSpan.FromMinutes(5), default);

    private static Task<int> Pending(AuthHost host) => Units(host, "pending");

    private static async Task<int> Units(AuthHost host, string state) =>
        (await Ok(host, "workspace_queue_status", """{"workspace_id":"A"}""")).GetProperty(state + "_work_units").GetInt32();

    [Theory]
    [InlineData("s1", "s1", "s1")]
    [InlineData("s1", "s2", null)]
    [InlineData("s1", null, null)]
    [InlineData(null, "s1", null)]
    public async Task ADreamRequest_JoinsTheOneThatWaits(string? first, string? second, string? waiting)
    {
        using var host = McpHost.Create();
        await host.SeedAll();
        var before = await Pending(host);
        foreach (var session in new[] { first, second })
        {
            var arguments = new JsonObject { ["workspace_id"] = "A", ["dream_type"] = "omni", ["observer"] = "p1" };
            if (session is not null) arguments["session_id"] = session;
            // Not the session, which the waiting dream need not have.
            (await Ok(host, "workspace_schedule_dream", arguments.ToJsonString())).GetRawText()
                .ShouldBe("""{"workspace_id":"A","dream_type":"omni","observer":"p1","observed":"p1","accepted":true}""");
            (await Pending(host)).ShouldBe(before + 1);
        }

        var dream = (await Next(host, WorkTaskType.Dream)).ShouldNotBeNull().Items.ShouldHaveSingleItem();
        ((string?)dream.Payload["session_id"]).ShouldBe(waiting);
        dream.SessionName.ShouldBe(waiting);
        (await Next(host, WorkTaskType.Dream)).ShouldBeNull();
        Text(host, "workspace_schedule_dream").ShouldContain("One dream at most waits for each dream_type, observer and observed, and another request joins it: "
            + "requests for different sessions become one for all sessions, and a request for one session changes nothing if the waiting dream is for all.");
    }

    [Theory]
    [InlineData("card_refresh", true, null)]
    [InlineData("card_refresh", false, "s1")]
    [InlineData("omni", true, "s1")]
    public async Task ADeletion_JoinsTheCardRefreshThatWaits_ForAllSessions(string type, bool samePair, string? waiting)
    {
        using var host = McpHost.Create();
        var seeded = await host.SeedAll();
        await Ok(host, "workspace_schedule_dream", $$"""{"workspace_id":"A","dream_type":"{{type}}","observer":"p1","session_id":"s1"}""");
        var before = await Pending(host);

        await Ok(host, "conclusion_delete", $$"""{"workspace_id":"A","conclusion_id":"{{(samePair ? seeded.Conclusion1 : seeded.Conclusion2)}}"}""");

        // Beside an omni dream, or one of another observer and observed, the deletion has a refresh of its own.
        (await Pending(host)).ShouldBe(type == "card_refresh" && samePair ? before : before + 1);
        var dream = (await Next(host, WorkTaskType.Dream)).ShouldNotBeNull().Items.ShouldHaveSingleItem();
        ((string?)dream.Payload["dream_type"]).ShouldBe(type);
        ((string?)dream.Payload["session_id"]).ShouldBe(waiting);
        dream.SessionName.ShouldBe(waiting);
        Text(host, "workspace_schedule_dream").ShouldContain("Deleting a conclusion with the same observer and observed makes a waiting card_refresh one for all sessions too.");
    }

    // What the last part of the sentence means for an argument other than the session.
    [Theory]
    [InlineData("""{"workspace_id":"A","dream_type":"card_refresh","observer":"p1","rebuild":true}""", true)]
    [InlineData("""{"workspace_id":"A","dream_type":"card_refresh","observer":"p1","rebuild":true,"session_id":"s1"}""", false)]
    public async Task ARebuild_JoinsTheWaitingDream_UnlessItIsForOneSessionOnly(string request, bool rebuilds)
    {
        using var host = McpHost.Create();
        await host.SeedAll();
        await Ok(host, "workspace_schedule_dream", """{"workspace_id":"A","dream_type":"card_refresh","observer":"p1"}""");

        await Ok(host, "workspace_schedule_dream", request);

        ((bool)(await Next(host, WorkTaskType.Dream)).ShouldNotBeNull().Items.ShouldHaveSingleItem().Payload["rebuild"]!).ShouldBe(rebuilds);
    }

    [Theory]
    [InlineData("omni", "p2")]
    [InlineData("card_refresh", "p1")]
    public async Task ADreamOfAnotherKind_WaitsBesideIt(string type, string observed)
    {
        using var host = McpHost.Create();
        await host.SeedAll();
        await Ok(host, "workspace_schedule_dream", """{"workspace_id":"A","dream_type":"omni","observer":"p1"}""");
        var one = await Pending(host);

        await Ok(host, "workspace_schedule_dream", $$"""{"workspace_id":"A","dream_type":"{{type}}","observer":"p1","observed":"{{observed}}"}""");

        (await Pending(host)).ShouldBe(one + 1);
    }

    [Fact]
    public async Task ADreamRequest_QueuesNothingWhileSuchADreamRuns_AndAnotherAfterwards()
    {
        const string Request = """{"workspace_id":"A","dream_type":"omni","observer":"p1"}""";
        using var host = McpHost.Create();
        await host.SeedAll();
        var (pending, inProgress) = (await Pending(host), await Units(host, "in_progress"));
        await Ok(host, "workspace_schedule_dream", Request);
        (await Pending(host)).ShouldBe(pending + 1);
        var running = (await Next(host, WorkTaskType.Dream)).ShouldNotBeNull();
        (await host.Store.Dreams.BeginAsync(running, new DreamGateThresholds(2, TimeSpan.FromHours(1), TimeSpan.FromHours(8)), default)).Ended.ShouldBeNull();
        (await Units(host, "in_progress")).ShouldBe(inProgress + 1);

        await Ok(host, "workspace_schedule_dream", """{"workspace_id":"A","dream_type":"omni","observer":"p1","session_id":"s1"}""");

        (await Pending(host)).ShouldBe(pending);
        await host.Store.Dreams.CancelAsync(running, DreamCancelReason.Disabled, default);
        (await Next(host, WorkTaskType.Dream)).ShouldBeNull();
        (await Units(host, "in_progress")).ShouldBe(inProgress);
        Advice(host, "workspace_schedule_dream").ShouldBe("workspace_queue_status counts a dream as pending or in progress until it has run. "
            + "Repeating the call queues nothing more until then, and another dream after that.");
        Text(host, "workspace_schedule_dream").ShouldContain("A request made while such a dream runs queues nothing.");

        await Ok(host, "workspace_schedule_dream", Request);
        (await Next(host, WorkTaskType.Dream)).ShouldNotBeNull();
    }

    [Fact]
    public async Task ARebuild_IsOnlyForTheTypeItsTextNames()
    {
        using var host = McpHost.Create();
        await host.SeedAll();
        string[] types = [.. Schema(host, "workspace_schedule_dream", "dream_type").GetProperty("enum").EnumerateArray().Select(type => type.GetString()!)];
        types.ShouldBe(["omni", "card_refresh"]);
        foreach (var type in types)
        {
            var refused = IsError(await Call(host, "workspace_schedule_dream",
                $$"""{"workspace_id":"A","dream_type":"{{type}}","observer":"p1","rebuild":true}"""));
            Text(host, "workspace_schedule_dream", "rebuild").Contains($"Only for {type}.", StringComparison.Ordinal).ShouldBe(!refused, type);
        }
    }

    /// <summary>Stores what a dream would: a conclusion that p1 reasoned from these.</summary>
    private static async Task<string> Reasoned(AuthHost host, params string[] sources) =>
        (await host.Store.Conclusions.InsertAsync("A",
            [new("p1", "p1", null, ConclusionLevel.Deductive, "reasoned from " + string.Join(' ', sources), null, sources, null)], default))[0].PublicId;

    private static async Task<bool> Exists(AuthHost host, string conclusion)
    {
        var result = await Call(host, "conclusion_get", $$"""{"workspace_id":"A","conclusion_id":"{{conclusion}}"}""");
        if (!IsError(result)) return true;
        result.GetProperty("structuredContent").GetProperty("code").GetString().ShouldBe("not_found");
        return false;
    }

    /// <summary>The card refreshes in the queue, by the peers of the card. They wait a while, so the clock is moved.</summary>
    private static async Task<string[]> CardRefreshes(AuthHost host, FakeTimeProvider clock)
    {
        clock.Advance(DreamDefaults.DeletionRefreshDelay);
        var found = new List<string>();
        while (await Next(host, WorkTaskType.Dream) is { } lease)
        {
            found.AddRange(lease.Items.Select(item => $"{item.Payload["dream_type"]} {item.Payload["observer"]} {item.Payload["observed"]}"));
            await host.Store.WorkQueue.CompleteAsync(lease, default);
        }

        return [.. found.Order(StringComparer.Ordinal)];
    }

    /// <summary>A host with the tools that delete but not the one that schedules dreams, on a clock of its own.</summary>
    private static AuthHost Deleting(FakeTimeProvider clock)
    {
        var host = McpHost.Create();
        host.ConfigurationOverride = McpHost.Switches("true", null);
        host.UseClock(clock);
        return host;
    }

    [Fact]
    public async Task DeletingAConclusion_DeletesWhatWasReasonedOnlyFromIt_AndQueuesACardRefresh()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var host = Deleting(clock);
        var seeded = await host.SeedAll();
        var only = await Reasoned(host, seeded.Conclusion1);
        var andThat = await Reasoned(host, only);
        var alsoAnother = await Reasoned(host, seeded.Conclusion1, seeded.Conclusion2);
        (await CardRefreshes(host, clock)).ShouldBeEmpty();
        var arguments = $$"""{"workspace_id":"A","conclusion_id":"{{seeded.Conclusion1}}"}""";

        var first = await Ok(host, "conclusion_delete", arguments);

        (await Exists(host, seeded.Conclusion1)).ShouldBeFalse();
        (await Exists(host, only)).ShouldBeFalse();
        (await Exists(host, andThat)).ShouldBeFalse();
        (await Exists(host, alsoAnother)).ShouldBeTrue();
        (await CardRefreshes(host, clock)).ShouldBe(["card_refresh p1 p1"]);
        // It does not exist any more now, and that is no error.
        (await Ok(host, "conclusion_delete", arguments)).GetRawText().ShouldBe(first.GetRawText());
        (await CardRefreshes(host, clock)).ShouldBeEmpty();

        var text = Text(host, "conclusion_delete");
        text.ShouldContain("with it every conclusion that was reasoned only from it. "
            + "A model may then update the peer cards concerned, in the background, which costs tokens.");
        text.ShouldContain("A conclusion that does not exist is no error: the result is the same.");
        Advice(host, "conclusion_delete").ShouldContain("conclusion_get finds no conclusion that is deleted.");
    }

    [Fact]
    public async Task DeletingASession_ShowsItAsNotActiveAtFirst_AndRemovesWhatItsTextSays()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var host = Deleting(clock);
        var seeded = await host.SeedAll();
        var only = await Reasoned(host, seeded.Conclusion1);
        (await CardRefreshes(host, clock)).ShouldBeEmpty();
        const string Arguments = """{"workspace_id":"A","session_id":"s1"}""";

        for (var i = 0; i < 2; i++)
        {
            (await Ok(host, "session_delete", Arguments)).GetRawText().ShouldBe("""{"workspace_id":"A","session_id":"s1","accepted":true}""");
        }

        (await Listed()).ShouldBe(false);
        (await Exists(host, seeded.Conclusion1)).ShouldBeTrue();
        (await Call(host, "message_add", """{"workspace_id":"A","session_id":"s1","messages":[{"peer_id":"p1","content":"x"}]}"""))
            .GetProperty("structuredContent").GetProperty("code").GetString().ShouldBe("conflict");

        // What the worker does in the background.
        var work = (await Next(host, WorkTaskType.Deletion)).ShouldNotBeNull();
        await ActivatorUtilities.CreateInstance<DeletionService>(host.Services).HandleAsync(work, default);

        (await Listed()).ShouldBeNull();
        (await Exists(host, seeded.Conclusion1)).ShouldBeFalse();
        (await Exists(host, only)).ShouldBeFalse();
        (await Exists(host, seeded.Conclusion2)).ShouldBeTrue("it belongs to no session");
        (await CardRefreshes(host, clock)).ShouldBe(["card_refresh p1 p1"]);

        var text = Text(host, "session_delete");
        text.ShouldContain("with its messages, its summaries, the conclusions that belong to it and every conclusion that was reasoned only from those.");
        text.ShouldContain("The result says that the deletion was accepted; it finishes later, in the background.");
        text.ShouldContain("From then on nothing can be written to the session, and until it is finished session_list still shows it, as not active. "
            + "A model may then update the peer cards concerned, which costs tokens.");
        Advice(host, "session_delete").ShouldContain("session_list shows the session as not active once its deletion is accepted, and no longer when it is finished.");

        async Task<bool?> Listed() => (await Ok(host, "session_list", """{"workspace_id":"A"}""")).GetProperty("sessions").EnumerateArray()
            .Where(session => session.GetProperty("id").GetString() == "s1").Select(session => (bool?)session.GetProperty("is_active").GetBoolean()).SingleOrDefault();
    }

    /// <summary>Those who draw conclusions from what this peer says in s1, as the queued work names them.</summary>
    private static async Task<IReadOnlyList<string>> Observers(AuthHost host, string speaker)
    {
        while (await Next(host, WorkTaskType.Representation) is { } earlier) await host.Store.WorkQueue.CompleteAsync(earlier, default);
        await Ok(host, "message_add", $$"""{"workspace_id":"A","session_id":"s1","messages":[{"peer_id":"{{speaker}}","content":"x"}]}""");
        if (await Next(host, WorkTaskType.Representation) is not { } lease) return [];
        await host.Store.WorkQueue.CompleteAsync(lease, default);
        return RepresentationPayload.Read(lease.Items.ShouldHaveSingleItem().Payload).Observers;
    }

    // p1 and p2 are members; what the tools say about a member that exists already is what p2 gets.
    [Theory]
    [InlineData("session_create")]
    [InlineData("session_add_peers")]
    public async Task TheObserveSettings_ReplaceTheOnesAMemberHas_AndHaveTheDefaultsTheTextsName(string tool)
    {
        using var host = McpHost.Create();
        await host.SeedAll();

        await Give("""{"peer_id":"p2","observe_me":false,"observe_others":true}""");
        (await Observers(host, "p1")).ShouldBe(["p1", "p2"]);
        (await Observers(host, "p2")).ShouldBeEmpty();

        await Give("""{"peer_id":"p2"}""");
        (await Observers(host, "p1")).ShouldBe(["p1"]);
        (await Observers(host, "p2")).ShouldBe(["p2"]);
        Text(host, tool).ShouldContain("For a peer that is a member already, the observe settings you give replace the ones it has in this session, "
            + "and a setting you leave out goes back to its default.");
        Text(host, tool, "peers.observe_others").ShouldEndWith("; false when omitted.");

        await host.Rest(AuthHost.Key("admin")).UpdatePeerAsync("A", "p2", configuration: new() { ["observe_me"] = false });
        await Give("""{"peer_id":"p2","observe_me":true}""");
        (await Observers(host, "p2")).ShouldBeEmpty();
        Text(host, tool, "peers.observe_me").ShouldEndWith("; true when omitted, but always off if the peer's own configuration turns it off.");

        Task Give(string peer) => Ok(host, tool, $$"""{"workspace_id":"A","session_id":"s1","peers":[{{peer}}]}""");
    }

    [Fact]
    public async Task ASessionThatExists_KeepsItsMetadata_AndGetsThePeers()
    {
        using var host = McpHost.Create();
        await host.SeedAll();
        var before = await Session();

        var result = await Ok(host, "session_create",
            """{"workspace_id":"A","session_id":"s1","metadata":{"replaced":true},"peers":[{"peer_id":"p3"}]}""");

        (await Session()).GetRawText().ShouldBe(before.GetRawText());
        before.GetProperty("metadata").GetRawText().ShouldContain("seeded-value");
        result.GetProperty("created_at").GetDateTimeOffset().ShouldBe(before.GetProperty("created_at").GetDateTimeOffset());
        (await Members(host)).ShouldContain("p3");
        Text(host, "session_create").ShouldContain("A session that exists already keeps its metadata, whatever you give; "
            + "created_at shows when it was created. The peers you give become its members in both cases.");

        await Ok(host, "session_create", """{"workspace_id":"A","session_id":"fresh","peers":[{"peer_id":"p3"}]}""");
        (await Members(host, "fresh")).ShouldBe(["p3"]);

        async Task<JsonElement> Session() => (await host.Send("POST", "/v3/workspaces/A/sessions/list", "{}", AuthHost.Key("admin"), 200))
            .GetProperty("items").EnumerateArray().Single(session => session.GetProperty("id").GetString() == "s1");
    }

    private static async Task<string[]> Members(AuthHost host, string session = "s1") =>
        [.. (await Ok(host, "session_list_peers", $$"""{"workspace_id":"A","session_id":"{{session}}"}""")).GetProperty("peers").EnumerateArray()
            .Select(peer => peer.GetProperty("id").GetString()!)];

    [Fact]
    public async Task AfterAMembershipIsLost_TheMembersShowIt_ButNotTheirSettings()
    {
        using var host = McpHost.Create();
        await host.SeedAll();
        var before = await Settings();

        await Ok(host, "session_add_peers", """{"workspace_id":"A","session_id":"s1","peers":[{"peer_id":"p1","observe_others":true}]}""");

        (await Settings()).ShouldBe(before);
        foreach (var tool in new[] { "session_create", "session_add_peers" })
        {
            Advice(host, tool).ShouldMatch("session_list_peers shows? .*members, but not their observe settings. Repeating the call is safe: it changes nothing more.$");
        }

        async Task<string> Settings() => (await Ok(host, "session_list_peers", """{"workspace_id":"A","session_id":"s1"}""")).GetRawText();
    }

    [Fact]
    public async Task APeerThatIsRemoved_LeavesItsPast()
    {
        using var host = McpHost.Create();
        var seeded = await host.SeedAll();
        await Ok(host, "session_add_peers", """{"workspace_id":"A","session_id":"s1","peers":[{"peer_id":"p2"}]}""");
        await Ok(host, "message_add", """{"workspace_id":"A","session_id":"s1","messages":[{"peer_id":"p2","content":"said by p2"}]}""");
        var seen = await Seen();
        seen.ShouldContain("said by p2");

        // p3 is not a member.
        await Ok(host, "session_remove_peers", """{"workspace_id":"A","session_id":"s1","peer_ids":["p1","p2","p3"]}""");
        await Ok(host, "message_add", """{"workspace_id":"A","session_id":"s1","messages":[{"peer_id":"p3","content":"said later"}]}""");

        (await Members(host)).ShouldBe(["p3"]);
        (await Exists(host, seeded.Conclusion1)).ShouldBeTrue();
        (await Ok(host, "message_list", """{"workspace_id":"A","session_id":"s1"}""")).GetRawText().ShouldContain("said by p2");
        // As a member it saw what was sent then, and it still sees that and no more.
        (await Seen()).ShouldBe(seen);
        Text(host, "session_remove_peers").ShouldContain("A peer's past stays: its messages, what was concluded from them, "
            + "and its view of the messages sent while it was a member. A peer that is not a member is ignored.");

        async Task<string> Seen() => string.Join('\n', (await Ok(host, "peer_search", """{"workspace_id":"A","peer_id":"p2","query":"said"}"""))
            .GetProperty("messages").EnumerateArray().Select(message => message.GetProperty("content").GetString()).Order(StringComparer.Ordinal));
    }

    private static string Message(string session, string content, string? key) =>
        $$"""{"workspace_id":"A","session_id":"{{session}}","messages":[{"peer_id":"p1","content":"{{content}}"}]{{(key is null ? "" : $",\"idempotency_key\":\"{key}\"")}}}""";

    private static async Task<long> Messages(AuthHost host) =>
        (await host.Rest(AuthHost.Key("admin")).ListMessagesAsync("A", "s1", null, new())).Total;

    /// <summary>The number is that of <c>/mcp</c>, which counts the whole request and refuses it before a tool runs.</summary>
    [Theory]
    [InlineData("message_add", "messages", "\"peer_id\":\"p1\"")]
    [InlineData("conclusion_create", "conclusions", "\"observer_id\":\"p1\",\"observed_id\":\"p1\"")]
    public async Task ABatch_FitsInACallOfTheSizeThatTheTextSays(string tool, string list, string members)
    {
        using var host = McpHost.Create();
        await host.SeedAll();
        var bytes = Number(Text(host, tool), @"A call that is larger than (\d+) MiB in all can be refused, so split a larger batch\.") * 1024 * 1024;

        (await Send(bytes)).ShouldBe((HttpStatusCode.OK, 100));
        (await Send(bytes + 1)).ShouldBe((HttpStatusCode.RequestEntityTooLarge, 0));

        // A hundred entries, all of them stored or none, in a request of exactly this size.
        async Task<(HttpStatusCode, long)> Send(int size)
        {
            var before = await Stored();
            var start = $$"""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"{{tool}}","arguments":{"workspace_id":"A",{{(tool == "message_add" ? "\"session_id\":\"s1\"," : "")}}"{{list}}":[""";
            const string End = "]}}}";
            var entry = Words(20_900);
            var first = string.Concat(Enumerable.Repeat($$"""{{{members}},"content":"{{entry}}"},""", 99)) + $$"""{{{members}},"content":""" + "\"";
            var request = start + first + Words(size - start.Length - first.Length - 2 - End.Length) + "\"}" + End;
            using var content = new StringContent(request, Encoding.UTF8, "application/json");
            content.Headers.ContentLength.ShouldBe(size);
            var (status, _, _) = await host.Post(AuthHost.Key("admin"), content);
            return (status, await Stored() - before);
        }

        static string Words(int length) => string.Concat(Enumerable.Repeat("tea ", (length / 4) + 1))[..length];

        async Task<long> Stored() => tool == "message_add"
            ? await Messages(host)
            : (await host.Rest(AuthHost.Key("admin")).ListConclusionsAsync("A", null, new())).Total;
    }

    [Fact]
    public async Task AnIdempotencyKey_NamesOneCallInTheWorkspace_ForAsLongAsTheTextSays()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var host = McpHost.Create();
        host.UseClock(clock);
        await host.SeedAll();
        var text = Text(host, "message_add", "idempotency_key");
        var (longest, hours) = (Number(text, @"1 to (\d+) ASCII characters"), Number(text, @"Within (\d+) hours, the same call with the same key stores nothing more and gives the same result; another call with that key is refused\."));
        var key = new string('k', longest);
        var stored = await Messages(host);

        var first = await Ok(host, "message_add", Message("s1", "x", key));
        clock.Advance(TimeSpan.FromHours(hours) - TimeSpan.FromSeconds(1));

        (await Ok(host, "message_add", Message("s1", "x", key))).GetRawText().ShouldBe(first.GetRawText());
        (await Messages(host)).ShouldBe(stored + 1);
        (await Refusal(Message("s1", "y", key))).ShouldBe("invalid");
        (await Refusal(Message("s2", "x", key))).ShouldBe("invalid");
        (await Refusal(Message("s1", "x", key + "k"))).ShouldBe("invalid");
        text.ShouldContain("names this call and no other in the workspace.");

        clock.Advance(TimeSpan.FromSeconds(1));
        await Ok(host, "message_add", Message("s1", "x", key));
        (await Messages(host)).ShouldBe(stored + 2);

        // Without a key each call stores its messages.
        for (var i = 0; i < 2; i++) await Ok(host, "message_add", Message("s1", "x", null));
        (await Messages(host)).ShouldBe(stored + 4);
        Text(host, "message_add").ShouldContain("Repeating the call stores the messages twice, unless both calls have the same idempotency_key.");

        async Task<string?> Refusal(string arguments) =>
            (await Call(host, "message_add", arguments)).GetProperty("structuredContent").GetProperty("code").GetString();
    }

    /// <summary>The number a text gives where <paramref name="pattern"/> has its group.</summary>
    private static int Number(string text, string pattern)
    {
        var match = Regex.Match(text, pattern);
        match.Success.ShouldBeTrue($"\"{text}\" does not say \"{pattern}\"");
        return int.Parse(match.Groups[1].Value, NumberStyles.AllowThousands, CultureInfo.InvariantCulture);
    }

    [Theory]
    [InlineData("2020-01-02T12:00:00Z")]
    [InlineData("2020-01-02T12:00:00+05:00")]
    [InlineData("2020-01-02T12:00:00")]
    [InlineData("2020-07-02")]
    [InlineData(null)]
    public async Task ATimeOfAMessage_IsReadAsItsTextSays(string? time)
    {
        var now = new DateTimeOffset(2031, 2, 3, 4, 5, 6, TimeSpan.Zero);
        using var host = McpHost.Create();
        host.UseClock(new FakeTimeProvider(now));
        await host.SeedAll();
        var message = new JsonObject { ["peer_id"] = "p1", ["content"] = "x" };
        if (time is not null) message["created_at"] = time;

        var result = await Ok(host, "message_add",
            new JsonObject { ["workspace_id"] = "A", ["session_id"] = "s1", ["messages"] = new JsonArray(message) }.ToJsonString());

        result.GetProperty("messages")[0].GetProperty("created_at").GetDateTimeOffset()
            .ShouldBe(time is null ? now : DateTimeOffset.Parse(time, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal));
        Text(host, "message_add", "messages.created_at").ShouldEndWith("; now when omitted. A time without an offset is UTC.");
    }

    /// <summary>What the texts say of a batch is what REST accepts, and its result gives an id for each entry, in order.</summary>
    [Theory]
    [InlineData("message_add", "messages", """{"workspace_id":"A","session_id":"s1"}""", """{"peer_id":"p1"}""")]
    [InlineData("conclusion_create", "conclusions", """{"workspace_id":"A"}""", """{"observer_id":"p1","observed_id":"p1"}""")]
    public async Task ABatch_HoldsWhatItsSchemaSays_AndIsStoredWholeInOrder(string tool, string list, string arguments, string entry)
    {
        using var host = McpHost.Create();
        await host.SeedAll();
        var schema = Schema(host, tool, list);
        var (least, most) = (schema.GetProperty("minItems").GetInt32(), schema.GetProperty("maxItems").GetInt32());
        var longest = Number(Text(host, tool, list + ".content"), @"([\d,]+) characters\.");
        var stored = await Stored();

        var ids = (await Ok(host, tool, Batch(most, 10))).GetProperty(list).EnumerateArray().Select(item => item.GetProperty("id").GetString()!).ToArray();

        ids.Length.ShouldBe(most);
        for (var i = 0; i < most; i += 33) (await Content(ids[i])).ShouldStartWith($"{i} ");
        await Ok(host, tool, Batch(least, longest));
        (await Stored()).ShouldBe(stored + most + least);

        await Refused(Batch(most + 1, 10));
        await Refused(Batch(least - 1, 10));
        await Refused(Batch(1, longest + 1));
        // One bad entry after a good one: none is stored.
        await Refused(Batch(2, 10, longest + 1));
        (await Stored()).ShouldBe(stored + most + least);
        Text(host, tool).ShouldContain(": all of them or, if one is refused, none.");
        Text(host, tool).ShouldMatch(tool == "message_add" ? "^Adds messages to a session, in the order given:" : "ids in the order of your list");

        async Task Refused(string batch)
        {
            var error = (await Call(host, tool, batch)).GetProperty("structuredContent");
            // REST's own words, not a second set of rules.
            error.GetProperty("code").GetString().ShouldBe("invalid");
            error.GetProperty("detail").GetString()!.ShouldStartWith("body." + list);
        }

        string Batch(int count, int length, int? last = null)
        {
            var batch = JsonNode.Parse(arguments)!.AsObject();
            batch[list] = new JsonArray([.. Enumerable.Range(0, count).Select(i =>
            {
                var item = JsonNode.Parse(entry)!.AsObject();
                item["content"] = $"{i} ".PadRight(i == count - 1 && last is { } other ? other : length, 'x');
                return item;
            })]);
            return batch.ToJsonString();
        }

        async Task<long> Stored() => tool == "message_add" ? await Messages(host)
            : (await host.Rest(AuthHost.Key("admin")).ListConclusionsAsync("A", null, new())).Total;

        async Task<string> Content(string id) => tool == "message_add"
            ? (await host.Rest(AuthHost.Key("admin")).GetMessageAsync("A", "s1", id)).Content
            : (await host.Rest(AuthHost.Key("admin")).GetConclusionAsync("A", id)).Content;
    }

    /// <summary>A text that sends a caller to a tool that is hidden from it is of no use.</summary>
    [Theory]
    [InlineData("admin")]
    [InlineData("workspace")]
    [InlineData("other")]
    [InlineData("peer")]
    [InlineData("nonmember")]
    [InlineData("session")]
    [InlineData("wrong-session")]
    [InlineData("scoped-admin")]
    public async Task ToolsNamedInATextOfAToolThatChangesSomething_AreOfferedToAllItIsOfferedTo(string identity)
    {
        using var host = McpHost.Create();
        await using var mcp = await host.Connect(AuthHost.Key(identity));
        var offered = (await mcp.ListToolsAsync()).Select(tool => tool.Name).ToHashSet();
        foreach (var tool in host.Tools().Where(tool => tool.ProtocolTool.Annotations!.ReadOnlyHint == false && offered.Contains(tool.ProtocolTool.Name)))
        {
            var name = tool.ProtocolTool.Name;
            var checks = Named(Advice(host, name));
            checks.ShouldContain(other => other.ProtocolTool.Annotations!.ReadOnlyHint == true, name);
            foreach (var other in checks.Concat(Named(tool.ProtocolTool.Description!)))
            {
                offered.ShouldContain(other.ProtocolTool.Name, $"{name} names it to {identity}");
            }
        }

        McpServerTool[] Named(string text) => [.. host.Tools().Where(tool => Regex.IsMatch(text, $@"\b{tool.ProtocolTool.Name}\b"))];
    }

    // The advice says how to see whether a call whose answer was lost was made.
    [Theory]
    [InlineData("message_add", """{"workspace_id":"A","session_id":"s1","messages":[{"peer_id":"p1","content":"made"}]}""",
        "messages", "message_list", """{"workspace_id":"A","session_id":"s1"}""")]
    [InlineData("conclusion_create", """{"workspace_id":"A","conclusions":[{"observer_id":"p1","observed_id":"p1","content":"made"}]}""",
        "conclusions", "conclusion_list", """{"workspace_id":"A"}""")]
    public async Task WhatWasStored_IsFoundAsTheAdviceSays_AndStoredAgainByARepeatedCall(string tool, string call, string list, string reader, string arguments)
    {
        using var host = McpHost.Create();
        await host.SeedAll();
        await Ok(host, tool, call);

        (await First(reverse: true)).ShouldBe("made");
        (await First(reverse: false)).ShouldNotBe("made");
        Advice(host, tool).ShouldStartWith($"{reader} with reverse set to true shows the newest {list}. Repeating the call stores them twice if they are there");

        await Ok(host, tool, call);
        (await Listed(reverse: true)).Count(content => content == "made").ShouldBe(2);
        Text(host, tool).ShouldContain(tool == "message_add" ? "Repeating the call stores the messages twice" : "Repeating the call stores them again.");

        async Task<string?> First(bool reverse) => (await Listed(reverse))[0];
        async Task<string?[]> Listed(bool reverse)
        {
            var query = JsonNode.Parse(arguments)!.AsObject();
            query["reverse"] = reverse;
            return [.. (await Ok(host, reader, query.ToJsonString())).GetProperty(list).EnumerateArray().Select(item => item.GetProperty("content").GetString())];
        }
    }

    [Fact]
    public async Task PeersAndSessions_AreCreatedOnlyWhereATextSaysSo()
    {
        using var host = McpHost.Create();
        await host.SeedAll();
        foreach (var conclusion in new[] { """{"observer_id":"none","observed_id":"p1","content":"x"}""", """{"observer_id":"p1","observed_id":"none","content":"x"}""",
            """{"observer_id":"p1","observed_id":"p1","session_id":"none","content":"x"}""" })
        {
            (await Call(host, "conclusion_create", $$"""{"workspace_id":"A","conclusions":[{{conclusion}}]}"""))
                .GetProperty("structuredContent").GetProperty("code").GetString().ShouldBe("not_found");
        }

        Text(host, "conclusion_create").ShouldContain("The peers and sessions they name must exist.");

        await Ok(host, "message_add", """{"workspace_id":"A","session_id":"s1","messages":[{"peer_id":"by_message","content":"x"}]}""");
        await Ok(host, "session_add_peers", """{"workspace_id":"A","session_id":"s1","peers":[{"peer_id":"by_membership"}]}""");

        var members = await Members(host);
        members.ShouldContain("by_message");
        members.ShouldContain("by_membership");
        Text(host, "message_add", "messages.peer_id").ShouldEndWith("A peer that does not exist is created, and it becomes a member of the session.");
        Text(host, "session_add_peers", "peers.peer_id").ShouldEndWith("A peer that does not exist is created.");
    }

    [Fact]
    public async Task APeerThatExists_IsReturnedUnchanged()
    {
        using var host = McpHost.Create();
        await host.SeedAll();
        var before = await Peers();

        await Ok(host, "peer_create", """{"workspace_id":"A","peer_id":"p1","metadata":{"replaced":true}}""");

        (await Peers()).ShouldBe(before);
        Text(host, "peer_create").ShouldContain("A peer that exists already is returned unchanged");

        async Task<string> Peers() => (await Ok(host, "peer_list", """{"workspace_id":"A"}""")).GetRawText();
    }

    [Fact]
    public async Task ANewCard_HasOnlyTheEntriesGiven()
    {
        using var host = McpHost.Create();
        await host.SeedAll();
        (await Card()).ShouldBe("""["likes tea"]""");

        await Ok(host, "peer_set_card", """{"workspace_id":"A","peer_id":"p1","peer_card":["works at night"]}""");

        (await Card()).ShouldBe("""["works at night"]""");
        Text(host, "peer_set_card").ShouldContain("Entries you leave out are gone");
        Advice(host, "peer_set_card").ShouldStartWith("peer_get_card shows the card as it is.");

        await Ok(host, "peer_set_card", """{"workspace_id":"A","peer_id":"p1","peer_card":[]}""");

        (await Card()).ShouldBe("[]");
        Text(host, "peer_set_card", "peer_card").ShouldEndWith("An empty list empties the card.");

        async Task<string> Card() => (await Ok(host, "peer_get_card", """{"workspace_id":"A","peer_id":"p1"}""")).GetProperty("peer_card").GetRawText();
    }

    [Fact]
    public async Task ACard_HoldsWhatItsSchemaAndTextSay()
    {
        using var host = McpHost.Create();
        await host.SeedAll();
        var text = Text(host, "peer_set_card", "peer_card");
        var most = Schema(host, "peer_set_card", "peer_card").GetProperty("maxItems").GetInt32();
        var longest = Number(text, @"([\d,]+) characters in an entry");
        var all = Number(text, @"([\d,]+) in all\.");
        (most, longest, all).ShouldBe((InputLimits.MaxPeerCardEntries, InputLimits.MaxPeerCardEntryCharacters, InputLimits.MaxPeerCardCharacters));

        // Characters, not UTF-16 code units: each of these has two.
        foreach (var unit in new[] { "x", "\U0001F600" })
        {
            string Entry(int length) => string.Concat(Enumerable.Repeat(unit, length));
            string[] full = [.. Enumerable.Repeat(Entry(all / most), most)], longs = [.. Enumerable.Repeat(Entry(longest), all / longest)];
            await Stored(full);
            await Stored(longs);

            await Refused([.. Enumerable.Repeat(unit, most + 1)], "body.peer_card: ");
            await Refused(["short", Entry(longest + 1)], "body.peer_card.1: ");
            await Refused([.. longs, unit], "body.peer_card: ");
            (await host.Rest(AuthHost.Key("admin")).GetPeerCardAsync("A", "p1")).PeerCard.ShouldBe(longs);
        }

        async Task Stored(string[] card)
        {
            await Ok(host, "peer_set_card", Arguments(card));
            (await host.Rest(AuthHost.Key("admin")).GetPeerCardAsync("A", "p1")).PeerCard.ShouldBe(card);
        }

        async Task Refused(string[] card, string where)
        {
            var error = (await Call(host, "peer_set_card", Arguments(card))).GetProperty("structuredContent");
            error.GetProperty("code").GetString().ShouldBe("invalid");
            error.GetProperty("detail").GetString()!.ShouldStartWith(where);
        }

        static string Arguments(string[] card) =>
            new JsonObject { ["workspace_id"] = "A", ["peer_id"] = "p1", ["peer_card"] = JsonSerializer.SerializeToNode(card) }.ToJsonString();
    }

    /// <summary>The tools of the model that dreams, called as it would call them.</summary>
    [Theory]
    [InlineData("omni", DreamAgentLoop.DeductionAgent)]
    [InlineData("omni", DreamAgentLoop.InductionAgent)]
    [InlineData("card_refresh", DreamAgentLoop.CardRefreshAgent)]
    public async Task ADreamForASession_IsLimitedInWhatTheTextNames(string type, string agent)
    {
        using var host = McpHost.Create();
        await host.SeedAll();
        // p1 concluded something about itself in s1 and in no session. It said hello in each session.
        const string InSession = "p1 likes tea", Elsewhere = "p1 speaks Danish", SaidInSession = "hello from p1", SaidElsewhere = "hello once more";
        await Ok(host, "message_add", $$"""{"workspace_id":"A","session_id":"s2","messages":[{"peer_id":"p1","content":"{{SaidElsewhere}}"}]}""");
        using var scope = host.Services.CreateScope();
        var toolset = ActivatorUtilities.CreateInstance<DreamToolset>(scope.ServiceProvider);

        foreach (var session in new[] { "s1", null })
        {
            var request = new DreamRequest("A", type == "omni" ? DreamType.Omni : DreamType.CardRefresh, "p1", "p1", false, session, DreamTrigger.Manual);
            var tools = toolset.For(agent, new(request, null, VisibilityPolicy.Unrestricted), new(1_000_000), []);
            var messages = await Read(tools, DreamToolNames.SearchMessages, new() { ["query"] = "hello" });
            messages.ShouldContain(SaidInSession);
            messages.Contains(SaidElsewhere, StringComparison.Ordinal).ShouldBe(session is null);
            var found = await Read(tools, DreamToolNames.SearchConclusions, new() { ["query"] = InSession });
            found.ShouldContain(InSession);
            found.ShouldContain(Elsewhere);

            tools.Any(tool => tool.Name == DreamToolNames.GetRecentConclusions).ShouldBe(type == "omni");
            if (type == "omni")
            {
                var recent = await Read(tools, DreamToolNames.GetRecentConclusions, []);
                recent.ShouldContain(InSession);
                recent.Contains(Elsewhere, StringComparison.Ordinal).ShouldBe(session is null);
            }
        }

        Text(host, "workspace_schedule_dream", "session_id").ShouldBe("Read only this session's messages and, for omni, its recent conclusions. "
            + "A search in the conclusions still finds those of every session.");

        static async Task<string> Read(IReadOnlyList<AIFunction> tools, string name, AIFunctionArguments arguments) =>
            (await tools.Single(tool => tool.Name == name).InvokeAsync(arguments)).ShouldNotBeNull().ToString()!;
    }

    [Fact]
    public void ADream_CanDoWhatItsToolsAllow()
    {
        using var host = McpHost.Create();
        IReadOnlyList<string> omni = DreamToolNames.ForAgent(DreamAgentLoop.DeductionAgent), refresh = DreamToolNames.ForAgent(DreamAgentLoop.CardRefreshAgent);
        string[] changes = [DreamToolNames.CreateDeductiveConclusions, DreamToolNames.DeleteConclusions, DreamToolNames.UpdatePeerCard];

        omni.Intersect(changes).ShouldBe(changes);
        refresh.Intersect(changes).ShouldBe([DreamToolNames.UpdatePeerCard]);
        Text(host, "workspace_schedule_dream").ShouldContain("costs tokens. It can add conclusions, delete conclusions and rewrite the peer card.");
        Text(host, "workspace_schedule_dream", "dream_type").ShouldEndWith("card_refresh only updates the peer card.");
    }

    [Theory]
    [InlineData("peer_create", "peer_id")]
    [InlineData("session_create", "session_id")]
    public async Task ANewId_MayBeAsLongAsItsTextSays(string tool, string argument)
    {
        using var host = McpHost.Create();
        await host.SeedAll();
        var longest = Number(Text(host, tool, argument), @"id: 1 to (\d+) letters, digits, underscores or hyphens\.");

        await Ok(host, tool, New("aZ0_-".PadRight(longest, 'x')));

        foreach (var id in new[] { "", new string('x', longest + 1), "a.b" })
        {
            (await Call(host, tool, New(id))).GetProperty("structuredContent").GetProperty("code").GetString().ShouldBe("invalid", id);
        }

        string New(string id) => new JsonObject { ["workspace_id"] = "A", [argument] = id }.ToJsonString();
    }

    [Fact]
    public async Task TheObserver_IsWhoHoldsAConclusion_AndTheObservedWhoItIsAbout()
    {
        using var host = McpHost.Create();
        await host.SeedAll();

        await Ok(host, "conclusion_create", """{"workspace_id":"A","conclusions":[{"observer_id":"p2","observed_id":"p1","content":"p1 sings"}]}""");
        await Ok(host, "conclusion_create", """{"workspace_id":"A","conclusions":[{"observer_id":"p2","observed_id":"p2","content":"p2 rides"}]}""");

        (await View("p2", "p1")).ShouldContain("p1 sings");
        (await View("p1", "p2")).ShouldNotContain("p1 sings");
        (await View("p2", "p2")).ShouldContain("p2 rides");
        Text(host, "conclusion_create", "conclusions.observer_id").ShouldBe("The peer who holds it.");
        Text(host, "conclusion_create", "conclusions.observed_id")
            .ShouldBe("The peer it is about; the same as observer_id for what a peer holds about itself.");

        async Task<string> View(string of, string about) => (await Ok(host, "peer_get_representation",
            $$"""{"workspace_id":"A","peer_id":"{{of}}","target":"{{about}}"}""")).GetProperty("representation").GetString()!;
    }

    [Theory]
    [InlineData("p2", "p2")]
    [InlineData(null, "p1")]
    public async Task ADream_IsAboutTheObserved_OrTheObserverItself(string? observed, string about)
    {
        using var host = McpHost.Create();
        await host.SeedAll();
        var arguments = new JsonObject { ["workspace_id"] = "A", ["dream_type"] = "omni", ["observer"] = "p1" };
        if (observed is not null) arguments["observed"] = observed;

        await Ok(host, "workspace_schedule_dream", arguments.ToJsonString());

        var dream = (await Next(host, WorkTaskType.Dream)).ShouldNotBeNull().Items.ShouldHaveSingleItem().Payload;
        ((string?)dream["observer"], (string?)dream["observed"]).ShouldBe(("p1", about));
        Text(host, "workspace_schedule_dream", "observer").ShouldBe("The peer whose knowledge it is.");
        Text(host, "workspace_schedule_dream", "observed").ShouldBe("The peer that the knowledge is about. Leave it out for what the observer knows about itself.");
    }
}
