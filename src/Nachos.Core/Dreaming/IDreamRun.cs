using Nachos.Abstractions;
using Nachos.Abstractions.Domain;

namespace Nachos.Core.Dreaming;

/// <summary>
/// One kind of dream (<see cref="DreamType"/>), run by <see cref="DreamHandler"/> once the store has begun the item. Registered
/// as a keyed scoped service, keyed by its <see cref="DreamType"/>.
/// </summary>
public interface IDreamRun
{
    /// <summary>
    /// Runs the dream through its own fenced commits (<see cref="Abstractions.Stores.IDreamStore.CommitAsync"/>), the last
    /// of which completes the item.
    /// </summary>
    /// <returns>
    /// The <see cref="DreamCommitResult.Terminal"/> of that last commit (D43): what the store persisted, never a guess.
    /// </returns>
    /// <exception cref="LeaseLostException">The lease was lost; the new owner finishes the dream.</exception>
    Task<DreamOutcome> RunAsync(DreamRunContext context, CancellationToken ct);
}
