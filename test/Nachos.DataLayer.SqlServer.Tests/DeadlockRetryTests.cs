using System.Reflection;
using Microsoft.Data.SqlClient;
using Nachos.DataLayer.SqlServer.Schema;
using Nachos.DataLayer.SqlServer.Storage;
using Shouldly;

namespace Nachos.DataLayer.SqlServer.Tests;

/// <summary>
/// The producer retry policy of D26 and the application-lock result mapping, without a database: each delegate counts
/// its calls, and a deadlock is a constructed <see cref="SqlException"/> 1205.
/// </summary>
public sealed class DeadlockRetryTests
{
    private const string Resource = "nachos:dream:0123";

    [Fact]
    public async Task ExactlyThreeTotalAttemptsForRaw1205()
    {
        var calls = 0;

        var thrown = await Should.ThrowAsync<SqlException>(() => DeadlockRetry.RunAsync<int>(
            _ =>
            {
                calls++;
                throw SqlExceptions.Create(1205);
            },
            CancellationToken.None));

        thrown.Number.ShouldBe(1205);
        calls.ShouldBe(3);
    }

    [Fact]
    public async Task ExactlyThreeTotalAttemptsForContentionException()
    {
        var calls = 0;

        await Should.ThrowAsync<DreamEnqueueContentionException>(() => DeadlockRetry.RunAsync<int>(
            _ =>
            {
                calls++;
                DreamEnqueue.ThrowIfLockFailed(-1, Resource, CancellationToken.None);
                return Task.FromResult(0);
            },
            CancellationToken.None));

        calls.ShouldBe(3);
    }

    [Fact]
    public async Task SucceedsOnTheThirdAttemptWithoutAFourth()
    {
        var calls = 0;

        var result = await DeadlockRetry.RunAsync(
            _ => ++calls < 3 ? throw SqlExceptions.Create(1205) : Task.FromResult(42),
            CancellationToken.None);

        result.ShouldBe(42);
        calls.ShouldBe(3);
    }

    [Fact]
    public async Task RethrowsTheLastFailure()
    {
        var failures = new List<Exception>();

        var thrown = await Should.ThrowAsync<DreamEnqueueContentionException>(() => DeadlockRetry.RunAsync<int>(
            _ =>
            {
                var failure = new DreamEnqueueContentionException($"attempt {failures.Count + 1}");
                failures.Add(failure);
                throw failure;
            },
            CancellationToken.None));

        failures.Count.ShouldBe(3);
        thrown.ShouldBeSameAs(failures[2]);
    }

    [Fact]
    public async Task OtherExceptionsPassThroughWithOneAttempt()
    {
        var calls = 0;
        var failure = SqlExceptions.Create(1222);

        var thrown = await Should.ThrowAsync<SqlException>(() => DeadlockRetry.RunAsync<int>(
            _ =>
            {
                calls++;
                throw failure;
            },
            CancellationToken.None));

        thrown.ShouldBeSameAs(failure);
        calls.ShouldBe(1);
    }

    [Fact]
    public async Task CancellationIsNotRetried()
    {
        using var cancellation = new CancellationTokenSource();
        var calls = 0;

        await Should.ThrowAsync<OperationCanceledException>(() => DeadlockRetry.RunAsync<int>(
            ct =>
            {
                calls++;
                cancellation.Cancel();
                ct.ThrowIfCancellationRequested();
                return Task.FromResult(0);
            },
            cancellation.Token));

        calls.ShouldBe(1);
    }

    [Fact]
    public async Task CancellationBetweenAttemptsStopsTheRetry()
    {
        using var cancellation = new CancellationTokenSource();
        var calls = 0;

        await Should.ThrowAsync<OperationCanceledException>(() => DeadlockRetry.RunAsync<int>(
            _ =>
            {
                calls++;
                cancellation.Cancel();
                throw SqlExceptions.Create(1205);
            },
            cancellation.Token));

        calls.ShouldBe(1);
    }

    [Fact]
    public void ContentionExceptionFromLockResultMinus1AndMinus3()
    {
        Should.Throw<DreamEnqueueContentionException>(() => DreamEnqueue.ThrowIfLockFailed(-1, Resource, CancellationToken.None)).Message.ShouldContain(Resource);
        Should.Throw<DreamEnqueueContentionException>(() => DreamEnqueue.ThrowIfLockFailed(-3, Resource, CancellationToken.None)).Message.ShouldContain(Resource);
        var other = Should.Throw<Exception>(() => DreamEnqueue.ThrowIfLockFailed(-999, Resource, CancellationToken.None));
        other.ShouldBeOfType<InvalidOperationException>();
        Should.NotThrow(() => DreamEnqueue.ThrowIfLockFailed(0, Resource, CancellationToken.None));
        Should.NotThrow(() => DreamEnqueue.ThrowIfLockFailed(1, Resource, CancellationToken.None));
    }

