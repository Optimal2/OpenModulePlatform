using Microsoft.Data.SqlClient;
using OpenModulePlatform.HostAgent.Runtime.Models;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

/// <summary>
/// Maintenance findings against the constraints of the production schema: what a new scan does to
/// an earlier outcome, and how findings let go of a job that will not run again or is removed.
/// </summary>
public sealed class MaintenanceFindingLifecycleTests : IDisposable
{
    private const string FindingKey = "directory:test";

    private readonly OmpHostArtifactRepositoryTestDatabase _database = new();
    private readonly OmpHostArtifactRepository _repository;
    private readonly Guid _hostId;

    public MaintenanceFindingLifecycleTests()
    {
        try
        {
            _repository = new OmpHostArtifactRepository(_database.CreateFactory());
            CreateSchema();
            _hostId = _database.InsertHost("maintenance-host");
        }
        catch
        {
            _database.Dispose();
            throw;
        }
    }

    public void Dispose() => _database.Dispose();

    [Theory]
    [InlineData(MaintenanceFindingStatuses.Cleaned)]
    [InlineData(MaintenanceFindingStatuses.Failed)]
    [InlineData(MaintenanceFindingStatuses.Skipped)]
    public async Task Upsert_WhenTheProblemIsSeenAgain_ReopensTheFinding(byte earlierStatus)
    {
        var scanJobId = InsertJob(_hostId, HostAgentJobStatuses.Succeeded);
        await _repository.UpsertMaintenanceFindingsAsync([DirectoryFinding()], scanJobId, CancellationToken.None);
        SetFinding(earlierStatus, cleanupJobId: null);

        await _repository.UpsertMaintenanceFindingsAsync([DirectoryFinding()], scanJobId, CancellationToken.None);

        var finding = ReadFinding(FindingKey);
        Assert.Equal(MaintenanceFindingStatuses.Open, finding.Status);
        Assert.Equal("Earlier outcome.", finding.ResultMessage);
    }

    [Theory]
    [InlineData(MaintenanceFindingStatuses.Cleaned)]
    [InlineData(MaintenanceFindingStatuses.Skipped)]
    public async Task UpsertStaleRuntimeState_WhenTheRowIsSeenAgain_ReopensTheFinding(byte earlierStatus)
    {
        InsertStaleRuntimeState();
        var scanJobId = InsertJob(_hostId, HostAgentJobStatuses.Succeeded);
        var key = Assert.Single(await _repository.UpsertStaleHostAgentRuntimeStateFindingsAsync(scanJobId, CancellationToken.None));
        SetFinding(earlierStatus, cleanupJobId: null);

        await _repository.UpsertStaleHostAgentRuntimeStateFindingsAsync(scanJobId, CancellationToken.None);

        var finding = ReadFinding(key);
        Assert.Equal(MaintenanceFindingStatuses.Open, finding.Status);
        Assert.Equal("Earlier outcome.", finding.ResultMessage);
    }

    [Theory]
    [InlineData(HostAgentJobStatuses.Pending, MaintenanceFindingStatuses.CleanupQueued)]
    [InlineData(HostAgentJobStatuses.Running, MaintenanceFindingStatuses.CleanupQueued)]
    [InlineData(HostAgentJobStatuses.Succeeded, MaintenanceFindingStatuses.Open)]
    [InlineData(HostAgentJobStatuses.Failed, MaintenanceFindingStatuses.Open)]
    [InlineData(HostAgentJobStatuses.Cancelled, MaintenanceFindingStatuses.Open)]
    public async Task Upsert_KeepsAFindingQueuedOnlyWhileItsCleanupJobCanRun(byte jobStatus, byte expectedStatus)
    {
        InsertStaleRuntimeState();
        var scanJobId = InsertJob(_hostId, HostAgentJobStatuses.Succeeded);
        await _repository.UpsertMaintenanceFindingsAsync([DirectoryFinding()], scanJobId, CancellationToken.None);
        var runtimeKey = Assert.Single(await _repository.UpsertStaleHostAgentRuntimeStateFindingsAsync(scanJobId, CancellationToken.None));
        SetFinding(MaintenanceFindingStatuses.CleanupQueued, InsertJob(_hostId, jobStatus));

        await _repository.UpsertMaintenanceFindingsAsync([DirectoryFinding()], scanJobId, CancellationToken.None);
        await _repository.UpsertStaleHostAgentRuntimeStateFindingsAsync(scanJobId, CancellationToken.None);

        var expectedMessage = expectedStatus == MaintenanceFindingStatuses.CleanupQueued ? "Earlier outcome." : null;
        foreach (var key in new[] { FindingKey, runtimeKey })
        {
            var finding = ReadFinding(key);
            Assert.Equal(expectedStatus, finding.Status);
            Assert.Equal(expectedMessage, finding.ResultMessage);
        }
    }

