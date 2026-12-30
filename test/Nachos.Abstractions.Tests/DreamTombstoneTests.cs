using Nachos.Abstractions.Domain;
using Shouldly;
using Xunit;

namespace Nachos.Abstractions.Tests;

public sealed class DreamTombstoneTests
{
    [Fact]
    public void TheReasonIsOptional() => new DreamTombstone("a", "b", "text").Reason.ShouldBeNull();

    /// <summary>Only the support cascade deletes a conclusion as unsupported.</summary>
    [Theory]
    [InlineData(DreamDeleteCause.Unsupported)]
    [InlineData((DreamDeleteCause)3)]
    public void AReasonADreamDoesNotGiveIsRefused(DreamDeleteCause cause) =>
        Should.Throw<ArgumentOutOfRangeException>(() => new DreamTombstone("a", "b", "text") { Reason = cause });
}
