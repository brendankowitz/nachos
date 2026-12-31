using Nachos.Abstractions.Domain;
using Shouldly;
using Xunit;

namespace Nachos.Abstractions.Tests;

public sealed class DreamOutcomesTests
{
    [Theory]
    [InlineData("cancelled_new_activity", DreamOutcome.Cancelled)]
    [InlineData("cancelled_not_due", DreamOutcome.Cancelled)]
    [InlineData("cancelled_disabled", DreamOutcome.Cancelled)]
    [InlineData("cancelled_scope", DreamOutcome.Cancelled)]
    [InlineData("resource_deleted", DreamOutcome.Deleted)]
    [InlineData("superseded_by_workspace_deletion", DreamOutcome.Deleted)]
    [InlineData("partially_succeeded:card_conflict", DreamOutcome.PartiallySucceeded)]
    [InlineData("partially_succeeded:deduction_failed,tool_round_cap", DreamOutcome.PartiallySucceeded)]
    public void ClassifiesEveryCanonicalError(string error, DreamOutcome expected)
    {
        DreamOutcomes.Classify(JobStatus.Completed, error).ShouldBe(expected);
    }

    [Fact]
    public void CanonicalConstantsClassifyAsTheirOutcome()
    {
        DreamOutcomes.Classify(JobStatus.Completed, DreamOutcomes.CancelledNewActivity).ShouldBe(DreamOutcome.Cancelled);
        DreamOutcomes.Classify(JobStatus.Completed, DreamOutcomes.CancelledNotDue).ShouldBe(DreamOutcome.Cancelled);
        DreamOutcomes.Classify(JobStatus.Completed, DreamOutcomes.CancelledDisabled).ShouldBe(DreamOutcome.Cancelled);
        DreamOutcomes.Classify(JobStatus.Completed, DreamOutcomes.ResourceDeleted).ShouldBe(DreamOutcome.Deleted);
    }

    [Fact]
    public void PartialErrorIsSortedAndStable()
    {
        var error = DreamOutcomes.PartialError(
            [DreamPartialReason.ToolRoundCap, DreamPartialReason.CardConflict, DreamPartialReason.InvalidReference]);

        error.ShouldBe("partially_succeeded:card_conflict,invalid_reference,tool_round_cap");
        DreamOutcomes.PartialError(
                [DreamPartialReason.InvalidReference, DreamPartialReason.ToolRoundCap, DreamPartialReason.CardConflict])
            .ShouldBe(error);
        DreamOutcomes.PartialError([DreamPartialReason.DeductionFailed, DreamPartialReason.InductionFailed])
            .ShouldBe("partially_succeeded:deduction_failed,induction_failed");
        DreamOutcomes.PartialError([]).ShouldBeNull();
    }

    [Fact]
    public void PartialErrorIsDistinct()
    {
        DreamOutcomes.PartialError([DreamPartialReason.CardConflict, DreamPartialReason.CardConflict])
            .ShouldBe("partially_succeeded:card_conflict");
    }

    [Theory]
    [InlineData("boom")]
    [InlineData("partially_succeeded")]
    [InlineData("cancelled_something_else")]
    public void UnrecognizedSucceededTextIsUnknown(string error)
    {
        DreamOutcomes.Classify(JobStatus.Completed, error).ShouldBe(DreamOutcome.Unknown);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("provider exploded")]
    [InlineData("partially_succeeded:card_conflict")]
    public void DeadLetteredIsFailed(string? error)
    {
        DreamOutcomes.Classify(JobStatus.DeadLettered, error).ShouldBe(DreamOutcome.Failed);
    }

    [Fact]
    public void NullErrorOnSucceededIsSucceeded()
    {
        DreamOutcomes.Classify(JobStatus.Completed, null).ShouldBe(DreamOutcome.Succeeded);
    }

    [Theory]
    [InlineData(JobStatus.Pending)]
    [InlineData(JobStatus.InProgress)]
    public void OpenStatusesHaveNoOutcome(JobStatus status)
    {
        Should.Throw<ArgumentOutOfRangeException>(() => DreamOutcomes.Classify(status, null));
    }
}
