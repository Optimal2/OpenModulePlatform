using OpenModulePlatform.Portal.Services;

namespace OpenModulePlatform.Portal.Tests.Services;

/// <summary>
/// A finding whose cleanup was skipped, or whose cleanup job ended before the finding was
/// processed, still describes a problem that is left. The administrator must be able to see
/// it and to queue or ignore it again.
/// </summary>
public sealed class OmpAdminRepositoryMaintenanceFindingRecoveryTests
    : IClassFixture<MaintenanceFindingRecoveryTestFixture>, IAsyncLifetime
{
    private const byte Open = 0;
    private const byte Ignored = 1;
    private const byte CleanupQueued = 2;
    private const byte Failed = 4;
    private const byte Skipped = 5;

    private const byte JobPending = 0;
    private const byte JobRunning = 1;
    private const byte JobSucceeded = 2;
    private const byte JobFailed = 3;
    private const byte JobWarning = 4;
    private const byte JobCancelled = 5;

    private readonly MaintenanceFindingRecoveryTestFixture _fixture;
    private readonly OmpAdminRepository _repository;

    public OmpAdminRepositoryMaintenanceFindingRecoveryTests(MaintenanceFindingRecoveryTestFixture fixture)
    {
        _fixture = fixture;
        _repository = fixture.CreatePortalRepository();
    }

    public Task InitializeAsync() => _fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task A_skipped_finding_is_listed_and_can_be_queued_again()
    {
        var jobId = await _fixture.InsertCleanupJobAsync(JobWarning);
        var findingId = await _fixture.InsertFindingAsync("skipped", Skipped, jobId, "The path is not allowed.");

        var listed = Assert.Single(await _repository.GetMaintenanceFindingsAsync(100, CancellationToken.None));
        Assert.Equal(findingId, listed.MaintenanceFindingId);
        Assert.Equal(Skipped, listed.Status);
        Assert.Equal("The path is not allowed.", listed.ResultMessage);

        var queued = await _repository.QueueMaintenanceCleanupAsync([findingId], "tester", CancellationToken.None);

        Assert.Equal(1, queued.QueuedJobCount);
        Assert.Equal(1, queued.QueuedFindingCount);
        Assert.Equal(CleanupQueued, await _fixture.GetFindingStatusAsync(findingId));
        Assert.NotEqual(jobId, await _fixture.GetCleanupJobIdAsync(findingId));
    }

    [Fact]
    public async Task A_skipped_finding_can_be_ignored()
    {
        var findingId = await _fixture.InsertFindingAsync("skipped-ignored", Skipped, jobId: null, "Skipped.");

        Assert.Equal(1, await _repository.IgnoreMaintenanceFindingsAsync([findingId], "tester", CancellationToken.None));

        Assert.Equal(Ignored, await _fixture.GetFindingStatusAsync(findingId));
    }

    [Theory]
    [InlineData(JobSucceeded)]
    [InlineData(JobFailed)]
    [InlineData(JobWarning)]
    [InlineData(JobCancelled)]
    public async Task A_queued_finding_whose_job_has_ended_is_listed_as_failed_and_can_be_queued_again(byte jobStatus)
    {
        var jobId = await _fixture.InsertCleanupJobAsync(jobStatus);
        var findingId = await _fixture.InsertFindingAsync("abandoned", CleanupQueued, jobId, "Cleanup queued.");

        var listed = Assert.Single(await _repository.GetMaintenanceFindingsAsync(100, CancellationToken.None));
        Assert.Equal(Failed, listed.Status);
        Assert.NotEqual("Cleanup queued.", listed.ResultMessage);

        var queued = await _repository.QueueMaintenanceCleanupAsync([findingId], "tester", CancellationToken.None);

        Assert.Equal(1, queued.QueuedJobCount);
        Assert.Equal(1, queued.QueuedFindingCount);
        Assert.NotEqual(jobId, await _fixture.GetCleanupJobIdAsync(findingId));
        var relisted = Assert.Single(await _repository.GetMaintenanceFindingsAsync(100, CancellationToken.None));
        Assert.Equal(CleanupQueued, relisted.Status);
    }

    [Fact]
    public async Task An_abandoned_finding_shows_the_error_of_its_job()
    {
        var jobId = await _fixture.InsertCleanupJobAsync(JobFailed, "HostAgent stopped while the job was running.");
        await _fixture.InsertFindingAsync("abandoned-error", CleanupQueued, jobId, "Cleanup queued.");

        var listed = Assert.Single(await _repository.GetMaintenanceFindingsAsync(100, CancellationToken.None));

        Assert.Equal("HostAgent stopped while the job was running.", listed.ResultMessage);
    }

    [Fact]
    public async Task An_abandoned_finding_can_be_ignored()
    {
        var jobId = await _fixture.InsertCleanupJobAsync(JobFailed);
        var findingId = await _fixture.InsertFindingAsync("abandoned-ignored", CleanupQueued, jobId, "Cleanup queued.");

        Assert.Equal(1, await _repository.IgnoreMaintenanceFindingsAsync([findingId], "tester", CancellationToken.None));

        Assert.Equal(Ignored, await _fixture.GetFindingStatusAsync(findingId));
    }

    [Theory]
    [InlineData(JobPending)]
    [InlineData(JobRunning)]
    public async Task A_finding_whose_job_can_still_run_stays_queued(byte jobStatus)
    {
        var jobId = await _fixture.InsertCleanupJobAsync(jobStatus);
        var findingId = await _fixture.InsertFindingAsync("active", CleanupQueued, jobId, "Cleanup queued.");

        var queued = await _repository.QueueMaintenanceCleanupAsync([findingId], "tester", CancellationToken.None);
        var ignored = await _repository.IgnoreMaintenanceFindingsAsync([findingId], "tester", CancellationToken.None);

        Assert.Equal(0, queued.QueuedJobCount);
        Assert.Equal(0, ignored);
        Assert.Equal(jobId, await _fixture.GetCleanupJobIdAsync(findingId));
        var listed = Assert.Single(await _repository.GetMaintenanceFindingsAsync(100, CancellationToken.None));
        Assert.Equal(CleanupQueued, listed.Status);
        Assert.Equal("Cleanup queued.", listed.ResultMessage);
    }

    [Fact]
    public async Task Findings_that_need_attention_are_listed_first()
    {
        var endedJobId = await _fixture.InsertCleanupJobAsync(JobFailed);
        var pendingJobId = await _fixture.InsertCleanupJobAsync(JobPending);
        await _fixture.InsertFindingAsync("skipped", Skipped, endedJobId, "Skipped.");
        await _fixture.InsertFindingAsync("queued", CleanupQueued, pendingJobId, "Cleanup queued.");
        await _fixture.InsertFindingAsync("open", Open, jobId: null, resultMessage: null);
        await _fixture.InsertFindingAsync("abandoned", CleanupQueued, endedJobId, "Cleanup queued.");

        var listed = await _repository.GetMaintenanceFindingsAsync(100, CancellationToken.None);

        Assert.Equal(["abandoned", "open", "queued", "skipped"], listed.Select(row => row.FindingKey));
    }
}

