namespace Nachos.Core.Dreaming;

/// <summary>Nudges the dream scheduler after new memory is committed, so it need not wait for its next scan (D7).</summary>
public interface IDreamTrigger
{
    /// <summary>
    /// Asks for a scan sooner than the next scheduled one. Never blocks and never throws; any number of pokes made while a scan
    /// runs cause exactly one more scan.
    /// </summary>
    void Poke();
}
