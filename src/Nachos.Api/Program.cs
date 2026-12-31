using Nachos.Abstractions;
using Nachos.Api.Auth;
using Nachos.Api.Endpoints;
using Nachos.Api.Errors;
using Nachos.Api.Health;
using Nachos.Api.Json;
using Nachos.Api.Mcp;
using Nachos.Api.Providers;
using Nachos.Core.Configuration;
using Nachos.Core.Keys;
using Nachos.ServiceDefaults;

var builder = WebApplication.CreateBuilder(args);
var generatingOpenApi = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name == "GetDocument.Insider";
if (generatingOpenApi)
{
    // Build-time OpenAPI generation starts this host in Production with no configuration; it only needs the routes, so
    // it asks for the fake AI explicitly instead of tripping the guard against an implicit fallback to it.
    builder.Configuration["Nachos:Ai:Mode"] = "Fake";
}
builder.AddServiceDefaults();
builder.Services.AddNachos(nachos =>
{
    ProviderSelection.Use(nachos, builder.Configuration);
    nachos.UseConfiguredAI(builder.Configuration);
    if (!ProviderSelection.UsesSqlServer(builder.Configuration) && !generatingOpenApi)
    {
        // In-memory state is only visible to this process, so the loops cannot run in a separate worker. OpenAPI
        // generation needs only the routes, not the loops.
        nachos.AddNachosWorker();
    }
    nachos.BindSigningKeys(builder.Configuration.GetSection("Nachos:Auth:NachosKey"));
});
builder.Services.AddNachosAuthentication(builder.Configuration);
builder.Services.AddSigningKeyVault();
builder.Services.Configure<NachosOptions>(builder.Configuration.GetSection("Nachos"));
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower;
    options.SerializerOptions.DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never;
    options.SerializerOptions.NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict;
    options.SerializerOptions.MaxDepth = int.MaxValue;
    options.SerializerOptions.TypeInfoResolver = NachosJsonContext.Default;
});
builder.Services.AddMcpEndpoint();
builder.Services.AddExceptionHandler<NachosExceptionHandler>();
builder.Services.AddHealthChecks().AddCheck<StoreReadinessCheck>("store");
builder.Services.AddOpenApi(options =>
{
    options.AddSchemaTransformer(NachosOpenApi.DescribeSchemasAsync);
    options.AddOperationTransformer(NachosOpenApi.DescribeErrorsAsync);
});

var app = builder.Build();
var authEnabled = app.Configuration.GetValue("Nachos:Auth:Enabled", true);
if (!authEnabled && !app.Environment.IsDevelopment())
{
    throw new InvalidOperationException("Authentication may be disabled only in Development.");
}
await SigningKeyVault.LoadAsync(app.Services, app.Lifetime.ApplicationStopping);
_ = app.Services.GetRequiredService<IKeyIssuer>();

app.UseInProcessPipeline();
app.UseExceptionHandler(_ => { });
app.UseStatusCodePages(async context =>
{
    var response = context.HttpContext.Response;
    await NachosExceptionHandler.WriteStatusAsync(context.HttpContext, response.StatusCode);
});
app.UseRouting();
app.UseAuthentication();
app.Use(async (context, next) =>
{
    var path = new PathString(Uri.UnescapeDataString(context.Request.Path.Value ?? ""));
    if (authEnabled && path.StartsWithSegments("/v3", StringComparison.OrdinalIgnoreCase) &&
        context.User is not NachosPrincipal)
    {
        throw new AuthException("Authentication is required.");
    }
    await next(context);
});
app.UseMcpGate(authEnabled);
app.UseAuthorization();
app.MapDefaultEndpoints();
var routes = app.MapGroup("").RequireAuthorization("Nachos");
routes.MapWorkspaceEndpoints();
routes.MapPeerEndpoints();
routes.MapSessionEndpoints();
routes.MapScopeEndpoints();
routes.MapMessageEndpoints();
routes.MapUploadEndpoints();
routes.MapConclusionEndpoints();
routes.MapPeerMemoryEndpoints();
routes.MapQueueEndpoints();
routes.MapSearchEndpoints();
routes.MapSessionContextEndpoints();
routes.MapJobEndpoints();
routes.MapKeyEndpoints();
routes.MapGrantEndpoints();
routes.MapChatEndpoints();
routes.MapDreamEndpoints();
routes.MapNotImplementedEndpoints();
app.MapMcpEndpoint();
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}
app.Run();

public partial class Program;