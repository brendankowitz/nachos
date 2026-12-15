using System.Runtime.CompilerServices;
using Nachos.Abstractions.Contracts;
using Nachos.Core.Dialectic;
using Nachos.Core.Dialectic.StructuredOutput;

[assembly: InternalsVisibleTo("Nachos.Api")]

namespace Nachos.Core;

public sealed partial class NachosService
{
    /// <summary>
    /// Answers <paramref name="options"/>' query from what <paramref name="peerId"/> knows (<c>POST P/chat</c>, JSON). The
    /// method decides that the answer is not streamed; <see cref="DialecticOptions.Stream"/> is the HTTP endpoint's switch.
    /// </summary>
    /// <exception cref="Nachos.Abstractions.RequestValidationException">The request or its <c>response_format</c> is invalid, or the query or schema does not fit the model input budget; no model was called.</exception>
    /// <exception cref="Nachos.Abstractions.NachosValidationException">A scope was named, or the model's answer did not match <c>response_format</c>.</exception>
    /// <exception cref="Nachos.Abstractions.NotFoundException">The workspace or the named session does not exist.</exception>
    /// <exception cref="Nachos.Abstractions.ServiceUnavailableException">This host has no chat model, or a semantic read could not embed the query.</exception>
    public async Task<DialecticResponse> ChatAsync(string workspaceId, string peerId, DialecticOptions options,
        CancellationToken ct = default)
    {
        var (request, format) = ReadChat(workspaceId, peerId, options, ct);
        var answer = await dialectic.AnswerAsync(request, format, ct).ConfigureAwait(false);
        return new DialecticResponse(answer.Content, request.IncludeEvidence ? answer.Evidence : null);
    }

    /// <summary>
    /// As <see cref="ChatAsync"/>, streamed: content deltas, then one terminal frame that carries the evidence when it was
    /// asked for. Every error that <see cref="ChatAsync"/> throws is thrown before the first frame.
    /// </summary>
    public async IAsyncEnumerable<DialecticStreamFrame> StreamChatAsync(string workspaceId, string peerId,
        DialecticOptions options, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var (request, format) = ReadChat(workspaceId, peerId, options, ct);
        await foreach (var frame in dialectic.StreamAsync(request, format, ct).ConfigureAwait(false))
        {
            yield return frame.Done && !request.IncludeEvidence ? frame with { Evidence = null } : frame;
        }
    }

    private static (DialecticRequest Request, ResponseFormatSchema? Format) ReadChat(
        string workspaceId, string peerId, DialecticOptions options, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(options);
        var request = DialecticRequestReader.Read(workspaceId, peerId, options);
        return (request, request.ResponseFormat is { } schema ? ResponseFormatSchema.ParseForChat(schema) : null);
    }
}