    [Fact]
    public async Task Upsert_StoresAnOrphanHostFindingAsADatabaseRowAndKeepsItsAction()
    {
        const string actionJson = """{"schemaVersion":1,"targetKind":"OrphanHost"}""";
        var finding = DirectoryFinding("orphan-host:test");
        finding.TargetKind = MaintenanceTargetKinds.OrphanHost;
        finding.ActionJson = actionJson;
        var scanJobId = InsertJob(_hostId, HostAgentJobStatuses.Succeeded);

        await _repository.UpsertMaintenanceFindingsAsync([finding], scanJobId, CancellationToken.None);

        using var connection = Open();
        using var command = new SqlCommand("SELECT TargetKind, ActionJson FROM omp.MaintenanceFindings;", connection);
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(MaintenanceTargetKinds.DatabaseRow, reader.GetString(0));
        Assert.Equal(actionJson, reader.GetString(1));
    }

    [Fact]
    public async Task DeleteOrphanHost_WhenOtherFindingsReferenceItsJobs_DeletesTheHostAndKeepsTheFindings()
    {
        var orphanId = _database.InsertHost("orphan-host");
        var orphanJobId = InsertJob(orphanId, HostAgentJobStatuses.Succeeded);
        var otherJobId = InsertJob(_hostId, HostAgentJobStatuses.Succeeded);
        await _repository.UpsertMaintenanceFindingsAsync([DirectoryFinding("detected")], orphanJobId, CancellationToken.None);
        await _repository.UpsertMaintenanceFindingsAsync([DirectoryFinding("cleaned")], otherJobId, CancellationToken.None);
        Execute(
            "UPDATE omp.MaintenanceFindings SET CleanupHostAgentJobId = @job WHERE FindingKey = N'cleaned';",
            new SqlParameter("@job", orphanJobId));

        var deleted = await _repository.DeleteOrphanHostAsync(orphanId, CancellationToken.None);

        Assert.Equal(1, deleted);
        Assert.False(_database.HostExists(orphanId));
        using var connection = Open();
        using var command = new SqlCommand(
            "SELECT DetectedByHostAgentJobId, CleanupHostAgentJobId FROM omp.MaintenanceFindings ORDER BY FindingKey;",
            connection);
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(otherJobId, reader.GetInt64(0));
        Assert.True(reader.IsDBNull(1));
        Assert.True(reader.Read());
        Assert.True(reader.IsDBNull(0));
        Assert.True(reader.IsDBNull(1));
        Assert.False(reader.Read());
    }

    private MaintenanceFindingUpsert DirectoryFinding(string findingKey = FindingKey)
        => new()
        {
            FindingKey = findingKey,
            Scope = MaintenanceScanScopes.Host,
            HostId = _hostId,
            Category = "Test",
            TargetKind = MaintenanceTargetKinds.Directory,
            TargetIdentifier = @"C:\OMP\test",
            Title = "Test finding",
            ActionJson = "{}"
        };

    private void InsertStaleRuntimeState()
        => Execute(
            "INSERT omp.HostAgentRuntimeStates(HostId, IsActive, ServiceName, RuntimeMode) VALUES(@host, 0, N'OMP.HostAgent.1.0.0', N'Failed');",
            new SqlParameter("@host", _hostId));

