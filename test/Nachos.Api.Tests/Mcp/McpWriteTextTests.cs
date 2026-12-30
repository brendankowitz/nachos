using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Work;
using Nachos.Api.Tests.Auth;
using Nachos.Core.Deletion;
using Nachos.Mcp;
using Shouldly;

namespace Nachos.Api.Tests.Mcp;

/// <summary>
/// A model knows a tool only by its texts. So each promise in the texts of a tool that changes something is looked up here
/// beside the calls that show it to be true. A sentence that promises nothing is not looked up.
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

    private static async Task<int> Pending(AuthHost host) =>
        (await Ok(host, "workspace_queue_status", """{"workspace_id":"A"}""")).GetProperty("pending_work_units").GetInt32();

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
        await Ok(host, "workspace_schedule_dream", Request);
        var running = (await Next(host, WorkTaskType.Dream)).ShouldNotBeNull();
        (await host.Store.Dreams.BeginAsync(running, new DreamGateThresholds(2, TimeSpan.FromHours(1), TimeSpan.FromHours(8)), default)).Ended.ShouldBeNull();
        var before = await Pending(host);

        await Ok(host, "workspace_schedule_dream", """{"workspace_id":"A","dream_type":"omni","observer":"p1","session_id":"s1"}""");

        (await Pending(host)).ShouldBe(before);
        await host.Store.Dreams.CancelAsync(running, DreamCancelReason.Disabled, default);
        (await Next(host, WorkTaskType.Dream)).ShouldBeNull();
        Text(host, "workspace_schedule_dream").ShouldContain("A request made while such a dream runs queues nothing.");

        await Ok(host, "workspace_schedule_dream", Request);
        (await Next(host, WorkTaskType.Dream)).ShouldNotBeNull();
    }

    [Fact]
    public async Task ARebuild_IsOnlyForTheTypeItsTextNames()
    {
        using var host = McpHost.Create();
        await host.SeedAll();
        foreach (var type in Schema(host, "workspace_schedule_dream", "dream_type").GetProperty("enum").EnumerateArray().Select(type => type.GetString()!))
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

    private const string Refresh = "Unless dreams are turned off in the workspace, a model then updates the peer cards concerned, in the background, which costs tokens.";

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
        text.ShouldContain("with it every conclusion that was reasoned only from it. " + Refresh);
        text.ShouldContain("A conclusion that does not exist is no error: the result is the same.");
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
        text.ShouldContain("From then on nothing can be written to the session, and until it is finished session_list still shows it, as not active. " + Refresh);
        Advice(host, "session_delete").ShouldContain("session_list shows the session as not active once its deletion is accepted, and no longer when it is finished.");

        async Task<bool?> Listed() => (await Ok(host, "session_list", """{"workspace_id":"A"}""")).GetProperty("sessions").EnumerateArray()
            .Where(session => session.GetProperty("id").GetString() == "s1").Select(session => (bool?)session.GetProperty("is_active").GetBoolean()).SingleOrDefault();
    }

    private static string Advice(AuthHost host, string tool) =>
        host.Tools().Single(t => t.ProtocolTool.Name == tool).Metadata.OfType<IfUnansweredAttribute>().Single().Advice;
}
