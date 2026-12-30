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

    private static void Throw() => throw new TalkativeException();

    private sealed class TalkativeException : Exception
    {
        public override string StackTrace => "private text in place of a trace";
    }
}
