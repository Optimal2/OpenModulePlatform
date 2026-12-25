using OpenModulePlatform.Worker.ExampleWorkerAppModule.Services;

namespace OpenModulePlatform.Worker.ExampleWorkerAppModule.Tests;

public sealed class ExampleWorkerAppModuleServicesTests : IClassFixture<ExampleWorkerAppModuleTestFixture>
{
    private readonly ExampleWorkerAppModuleTestFixture _fixture;
    private readonly ExampleWorkerAppModuleJobRepository _jobs;

    public ExampleWorkerAppModuleServicesTests(ExampleWorkerAppModuleTestFixture fixture)
    {
        _fixture = fixture;
        _jobs = new ExampleWorkerAppModuleJobRepository(fixture.CreateConnectionFactory());
    }

    [Theory]
    [InlineData("{\"scanBatchSize\": 1,}")]
    [InlineData("{\"scanBatchSize\": \"many\"}")]
    public async Task Refresh_reports_invalid_configuration_json_as_a_state_reason(string json)
    {
        var appInstanceId = await InsertAppInstanceAsync(json);

        var refresh = await CreateConfigService().RefreshAsync(appInstanceId, CancellationToken.None);

        Assert.NotNull(refresh.Runtime);
        Assert.Null(refresh.Config);
        Assert.Equal("config_invalid", refresh.StateReason);
    }

    [Fact]
    public async Task Refresh_returns_valid_configuration()
    {
        var appInstanceId = await InsertAppInstanceAsync("{\"scanBatchSize\": 7, \"sampleMode\": false}");

        var refresh = await CreateConfigService().RefreshAsync(appInstanceId, CancellationToken.None);

        Assert.Null(refresh.StateReason);
        Assert.NotNull(refresh.Config);
        Assert.Equal(7, refresh.Config.ScanBatchSize);
        Assert.False(refresh.Config.SampleMode);
    }

    [Fact]
    public async Task Expired_claim_is_claimed_again()
    {
        var jobId = await InsertOnlyJobAsync();
        Assert.NotNull(await _jobs.TryClaimNextAsync(Guid.NewGuid(), CancellationToken.None));
        await ExpireClaimAsync(jobId);

        var reclaimed = await _jobs.TryClaimNextAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.NotNull(reclaimed);
        Assert.Equal(jobId, reclaimed.JobId);
        Assert.Equal(2, await _fixture.ScalarAsync<int>(
            "SELECT Attempts FROM omp_example_workerapp.Jobs WHERE JobId = @jobId;", ("@jobId", jobId)));
    }

    [Fact]
    public async Task Active_claim_is_not_claimed_again()
    {
        await InsertOnlyJobAsync();
        Assert.NotNull(await _jobs.TryClaimNextAsync(Guid.NewGuid(), CancellationToken.None));

        Assert.Null(await _jobs.TryClaimNextAsync(Guid.NewGuid(), CancellationToken.None));
    }

    [Fact]
    public async Task Expired_claim_without_remaining_attempts_is_marked_failed()
    {
        var jobId = await InsertOnlyJobAsync();
        Assert.NotNull(await _jobs.TryClaimNextAsync(Guid.NewGuid(), CancellationToken.None));
        await ExpireClaimAsync(jobId);
        await _fixture.ExecuteAsync(
            "UPDATE omp_example_workerapp.Jobs SET Attempts = 5 WHERE JobId = @jobId;", ("@jobId", jobId));

        Assert.Null(await _jobs.TryClaimNextAsync(Guid.NewGuid(), CancellationToken.None));

        Assert.Equal((byte)3, await ReadStatusAsync(jobId));
        Assert.Equal(1, await CountExecutionsAsync(jobId, "Failed"));
    }

    [Fact]
    public async Task Failed_job_stores_its_error_and_execution()
    {
        var jobId = await InsertOnlyJobAsync();
        var worker = Guid.NewGuid();
        Assert.NotNull(await _jobs.TryClaimNextAsync(worker, CancellationToken.None));

        await _jobs.FailAsync(jobId, worker, DateTime.UtcNow, "synthetic failure", CancellationToken.None);

        Assert.Equal((byte)3, await ReadStatusAsync(jobId));
        Assert.Equal("synthetic failure", await _fixture.ScalarAsync<string>(
            "SELECT LastError FROM omp_example_workerapp.Jobs WHERE JobId = @jobId;", ("@jobId", jobId)));
        Assert.Equal("synthetic failure", await _fixture.ScalarAsync<string>(
            "SELECT ErrorMessage FROM omp_example_workerapp.JobExecutions WHERE JobId = @jobId AND AppInstanceId = @worker;",
            ("@jobId", jobId),
            ("@worker", worker)));
    }

