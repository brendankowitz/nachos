namespace Nachos.Abstractions.Domain;

/// <summary>Why a dream run stopped before any model call.</summary>
public enum DreamCancelReason
{
    /// <summary>Dreaming or reasoning is disabled for it, or it may not write what it would; <c>cancelled_disabled</c>.</summary>
    Disabled,

    /// <summary>Its observer is a scope's, and no dream runs over a scope; <c>cancelled_scope</c>.</summary>
    ScopeCollection,
}
