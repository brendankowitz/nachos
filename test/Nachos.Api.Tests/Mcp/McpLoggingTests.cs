using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Nachos.Api.Mcp;
using Nachos.Api.Tests.Auth;
using Nachos.Mcp;
using Shouldly;

namespace Nachos.Api.Tests.Mcp;

/// <summary>What an MCP request may leave in the logs, whatever levels the deployment configures.</summary>
public sealed class McpLoggingTests
{
    private const string Marker = "marker-name";
    private const string Sdk = "ModelContextProtocol";

    public static TheoryData<string> Requests => [.. Bodies.Keys];

    private static readonly Dictionary<string, object> Bodies = new()
    {
        ["unknown tool, long"] = Rpc("tools/call", new { name = Marker + new string('x', 100_000) }),
        ["unknown tool, control characters"] = Rpc("tools/call", new { name = Marker + "\nforged\u001b[31m\r" }),
        ["hidden tool"] = Rpc("tools/call", new { name = "peer_get_card", arguments = new { workspace_id = "A", peer_id = Marker } }),
        ["unknown method, long"] = Rpc(Marker + new string('x', 100_000), new { }),
        ["unknown method, control characters"] = Rpc(Marker + "\nforged", new { }),
        ["request id"] = Rpc("tools/list", new { }, Marker + "\n" + new string('x', 100_000)),
        ["cancellation reason"] = new
        {
            jsonrpc = "2.0", method = "notifications/cancelled",
            @params = new { requestId = Marker + "\nforged", reason = Marker + new string('x', 100_000) },
        },
        ["wrong parameters"] = Rpc("tools/call", new Dictionary<string, object> { [Marker + "\nforged"] = Marker, ["name"] = 5 }),
        ["unknown argument"] = Rpc("tools/call", new
        {
            name = "session_get_context",
            arguments = new Dictionary<string, object> { ["workspace_id"] = "A", ["session_id"] = "s1", [Marker + "\nforged"] = Marker },
        }),
        ["refused request"] = Rpc("initialize", new Dictionary<string, object> { [Marker + "\nforged"] = Marker, ["protocolVersion"] = new[] { Marker } }),
        ["memory text"] = Rpc("tools/call", new { name = "session_get_context", arguments = new { workspace_id = "A", session_id = "s1" } }),
    };

    private static object Rpc(string method, object parameters, string id = "1") => new { jsonrpc = "2.0", id, method, @params = parameters };