    private long InsertJob(Guid hostId, byte status)
    {
        using var connection = Open();
        using var command = new SqlCommand(@"
INSERT omp.HostAgentJobs(HostId, JobType, Status)
OUTPUT inserted.HostAgentJobId
VALUES(@host, N'MaintenanceCleanup', @status);", connection);
        command.Parameters.AddWithValue("@host", hostId);
        command.Parameters.AddWithValue("@status", status);
        return (long)command.ExecuteScalar()!;
    }

    private void SetFinding(byte status, long? cleanupJobId)
        => Execute(
            "UPDATE omp.MaintenanceFindings SET Status = @status, CleanupHostAgentJobId = @job, ResultMessage = N'Earlier outcome.';",
            new SqlParameter("@status", status),
            new SqlParameter("@job", (object?)cleanupJobId ?? DBNull.Value));

    private (byte Status, string? ResultMessage) ReadFinding(string findingKey)
    {
        using var connection = Open();
        using var command = new SqlCommand(
            "SELECT Status, ResultMessage FROM omp.MaintenanceFindings WHERE FindingKey = @key;",
            connection);
        command.Parameters.AddWithValue("@key", findingKey);
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        return (reader.GetByte(0), reader.IsDBNull(1) ? null : reader.GetString(1));
    }

    private SqlConnection Open()
    {
        var connection = new SqlConnection(_database.ConnectionString);
        connection.Open();
        return connection;
    }

    private void Execute(string sql, params SqlParameter[] parameters)
    {
        using var connection = Open();
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddRange(parameters);
        command.ExecuteNonQuery();
    }

    private void CreateSchema()
    {
        Execute(@"
ALTER TABLE omp.HostAgentRuntimeStates ADD
    ServiceName nvarchar(200) NOT NULL,
    Version nvarchar(50) NULL,
    RuntimeMode nvarchar(50) NULL,
    InstallPath nvarchar(500) NULL,
    LastSeenUtc datetime2(3) NULL;
ALTER TABLE omp.HostAgentDesiredStates ADD ServiceNamePrefix nvarchar(200) NULL;
ALTER TABLE omp.Artifacts ADD Version nvarchar(50) NULL;
CREATE TABLE omp.HostAgentLeases
(
    HostId uniqueidentifier NOT NULL,
    ServiceName nvarchar(200) NOT NULL,
    LeaseUntilUtc datetime2(3) NOT NULL
);");
        // The keys and checks of sql/1-setup-openmoduleplatform.sql: they are what the
        // repository has to satisfy, so the reduced shared fixture table is not used here.
        Execute(@"
ALTER TABLE omp.HostAgentJobs ADD FOREIGN KEY(HostId) REFERENCES omp.Hosts(HostId);
CREATE TABLE omp.MaintenanceFindings
(
    MaintenanceFindingId bigint IDENTITY(1,1) NOT NULL PRIMARY KEY,
    FindingKey nvarchar(450) NOT NULL UNIQUE,
    Scope nvarchar(20) NOT NULL CHECK(Scope IN (N'Global', N'Host')),
    HostId uniqueidentifier NULL REFERENCES omp.Hosts(HostId),
    Category nvarchar(100) NOT NULL,
    TargetKind nvarchar(80) NOT NULL
        CHECK(TargetKind IN (N'DatabaseRow', N'Directory', N'File', N'WindowsService', N'IisApplication', N'IisAppPool')),
    TargetIdentifier nvarchar(1000) NOT NULL,
    Title nvarchar(300) NOT NULL,
    Detail nvarchar(max) NULL,
    RecommendedAction nvarchar(300) NULL,
    SafetyNotes nvarchar(max) NULL,
    ActionJson nvarchar(max) NULL CHECK(ActionJson IS NULL OR ISJSON(ActionJson) = 1),
    Status tinyint NOT NULL DEFAULT(0),
    Severity tinyint NOT NULL DEFAULT(1),
    Confidence tinyint NOT NULL DEFAULT(80),
    DetectedByHostAgentJobId bigint NULL REFERENCES omp.HostAgentJobs(HostAgentJobId),
    CleanupHostAgentJobId bigint NULL REFERENCES omp.HostAgentJobs(HostAgentJobId),
    ResultMessage nvarchar(max) NULL,
    DetectedUtc datetime2(3) NOT NULL,
    LastSeenUtc datetime2(3) NOT NULL,
    UpdatedUtc datetime2(3) NOT NULL
);");
    }
}
