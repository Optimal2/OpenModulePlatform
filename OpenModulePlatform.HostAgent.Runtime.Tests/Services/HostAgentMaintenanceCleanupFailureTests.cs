using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using OpenModulePlatform.HostAgent.Runtime.Models;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

/// <summary>
/// A finding must not stay queued for a cleanup job that has ended: the Portal can neither
/// queue nor ignore a queued finding.
/// </summary>
public sealed class HostAgentMaintenanceCleanupFailureTests : IDisposable
{
    private const string HostKey = "cleanup-host";

    private readonly OmpHostArtifactRepositoryTestDatabase _database;
    private readonly HostAgentJobProcessor _processor;
    private readonly Guid _hostId;

    public HostAgentMaintenanceCleanupFailureTests()
    {
        _database = new OmpHostArtifactRepositoryTestDatabase();
        try
        {
            _database.CreateMaintenanceFindingsTable();
            Execute(@"
IF COL_LENGTH(N'omp.HostAgentJobs', N'RequestedUtc') IS NULL
    ALTER TABLE omp.HostAgentJobs ADD RequestedUtc datetime2(3) NOT NULL DEFAULT(SYSUTCDATETIME());
IF COL_LENGTH(N'omp.HostAgentJobs', N'AttemptCount') IS NULL
    ALTER TABLE omp.HostAgentJobs ADD AttemptCount int NOT NULL DEFAULT(0);
IF COL_LENGTH(N'omp.HostAgentJobs', N'ClaimedByServiceName') IS NULL
    ALTER TABLE omp.HostAgentJobs ADD ClaimedByServiceName nvarchar(200) NULL;
IF COL_LENGTH(N'omp.HostAgentJobs', N'ClaimedUtc') IS NULL
    ALTER TABLE omp.HostAgentJobs ADD ClaimedUtc datetime2(3) NULL;
IF COL_LENGTH(N'omp.HostAgentJobs', N'LeaseUntilUtc') IS NULL
    ALTER TABLE omp.HostAgentJobs ADD LeaseUntilUtc datetime2(3) NULL;
IF COL_LENGTH(N'omp.HostAgentJobs', N'LeaseToken') IS NULL
    ALTER TABLE omp.HostAgentJobs ADD LeaseToken uniqueidentifier NULL;
IF COL_LENGTH(N'omp.HostAgentJobs', N'StartedUtc') IS NULL
    ALTER TABLE omp.HostAgentJobs ADD StartedUtc datetime2(3) NULL;
IF COL_LENGTH(N'omp.HostAgentJobs', N'CompletedUtc') IS NULL
    ALTER TABLE omp.HostAgentJobs ADD CompletedUtc datetime2(3) NULL;
IF COL_LENGTH(N'omp.HostAgentJobs', N'LastError') IS NULL
    ALTER TABLE omp.HostAgentJobs ADD LastError nvarchar(max) NULL;
IF COL_LENGTH(N'omp.HostAgentJobs', N'ResultJson') IS NULL
    ALTER TABLE omp.HostAgentJobs ADD ResultJson nvarchar(max) NULL;
IF COL_LENGTH(N'omp.HostAgentJobs', N'UpdatedUtc') IS NULL
    ALTER TABLE omp.HostAgentJobs ADD UpdatedUtc datetime2(3) NULL;
IF COL_LENGTH(N'omp.MaintenanceFindings', N'CleanupHostAgentJobId') IS NULL
    ALTER TABLE omp.MaintenanceFindings ADD CleanupHostAgentJobId bigint NULL;");
            _hostId = _database.InsertHost(HostKey);
            _processor = new HostAgentJobProcessor(
                new FakeOptionsMonitor<HostAgentSettings>(),
                new OmpHostArtifactRepository(_database.CreateFactory()),
                webAppHealthMonitor: null!,
                NullLogger<HostAgentJobProcessor>.Instance);
        }
        catch
        {
            _database.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        _database.Dispose();
    }

    [Fact]
    public async Task CleanupJob_WhenOneFindingThrows_RecordsItAsFailedAndHandlesTheRest()
    {
        var unreadable = InsertQueuedFinding("unreadable", MaintenanceTargetKinds.WindowsService, "not json");
        var following = InsertQueuedFinding("following", MaintenanceTargetKinds.File, "{}");
        var jobId = InsertCleanupJob(unreadable, following);

        await _processor.ProcessPendingJobsAsync(HostKey, "OMP.HostAgent.Test", 1, CancellationToken.None);

        Assert.Equal(MaintenanceFindingStatuses.Failed, FindingStatus(unreadable));
        Assert.Equal(MaintenanceFindingStatuses.Skipped, FindingStatus(following));
        Assert.Equal(HostAgentJobStatuses.Warning, JobStatus(jobId));
    }

    [Fact]
    public async Task CleanupJob_WhenTheJobItselfFails_ReleasesItsQueuedFindings()
    {
        var first = InsertQueuedFinding("first", MaintenanceTargetKinds.File, "{}");
        var second = InsertQueuedFinding("second", MaintenanceTargetKinds.File, "{}");
        var jobId = InsertCleanupJob(first, second);

        // Finding updates fail for as long as the job is running.
        Execute($@"
CREATE TRIGGER omp.TR_Test_RefuseFindingUpdates ON omp.MaintenanceFindings AFTER UPDATE AS
BEGIN
    IF EXISTS (SELECT 1 FROM omp.HostAgentJobs WHERE Status = {HostAgentJobStatuses.Running})
    BEGIN
        THROW 51000, 'Finding updates are refused in this test.', 1;
    END;
END;");

        await _processor.ProcessPendingJobsAsync(HostKey, "OMP.HostAgent.Test", 1, CancellationToken.None);

        Assert.Equal(HostAgentJobStatuses.Failed, JobStatus(jobId));
        Assert.Equal(MaintenanceFindingStatuses.Failed, FindingStatus(first));
        Assert.Equal(MaintenanceFindingStatuses.Failed, FindingStatus(second));
    }

    private long InsertQueuedFinding(string key, string targetKind, string actionJson)
        => Convert.ToInt64(
            Scalar(
                @"
INSERT INTO omp.MaintenanceFindings
    (FindingKey, Scope, HostId, Category, TargetKind, TargetIdentifier, Title, ActionJson, Status, DetectedUtc, LastSeenUtc, UpdatedUtc)
VALUES
    (@key, N'Host', @hostId, N'Test', @targetKind, @key, @key, @actionJson, @status, SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME());
SELECT CAST(SCOPE_IDENTITY() AS bigint);",
                new SqlParameter("@key", key),
                new SqlParameter("@hostId", _hostId),
                new SqlParameter("@targetKind", targetKind),
                new SqlParameter("@actionJson", actionJson),
                new SqlParameter("@status", MaintenanceFindingStatuses.CleanupQueued)),
            System.Globalization.CultureInfo.InvariantCulture);

    private long InsertCleanupJob(params long[] findingIds)
        => Convert.ToInt64(
            Scalar(
                @"
INSERT INTO omp.HostAgentJobs(HostId, JobType, PayloadJson)
VALUES(@hostId, @jobType, @payloadJson);
SELECT CAST(SCOPE_IDENTITY() AS bigint);",
                new SqlParameter("@hostId", _hostId),
                new SqlParameter("@jobType", HostAgentJobTypes.MaintenanceCleanup),
                new SqlParameter("@payloadJson", $"{{\"findingIds\":[{string.Join(',', findingIds)}]}}")),
            System.Globalization.CultureInfo.InvariantCulture);

    private byte FindingStatus(long findingId)
        => (byte)Scalar(
            "SELECT Status FROM omp.MaintenanceFindings WHERE MaintenanceFindingId = @id;",
            new SqlParameter("@id", findingId));

    private byte JobStatus(long jobId)
        => (byte)Scalar(
            "SELECT Status FROM omp.HostAgentJobs WHERE HostAgentJobId = @id;",
            new SqlParameter("@id", jobId));

    private object Scalar(string sql, params SqlParameter[] parameters)
    {
        using var conn = new SqlConnection(_database.ConnectionString);
        conn.Open();
        using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddRange(parameters);
        return cmd.ExecuteScalar()!;
    }

    private void Execute(string sql)
    {
        using var conn = new SqlConnection(_database.ConnectionString);
        conn.Open();
        using var cmd = new SqlCommand(sql, conn);
        cmd.ExecuteNonQuery();
    }
}
