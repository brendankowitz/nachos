using System.Data.Common;
using System.Net;
using Nachos.Core.Llm;
using Shouldly;

namespace Nachos.Core.Tests.Llm;

public sealed class FailureTypesTests
{
    [Fact]
    public void Frames_ComeFromTheRuntimesTrace_NotFromAnOverriddenStackTrace()
    {
        var failure = Record.Exception(Throw).ShouldNotBeNull();

        var frames = FailureTypes.FramesOf(failure);

        frames.ShouldContain(nameof(Throw));
        frames.ShouldNotContain("private");
    }

    [Fact]
    public void ADescription_HoldsTypesStatusAndDatabaseErrorNumber_AndNoMessage()
    {
        var model = FailureTypes.Describe(new InvalidOperationException("private", new HttpRequestException("private", null, HttpStatusCode.BadGateway)));
        var database = FailureTypes.Describe(new InvalidOperationException("private", new NumberedDbException(1205)));

        model.ShouldStartWith("System.InvalidOperationException <- System.Net.Http.HttpRequestException; provider status: 502; SQL error: none; reason: none.");
        database.ShouldStartWith($"System.InvalidOperationException <- {typeof(NumberedDbException).FullName}; provider status: none; SQL error: 1205; reason: none.");
        (model + database).ShouldNotContain("private");
    }

    /// <summary>Has its number where SqlException has it.</summary>
    private sealed class NumberedDbException(int number) : DbException("private")
    {
        public int Number { get; } = number;
    }

    private static void Throw() => throw new TalkativeException();

    private sealed class TalkativeException : Exception
    {
        public override string StackTrace => "private text in place of a trace";
    }
}
