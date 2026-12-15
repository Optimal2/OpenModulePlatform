using System.Reflection;
using Microsoft.Data.SqlClient;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

public sealed class ModuleDefinitionSqlDeadlockRetryTests
{
    [Fact]
    public async Task ExecuteAsync_DeadlockThenSuccess_RetriesOnce()
    {
        var executions = 0;
        var retries = new List<(int Attempt, TimeSpan Delay)>();
        var deadlock = CreateSqlException(1205, "Deadlock victim");

        await ModuleDefinitionSqlDeadlockRetry.ExecuteAsync(
            _ => ++executions == 1 ? Task.FromException(deadlock) : Task.CompletedTask,
            (attempt, delay) => retries.Add((attempt, delay)),
            CancellationToken.None,
            SkipDelayAsync);

        Assert.Equal(2, executions);
        Assert.Equal((2, TimeSpan.FromSeconds(2)), Assert.Single(retries));
    }

    [Fact]
    public async Task ExecuteAsync_DeadlockOnEveryAttempt_ThrowsLastErrorUnchanged()
    {
        var executions = 0;
        var delays = new List<TimeSpan>();
        var deadlocks = Enumerable.Range(1, 4)
            .Select(attempt => CreateSqlException(1205, $"Deadlock on attempt {attempt}"))
            .ToArray();

        var error = await Assert.ThrowsAsync<SqlException>(() => ModuleDefinitionSqlDeadlockRetry.ExecuteAsync(
            _ => Task.FromException(deadlocks[executions++]),
            (_, _) => { },
            CancellationToken.None,
            (delay, _) =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            }));

        Assert.Equal(4, executions);
        Assert.Equal(new[] { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(6) }, delays);
        Assert.Same(deadlocks[3], error);
        Assert.Equal("Deadlock on attempt 4", error.Message);
    }

    [Fact]
    public async Task ExecuteAsync_OtherSqlError_DoesNotRetry()
    {
        var executions = 0;
        var sqlError = CreateSqlException(2627, "Duplicate key");

        var error = await Assert.ThrowsAsync<SqlException>(() => ModuleDefinitionSqlDeadlockRetry.ExecuteAsync(
            _ =>
            {
                executions++;
                return Task.FromException(sqlError);
            },
            (_, _) => throw new InvalidOperationException("Unexpected retry"),
            CancellationToken.None,
            SkipDelayAsync));

        Assert.Equal(1, executions);
        Assert.Same(sqlError, error);
    }

    [Fact]
    public async Task ExecuteAsync_CancellationDuringDelay_StopsBeforeNextAttempt()
    {
        using var cancellation = new CancellationTokenSource();
        var executions = 0;
        var deadlock = CreateSqlException(1205, "Deadlock victim");

        var execution = ModuleDefinitionSqlDeadlockRetry.ExecuteAsync(
            _ =>
            {
                executions++;
                return Task.FromException(deadlock);
            },
            (_, _) => { },
            cancellation.Token,
            (_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token));

        Assert.False(execution.IsCompleted);
        cancellation.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => execution.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(1, executions);
    }

    private static Task SkipDelayAsync(TimeSpan delay, CancellationToken cancellationToken) => Task.CompletedTask;

    private static SqlException CreateSqlException(int number, string message)
    {
        // SqlClient does not expose constructors for server errors. Create a real error without connecting to SQL Server.
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
        var errorConstructor = typeof(SqlError).GetConstructor(instance, null,
            [typeof(int), typeof(byte), typeof(byte), typeof(string), typeof(string), typeof(string), typeof(int), typeof(Exception)], null)!;
        var error = (SqlError)errorConstructor.Invoke([number, (byte)0, (byte)13, "", message, "", 1, null]);
        var errors = (SqlErrorCollection)Activator.CreateInstance(typeof(SqlErrorCollection), nonPublic: true)!;
        typeof(SqlErrorCollection).GetMethod("Add", instance)!.Invoke(errors, [error]);

        var factory = typeof(SqlException).GetMethod("CreateException", BindingFlags.Static | BindingFlags.NonPublic,
            null, [typeof(SqlErrorCollection), typeof(string)], null)!;
        return (SqlException)factory.Invoke(null, [errors, "16.0.0"])!;
    }
}
