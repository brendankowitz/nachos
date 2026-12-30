using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;
using Nachos.Abstractions;
using Nachos.Api.Mcp;
using Nachos.Api.Tests.Auth;
using Nachos.Mcp;
using Shouldly;

namespace Nachos.Api.Tests.Mcp;

/// <summary>INV-15: the tools that delete and the one that dreams are there only when the host turns them on.</summary>
public sealed class McpSwitchTests
{
    private static readonly string[] Always =
    [
        "conclusion_create", "conclusion_get", "conclusion_list", "conclusion_query", "message_add", "message_get", "message_list",
        "peer_chat", "peer_create", "peer_get_card", "peer_get_context", "peer_get_representation", "peer_list", "peer_list_sessions",
        "peer_search", "peer_set_card", "session_add_peers", "session_create", "session_get_context", "session_list", "session_list_peers",
        "session_remove_peers", "session_search", "workspace_inspect", "workspace_queue_status", "workspace_search",
    ];

    private static readonly string[] Deletes = ["conclusion_delete", "session_delete"], Dreams = ["workspace_schedule_dream"];

    private static AuthHost Host(string? deletes, string? dreams)
    {
        var host = McpHost.Create();
        host.ConfigurationOverride = McpHost.Switches(deletes, dreams);
        return host;
    }

    [Theory]
    [InlineData(null, null, false, false)]
    [InlineData("false", "false", false, false)]
    [InlineData("true", "false", true, false)]
    [InlineData(null, "True", false, true)]
    [InlineData("true", "true", true, true)]
    public async Task EachSwitch_AddsItsToolsAndNoOthers(string? deletes, string? dreams, bool deleting, bool dreaming)
    {
        using var host = Host(deletes, dreams);
        string[] on = [.. Always, .. deleting ? Deletes : [], .. dreaming ? Dreams : []];
        string[] off = [.. deleting ? [] : Deletes, .. dreaming ? [] : Dreams];
        await using var mcp = await host.Connect(AuthHost.Key("admin"));

        (await mcp.ListToolsAsync()).Select(tool => tool.Name).ShouldBe(on, ignoreOrder: true);

        // Whoever asks, and with whatever arguments, it is a name like any other that no tool has.
        foreach (var identity in new[] { "admin", "workspace", "other", "peer", "nonmember", "session", "wrong-session", "scoped-admin" })
        {
            foreach (var name in off)
            {
                foreach (var arguments in new object[] { new { }, new { workspace_id = "A", session_id = "s1", conclusion_id = "c", dream_type = "omni", observer = "p1" } })
                {
                    var absent = await Answer(name, arguments);
                    var unknown = await Answer("no_such_tool", arguments);
                    absent.ShouldBe((unknown.Status, unknown.Body.Replace("no_such_tool", name, StringComparison.Ordinal)), identity);
                    absent.Body.ShouldContain("\"error\"");
                }
            }

            async Task<(HttpStatusCode Status, string Body)> Answer(string name, object arguments)
            {
                var (status, _, body) = await host.Post(AuthHost.Key(identity), McpHost.Rpc("tools/call", new { name, arguments }));
                return (status, body);
            }
        }
    }

    // The switches are about what a model is offered, not about what a caller may do.
    [Fact]
    public async Task WithoutTheTools_RestStillDeletesAndDreams()
    {
        using var host = Host(null, null);
        var seeded = await host.SeedAll();
        var admin = host.Rest(AuthHost.Key("admin"));
        await admin.ScheduleDreamAsync("A", Abstractions.Domain.DreamType.Omni, "p1");
        await admin.DeleteConclusionAsync("A", seeded.Conclusion1);
        await admin.DeleteSessionAsync("A", "s1");
        await Should.ThrowAsync<NotFoundException>(() => admin.GetConclusionAsync("A", seeded.Conclusion1));
    }

    [Theory]
    [InlineData("EnableDeletes", "yes")]
    [InlineData("EnableDeletes", "1")]
    [InlineData("EnableDreams", "")]
    [InlineData("EnableDreams", "on")]
    [InlineData("EnableDreams", "true")]
    public async Task OnlyABoolean_LetsTheHostStart(string name, string value)
    {
        // The services of the real endpoint, in a host the test starts itself: a test client can find the host gone before it learns why.
        var builder = WebApplication.CreateEmptyBuilder(new());
        builder.WebHost.UseTestServer();
        builder.Services.AddLogging();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Nachos:Mcp:" + name] = value });
        builder.Services.AddMcpEndpoint();
        await using var app = builder.Build();

        if (value == "true")
        {
            await app.StartAsync();
            return;
        }

        (await Should.ThrowAsync<InvalidOperationException>(() => app.StartAsync())).Message.ShouldContain("Nachos:Mcp:" + name);
    }

    // As a host without configuration does.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void AHost_CanTurnThemOnItself(bool deletes, bool dreams)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddNachosMcp(options => (options.EnableDeletes, options.EnableDreams) = (deletes, dreams));
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IOptions<McpServerOptions>>().Value.ToolCollection!.Select(tool => tool.ProtocolTool.Name)
            .ShouldBe([.. Always, .. deletes ? Deletes : [], .. dreams ? Dreams : []], ignoreOrder: true);
    }
}
