using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using Nachos.Abstractions.Filtering;

namespace Nachos.Core.Memory;

/// <summary>The conclusions one peer holds about another: the collection a representation and the dialectic tools read.</summary>
[SuppressMessage("Naming", "CA1711", Justification = "A collection is the spec's name for an observer→observed set of conclusions.")]
public static class ConclusionCollection
{
    /// <summary>Matches the conclusions <paramref name="observerName"/> holds about <paramref name="observedName"/>, and <paramref name="filter"/> when it is set.</summary>
    public static FilterNode.And Filter(string observerName, string observedName, FilterNode? filter = null)
    {
        FilterNode observer = new FilterNode.Field(FilterColumns.ObserverId, FilterOp.Eq, JsonValue.Create(observerName));
        FilterNode observed = new FilterNode.Field(FilterColumns.ObservedId, FilterOp.Eq, JsonValue.Create(observedName));
        return new FilterNode.And(filter is null ? [observer, observed] : [observer, observed, filter]);
    }
}
