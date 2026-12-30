namespace Nachos.Abstractions.Domain;

/// <summary>
/// What a dream run records of the card: before its first change and after its latest. The rules both providers apply.
/// </summary>
/// <remarks>
/// <see cref="AfterUpdatedAt"/> null means the run has not changed the card. Set with <see cref="After"/> null, the run
/// changed the card but keeps no snapshot, and never will again. Set with only <see cref="Before"/> null, there was no card
/// before the run.
/// </remarks>
public sealed record DreamCardHistory(DreamCardSnapshot? Before, DreamCardSnapshot? After, DateTimeOffset? AfterUpdatedAt)
{
    /// <summary>A run that has not changed the card.</summary>
    public static DreamCardHistory Unchanged { get; } = new(null, null, null);

    /// <summary>
    /// The history after one commit of the run changed the card from <paramref name="before"/> (null: no card) to
    /// <paramref name="after"/>.
    /// </summary>
    /// <param name="before">The card as the commit found it.</param>
    /// <param name="after">The card as the commit leaves it.</param>
    /// <param name="keepsNoText">
    /// Whether the run may keep no copy at all: it takes a deletion's evidence out of the card, or no history is kept.
    /// </param>
    /// <param name="stands">
    /// Whether a source of <paramref name="before"/> or of <see cref="Before"/> still stands: it is live, or this run itself
    /// deleted it and it is still restorable.
    /// </param>
    /// <remarks>
    /// Text a user deleted must not survive in a snapshot, so none is kept when <paramref name="keepsNoText"/> says so, when an entry of
    /// either earlier card has lost a source, or when someone else wrote the card between two of the run's changes: that writer may have
    /// removed an entry the first snapshot holds.
    /// </remarks>
    public DreamCardHistory Record(PeerCardRecord? before, PeerCardRecord after, bool keepsNoText, Func<string, bool> stands)
    {
        ArgumentNullException.ThrowIfNull(after);
        ArgumentNullException.ThrowIfNull(stands);
        var first = AfterUpdatedAt is null;
        var keeps = !keepsNoText
            && (first || (After is not null && before?.UpdatedAt == AfterUpdatedAt))
            && (before is null || CardProvenance.Lost(before.Entries, before.EntrySources, stands).Count == 0)
            && (Before is null || CardProvenance.Lost(Before.Entries, Before.EntrySources, stands).Count == 0);
        return keeps
            ? new DreamCardHistory(
                first ? before is null ? null : DreamCardSnapshot.Of(before) : Before, DreamCardSnapshot.Of(after), after.UpdatedAt)
            : new DreamCardHistory(null, null, after.UpdatedAt);
    }

    /// <summary>The history once its text may no longer be kept; that the run changed the card stays recorded.</summary>
    public DreamCardHistory WithoutText() => this with { Before = null, After = null };
}
