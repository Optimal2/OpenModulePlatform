using Microsoft.Data.SqlClient;

namespace OpenModulePlatform.HostAgent.Runtime.Services;

internal static class ModuleDefinitionSqlDeadlockRetry
{
    private const int DeadlockErrorNumber = 1205;
    private const int MaxRetries = 3;

    internal static async Task ExecuteAsync(
        Func<CancellationToken, Task> executeAsync,
        Action<int, TimeSpan> onRetry,
        CancellationToken cancellationToken,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        delayAsync ??= Task.Delay;

        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await executeAsync(cancellationToken);
                return;
            }
            catch (SqlException ex) when (attempt <= MaxRetries
                && ex.Errors.Cast<SqlError>().Any(static error => error.Number == DeadlockErrorNumber))
            {
                var delay = TimeSpan.FromSeconds(attempt * 2);
                onRetry(attempt + 1, delay);
                await delayAsync(delay, cancellationToken);
            }
        }
    }
}
