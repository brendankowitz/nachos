namespace Nachos.Evals.Tests;

/// <summary>
/// Tests that change the process environment or the console, which every test in the process shares, so they run alone.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessEnvironment
{
    public const string Name = "Process environment";
}
