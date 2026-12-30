namespace Nachos.Abstractions.Domain;

/// <summary>The kind of a dream (spec §10.4). The values are stable; the wire names are <c>omni</c> and <c>card_refresh</c>.</summary>
public enum DreamType
{
    /// <summary>Deduction, then induction, then a card update.</summary>
    Omni = 0,

    /// <summary>Only a peer-card update.</summary>
    CardRefresh = 1,
}