    [Fact]
    public async Task LockResultMinus2WithALiveTokenFailsWithoutRetry()
    {
        using var live = new CancellationTokenSource();
        var calls = 0;

        var thrown = await Should.ThrowAsync<InvalidOperationException>(() => DeadlockRetry.RunAsync<int>(
            ct =>
            {
                calls++;
                DreamEnqueue.ThrowIfLockFailed(-2, Resource, ct);
                return Task.FromResult(0);
            },
            live.Token));

        thrown.Message.ShouldContain(Resource);
        thrown.Message.ShouldContain("-2");
        thrown.Message.ShouldContain("cancelled by the server");
        calls.ShouldBe(1);
    }

    [Fact]
    public void LockResultMinus2WithACancelledTokenIsTheCallersCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var thrown = Should.Throw<OperationCanceledException>(() => DreamEnqueue.ThrowIfLockFailed(-2, Resource, cancellation.Token));

        thrown.CancellationToken.ShouldBe(cancellation.Token);
    }

    [Fact]
    public void ContentionExceptionIsTransientAndARaw1205StaysUnwrapped()
    {
        // Never connects: classifying an exception reads only the exception.
        var options = new SqlServerOptions { ConnectionString = "Server=tcp:127.0.0.1,1;Database=nachos;Connect Timeout=2;Encrypt=false" };
        var store = SqlTestDatabase.CreateStore(options, new SchemaGate(new SchemaDeployer(options), options), TimeProvider.System);

        store.IsTransientFailure(new DreamEnqueueContentionException("timeout")).ShouldBeTrue();
        store.IsTransientFailure(SqlExceptions.Create(1205)).ShouldBeTrue();
        store.IsTransientFailure(new InvalidOperationException("other")).ShouldBeFalse();
    }

    [Theory]
    [InlineData(1205, true)]
    [InlineData(1222, true)]
    [InlineData(1204, true)]
    [InlineData(-2, true)]
    [InlineData(2627, false)]
    [InlineData(40613, false)]
    public void OnlyAFailureToGetLocksIsLockContention(int number, bool expected) =>
        SqlErrors.IsLockContention(SqlExceptions.Create(number)).ShouldBe(expected);

    /// <summary>
    /// Builds a <see cref="SqlException"/> carrying one error of the given number. SqlClient exposes no public constructor,
    /// so its internal factory is called by reflection; the parameters are matched by name, not position.
    /// </summary>
    private static class SqlExceptions
    {
        private const BindingFlags Internal = BindingFlags.NonPublic | BindingFlags.Instance;

        public static SqlException Create(int number)
        {
            var errorConstructor = typeof(SqlError).GetConstructors(Internal).MaxBy(c => c.GetParameters().Length)
                ?? throw new InvalidOperationException("SqlError has no internal constructor.");
            var error = (SqlError)errorConstructor.Invoke(
                [.. errorConstructor.GetParameters().Select(p => Argument(p, number))]);

            var errors = (SqlErrorCollection)Activator.CreateInstance(typeof(SqlErrorCollection), nonPublic: true)!;
            typeof(SqlErrorCollection).GetMethod("Add", Internal)!.Invoke(errors, [error]);

            var create = typeof(SqlException).GetMethod(
                    "CreateException",
                    BindingFlags.NonPublic | BindingFlags.Static,
                    [typeof(SqlErrorCollection), typeof(string)])
                ?? throw new InvalidOperationException("SqlException.CreateException(SqlErrorCollection, string) is missing.");
            return (SqlException)create.Invoke(null, [errors, "16.0.0"])!;
        }

        private static object? Argument(ParameterInfo parameter, int number) => parameter.Name switch
        {
            "infoNumber" => number,
            "errorClass" => (byte)13,
            "errorMessage" => $"Simulated SQL error {number}.",
            _ when parameter.ParameterType == typeof(string) => string.Empty,
            _ when parameter.ParameterType == typeof(int) => 0,
            _ when parameter.ParameterType == typeof(uint) => 0u,
            _ when parameter.ParameterType == typeof(byte) => (byte)0,
            _ => null,
        };
    }
}
