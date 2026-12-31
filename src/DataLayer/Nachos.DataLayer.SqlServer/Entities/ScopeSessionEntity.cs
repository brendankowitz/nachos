namespace Nachos.DataLayer.SqlServer.Entities;

/// <summary>The part of <c>dbo.ScopeSessions</c> that listing members reads; the scope store writes it in SQL.</summary>
internal sealed class ScopeSessionEntity
{
    public long ScopeId { get; set; }

    public long SessionId { get; set; }

    public DateTimeOffset AddedAt { get; set; }

    public DateTimeOffset? RemovedAt { get; set; }
}
