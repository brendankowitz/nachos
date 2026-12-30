using Nachos.Abstractions.Domain;

namespace Nachos.DataLayer.InMemory.Storage;

/// <summary>The dream run that tombstoned a conclusion, by public id, with the replacement it named and the cause.</summary>
internal sealed record DreamDeletionMark(string RunId, string? ReplacedById, DreamDeleteCause? Cause);
