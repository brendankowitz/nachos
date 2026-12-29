using Microsoft.Extensions.Logging;
using Nachos.Abstractions.Domain;
using Nachos.Core.Dreaming;
using Nachos.Core.Tests.Worker;
using Shouldly;
using Xunit;

namespace Nachos.Core.Tests.Dreaming;

public sealed class DreamCommitLogTests
{
    [Theory]
    [InlineData(true, false, "the card was cleared")]
    [InlineData(false, true, "Check that it does not repeat a deleted fact")]
    public void ADeletionRefreshThatGaveUpIsAnErrorNamingThePairOnly(bool cleared, bool kept, string said)
    {
        var logs = new RecordingLogs();
        var card = new PeerCardRecord("w", "bob", "alice", ["IDENTITY: secret"], DateTimeOffset.UnixEpoch, PeerCardAuthor.Api);
        var request = new DreamRequest("w", DreamType.CardRefresh, "bob", "alice", Rebuild: false, SessionName: null, DreamTrigger.Deletion);

        DreamCommitLog.Write(
            new RecordingLogger<DreamCommitLogTests>(logs),
            request,
            new DreamCommitResult(false, 0, 0, 0, Discarded: false, card, DreamOutcome.PartiallySucceeded)
            {
                CardCleared = cleared,
                CardKept = kept,
            });

        var error = logs.At(LogLevel.Error).ShouldHaveSingleItem();
        error.ShouldContain(said);
        error.ShouldContain("(bob, alice)");
        logs.Entries.ShouldNotContain(e => e.Message.Contains("secret", StringComparison.Ordinal));
    }

    [Fact]
    public void ADiscardedCommitIsNotLoggedAsCommitted()
    {
        var logs = new RecordingLogs();
        var request = new DreamRequest("w", DreamType.Omni, "bob", "alice", Rebuild: false, SessionName: null, DreamTrigger.Manual);

        DreamCommitLog.Write(
            new RecordingLogger<DreamCommitLogTests>(logs),
            request,
            new DreamCommitResult(false, 0, 0, 0, Discarded: true, Card: null, DreamOutcome.Deleted));

        var logged = logs.At(LogLevel.Information).ShouldHaveSingleItem();
        logged.ShouldContain("discarded");
        logged.ShouldNotContain("committed");
    }
}
