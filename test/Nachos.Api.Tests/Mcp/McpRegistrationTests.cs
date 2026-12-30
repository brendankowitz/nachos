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
    public void ToolsTheHostConfiguredBefore_Stay()
    {
        var services = new ServiceCollection().AddLogging();
        services.Configure<McpServerOptions>(options => options.ToolCollection = [McpServerTool.Create(() => "x", new() { Name = "of_the_host" })]);
        services.AddNachosMcp();
        using var provider = services.BuildServiceProvider();

        var names = provider.GetRequiredService<IOptions<McpServerOptions>>().Value.ToolCollection!.Select(tool => tool.ProtocolTool.Name).ToArray();

        names.ShouldContain("of_the_host");
        names.ShouldContain("message_add");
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
