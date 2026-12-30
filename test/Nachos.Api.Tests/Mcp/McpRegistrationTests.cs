using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;
using Nachos.Mcp;
using Shouldly;

namespace Nachos.Api.Tests.Mcp;

/// <summary>Every method marked as a tool is one, whatever its type and visibility.</summary>
public sealed class McpRegistrationTests
{
    [Fact]
    public void EveryMarkedMethod_IsRegistered()
    {
        using var host = McpHost.Create();
        var marked = NachosMcpServiceCollectionExtensions.ToolMethods(typeof(ToolClient).Assembly)
            .Select(method => method.GetCustomAttributes(typeof(McpServerToolAttribute), false).Cast<McpServerToolAttribute>().Single().Name);

        host.Tools().Select(tool => tool.ProtocolTool.Name).ShouldBe(marked, ignoreOrder: true);
    }

    [Fact]
    public void AMarkedMethod_IsFound_InAnyTypeAndOfAnyVisibility() =>
        NachosMcpServiceCollectionExtensions.ToolMethods(typeof(McpRegistrationTests).Assembly).Select(method => method.Name)
            .ShouldBe([nameof(Marked.Open), nameof(Marked.Inner), nameof(Marked.Nested.Fixed), "Hidden"], ignoreOrder: true);

    [Fact]
    public void ToolsTheHostConfiguredBefore_AreInACollectionOfItsOwnForEachServer()
    {
        McpServerPrimitiveCollection<McpServerTool> configured = [McpServerTool.Create(() => "x", new() { Name = "of_the_host" })];
        var services = new ServiceCollection().AddLogging();
        services.Configure<McpServerOptions>(options => options.ToolCollection = configured);
        services.AddNachosMcp();
        using var provider = services.BuildServiceProvider();
        var servers = provider.GetRequiredService<IOptionsFactory<McpServerOptions>>();

        var first = servers.Create("").ToolCollection!;
        var second = servers.Create("").ToolCollection!;

        Names(first).ShouldContain("of_the_host");
        Names(first).ShouldContain("message_add");
        Names(second).ShouldBe(Names(first), ignoreOrder: true);
        first.Clear();
        Names(second).ShouldContain("message_add");
        Names(configured).ShouldBe(["of_the_host"]);

        static string[] Names(IEnumerable<McpServerTool> tools) => [.. tools.Select(tool => tool.ProtocolTool.Name)];
    }

    private sealed class Marked
    {
        private int _calls;

        [McpServerTool] public void Open() => Hidden();
        [McpServerTool] internal void Inner() => _calls++;
        [McpServerTool] private void Hidden() => _calls++;
        public void NotMarked() => _calls++;

        internal static class Nested
        {
            [McpServerTool] internal static void Fixed() { }
        }
    }
}
