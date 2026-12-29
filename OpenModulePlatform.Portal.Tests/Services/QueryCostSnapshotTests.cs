namespace OpenModulePlatform.Portal.Tests.Services;

public sealed class QueryCostSnapshotTestFixture() : CoreSchemaTestDatabase("QueryCostSnapshot");

/// <summary>
/// The capture reads the plan cache of the whole server. Test classes that create and
/// drop databases at the same time make it fail or empty the cache, so this class runs alone.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class QueryCostSnapshotTestCollection
{
    public const string Name = "Query cost snapshots";
}

/// <summary>omp.CaptureQueryCostSnapshot when the server's query counters restart.</summary>
[Collection(QueryCostSnapshotTestCollection.Name)]
public sealed class QueryCostSnapshotTests(QueryCostSnapshotTestFixture fixture) : IClassFixture<QueryCostSnapshotTestFixture>
{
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

    private Task CaptureQueryCostAsync()
        => fixture.ExecuteAsync("EXEC omp.CaptureQueryCostSnapshot @TopStatements = 500;");
}
