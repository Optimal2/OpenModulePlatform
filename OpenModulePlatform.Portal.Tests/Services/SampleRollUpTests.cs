using Microsoft.Data.SqlClient;

namespace OpenModulePlatform.Portal.Tests.Services;

public sealed class SampleRollUpTestFixture() : CoreSchemaTestDatabase("SampleRollUp");

/// <summary>
/// The telemetry procedures of the core setup script when runs overlap and when the
/// server's query counters restart.
/// </summary>
public sealed class SampleRollUpTests(SampleRollUpTestFixture fixture) : IClassFixture<SampleRollUpTestFixture>
{
    private const string RollUpPerformance = "EXEC omp.RollUpAndPrunePerformanceSamples @RetainHours = 24, @RetainDays = 400;";
    private const string PruneHostResources = "EXEC omp.PruneHostResourceSamples @RetainHours = 24, @RetainDays = 400;";

    [Theory]
    [InlineData(RollUpPerformance, "omp.PerformanceSamplesDaily")]
    [InlineData(PruneHostResources, "omp.HostResourceSamplesDaily")]
    public async Task OverlappingRunsAddTheHourlyRowsOnce(string rollUp, string dailyTable)
    {
        // Row versioning lets the second run read the hourly rows the first one is deleting.
        await fixture.ExecuteAsync("ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE;");
        await fixture.ExecuteAsync(
            """
            DECLARE @instanceId uniqueidentifier = NEWID(), @hostId uniqueidentifier = NEWID();
            DECLARE @bucket datetime2(3) = DATEADD(day, -10, SYSUTCDATETIME());
            DECLARE @key nvarchar(100) = CONVERT(nvarchar(36), @hostId);
            DELETE FROM omp.HostResourceSamples;
            DELETE FROM omp.HostResourceSamplesDaily;
            DELETE FROM omp.PerformanceSamples;
            DELETE FROM omp.PerformanceSamplesDaily;
            INSERT INTO omp.Instances (InstanceId, InstanceKey, DisplayName) VALUES (@instanceId, @key, @key);
            INSERT INTO omp.Hosts (HostId, InstanceId, HostKey) VALUES (@hostId, @instanceId, @key);
            INSERT INTO omp.HostResourceSamples
                (HostId, SampleBucketUtc, SampleKey, SampleValue, SampleCount, FirstSampledUtc, LastSampledUtc, MinValue, MaxValue)
            VALUES (@hostId, @bucket, N'cpu', 5, 3, @bucket, @bucket, 5, 5);
            INSERT INTO omp.PerformanceSamples
                (AppKey, Scope, MetricKey, SampleBucketUtc, SampleCount, TotalValue, MinValue, MaxValue, FirstSampledUtc, LastSampledUtc)
            VALUES (N'app', N'scope', N'metric', @bucket, 3, 15, 5, 5, @bucket, @bucket);
            """);

        await using var first = new SqlConnection(fixture.ConnectionString);
        await first.OpenAsync();
        await using var hold = (SqlTransaction)await first.BeginTransactionAsync();
        await using (var cmd = new SqlCommand(rollUp, first, hold))
        {
            await cmd.ExecuteNonQueryAsync();
        }

        await using var second = new SqlConnection(fixture.ConnectionString);
        await second.OpenAsync();
        await using var overlapping = new SqlCommand(rollUp, second);
        var overlappingRun = overlapping.ExecuteNonQueryAsync();
        await WaitUntilBlockedAsync(second.ServerProcessId, overlappingRun);

        await hold.CommitAsync();
        await overlappingRun;

        Assert.Equal(3, await fixture.ScalarAsync<long>($"SELECT SUM(SampleCount) FROM {dailyTable};"));
    }

    [Fact]
    public async Task QueryCostSnapshotKeepsTheDaysTotalsWhenTheCountersRestart()
    {
        await fixture.ScalarAsync<int>("SELECT COUNT(1) FROM omp.Hosts;");
        await CaptureQueryCostAsync();
        Assert.NotEqual(0, await fixture.ScalarAsync<int>("SELECT COUNT(1) FROM omp.QueryCostSnapshots;"));

        // Totals from before a restart are higher than anything the new counters hold.
        await fixture.ExecuteAsync(
            "UPDATE omp.QueryCostSnapshots SET ExecutionCount = 900000000, TotalElapsedTimeMs = 900000000;");
        await CaptureQueryCostAsync();
        Assert.Equal(
            0,
            await fixture.ScalarAsync<int>(
                "SELECT COUNT(1) FROM omp.QueryCostSnapshots WHERE ExecutionCount < 900000000 AND CapturedUtc > FirstCapturedUtc;"));

        // The totals of one row come from one capture, or the average time would be wrong.
        // The longest single execution is kept on its own.
        await fixture.ExecuteAsync(
            "UPDATE omp.QueryCostSnapshots SET TotalElapsedTimeMs = 900000000, ExecutionCount = 0, TotalLogicalReads = -1, MaxElapsedTimeMs = -1, StatementText = N'earlier', PlanCreatedUtc = '2020-01-01';");
        await CaptureQueryCostAsync();
        Assert.Equal(
            0,
            await fixture.ScalarAsync<int>(
                "SELECT COUNT(1) FROM omp.QueryCostSnapshots WHERE CapturedUtc > FirstCapturedUtc AND TotalElapsedTimeMs = 900000000 AND (ExecutionCount <> 0 OR TotalLogicalReads <> -1 OR StatementText <> N'earlier' OR PlanCreatedUtc <> '2020-01-01');"));
        Assert.NotEqual(
            0,
            await fixture.ScalarAsync<int>(
                "SELECT COUNT(1) FROM omp.QueryCostSnapshots WHERE TotalElapsedTimeMs = 900000000 AND MaxElapsedTimeMs >= 0;"));

        // Growing counters still replace the earlier capture of the day.
        await fixture.ExecuteAsync("UPDATE omp.QueryCostSnapshots SET ExecutionCount = -1, TotalElapsedTimeMs = 0;");
        await CaptureQueryCostAsync();
        Assert.NotEqual(
            0,
            await fixture.ScalarAsync<int>(
                "SELECT COUNT(1) FROM omp.QueryCostSnapshots WHERE ExecutionCount > 0 AND CapturedUtc > FirstCapturedUtc;"));
    }

    private async Task CaptureQueryCostAsync()
    {
        const int databaseInTransition = 952;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await fixture.ExecuteAsync("EXEC omp.CaptureQueryCostSnapshot @TopStatements = 500;");
                return;
            }
            catch (SqlException ex) when (ex.Number == databaseInTransition && attempt < 50)
            {
                // The capture reads the plans of every database on the server, and a
                // parallel test class is dropping its own. The product tries again
                // the next hour.
                await Task.Delay(100);
            }
        }
    }

    private async Task WaitUntilBlockedAsync(int sessionId, Task run)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            Assert.False(run.IsCompleted, "The overlapping run did not wait for the first one.");
            if (await fixture.ScalarAsync<int>(
                    "SELECT COUNT(1) FROM sys.dm_exec_requests WHERE session_id = @id AND blocking_session_id <> 0;",
                    ("@id", sessionId)) > 0)
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.Fail("The overlapping run was never blocked.");
    }
}