    [Theory]
    [MemberData(nameof(Requests))]
    public async Task ARequest_LeavesNothingItCarriesInTheLogs(string request)
    {
        var logs = new LogCapture();
        using var host = McpHost.Create(logs: logs);
        // The most an operator can ask for, by category and for one provider.
        host.ConfigurationOverride = configuration => configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Logging:LogLevel:Default"] = "Trace",
            ["Logging:LogLevel:Microsoft.AspNetCore"] = "Trace",
            [$"Logging:LogLevel:{Sdk}.Server.McpServer"] = "Trace",
            [$"Logging:Capture:LogLevel:{Sdk}"] = "Trace",
        });
        await host.SeedAll();
        var token = AuthHost.Key("session");
        logs.Entries.Clear();

        using var content = new StringContent(JsonSerializer.Serialize(Bodies[request]), new System.Net.Http.Headers.MediaTypeHeaderValue("application/json"));
        await host.Post(token, content);

        var entries = logs.Entries.ToArray();
        entries.ShouldContain(entry => entry.Level == LogLevel.Trace || entry.Level == LogLevel.Debug);
        // The SDK logs nothing about a request it cannot read; the gate does.
        var source = request == "refused request" ? typeof(McpGate).FullName! : Sdk;
        entries.ShouldContain(entry => entry.Category.StartsWith(source, StringComparison.Ordinal));
        foreach (var entry in entries)
        {
            (entry.Level < LogLevel.Error).ShouldBeTrue(entry.Text);
            foreach (var text in new[] { Marker, "forged", "hello from p1", token })
            {
                entry.Text.ShouldNotContain(text, Case.Sensitive, entry.Category);
            }

            if (entry.Category.StartsWith(Sdk, StringComparison.Ordinal))
            {
                entry.Level.ShouldNotBe(LogLevel.Trace);
                entry.Text.Length.ShouldBeLessThan(1_000);
                entry.Text.Any(char.IsControl).ShouldBeFalse();
            }
        }
    }

    [Fact]
    public async Task AFaultInTheSdk_IsStillLogged_WithItsTypeAndPlace()
    {
        var entry = (await SdkEntriesWhenACallThrows(() => throw new InvalidOperationException(Marker, new TimeoutException(Marker))))
            .Where(entry => entry.Level == LogLevel.Error).ShouldHaveSingleItem();

        entry.Text.ShouldContain(nameof(InvalidOperationException));
        entry.Text.ShouldContain(nameof(TimeoutException));
        entry.Text.ShouldContain(nameof(AFaultInTheSdk_IsStillLogged_WithItsTypeAndPlace));
        entry.Text.ShouldNotContain(Marker);
    }

    // The SDK reports its own faults with this exception type too, not only the caller's mistakes.
    [Fact]
    public async Task AnInternalProtocolError_IsLoggedAsAFault()
    {
        var entry = (await SdkEntriesWhenACallThrows(Fail)).Where(entry => entry.Level == LogLevel.Error).ShouldHaveSingleItem();

        entry.Text.ShouldContain(nameof(McpProtocolException));
        entry.Text.ShouldContain(nameof(Fail));
        entry.Text.ShouldContain(nameof(InvalidOperationException));
        entry.Text.ShouldContain(nameof(Cause));
        entry.Text.ShouldNotContain(Marker);

        static void Fail()
        {
            try
            {
                Cause();
            }
            catch (InvalidOperationException cause)
            {
                throw new McpProtocolException(Marker, cause, McpErrorCode.InternalError);
            }
        }

        static void Cause() => throw new InvalidOperationException(Marker);
    }

    [Theory]
    [InlineData("peer_get_card")]
    [InlineData("no_such_tool")]
    public async Task AHiddenOrUnknownTool_IsLoggedAtInformation_WithoutAStack(string tool)
    {
        var logs = new LogCapture();
        using var host = McpHost.Create(logs: logs);

        await host.Post(AuthHost.Key("session"), McpHost.Rpc("tools/call", new { name = tool }));

        var failures = logs.Entries.Where(entry => entry.Text.Contains(nameof(McpProtocolException), StringComparison.Ordinal)).ToArray();
        failures.ShouldNotBeEmpty();
        failures.ShouldAllBe(entry => entry.Level == LogLevel.Information && !entry.Text.Contains('\n'));
    }

    /// <summary>The SDK's entries for a call that fails outside our own error filter, so that only the SDK sees it.</summary>
    private static async Task<LogCapture.Entry[]> SdkEntriesWhenACallThrows(Action fail)
    {
        var logs = new LogCapture();
        using var host = McpHost.Create(logs: logs);
        var services = host.ServicesOverride!;
        host.ServicesOverride = collection =>
        {
            services(collection);
            collection.PostConfigure<McpServerOptions>(options => options.Filters.Request.CallToolFilters.Insert(0, next => (request, ct) =>
            {
                fail();
                return next(request, ct);
            }));
        };
        await host.SeedAll();
        logs.Entries.Clear();
        await host.Post(AuthHost.Key("admin"), McpHost.CallContext());
        return [.. logs.Entries.Where(entry => entry.Category.StartsWith(Sdk, StringComparison.Ordinal))];
    }

    // No web host here: a stdio host starts the same way.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFactoryRegisteredLater_StopsTheHost_AndALaterProviderDoesNot(bool factory)
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateEmptyApplicationBuilder(null);
        builder.Services.AddNachosMcp();
        var logs = new LogCapture();
        builder.Logging.AddProvider(logs);
        if (factory) builder.Services.AddSingleton<ILoggerFactory, LoggerFactory>();
        using var host = builder.Build();

        if (factory)
        {
            (await Should.ThrowAsync<InvalidOperationException>(() => host.StartAsync())).Message.ShouldContain("AddNachosMcp");
            return;
        }

        await host.StartAsync();
        host.Services.GetRequiredService<ILoggerFactory>().CreateLogger(Sdk).Log(LogLevel.Error, default, "text", null, (state, _) => state);
        logs.Entries.ShouldContain(entry => entry.Category == Sdk);
        await host.StopAsync();
    }

    [Fact]
    public void AKeyedFactory_IsLeftAlone()
    {
        var logs = new LogCapture();
        using var other = new LoggerFactory();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddProvider(logs));
        services.AddKeyedSingleton<ILoggerFactory>("other", other);
        services.AddNachosMcp();
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredKeyedService<ILoggerFactory>("other").ShouldBeSameAs(other);
        provider.GetRequiredService<ILoggerFactory>().CreateLogger(Sdk).Log(LogLevel.Error, default, Marker, null, (state, _) => state);
        logs.Entries.ShouldHaveSingleItem().Text.ShouldNotContain(Marker);
    }

    [Fact]
    public void WithoutLogging_TheMessageSaysWhatIsMissing()
    {
        var services = new ServiceCollection();
        services.AddKeyedSingleton<ILoggerFactory>("other", new LoggerFactory());
        Should.Throw<InvalidOperationException>(() => services.AddNachosMcp()).Message.ShouldContain("AddLogging");
    }

    [Fact]
    public void OtherCategories_AreLoggedUnchanged()
    {
        var logs = new LogCapture();
        using var host = McpHost.Create(logs: logs);
        var error = new InvalidOperationException("the reason");

        host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Nachos.Other").Log(
            LogLevel.Error, default, KeyValuePair.Create("Value", "v1"), error, (state, _) => state.ToString());

        logs.Entries.ShouldContain(entry => entry.Category == "Nachos.Other" && entry.Text == $"[Value, v1]||{error}");
    }
}
