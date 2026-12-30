using System.Text.Json;
using System.Text.Json.Nodes;
using Nachos.Api.Tests.Auth;
using Shouldly;

namespace Nachos.Api.Tests.Mcp;

/// <summary>INV-10: what a tool does not declare is refused before the tool runs. Every registered tool is covered.</summary>
public sealed class McpArgumentTests
{
    private static async Task<JsonElement> Call(AuthHost host, string tool, JsonObject arguments, string identity = "admin")
    {
        var (_, _, body) = await host.Post(AuthHost.Key(identity),
            McpHost.Rpc("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = arguments }));
        return JsonElement.Parse(body[body.IndexOf('{', StringComparison.Ordinal)..]);
    }

    private static void ShouldBeInvalid(JsonElement answer, string detail, string because)
    {
        var result = answer.GetProperty("result");
        result.GetProperty("isError").GetBoolean().ShouldBeTrue(because);
        var error = result.GetProperty("structuredContent");
        error.GetProperty("code").GetString().ShouldBe("invalid", because);
        error.GetProperty("detail").GetString().ShouldBe(detail, because);
    }

    [Fact]
    public async Task AnUndeclaredArgument_IsRefusedByEveryTool_BeforeAnyRoute()
    {
        var reached = 0;
        using var host = McpHost.Create(_ =>
        {
            Interlocked.Increment(ref reached);
            return Task.CompletedTask;
        });
        var seeded = await host.SeedAll();
        foreach (var tool in host.Tools())
        {
            var name = tool.ProtocolTool.Name;
            Volatile.Write(ref reached, 0);
            // The last one differs from a declared name in case only.
            foreach (var (argument, value, shown) in new[]
            {
                ("sesion_id", "x", "sesion_id"), ("sesion_id", null, "sesion_id"), ("", "x", "(empty)"),
                (" workspace_id", "x", "?workspace_id"), ("WORKSPACE_ID", "x", "WORKSPACE_ID"),
            })
            {
                var arguments = McpHost.Required(tool, seeded);
                arguments[argument] = value;
                ShouldBeInvalid(await Call(host, name, arguments), $"Unknown argument: {shown}.", name);
            }

            reached.ShouldBe(0, name);
            await Call(host, name, McpHost.Required(tool, seeded));
            reached.ShouldBeGreaterThan(0, name);
        }
    }

    [Fact]
    public void EveryInputSchema_SaysThatNothingElseIsAccepted()
    {
        using var host = McpHost.Create();
        foreach (var tool in host.Tools())
        {
            tool.ProtocolTool.InputSchema.GetProperty("additionalProperties").ValueKind.ShouldBe(JsonValueKind.False, tool.ProtocolTool.Name);
        }
    }

    [Theory]
    [InlineData("Unknown arguments: a, (empty).", "a", "")]
    [InlineData("Unknown arguments: a, b.", "a", "b")]
    [InlineData("Unknown arguments: a, b, c.", "a", "b", "c")]
    [InlineData("Unknown arguments: a, b, c and 2 more.", "a", "b", "c", "d", "e")]
    [InlineData("Unknown argument: größe-1.x_y.", "größe-1.x_y")]
    [InlineData("Unknown argument: a?b??c?d?.", "a\nb\u001b[c\u202ed😀")]
    [InlineData("Unknown argument: aaaaaaaaaabbbbbbbbbbccccccccccdddddddddd.", "aaaaaaaaaabbbbbbbbbbccccccccccdddddddddd")]
    [InlineData("Unknown argument: aaaaaaaaaabbbbbbbbbbccccccccccdddddddddd....", "aaaaaaaaaabbbbbbbbbbccccccccccdddddddddde")]
    public async Task TheNames_AreFewAndShortAndClean(string detail, params string[] names)
    {
        using var host = McpHost.Create();
        await host.SeedAll();
        var arguments = new JsonObject { ["workspace_id"] = "A" };
        foreach (var name in names) arguments[name] = 1;

        ShouldBeInvalid(await Call(host, "workspace_queue_status", arguments), detail, detail);
    }

    // INV-8: nothing about the arguments may tell a hidden tool from an unknown one.
    [Fact]
    public async Task AHiddenTool_AnswersAsAnUnknownOne_WhateverItsArguments()
    {
        using var host = McpHost.Create();
        var seeded = await host.SeedAll();
        var visible = JsonElement.Parse(Json((await host.Post(AuthHost.Key("session"), McpHost.Rpc("tools/list"))).Body))
            .GetProperty("result").GetProperty("tools").EnumerateArray().Select(tool => tool.GetProperty("name").GetString()).ToHashSet();
        var hidden = host.Tools().Where(tool => !visible.Contains(tool.ProtocolTool.Name)).ToArray();
        hidden.ShouldNotBeEmpty();
        foreach (var tool in hidden)
        {
            var name = tool.ProtocolTool.Name;
            foreach (var arguments in new[] { McpHost.Required(tool, seeded), new JsonObject(), new JsonObject { ["other"] = 1 } })
            {
                var answer = (await Call(host, name, (JsonObject)arguments.DeepClone(), "session")).GetRawText();
                answer.ShouldBe((await Call(host, "no_such_tool", arguments, "session")).GetRawText().Replace("no_such_tool", name, StringComparison.Ordinal));
                answer.ShouldContain("Unknown tool");
            }
        }

        static string Json(string body) => body[body.IndexOf('{', StringComparison.Ordinal)..];
    }
}
