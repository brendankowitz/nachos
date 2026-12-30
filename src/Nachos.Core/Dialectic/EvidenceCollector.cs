using System.Text.Json.Nodes;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Core.Dialectic.Tools;

namespace Nachos.Core.Dialectic;

/// <summary>
/// Collates what one dialectic request supplied to the model (D13): rows as they are supplied, and tool calls once they
/// have executed successfully.
/// </summary>
/// <remarks>
/// <para>
/// Records made between <see cref="BeginRound"/> and <see cref="CommitRound"/> or <see cref="DiscardRound"/> are pending:
/// <see cref="ReadNothing"/> and <see cref="ToEvidence"/> ignore them. A committed round's rows and calls become
/// evidence. A discarded round was never sent, so its rows are dropped, but its calls executed and become evidence.
/// Records made outside a round are evidence at once.
/// </para>
/// <para>
/// Rows are de-duplicated by public id, keeping the first read, except that a conclusion read in full replaces a shortened
/// read of it; calls stay in call order.
/// </para>
/// <para>Not thread-safe: the tool loop invokes tools one at a time.</para>
/// </remarks>
public sealed class EvidenceCollector(string? traceId)
{
    private readonly Reads _committed = new();
    private Reads? _round;
    private bool _peerCard;

    /// <summary>True until a committed row or a non-empty peer card was supplied to the model (D7).</summary>
    public bool ReadNothing => !_peerCard && _committed.Conclusions.Count == 0 && _committed.Messages.Count == 0;

    private Reads Current => _round ?? _committed;

    public void RecordConclusions(IEnumerable<ProjectedConclusion> conclusions)
    {
        ArgumentNullException.ThrowIfNull(conclusions);
        foreach (var conclusion in conclusions)
        {
            Current.Add(conclusion);
        }
    }

    public void RecordMessages(IEnumerable<MessageRecord> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        foreach (var message in messages)
        {
            Current.Add(message);
        }
    }

    /// <summary>Records a call that executed successfully; <paramref name="arguments"/> is copied.</summary>
    public void RecordToolCall(string toolName, JsonObject arguments)
    {
        ArgumentNullException.ThrowIfNull(toolName);
        ArgumentNullException.ThrowIfNull(arguments);
        Current.Calls.Add(new EvidenceToolCall(toolName, (JsonObject)arguments.DeepClone()));
    }

    /// <summary>Marks a non-empty peer card as sent. The evidence has no card field, so only <see cref="ReadNothing"/> changes.</summary>
    public void RecordPeerCard() => _peerCard = true;

    /// <exception cref="InvalidOperationException">A round is already open.</exception>
    public void BeginRound()
    {
        if (_round is not null)
        {
            throw new InvalidOperationException("A round is already open.");
        }

        _round = new Reads();
    }

    /// <summary>The round was sent to the model: its rows and calls become evidence.</summary>
    /// <exception cref="InvalidOperationException">No round is open.</exception>
    public void CommitRound()
    {
        var round = EndRound();
        round.Conclusions.ForEach(_committed.Add);
        round.Messages.ForEach(_committed.Add);
        _committed.Calls.AddRange(round.Calls);
    }

    /// <summary>The round was dropped before it was sent: its rows are dropped, its executed calls become evidence.</summary>
    /// <exception cref="InvalidOperationException">No round is open.</exception>
    public void DiscardRound() => _committed.Calls.AddRange(EndRound().Calls);

    /// <summary>The committed conclusions, with what the wire does not carry, such as whether each was shortened.</summary>
    internal IReadOnlyList<ProjectedConclusion> Conclusions => _committed.Conclusions;

    /// <summary>The committed evidence, as a new object the caller may change.</summary>
    public Evidence ToEvidence() => new(
        [.. _committed.Conclusions.Select(Observation)],
        [.. _committed.Messages.Select(m => new EvidenceMessageRef(m.PublicId, m.SessionName, m.PeerName, m.CreatedAt))],
        [.. _committed.Calls.Select(c => c with { ToolInput = (JsonObject)c.ToolInput.DeepClone() })],
        traceId);

    private static EvidenceObservation Observation(ProjectedConclusion conclusion)
    {
        var record = conclusion.Record;
        return new EvidenceObservation(record.PublicId, record.Content, record.ObserverName, record.ObservedName,
            record.SessionName, ConclusionLevelNames.Of(record.Level), conclusion.SourceIds, record.CreatedAt);
    }

    private Reads EndRound()
    {
        var round = _round ?? throw new InvalidOperationException("No round is open.");
        _round = null;
        return round;
    }

    private sealed class Reads
    {
        private readonly HashSet<string> _conclusionIds = new(StringComparer.Ordinal);
        private readonly HashSet<string> _messageIds = new(StringComparer.Ordinal);

        public List<ProjectedConclusion> Conclusions { get; } = [];

        public List<MessageRecord> Messages { get; } = [];

        public List<EvidenceToolCall> Calls { get; } = [];

        public void Add(ProjectedConclusion conclusion)
        {
            if (_conclusionIds.Add(conclusion.Record.PublicId))
            {
                Conclusions.Add(conclusion);
            }
            else if (!conclusion.Shortened)
            {
                var index = Conclusions.FindIndex(c => c.Record.PublicId == conclusion.Record.PublicId);
                if (Conclusions[index].Shortened)
                {
                    Conclusions[index] = conclusion;
                }
            }
        }

        public void Add(MessageRecord message)
        {
            if (_messageIds.Add(message.PublicId))
            {
                Messages.Add(message);
            }
        }
    }
}
