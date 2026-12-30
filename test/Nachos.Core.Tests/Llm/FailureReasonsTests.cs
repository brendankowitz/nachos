using System.Reflection;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Work;
using Nachos.Core.Deriver;
using Nachos.Core.Llm;
using Shouldly;

namespace Nachos.Core.Tests.Llm;

public sealed class FailureReasonsTests
{
    public static TheoryData<string> Codes() =>
        [.. typeof(FailureReasons).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field.IsLiteral).Select(field => (string)field.GetRawConstantValue()!)];

    [Theory]
    [MemberData(nameof(Codes))]
    public void ACode_IsReadBack_AlsoFromInside(string code)
    {
        var failure = FailureReasons.With(new InvalidOperationException("private"), code);

        FailureReasons.Of(failure).ShouldBe(code);
        FailureReasons.Of(new InvalidOperationException("outer", failure)).ShouldBe(code);
    }

    [Fact]
    public void EveryDistinctCodeOfAnAggregate_IsNamedOnce()
    {
        Exception Failed(string code) => FailureReasons.With(new InvalidOperationException("private"), code);

        FailureReasons.Of(new AggregateException(
                Failed(FailureReasons.ContentFiltered), Failed(FailureReasons.InvalidJson), Failed(FailureReasons.ContentFiltered)))
            .ShouldBe($"{FailureReasons.ContentFiltered}, {FailureReasons.InvalidJson}");
    }

    [Fact]
    public void AnythingElseUnderTheKey_IsNoReason()
    {
        foreach (var value in new object?[] { "private", FailureReasons.InvalidJson + " private", FailureReasons.InvalidJson.ToUpperInvariant(), 7, new[] { FailureReasons.InvalidJson }, null })
        {
            var failure = new InvalidOperationException("private");
            failure.Data["nachos.failure_reason"] = value;

            FailureReasons.Of(failure).ShouldBe("none");
        }

        FailureReasons.Of(new InvalidOperationException("private")).ShouldBe("none");
    }

    [Theory]
    [InlineData("no message")]
    [InlineData("payload")]
    [InlineData("repeated")]
    public void AMalformedWorkItem_FailsWithItsReason(string problem)
    {
        WorkItemRecord Item(long id) => new(
            id, "W", WorkTaskType.Representation, "unit", problem == "payload" ? [] : RepresentationPayload.Create(["alice"]), 1, 1, "S",
            problem == "no message" ? null : "m1", DateTimeOffset.UnixEpoch);

        var failure = Should.Throw<InvalidOperationException>(() => WorkBatch.From(new WorkLease("unit", "worker", 1, [Item(1), Item(2)])));

        FailureReasons.Of(failure).ShouldBe(FailureReasons.MalformedWorkItem);
    }
}
