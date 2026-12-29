namespace Nachos.Api.Mcp;

/// <summary>This API's own middleware pipeline, from the exception handler to the endpoints, as one delegate.</summary>
internal sealed class InProcessPipeline
{
    private RequestDelegate? _pipeline;

    /// <summary>Middleware that records everything registered after it and adds nothing to a request.</summary>
    public RequestDelegate Capture(RequestDelegate next) => _pipeline = next;

    public Task InvokeAsync(HttpContext context) =>
        (_pipeline ?? throw new InvalidOperationException("The request pipeline has not been built."))(context);
}
