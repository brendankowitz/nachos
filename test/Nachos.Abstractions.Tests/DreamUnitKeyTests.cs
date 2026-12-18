using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Work;
using Shouldly;
using Xunit;

namespace Nachos.Abstractions.Tests;

public sealed class DreamUnitKeyTests
{
    [Fact]
    public void KeyFollowsSpecFormat()
    {
        WorkUnitKeys.Dream(DreamType.Omni, "ws_1", "alice", "bob").ShouldBe("dream:omni:ws_1:alice:bob");
        WorkUnitKeys.Dream(DreamType.CardRefresh, "ws_1", "alice", "alice").ShouldBe("dream:card_refresh:ws_1:alice:alice");
    }

    [Fact]
    public void LongComponentsAreHashedAndKeyStaysUnder450Chars()
    {
        var name = new string('a', 512);

        var key = WorkUnitKeys.Dream(DreamType.CardRefresh, name, name, name);

        key.Length.ShouldBeLessThanOrEqualTo(WorkUnitKeys.MaxLength);
        key.Split(':').Skip(2).ShouldAllBe(component => component.StartsWith('~') && component.Length == 33);
        WorkUnitKeys.Dream(DreamType.CardRefresh, name, name, name + "b").ShouldNotBe(key);
        var longest = new string('z', WorkUnitKeys.MaxComponentLength);
        WorkUnitKeys.Dream(DreamType.CardRefresh, longest, longest, longest).Length.ShouldBeLessThanOrEqualTo(WorkUnitKeys.MaxLength);
    }
}
