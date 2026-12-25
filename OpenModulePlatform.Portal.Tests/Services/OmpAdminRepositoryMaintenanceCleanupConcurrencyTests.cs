using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;
using OpenModulePlatform.Portal.Models;
using OpenModulePlatform.Portal.Services;

namespace OpenModulePlatform.Portal.Tests.Services;

/// <summary>
/// Separate database, because the test turns on row versioning for the whole database.
/// </summary>
public sealed class MaintenanceCleanupConcurrencyTestFixture : MaintenanceFindingRecoveryTestFixture
{
    public MaintenanceCleanupConcurrencyTestFixture()
        : base("MaintenanceCleanupConcurrency")
    {
    }
}

/// <summary>
/// Two overlapping requests for the same finding must create one cleanup job. With
/// READ_COMMITTED_SNAPSHOT a statement that waits for a row lock still reads other tables as
/// they were when the statement started, so the job of the first request can be invisible to
/// the statement that waited for it.
/// </summary>
public sealed class OmpAdminRepositoryMaintenanceCleanupConcurrencyTests
    : IClassFixture<MaintenanceCleanupConcurrencyTestFixture>
{
    private static readonly TimeSpan BlockedWaitTimeout = TimeSpan.FromSeconds(20);

    private readonly MaintenanceCleanupConcurrencyTestFixture _fixture;

    public OmpAdminRepositoryMaintenanceCleanupConcurrencyTests(MaintenanceCleanupConcurrencyTestFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task A_request_that_waited_for_another_request_does_not_queue_a_second_job()
    {
        await _fixture.ExecuteAsync("ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE;");
        var findingId = await _fixture.InsertFindingAsync("overlapping", status: 0, jobId: null, resultMessage: null);

        await using var first = new SqlConnection(_fixture.ConnectionString);
        await first.OpenAsync();
        await using var firstTransaction = (SqlTransaction)await first.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        long firstJobId;
        await using (var queueFirst = new SqlCommand(
            @"
DECLARE @jobId bigint;
INSERT INTO omp.HostAgentJobs(HostId, JobType, PayloadJson, Status)
VALUES(NULL, N'MaintenanceCleanup', N'{}', 0);
SET @jobId = CAST(SCOPE_IDENTITY() AS bigint);
UPDATE omp.MaintenanceFindings
SET Status = 2,
    CleanupHostAgentJobId = @jobId
WHERE MaintenanceFindingId = @findingId;
SELECT @jobId;",
            first,
            firstTransaction))
        {
            queueFirst.Parameters.AddWithValue("@findingId", findingId);
            firstJobId = Convert.ToInt64(await queueFirst.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
        }

        var second = Task.Run(() => _fixture.CreatePortalRepository()
            .QueueMaintenanceCleanupAsync([findingId], "tester", CancellationToken.None));
        await WaitUntilBlockedAsync(second);
        await firstTransaction.CommitAsync();

        MaintenanceCleanupQueueResult result = await second;

        Assert.Equal(0, result.QueuedJobCount);
        Assert.Equal(0, result.QueuedFindingCount);
        Assert.Equal(firstJobId, await _fixture.GetCleanupJobIdAsync(findingId));
        Assert.Equal(1, await _fixture.ScalarAsync<int>("SELECT COUNT(1) FROM omp.HostAgentJobs;"));
    }

    private async Task WaitUntilBlockedAsync(Task request)
    {
        await using var monitor = new SqlConnection(_fixture.ConnectionString);
        await monitor.OpenAsync();
        await using var cmd = new SqlCommand(
            "SELECT COUNT(1) FROM sys.dm_exec_requests WHERE database_id = DB_ID() AND blocking_session_id <> 0;",
            monitor);

        var deadline = DateTime.UtcNow + BlockedWaitTimeout;
        while (DateTime.UtcNow < deadline)
        {
            if (request.IsCompleted)
            {
                // Surfaces the request's exception, if any, with its own message.
                await request;
                Assert.Fail("The second request finished while the first one still held the finding.");
            }

            if (Convert.ToInt32(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture) > 0)
            {
                return;
            }

            await Task.Delay(25);
        }

        Assert.Fail($"The second request was not blocked by the first one within {BlockedWaitTimeout}.");
    }
}
