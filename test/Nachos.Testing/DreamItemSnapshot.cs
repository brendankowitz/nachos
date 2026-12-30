using System.Text.Json.Nodes;
using Nachos.Abstractions.Domain;

namespace Nachos.Testing;

/// <summary>Where a dream item stands, as the provider stores it.</summary>
public enum DreamItemState
{
    /// <summary>Pending, leased or waiting for a retry.</summary>
    Open,

    Succeeded,

    DeadLettered,
}

/// <summary>
/// A test-side reading of one stored dream item (D23): its persisted payload and its row columns. Providers produce it
/// through <see cref="DreamStoreContractTests.ReadDreamItemsAsync"/>; production code never reads dream items this way.
/// </summary>
/// <param name="SessionName">The item's relational session, which must agree with the payload's <c>session_id</c>.</param>
public sealed record DreamItemSnapshot(
    string WorkUnitKey,
    DreamTrigger Trigger,
    bool Rebuild,
    bool Started,
    DreamItemState State,
    string? Error,
    DateTimeOffset AvailableAt,
    string? SessionName,
    IReadOnlyList<DreamPhase> PhasesDone,
    IReadOnlyList<DreamPartialReason> PartialReasons)
{
    /// <summary>Reads the stored payload of a dream item together with its row columns.</summary>
    /// <exception cref="FormatException">The payload is not a dream payload, or its scope disagrees with the row.</exception>
    public static DreamItemSnapshot Parse(
        string workUnitKey, JsonObject payload, DreamItemState state, string? error, DateTimeOffset availableAt, string? sessionName)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var payloadSession = (string?)payload["session_id"];
        if (!string.Equals(payloadSession, sessionName, StringComparison.Ordinal))
        {
            throw new FormatException(
                $"Dream item '{workUnitKey}' has payload session '{payloadSession}' but row session '{sessionName}'.");
        }

        return new DreamItemSnapshot(
            workUnitKey,
            (string?)payload["trigger"] switch
            {
                "manual" => DreamTrigger.Manual,
                "idle" => DreamTrigger.Idle,
                "deletion" => DreamTrigger.Deletion,
                var other => throw new FormatException($"Dream item '{workUnitKey}' has trigger '{other}'."),
            },
            (bool?)payload["rebuild"] ?? throw new FormatException($"Dream item '{workUnitKey}' has no 'rebuild'."),
            payload["started_at"] is not null,
            state,
            error,
            availableAt,
            sessionName,
            [.. Strings(payload["phase_done"]).Select(name => name switch
            {
                "deduction" => DreamPhase.Deduction,
                "induction" => DreamPhase.Induction,
                _ => throw new FormatException($"Dream item '{workUnitKey}' has phase '{name}'."),
            })],
            [.. Strings(payload["partial_reasons"]).Select(DreamOutcomes.ParseReason)]);
    }

    /// <summary>Value equality, including the order of <see cref="PhasesDone"/> and <see cref="PartialReasons"/>.</summary>
    public bool Equals(DreamItemSnapshot? other) =>
        other is not null
        && WorkUnitKey == other.WorkUnitKey
        && Trigger == other.Trigger
        && Rebuild == other.Rebuild
        && Started == other.Started
        && State == other.State
        && Error == other.Error
        && AvailableAt == other.AvailableAt
        && SessionName == other.SessionName
        && PhasesDone.SequenceEqual(other.PhasesDone)
        && PartialReasons.SequenceEqual(other.PartialReasons);

    public override int GetHashCode() => HashCode.Combine(WorkUnitKey, Trigger, Started, State, Error, AvailableAt, SessionName);

    public override string ToString() =>
        $"{WorkUnitKey} {Trigger} rebuild={Rebuild} started={Started} {State} error={Error ?? "null"} available={AvailableAt:O} " +
        $"session={SessionName ?? "null"} phases=[{string.Join(',', PhasesDone)}] reasons=[{string.Join(',', PartialReasons)}]";

    private static IEnumerable<string> Strings(JsonNode? node) =>
        node is JsonArray array ? array.Select(element => (string?)element ?? throw new FormatException("A null array element.")) : [];
}