public class MaintenanceFindingRecoveryTestFixture : CoreSchemaTestDatabase
{
    public MaintenanceFindingRecoveryTestFixture()
        : this("MaintenanceFindingRecovery")
    {
    }

    protected MaintenanceFindingRecoveryTestFixture(string databaseNameSuffix)
        : base(databaseNameSuffix)
    {
    }

    public OmpAdminRepository CreatePortalRepository() => new(CreateConnectionFactory());

    public Task ResetAsync() => ExecuteAsync(@"
DELETE FROM omp.MaintenanceFindings;
DELETE FROM omp.HostAgentJobs;");

    public Task<long> InsertCleanupJobAsync(byte status, string? lastError = null)
        => ScalarAsync<long>(
            @"
INSERT INTO omp.HostAgentJobs(HostId, JobType, PayloadJson, Status, LastError)
OUTPUT inserted.HostAgentJobId
VALUES(NULL, N'MaintenanceCleanup', N'{}', @status, CONVERT(nvarchar(max), @lastError));",
            ("@status", status),
            ("@lastError", lastError));

    public Task<long> InsertFindingAsync(string findingKey, byte status, long? jobId, string? resultMessage)
        => ScalarAsync<long>(
            @"
INSERT INTO omp.MaintenanceFindings
    (FindingKey, Scope, Category, TargetKind, TargetIdentifier, Title, ActionJson, Status, CleanupHostAgentJobId, ResultMessage)
OUTPUT inserted.MaintenanceFindingId
VALUES
    (@findingKey, N'Global', N'Test', N'DatabaseRow', @findingKey, N'Test finding', N'{}', @status,
     CONVERT(bigint, @jobId), CONVERT(nvarchar(max), @resultMessage));",
            ("@findingKey", findingKey),
            ("@status", status),
            ("@jobId", jobId),
            ("@resultMessage", resultMessage));

    public Task<byte> GetFindingStatusAsync(long findingId)
        => ScalarAsync<byte>(
            "SELECT Status FROM omp.MaintenanceFindings WHERE MaintenanceFindingId = @findingId;",
            ("@findingId", findingId));

    public Task<long> GetCleanupJobIdAsync(long findingId)
        => ScalarAsync<long>(
            "SELECT CleanupHostAgentJobId FROM omp.MaintenanceFindings WHERE MaintenanceFindingId = @findingId;",
            ("@findingId", findingId));
}
