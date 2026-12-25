using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using OpenModulePlatform.HostAgent.Runtime.Models;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

/// <summary>
/// An orphan host runs no HostAgent, so its cleanup has to run on another host, and only while
/// the host still is an orphan.
/// </summary>
public sealed class HostAgentOrphanHostCleanupTests : IDisposable
{
    private const string RunningHostKey = "running-host";
    private const string OrphanHostKey = "orphan-host";

    private readonly OmpHostArtifactRepositoryTestDatabase _database = new();
    private readonly OmpHostArtifactRepository _repository;
    private readonly HostAgentJobProcessor _processor;
    private readonly Guid _runningHostId;
    private readonly Guid _orphanHostId;

    public HostAgentOrphanHostCleanupTests()
    {
        try
        {
            _database.CreateMaintenanceFindingsTable();
            Execute("""
                ALTER TABLE omp.HostAgentJobs ADD
                    RequestedUtc datetime2(3) NOT NULL DEFAULT(SYSUTCDATETIME()),
                    AttemptCount int NOT NULL DEFAULT(0),
                    ClaimedByServiceName nvarchar(200) NULL,
                    ClaimedUtc datetime2(3) NULL,
                    LeaseUntilUtc datetime2(3) NULL,
                    LeaseToken uniqueidentifier NULL,
                    StartedUtc datetime2(3) NULL,
                    CompletedUtc datetime2(3) NULL,
                    LastError nvarchar(max) NULL,
                    ResultJson nvarchar(max) NULL,
                    UpdatedUtc datetime2(3) NULL;
                """);
            _repository = new OmpHostArtifactRepository(_database.CreateFactory());
            _processor = new HostAgentJobProcessor(
                new FakeOptionsMonitor<HostAgentSettings>(),
                _repository,
                webAppHealthMonitor: null!,
                NullLogger<HostAgentJobProcessor>.Instance);
            _runningHostId = _database.InsertHost(RunningHostKey);
            _orphanHostId = _database.InsertHost(OrphanHostKey);
        }
        catch
        {
            _database.Dispose();
            throw;
        }
    }

    public void Dispose() => _database.Dispose();

    [Fact]
    public async Task ApprovedCleanup_RunsOnAnotherHostAndDeletesTheOrphan()
    {
        await QueueCleanupOfScannedOrphanAsync();

        await ProcessJobsAsync(RunningHostKey);

        Assert.False(_database.HostExists(_orphanHostId));
        Assert.True(_database.HostExists(_runningHostId));
        Assert.Equal(MaintenanceFindingStatuses.Cleaned, Assert.Single(_database.GetMaintenanceFindings()).Status);
    }

    [Fact]
    public async Task ApprovedCleanup_WhenTheHostHasBeenPutIntoUse_KeepsIt()
    {
        await QueueCleanupOfScannedOrphanAsync();
        _database.InsertAppInstance(Guid.NewGuid(), "new-app", _orphanHostId);

        await ProcessJobsAsync(RunningHostKey);

        Assert.True(_database.HostExists(_orphanHostId));
        Assert.Equal(MaintenanceFindingStatuses.Skipped, Assert.Single(_database.GetMaintenanceFindings()).Status);
    }

    [Fact]
    public async Task ApprovedCleanup_WhenTheHostItselfRunsTheJob_KeepsIt()
    {
        await QueueCleanupOfScannedOrphanAsync();

        await ProcessJobsAsync(OrphanHostKey);

        Assert.True(_database.HostExists(_orphanHostId));
        Assert.Equal(MaintenanceFindingStatuses.Skipped, Assert.Single(_database.GetMaintenanceFindings()).Status);
    }

    private Task ProcessJobsAsync(string hostKey)
        => _processor.ProcessPendingJobsAsync(hostKey, "OMP.HostAgent.Test", 1, CancellationToken.None);

    // Queues the way the Portal does: a job for a Host finding is bound to the finding's host,
    // a job for a Global finding has no host.
    private async Task QueueCleanupOfScannedOrphanAsync()
    {
        var findings = await _processor.BuildOrphanHostFindings(_runningHostId, RunningHostKey, CancellationToken.None);
        Assert.Equal(_orphanHostId, Assert.Single(findings).HostId);
        await _repository.UpsertMaintenanceFindingsAsync(findings, 0, CancellationToken.None);

        Execute(
            """
            INSERT omp.HostAgentJobs(HostId, JobType, PayloadJson)
            SELECT CASE WHEN Scope = N'Host' THEN HostId END, @type, CONCAT(N'{"findingIds":[', MaintenanceFindingId, N']}')
            FROM omp.MaintenanceFindings;
            UPDATE omp.MaintenanceFindings SET Status = @queued, CleanupHostAgentJobId = SCOPE_IDENTITY();
            """,
            new SqlParameter("@type", HostAgentJobTypes.MaintenanceCleanup),
            new SqlParameter("@queued", MaintenanceFindingStatuses.CleanupQueued));
    }

    private void Execute(string sql, params SqlParameter[] parameters)
    {
        using var connection = new SqlConnection(_database.ConnectionString);
        connection.Open();
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddRange(parameters);
        command.ExecuteNonQuery();
    }
}
