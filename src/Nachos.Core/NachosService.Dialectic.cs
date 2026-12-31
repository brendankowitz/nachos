using System.Runtime.CompilerServices;
using Nachos.Abstractions.Contracts;
using Nachos.Core.Dialectic;
using Nachos.Core.Memory;

namespace Nachos.Core;

public sealed partial class NachosService
{
    /// <summary>
    /// Answers <paramref name="options"/>' query from what <paramref name="peerId"/> knows (<c>POST P/chat</c>, JSON). The
    /// method decides that the answer is not streamed; <see cref="DialecticOptions.Stream"/> is the HTTP endpoint's switch.
    /// </summary>
    /// <exception cref="Nachos.Abstractions.RequestValidationException">The request or its <c>response_format</c> is invalid, or the query or schema does not fit the model input budget; no model was called.</exception>
    /// <exception cref="Nachos.Abstractions.NachosValidationException">The model's answer did not match <c>response_format</c>.</exception>
    /// <exception cref="Nachos.Abstractions.NotFoundException">The workspace or the named session does not exist.</exception>
    /// <exception cref="Nachos.Abstractions.ServiceUnavailableException">This host has no chat model, or a semantic read could not embed the query.</exception>
    public async Task<DialecticResponse> ChatAsync(string workspaceId, string peerId, DialecticOptions options,
        CancellationToken ct = default) =>
        await ExecuteChatAsync(DialecticRequestReader.Prepare(workspaceId, peerId, options, ct: ct), ct).ConfigureAwait(false);

    internal async Task<DialecticResponse> ExecuteChatAsync(PreparedChat chat, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var request = await ResolveScopeAsync(chat.Request, ct).ConfigureAwait(false);
        var answer = await dialectic.AnswerAsync(request, chat.Format, ct).ConfigureAwait(false);
        return new DialecticResponse(answer.Content, request.IncludeEvidence ? answer.Evidence : null);
    }

    private async Task<DialecticRequest> ResolveScopeAsync(DialecticRequest request, CancellationToken ct)
    {
        if (request.Scope is not { } selection)
        {
            return request;
        }

        var scoped = await ScopeViewResolver.ResolveAsync(store, request.WorkspaceName, selection, ct).ConfigureAwait(false);
        return request with { ObserverName = scoped.ObserverName ?? request.ObserverName, Policy = scoped.Policy };
    }

    /// <summary>
    /// As <see cref="ChatAsync"/>, streamed: content deltas, then one terminal frame that carries the evidence when it was
    /// asked for. Every error that <see cref="ChatAsync"/> throws is thrown before the first frame.
    /// </summary>
    public async IAsyncEnumerable<DialecticStreamFrame> StreamChatAsync(string workspaceId, string peerId,
        DialecticOptions options, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var chat = DialecticRequestReader.Prepare(workspaceId, peerId, options, ct: ct);
        await foreach (var frame in ExecuteChatStreamAsync(chat, ct).ConfigureAwait(false))
        {
            yield return frame;
        }
    }

    internal async IAsyncEnumerable<DialecticStreamFrame> ExecuteChatStreamAsync(PreparedChat chat,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var request = await ResolveScopeAsync(chat.Request, ct).ConfigureAwait(false);
        await foreach (var frame in dialectic.StreamAsync(request, chat.Format, ct).ConfigureAwait(false))
        {
            yield return frame.Done && !chat.Request.IncludeEvidence ? frame with { Evidence = null } : frame;
        }
    }
}
