using Microsoft.Extensions.Primitives;

namespace Nachos.Api.Mcp;

/// <summary>
/// What the inner requests of one <c>/mcp</c> request take from it, and nothing else. Scoped, and filled by
/// <see cref="McpGate"/> from the request itself: a scope no <c>/mcp</c> request filled has no credential to pass on.
/// </summary>
internal sealed class McpCaller
{
    public StringValues Authorization { get; private set; }
    public StringValues TraceParent { get; private set; }
    public StringValues TraceState { get; private set; }

    public void Capture(IHeaderDictionary headers)
    {
        Authorization = headers.Authorization;
        TraceParent = headers.TraceParent;
        TraceState = headers.TraceState;
    }
}