    [Fact]
    public async Task Worker_that_lost_its_claim_cannot_change_the_stored_result()
    {
        var jobId = await InsertOnlyJobAsync();
        var firstWorker = Guid.NewGuid();
        var secondWorker = Guid.NewGuid();
        Assert.NotNull(await _jobs.TryClaimNextAsync(firstWorker, CancellationToken.None));
        await ExpireClaimAsync(jobId);
        Assert.NotNull(await _jobs.TryClaimNextAsync(secondWorker, CancellationToken.None));
        await _jobs.CompleteAsync(jobId, secondWorker, DateTime.UtcNow, "{\"worker\":2}", CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _jobs.CompleteAsync(jobId, firstWorker, DateTime.UtcNow, "{\"worker\":1}", CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _jobs.FailAsync(jobId, firstWorker, DateTime.UtcNow, "late failure", CancellationToken.None));

        Assert.Equal((byte)2, await ReadStatusAsync(jobId));
        Assert.Equal("{\"worker\":2}", await _fixture.ScalarAsync<string>(
            "SELECT ResultJson FROM omp_example_workerapp.Jobs WHERE JobId = @jobId;", ("@jobId", jobId)));
        Assert.Equal("{\"worker\":2}", await _fixture.ScalarAsync<string>(
            "SELECT ResultJson FROM omp_example_workerapp.JobExecutions WHERE JobId = @jobId;", ("@jobId", jobId)));
        Assert.Equal(1, await CountExecutionsAsync(jobId, "Completed"));
        Assert.Equal(0, await CountExecutionsAsync(jobId, "Failed"));
    }

    private ExampleWorkerAppModuleConfigService CreateConfigService()
    {
        var db = _fixture.CreateConnectionFactory();
        return new ExampleWorkerAppModuleConfigService(
            new AppInstanceRepository(db),
            new ExampleWorkerAppModuleConfigurationRepository(db));
    }

    private async Task<Guid> InsertAppInstanceAsync(string configJson)
    {
        var appInstanceId = Guid.NewGuid();
        await _fixture.ExecuteAsync(
            @"
INSERT INTO omp_example_workerapp.Configurations(VersionNo, ConfigJson) VALUES(0, @configJson);
INSERT INTO omp.AppInstances(AppInstanceId, AppId, IsAllowed, DesiredState, ConfigId)
SELECT @appInstanceId, a.AppId, 1, 1, CAST(SCOPE_IDENTITY() AS int)
FROM omp.Apps a;",
            ("@configJson", configJson),
            ("@appInstanceId", appInstanceId));
        return appInstanceId;
    }

    private Task<long> InsertOnlyJobAsync()
        => _fixture.ScalarAsync<long>(@"
DELETE FROM omp_example_workerapp.Jobs;
INSERT INTO omp_example_workerapp.Jobs(RequestType, PayloadJson, Status, RequestedUtc)
VALUES(N'test', N'{}', 0, SYSUTCDATETIME());
SELECT CAST(SCOPE_IDENTITY() AS bigint);");

    private Task ExpireClaimAsync(long jobId)
        => _fixture.ExecuteAsync(
            "UPDATE omp_example_workerapp.Jobs SET ClaimedUtc = DATEADD(HOUR, -1, SYSUTCDATETIME()) WHERE JobId = @jobId;",
            ("@jobId", jobId));

    private Task<byte> ReadStatusAsync(long jobId)
        => _fixture.ScalarAsync<byte>(
            "SELECT Status FROM omp_example_workerapp.Jobs WHERE JobId = @jobId;", ("@jobId", jobId));

    private Task<int> CountExecutionsAsync(long jobId, string outcome)
        => _fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM omp_example_workerapp.JobExecutions WHERE JobId = @jobId AND Outcome = @outcome;",
            ("@jobId", jobId),
            ("@outcome", outcome));
}
