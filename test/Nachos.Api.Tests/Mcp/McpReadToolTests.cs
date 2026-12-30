using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Filtering;
using Nachos.Api.Tests.Auth;
using Nachos.Core.Memory;
using Nachos.Core.Validation;
using Nachos.Testing;
using Shouldly;

namespace Nachos.Api.Tests.Mcp;

/// <summary>What the read tools promise beyond the outcome of their REST requests, which <see cref="McpMatrixTests"/> compares.</summary>
public sealed class McpReadToolTests
{
    private static async Task<JsonElement> Call(AuthHost host, string tool, JsonObject arguments)
    {
        var (_, _, body) = await host.Post(AuthHost.Key("admin"),
            McpHost.Rpc("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = arguments.DeepClone() }));
        return JsonElement.Parse(body[body.IndexOf('{', StringComparison.Ordinal)..]).GetProperty("result");
    }

    private static string Code(JsonElement result)
    {
        if (!result.TryGetProperty("isError", out var error) || !error.GetBoolean()) return "ok";
        var content = result.GetProperty("structuredContent");
        return $"{content.GetProperty("code")}: {content.GetProperty("detail")}";
    }

    private static JsonElement Argument(McpServerTool tool, string name) =>
        tool.ProtocolTool.InputSchema.GetProperty("properties").TryGetProperty(name, out var schema) ? schema : default;

    private static McpServerTool[] With(AuthHost host, string argument)
    {
        McpServerTool[] tools = [.. host.Tools().Where(tool => Argument(tool, argument).ValueKind != JsonValueKind.Undefined)];
        tools.ShouldNotBeEmpty();
        return tools;
    }

    [Theory]
    [InlineData("size", 20)]
    [InlineData("limit", 10)]
    public async Task ASizeOverTheLimit_IsRefusedByEveryListAndSearch_BeforeAnyRoute(string argument, int byDefault)
    {
        var reached = 0;
        using var host = McpHost.Create(_ =>
        {
            Interlocked.Increment(ref reached);
            return Task.CompletedTask;
        });
        var seeded = await host.SeedAll();
        foreach (var tool in With(host, argument))
        {
            var name = tool.ProtocolTool.Name;
            var schema = Argument(tool, argument);
            (schema.GetProperty("default").GetInt32(), schema.GetProperty("minimum").GetInt32(), schema.GetProperty("maximum").GetInt32())
                .ShouldBe((byDefault, 1, 50), name);
            var arguments = McpHost.Required(tool, seeded);
            arguments[argument] = 50;
            Code(await Call(host, name, arguments)).ShouldBe("ok", name);
            Volatile.Write(ref reached, 0);
            arguments[argument] = 51;
            Code(await Call(host, name, arguments)).ShouldBe($"invalid: {argument} must be at most 50.", name);
            reached.ShouldBe(0, name);
        }
    }

    // REST refuses it, after authorization, and its error must name an argument the tool has.
    [Fact]
    public async Task ALimitBelowOne_IsRefusedUnderTheNameOfTheArgument()
    {
        using var host = McpHost.Create();
        var seeded = await host.SeedAll();
        foreach (var tool in With(host, "limit"))
        {
            var arguments = McpHost.Required(tool, seeded);
            arguments["limit"] = 0;
            Code(await Call(host, tool.ProtocolTool.Name, arguments))
                .ShouldBe("invalid: body.limit: Input should be greater than or equal to 1", tool.ProtocolTool.Name);
        }
    }

    // The object is the caller's own filter: REST judges what is in it, and only the object itself is ours to refuse.
    [Fact]
    public async Task Filters_ReachRestAsTheyAre()
    {
        var logs = new LogCapture();
        using var host = McpHost.Create(logs: logs);
        var seeded = await host.SeedAll();
        logs.Entries.Clear();
        foreach (var tool in With(host, "filters"))
        {
            var name = tool.ProtocolTool.Name;
            foreach (var (filters, code) in new[]
            {
                ("""{"no_such_field":{"any":[1,{"nested":null}]}}""", "ok"), ("{}", "ok"), ("null", "ok"),
                ("""{"id":{"gt":1}}""", "invalid: Operator 'gt'"), ("""{"AND":{"id":"x"}}""", "invalid: "),
                ("""{"id":"a","id":"b"}""", "invalid: "), ("""["id"]""", "invalid: "), ("\"id\"", "invalid: "),
            })
            {
                // As text, because a JsonObject cannot hold a repeated member.
                var arguments = McpHost.Required(tool, seeded).ToJsonString();
                var request = """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"arguments":""" + arguments[..^1] +
                    ",\"filters\":" + filters + "},\"name\":\"" + name + "\"}}";
                using var content = new StringContent(request, Encoding.UTF8, "application/json");
                var (_, _, body) = await host.Post(AuthHost.Key("admin"), content);
                Code(JsonElement.Parse(body[body.IndexOf('{', StringComparison.Ordinal)..]).GetProperty("result"))
                    .ShouldStartWith(code, Case.Sensitive, $"{name} {filters}");
            }

            Argument(tool, "filters").GetProperty("type").ToString().ShouldContain("object");
            Argument(tool, "filters").TryGetProperty("additionalProperties", out _).ShouldBeFalse(name);
        }

        logs.Entries.ShouldNotContain(entry => entry.Level >= LogLevel.Error);
    }

    private static ResourceKind FilterKind(string tool) => tool switch
    {
        "peer_list" => ResourceKind.Peer,
        "session_list" or "peer_list_sessions" => ResourceKind.Session,
        "workspace_search" or "peer_search" or "session_search" or "message_list" => ResourceKind.Message,
        "conclusion_list" or "conclusion_query" or "peer_get_representation" => ResourceKind.Conclusion,
        _ => throw new InvalidOperationException($"{tool}: say what its filters select."),
    };

    /// <summary>The operators the text allows for a type of field; is_active, level and metadata have a sentence of their own.</summary>
    private static string[] Operators(FieldType type) => type switch
    {
        FieldType.Text => ["ne", "in", "contains", "icontains"],
        FieldType.Number or FieldType.Timestamp => ["ne", "in", "gt", "gte", "lt", "lte"],
        FieldType.Boolean => ["ne"],
        FieldType.Level => ["ne", "in"],
        _ => [],
    };

    private static JsonNode Value(FieldType type) => type switch
    {
        FieldType.Number => 1,
        FieldType.Timestamp => "2026-01-01",
        FieldType.Boolean => true,
        FieldType.Level => "explicit",
        _ => "x",
    };

    [Fact]
    public async Task TheFilterTexts_AreTrue_ForEachResource()
    {
        using var host = McpHost.Create();
        var seeded = await host.SeedAll();
        foreach (var tool in With(host, "filters"))
        {
            var name = tool.ProtocolTool.Name;
            var kind = FilterKind(name);
            var text = Argument(tool, "filters").GetProperty("description").GetString()!;
            var fields = ResourceFields.For(kind);
            var named = Regex.Match(text, @"Fields: (.*?)\.").Groups[1].Value.Replace(" (an active member)", "", StringComparison.Ordinal)
                .Replace("(or ", ", ", StringComparison.Ordinal).Replace(")", "", StringComparison.Ordinal)
                .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();
            if (name == "peer_get_representation")
            {
                text.ShouldContain("do not filter on observer_id or observed_id");
                named.AddRange(["observer_id", "observed_id"]);
            }

            named.ShouldBe(fields.Keys, ignoreOrder: true, name);
            text.ShouldContain("Any other field is ignored.");
            foreach (var refused in ResourceFields.UnsupportedFor(kind))
            {
                text.ShouldContain(refused);
                (await Filtered(refused, "x")).ShouldBeFalse($"{name} {refused}");
            }

            text.Contains(" are refused", StringComparison.Ordinal).ShouldBe(ResourceFields.UnsupportedFor(kind).Count > 0);
            text.Contains("is_active takes true, false or ne.", StringComparison.Ordinal).ShouldBe(fields.ContainsKey("is_active"));
            text.Contains("metadata takes an object of its keys", StringComparison.Ordinal).ShouldBe(fields.ContainsKey("metadata"));
            text.Contains("level takes a level name (explicit, deductive, inductive, contradiction), ne or in.", StringComparison.Ordinal)
                .ShouldBe(fields.ContainsKey("level"));
            (await Filtered("no_such_field", "x")).ShouldBeTrue(name);
            foreach (var (field, definition) in fields)
            {
                var value = definition.Type == FieldType.Metadata ? new JsonObject { ["key"] = "x" } : Value(definition.Type);
                (await Filtered(field, value)).ShouldBeTrue($"{name} {field}");
                foreach (var op in new[] { "ne", "in", "contains", "icontains", "gt", "gte", "lt", "lte" })
                {
                    // On metadata as a whole one operator works, which the text need not mention.
                    if (definition.Type == FieldType.Metadata && op == "contains") continue;
                    JsonNode operand = op == "in" ? new JsonArray(Value(definition.Type)) : Value(definition.Type);
                    (await Filtered(field, new JsonObject { [op] = operand })).ShouldBe(Operators(definition.Type).Contains(op), $"{name} {field} {op}");
                }
            }

            async Task<bool> Filtered(string field, JsonNode value)
            {
                var arguments = McpHost.Required(tool, seeded);
                arguments["filters"] = new JsonObject { [field] = value.DeepClone() };
                return Code(await Call(host, name, arguments)) == "ok";
            }
        }
    }

    [Fact]
    public void ListsAndSearches_SayWhatTheyLeaveOut()
    {
        using var host = McpHost.Create();
        foreach (var tool in With(host, "size").Concat(With(host, "limit")))
        {
            tool.ProtocolTool.Description.ShouldNotBeNull().ShouldContain("not included", Case.Sensitive, tool.ProtocolTool.Name);
            tool.ProtocolTool.Description.ShouldContain("omitted says how many", Case.Sensitive, tool.ProtocolTool.Name);
        }

        foreach (var tool in With(host, "size"))
        {
            tool.ProtocolTool.Description.ShouldNotBeNull().ShouldContain("ask with a smaller size", Case.Sensitive, tool.ProtocolTool.Name);
        }
    }

    private static AuthHost WithModel(ScriptedChatClient model, LogCapture? logs = null)
    {
        var host = McpHost.Create(logs: logs);
        var services = host.ServicesOverride!;
        host.ServicesOverride = collection =>
        {
            services(collection);
            ChatApiTest.UseChatClient(collection, model);
        };
        return host;
    }

    [Fact]
    public async Task Chat_GivesTheModelsAnswer()
    {
        var model = new ScriptedChatClient().EnqueueText("p1 likes tea.");
        using var host = WithModel(model);
        await host.SeedAll();

        var result = await Call(host, "peer_chat", new() { ["workspace_id"] = "A", ["peer_id"] = "p1", ["query"] = "What does p1 drink?" });

        result.GetProperty("structuredContent").GetRawText().ShouldBe(
            """{"workspace_id":"A","peer_id":"p1","target":"p1","session_id":null,"content":"p1 likes tea."}""");
        model.Requests.ShouldHaveSingleItem().Messages.ShouldContain(message => message.Text.Contains("What does p1 drink?", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("blank", 502, "unavailable: Nachos, or a service behind it, gave no usable answer. Try again; if the call asks a model a question, other words can help.")]
    [InlineData("filtered", 502, "unavailable: Nachos, or a service behind it, gave no usable answer. Try again; if the call asks a model a question, other words can help.")]
    [InlineData("unreachable", 503, "unavailable: A service this call depends on is unavailable. Try again later.")]
    [InlineData("refused", 422, "invalid: The model provider's content filter refused this request.")]
    [InlineData("broken", 500, "internal: The call failed unexpectedly.")]
    public async Task AChatWithoutAnAnswer_SaysWhy(string failure, int rest, string expected)
    {
        var logs = new LogCapture();
        using var host = WithModel(Failing(), logs);
        await host.SeedAll();
        logs.Entries.Clear();

        var result = await Call(host, "peer_chat", new() { ["workspace_id"] = "A", ["peer_id"] = "p1", ["query"] = "tea?" });

        Code(result).ShouldBe(expected);
        // REST has logged it, and the tool adds nothing.
        logs.Entries.Count(entry => entry.Level >= LogLevel.Error).ShouldBe(rest == 500 ? 1 : 0);
        logs.Entries.Where(entry => entry.Category.StartsWith("Nachos.Mcp", StringComparison.Ordinal)).ShouldBeEmpty();

        using var again = WithModel(Failing());
        await again.SeedAll();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v3/workspaces/A/peers/p1/chat")
        {
            Content = new StringContent("""{"query":"tea?"}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new("Bearer", AuthHost.Key("admin"));
        using var response = await again.Http.SendAsync(request);
        ((int)response.StatusCode).ShouldBe(rest);

        ScriptedChatClient Failing() => failure switch
        {
            "blank" => new ScriptedChatClient().EnqueueText(" "),
            "filtered" => new ScriptedChatClient().EnqueueResponse(new(new ChatMessage(ChatRole.Assistant, "")) { FinishReason = ChatFinishReason.ContentFilter }),
            "unreachable" => new ScriptedChatClient().EnqueueFailure(new HttpRequestException("secret")),
            // What the pipeline makes of a provider's refusal.
            "refused" => new ScriptedChatClient().EnqueueFailure(new NachosValidationException("The model provider's content filter refused this request.")),
            _ => new ScriptedChatClient().EnqueueFailure(new HttpRequestException("secret", null, System.Net.HttpStatusCode.BadRequest)),
        };
    }

    [Fact]
    public async Task ATextToSearchWith_MayBeAsLongAsItsSchemaSays()
    {
        using var host = McpHost.Create();
        var seeded = await host.SeedAll();
        var tools = With(host, "query").Select(tool => (Tool: tool, Argument: "query"))
            .Concat(With(host, "search_query").Where(tool => !InUrl.Contains(tool.ProtocolTool.Name)).Select(tool => (Tool: tool, Argument: "search_query")))
            .ToArray();
        tools.Length.ShouldBe(6);
        foreach (var (tool, argument) in tools)
        {
            var name = tool.ProtocolTool.Name;
            var longest = Argument(tool, argument).GetProperty("maxLength").GetInt32();
            longest.ShouldBe(InputLimits.MaxQueryCharacters, name);
            var arguments = McpHost.Required(tool, seeded);

            // Characters, not UTF-16 code units: the second has two.
            foreach (var unit in new[] { "x", "\U0001F600" })
            {
                arguments[argument] = string.Concat(Enumerable.Repeat(unit, longest));
                var code = Code(await Call(host, name, arguments));
                if (name == "peer_chat" && unit != "x")
                {
                    // Not too many characters, but more than this server gives a model to read.
                    code.ShouldStartWith("invalid: body.query: The query is too large for this deployment's model input limit");
                }
                else
                {
                    code.ShouldBe("ok", name);
                }

                arguments[argument] = string.Concat(Enumerable.Repeat(unit, longest + 1));
                Code(await Call(host, name, arguments)).ShouldBe($"invalid: body.{argument}: String should have at most {longest} characters", name);
            }
        }
    }

    private static readonly string[] InUrl = ["peer_get_context", "session_get_context"];

    [Fact]
    public async Task ATextToSearchWith_ThatIsSentInTheUrl_FitsAsItsTextSays_WithTheLongestIds()
    {
        using var host = McpHost.Create();
        string workspace = new('w', 512), session = new('s', 512), peer = new('p', 512), other = new('o', 512);
        var admin = host.Rest(AuthHost.Key("admin"));
        await admin.GetOrCreateWorkspaceAsync(workspace);
        await admin.GetOrCreateSessionAsync(workspace, session, peers: new Dictionary<string, SessionPeerConfig> { [peer] = new(), [other] = new() });
        var arguments = new Dictionary<string, JsonObject>
        {
            ["peer_get_context"] = new() { ["workspace_id"] = workspace, ["peer_id"] = peer, ["target"] = other, ["max_conclusions"] = 100 },
            ["session_get_context"] = new()
            {
                ["workspace_id"] = workspace, ["session_id"] = session, ["tokens"] = 20_000, ["summary"] = false,
                ["peer_target"] = peer, ["peer_perspective"] = other, ["limit_to_session"] = false,
            },
        };
        foreach (var tool in With(host, "search_query").Where(tool => InUrl.Contains(tool.ProtocolTool.Name)))
        {
            var name = tool.ProtocolTool.Name;
            var schema = Argument(tool, "search_query");
            schema.TryGetProperty("maxLength", out _).ShouldBeFalse(name);
            var fits = int.Parse(Regex.Match(schema.GetProperty("description").GetString()!, @"Up to (\d+) characters always fit; a far longer text can be refused\.$").Groups[1].Value, CultureInfo.InvariantCulture);
            var call = arguments[name];
            tool.ProtocolTool.InputSchema.GetProperty("properties").EnumerateObject().Select(property => property.Name)
                .ShouldBe([.. call.Select(argument => argument.Key), "search_query"], ignoreOrder: true, name);

            // No character takes more of a URL.
            call["search_query"] = string.Concat(Enumerable.Repeat("\U0001F600", fits));
            Code(await Call(host, name, call)).ShouldBe("ok", name);
            call["search_query"] = new string('x', InputLimits.MaxQueryCharacters);
            Code(await Call(host, name, call)).ShouldStartWith("invalid: ", Case.Sensitive, name);
        }
    }

    // The two read alike to a caller unless the text tells them apart.
    [Fact]
    public async Task AnEmptyAnswer_IsWhatTheDescriptionSays()
    {
        using var host = McpHost.Create();
        await host.SeedAll();
        string Description(string name) => host.Tools().Single(tool => tool.ProtocolTool.Name == name).ProtocolTool.Description!;

        var chat = await Call(host, "peer_chat", new() { ["workspace_id"] = "A", ["peer_id"] = "p3", ["query"] = "tea?" });
        chat.GetProperty("structuredContent").GetProperty("content").ValueKind.ShouldBe(JsonValueKind.Null);
        Description("peer_chat").ShouldContain("content is null when nothing was found to answer from.");

        foreach (var (name, argument) in new[] { ("peer_search", "peer_id"), ("session_search", "session_id") })
        {
            var search = await Call(host, name, new() { ["workspace_id"] = "A", [argument] = "missing", ["query"] = "hello" });
            Code(search).ShouldBe("ok");
            search.GetProperty("structuredContent").GetProperty("messages").GetArrayLength().ShouldBe(0);
            Description(name).ShouldContain($"A {argument} that does not exist finds nothing");
        }

        Description("peer_search").ShouldContain("and those it sent itself");
    }

    [Fact]
    public async Task CancellingAChat_StopsTheModel()
    {
        var model = new ScriptedChatClient().EnqueueBlockUntilCancelled();
        using var host = WithModel(model);
        await host.SeedAll();
        using var caller = new CancellationTokenSource();

        var call = host.Post(AuthHost.Key("admin"), McpHost.Rpc("tools/call", new
        {
            name = "peer_chat", arguments = new { workspace_id = "A", peer_id = "p1", query = "tea?" },
        }), ct: caller.Token);
        while (model.Requests.Count == 0)
        {
            call.IsCompleted.ShouldBeFalse();
            await Task.Delay(10);
        }

        await caller.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(call);
        await model.CancellationObserved.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task AMessageWithoutText_IsShownLikeAnyOther()
    {
        using var host = McpHost.Create();
        var seeded = await host.SeedAll();
        var id = (await host.Rest(AuthHost.Key("admin")).CreateMessagesAsync("A", "s1", [new MessageCreate("", "p1")])).Single().Id;
        JsonObject arguments = new() { ["workspace_id"] = "A", ["session_id"] = "s1" };

        var listed = (await Call(host, "message_list", arguments)).GetProperty("structuredContent").GetProperty("messages");
        listed.EnumerateArray().Select(message => message.GetProperty("id").GetString()).ShouldBe([seeded.Message1, id]);
        listed[1].GetProperty("content").GetString().ShouldBe("");
        var context = (await Call(host, "session_get_context", arguments)).GetProperty("structuredContent").GetProperty("messages");
        context.EnumerateArray().Last().GetProperty("content").GetString().ShouldBe("");

        arguments["message_id"] = id;
        var read = (await Call(host, "message_get", arguments)).GetProperty("structuredContent");
        read.GetProperty("content").GetString().ShouldBe("");
        read.GetProperty("metadata").EnumerateObject().ShouldBeEmpty();
        read.TryGetProperty("truncated", out _).ShouldBeFalse();
    }

    // The tools do not send the number, so the text must follow REST's own default.
    [Theory]
    [InlineData("peer_get_context", "representation")]
    [InlineData("peer_get_representation", "representation")]
    [InlineData("session_get_context", "peer_representation")]
    public async Task TheTexts_NameTheDefaultNumberOfConclusions(string name, string member)
    {
        const int Default = RepresentationQuery.DefaultMaxConclusions;
        using var host = McpHost.Create();
        var seeded = await host.SeedAll();
        await host.Rest(AuthHost.Key("admin")).CreateConclusionsAsync("A",
            [.. Enumerable.Range(0, Default + 5).Select(i => new ConclusionCreate($"fact {i}", "p1", "p1"))]);
        var tool = host.Tools().Single(tool => tool.ProtocolTool.Name == name);
        var arguments = McpHost.Required(tool, seeded);
        if (name == "session_get_context") arguments["peer_target"] = "p1";

        var result = (await Call(host, name, arguments)).GetProperty("structuredContent");

        var lines = result.GetProperty(member).GetString()!.Split('\n').Where(line => line.StartsWith("- ", StringComparison.Ordinal)).ToArray();
        lines.Length.ShouldBe(Default);
        lines.ShouldContain(line => line.Contains($"fact {Default + 4}", StringComparison.Ordinal));
        lines.ShouldNotContain(line => line.Contains("fact 4", StringComparison.Ordinal));
        result.TryGetProperty("truncated", out _).ShouldBeFalse();
        var description = tool.ProtocolTool.Description.ShouldNotBeNull();
        description.ShouldContain("newest conclusions");
        (Argument(tool, "max_conclusions") is { ValueKind: JsonValueKind.Object } maximum
            ? maximum.GetProperty("description").GetString()!
            : description).ShouldMatch($@"\b{Default}\b");
        await using var mcp = await host.Connect(AuthHost.Key("admin"));
        mcp.ServerInstructions.ShouldNotBeNull().ShouldNotContain("nothing was left out");
        mcp.ServerInstructions.ShouldContain("the limits of the call still apply: size, limit, tokens and max_conclusions");

        // With a search_query, that many of the closest come before the newest.
        const int Closest = RepresentationQuery.DefaultSearchTopK;
        arguments["search_query"] = "fact";
        var mine = new JsonObject { ["observer_id"] = "p1", ["observed_id"] = "p1" };
        var closest = await host.Rest(AuthHost.Key("admin")).QueryConclusionsAsync("A", new ConclusionQuery("fact", Closest, Filters: mine));
        var newest = (await host.Rest(AuthHost.Key("admin")).ListConclusionsAsync("A", mine, new(Size: 100, Reverse: true))).Items;
        string[] expected = [.. closest.Concat(newest).Select(conclusion => conclusion.Content).Distinct().Take(Default)];

        var searched = (await Call(host, name, arguments)).GetProperty("structuredContent").GetProperty(member).GetString()!.Split('\n');

        searched.Count(line => line.StartsWith("- ", StringComparison.Ordinal)).ShouldBe(Default);
        foreach (var content in expected) searched.ShouldContain(line => line.EndsWith(content, StringComparison.Ordinal));
        expected.ShouldContain(content => !lines.Any(line => line.EndsWith(content, StringComparison.Ordinal)), "the search must matter");
        Argument(tool, "search_query").GetProperty("description").GetString()!.ShouldMatch($@"\bup to {Closest} of the conclusions\b.* before the newest ones");
    }

    [Fact]
    public async Task TheOverview_GivesEachNumberItsOwnName()
    {
        using var host = McpHost.Create();
        host.AnswerToolsWith(method => method switch
        {
            nameof(INachosClient.ListPeersAsync) => Task.FromResult(new Page<Peer>([], 1, 1, 1, 1)),
            nameof(INachosClient.ListSessionsAsync) => Task.FromResult(new Page<Session>([], 2, 1, 1, 2)),
            nameof(INachosClient.ListConclusionsAsync) => Task.FromResult(new Page<Conclusion>([], 3, 1, 1, 3)),
            nameof(INachosClient.GetQueueStatusAsync) => Task.FromResult(new QueueStatus(15, 4, 5, 6, null)),
            _ => throw new NotSupportedException(method),
        });

        (await Call(host, "workspace_inspect", new() { ["workspace_id"] = "A" })).GetProperty("structuredContent").GetRawText().ShouldBe(
            """{"workspace_id":"A","total_peers":1,"total_sessions":2,"total_conclusions":3,"total_work_units":15,"completed_work_units":4,"in_progress_work_units":5,"pending_work_units":6}""");
    }

    [Theory]
    [InlineData("/v3/workspaces/A/peers/list")]
    [InlineData("/v3/workspaces/A/sessions/list")]
    [InlineData("/v3/workspaces/A/conclusions/list")]
    [InlineData("/v3/workspaces/A/queue/status")]
    public async Task AnOverviewWithAFailedPart_IsThatFailure(string failing)
    {
        var paths = new ConcurrentQueue<string>();
        var measuring = false;
        using var host = McpHost.Create(context =>
        {
            if (!measuring) return Task.CompletedTask;
            paths.Enqueue(context.Request.Path);
            return context.Request.Path == failing ? throw new ServiceUnavailableException("down") : Task.CompletedTask;
        });
        await host.SeedAll();
        measuring = true;

        var result = await Call(host, "workspace_inspect", new() { ["workspace_id"] = "A" });

        Code(result).ShouldStartWith("unavailable: ");
        result.GetProperty("structuredContent").EnumerateObject().Select(member => member.Name).ShouldBe(["code", "detail"]);
        paths.Last().ShouldBe(failing);
    }
}
