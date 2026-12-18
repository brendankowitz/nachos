using Nachos.Abstractions.Domain;
using Shouldly;
using Xunit;

namespace Nachos.Abstractions.Tests;

public sealed class DreamRequestTests
{
    [Fact]
    public void OmniRejectsDeletionTrigger()
    {
        Should.Throw<ArgumentException>(() => Request(DreamType.Omni, DreamTrigger.Deletion));

        Request(DreamType.Omni, DreamTrigger.Manual).Trigger.ShouldBe(DreamTrigger.Manual);
        Request(DreamType.Omni, DreamTrigger.Idle).Trigger.ShouldBe(DreamTrigger.Idle);
    }

    [Fact]
    public void CardRefreshRejectsIdleTrigger()
    {
        Should.Throw<ArgumentException>(() => Request(DreamType.CardRefresh, DreamTrigger.Idle));

        Request(DreamType.CardRefresh, DreamTrigger.Manual).Trigger.ShouldBe(DreamTrigger.Manual);
        Request(DreamType.CardRefresh, DreamTrigger.Deletion).Trigger.ShouldBe(DreamTrigger.Deletion);
    }

    [Fact]
    public void RebuildOnOmniIsRejected()
    {
        Should.Throw<ArgumentException>(() => Request(DreamType.Omni, DreamTrigger.Manual, rebuild: true));

        Request(DreamType.CardRefresh, DreamTrigger.Manual, rebuild: true).Rebuild.ShouldBeTrue();
        Request(DreamType.CardRefresh, DreamTrigger.Deletion, rebuild: true).Rebuild.ShouldBeTrue();
    }

    [Fact]
    public void SessionRequiresManualTrigger()
    {
        Should.Throw<ArgumentException>(() => Request(DreamType.Omni, DreamTrigger.Idle, session: "s1"));
        Should.Throw<ArgumentException>(() => Request(DreamType.CardRefresh, DreamTrigger.Deletion, session: "s1"));

        Request(DreamType.Omni, DreamTrigger.Manual, session: "s1").SessionName.ShouldBe("s1");
        Request(DreamType.CardRefresh, DreamTrigger.Manual, session: "s1").SessionName.ShouldBe("s1");
    }

    private static DreamRequest Request(DreamType type, DreamTrigger trigger, bool rebuild = false, string? session = null) =>
        new("ws", type, "alice", "bob", rebuild, session, trigger);
}
