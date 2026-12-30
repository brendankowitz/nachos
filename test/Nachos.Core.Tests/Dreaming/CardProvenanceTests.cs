using Nachos.Abstractions.Domain;
using Shouldly;

namespace Nachos.Core.Tests.Dreaming;

public sealed class CardProvenanceTests
{
    [Fact]
    public void KeysThatMatchNoEntryAreIgnoredAndDroppedAtTheNextWrite()
    {
        var stale = new Dictionary<string, IReadOnlyList<string>> { ["A"] = ["gone"] };

        CardProvenance.Lost(["B"], stale, _ => false).ShouldBeEmpty();
        // The entry comes back later: the key that matched nothing gives it no sources.
        CardProvenance.Retain(["B"], stale, ["A", "B"]).ShouldBeEmpty();
    }

    [Fact]
    public void OneDeadSourceOfSeveralLosesTheEvidence()
    {
        var sources = new Dictionary<string, IReadOnlyList<string>> { ["A"] = ["live", "gone"], ["B"] = ["live"] };

        CardProvenance.Lost(["A", "B", "C"], sources, id => id == "live").ShouldBe(["A"]);
    }

    /// <summary>One instance is shared by every card without sources, so it cannot be written to through any cast.</summary>
    [Fact]
    public void NoneCannotBeWrittenTo()
    {
        var none = (IDictionary<string, IReadOnlyList<string>>)CardProvenance.None;

        Should.Throw<NotSupportedException>(() => none.Add("entry", ["id"]));
        CardProvenance.None.ShouldBeEmpty();
    }
}
