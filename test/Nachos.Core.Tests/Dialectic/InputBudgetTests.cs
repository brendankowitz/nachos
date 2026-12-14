using Nachos.Core.Dialectic;
using Shouldly;

namespace Nachos.Core.Tests.Dialectic;

public sealed class InputBudgetTests
{
    [Fact]
    public void TryCharge_RefusesWhatDoesNotFit_LeavesRemaining()
    {
        var budget = new InputBudget(10);

        budget.Remaining.ShouldBe(10);
        budget.TryCharge(4).ShouldBeTrue();
        budget.Remaining.ShouldBe(6);
        budget.TryCharge(7).ShouldBeFalse();
        budget.Remaining.ShouldBe(6);
        budget.TryCharge(6).ShouldBeTrue();
        budget.Remaining.ShouldBe(0);
        budget.TryCharge(0).ShouldBeTrue();
        budget.TryCharge(1).ShouldBeFalse();
        budget.Remaining.ShouldBe(0);
    }

    [Fact]
    public void Refund_RestoresRemaining()
    {
        var budget = new InputBudget(10);
        budget.TryCharge(7).ShouldBeTrue();

        budget.Refund(3);
        budget.Remaining.ShouldBe(6);
        budget.Refund(4);
        budget.Remaining.ShouldBe(10);
        Should.Throw<InvalidOperationException>(() => budget.Refund(1), "more than was charged is a bug");
        budget.Remaining.ShouldBe(10);
    }

    [Fact]
    public void ToolResultCut_FalseUntilSet()
    {
        var budget = new InputBudget(10);
        budget.TryCharge(10).ShouldBeTrue();
        budget.TryCharge(1).ShouldBeFalse();

        budget.ToolResultCut.ShouldBeFalse("a refused charge alone is not a cut tool result");

        budget.ToolResultCut = true;
        budget.ToolResultCut.ShouldBeTrue();
    }

    [Fact]
    public void NegativeAmounts_Throw()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => new InputBudget(-1));
        var budget = new InputBudget(10);
        Should.Throw<ArgumentOutOfRangeException>(() => budget.TryCharge(-1));
        Should.Throw<ArgumentOutOfRangeException>(() => budget.Refund(-1));
    }
}
