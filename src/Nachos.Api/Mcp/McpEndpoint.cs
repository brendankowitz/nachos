using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Server;
using Nachos.Api.Auth;
using Nachos.Client;
using Nachos.Mcp;

namespace Nachos.Api.Mcp;

/// <summary>The MCP server over streamable HTTP at <c>/mcp</c> (spec §15).</summary>
internal static class McpEndpoint
{
    public static void AddMcpEndpoint(this IServiceCollection services)
    {
        services.AddSingleton<InProcessPipeline>();
        services.AddScoped<McpCaller>();
        services.AddScoped<ToolCall>();
        services.AddSingleton<ResponseBudget>();
        services.AddScoped<ResponseCharge>();
        services.AddScoped<InProcessHandler>();
        // No retries and no timeout: the call runs in this process, so only the caller's cancellation bounds it, as over REST.
        services.AddScoped(provider => new ToolClient(new NachosHttpClient(
            new HttpClient(provider.GetRequiredService<InProcessHandler>(), disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan },
            new NachosClientOptions { BaseAddress = new Uri("http://localhost/") })));
        // A value that is not a boolean stops the start.
        services.AddOptions<NachosMcpOptions>().BindConfiguration("Nachos:Mcp").ValidateOnStart();
        services.AddNachosMcp().WithHttpTransport(options =>
        {
            // GHSA-x863-g495-4cjc concerns servers that keep sessions, and it is inconsistent about which version fixes it, so
            // the package version is not relied on. The protection is this setting: /mcp never issues or uses a session id,
            // which McpTransportTests enforces. Do not change it without reviewing the advisory.
            options.SessionMode = HttpServerSessionMode.Stateless;
            // Stateless servers are built per request, so this offers each caller its own tools. A tool left out is unknown
            // to that server, for listing and calling alike.
            options.ConfigureSessionOptions = (context, server, _) =>
            {
                if (context.User is NachosPrincipal principal)
                {
                    HideTools(server.ToolCollection!, principal);
                }

                return Task.CompletedTask;
            };
        }).WithRequestFilters(filters => filters.AddCallToolFilter(next => async (request, cancellationToken) =>
        {
            // Without a match no tool runs. A tool that does not say it only reads is taken for one that changes something.
            request.Services!.GetRequiredService<ToolCall>().Changes =
                request.MatchedPrimitive is McpServerTool { ProtocolTool.Annotations: not { ReadOnlyHint: true } };
            try
            {
                return await next(request, cancellationToken);
            }
            finally
            {
                request.Services!.GetRequiredService<ResponseCharge>().Release();
            }
        }));
    }

    /// <summary>Lets tool calls run through everything registered after this, so it must come first.</summary>
    public static void UseInProcessPipeline(this WebApplication app) =>
        ((IApplicationBuilder)app).Use(app.Services.GetRequiredService<InProcessPipeline>().Capture);

    public static void MapMcpEndpoint(this WebApplication app) => app.MapMcp(McpGate.Path);

    private static void HideTools(McpServerPrimitiveCollection<McpServerTool> tools, NachosPrincipal principal)
    {
        foreach (var tool in tools.ToArray())
        {
            if (!CouldAllow(principal, tool))
            {
                tools.Remove(tool);
            }
        }
    }

    /// <summary>Whether every route of the tool could be allowed: one that never is would fail each call of the tool.</summary>
    internal static bool CouldAllow(NachosPrincipal principal, McpServerTool tool)
    {
        RestRouteAttribute[] routes = [.. tool.Metadata.OfType<RestRouteAttribute>()];
        return routes.Length > 0
            ? routes.All(route => RouteVisibility.CouldAllow(principal, route.Method, route.Template))
            : throw new InvalidOperationException($"The tool {tool.ProtocolTool.Name} declares no REST route.");
    }
}
