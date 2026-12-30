using Nachos.Abstractions.Domain;
using Nachos.DataLayer.SqlServer.Storage;
using Shouldly;

namespace Nachos.DataLayer.SqlServer.Tests;

/// <summary>The stored form of a dream run's card snapshots. Needs no database.</summary>
public sealed class DreamCardJsonTests
{
    [Fact]
    public void ASnapshotRoundTripsWithItsEntryTextAsTheKey()
    {
        const string Entry = "IDENTITY: \"Zoë\" CamelCase";
        var snapshot = new DreamCardSnapshot([Entry, "B"], new Dictionary<string, IReadOnlyList<string>> { [Entry] = ["s1", "s2"] });
        var updatedAt = DateTimeOffset.UnixEpoch.AddTicks(1);

        var stored = DreamCardJson.Write(snapshot).ShouldNotBeNull();
        var history = DreamCardJson.Read(null, stored, updatedAt);

        stored.ShouldStartWith("""{"entries":[""");
        stored.ShouldContain("\"entry_sources\":{");
        (history.Before, history.AfterUpdatedAt).ShouldBe((null, updatedAt));
        history.After.ShouldNotBeNull().Entries.ShouldBe([Entry, "B"]);
        history.After.EntrySources.ShouldHaveSingleItem().Key.ShouldBe(Entry);
        history.After.EntrySources[Entry].ShouldBe(["s1", "s2"]);
        DreamCardJson.Write(null).ShouldBeNull();
    }
}
