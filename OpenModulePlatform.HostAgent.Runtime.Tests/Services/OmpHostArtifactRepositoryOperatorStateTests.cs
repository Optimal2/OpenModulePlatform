using System.Text.Json;
using Microsoft.Data.SqlClient;
using OpenModulePlatform.HostAgent.Runtime.Models;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

/// <summary>
/// Automatic steps must not take over state that belongs to the operator or to another job.
/// </summary>
public sealed class OmpHostArtifactRepositoryOperatorStateTests : IDisposable
{
    private const string HostKey = "operator-state-host";
    private const string ModuleKey = "test_module";
    private const string AppKey = "test-app";

    private readonly OmpHostArtifactRepositoryTestDatabase _database = new();
    private readonly OmpHostArtifactRepository _repository;
    private readonly Guid _hostId;

    public OmpHostArtifactRepositoryOperatorStateTests()
    {
        try
        {
            _repository = new OmpHostArtifactRepository(_database.CreateFactory());
            _hostId = _database.InsertHost(HostKey);
            _database.CreateMaintenanceFindingsTable();
            Execute("""
                CREATE TABLE omp.ModuleDefinitionDocuments
                (
                    ModuleDefinitionDocumentId int NOT NULL PRIMARY KEY,
                    ModuleKey nvarchar(100) NOT NULL,
                    DefinitionJson nvarchar(max) NOT NULL,
                    IsApplied bit NOT NULL DEFAULT(0),
                    AppliedUtc datetime2(3) NULL,
                    UpdatedUtc datetime2(3) NULL
                );
                CREATE TABLE omp.Modules
                (
                    ModuleId int IDENTITY(1,1) NOT NULL PRIMARY KEY,
                    ModuleKey nvarchar(100) NOT NULL,
                    DisplayName nvarchar(200) NOT NULL,
                    ModuleType nvarchar(50) NOT NULL,
                    SchemaName nvarchar(128) NULL,
                    Description nvarchar(500) NULL,
                    SortOrder int NOT NULL,
                    IsEnabled bit NOT NULL,
                    UpdatedUtc datetime2(3) NULL
                );
                CREATE TABLE omp.Apps
                (
                    AppId int IDENTITY(1,1) NOT NULL PRIMARY KEY,
                    ModuleId int NOT NULL,
                    AppKey nvarchar(100) NOT NULL,
                    DisplayName nvarchar(200) NOT NULL,
                    AppType nvarchar(50) NOT NULL,
                    AllowMultipleActiveInstances bit NOT NULL,
                    Description nvarchar(500) NULL,
                    SortOrder int NOT NULL,
                    IsEnabled bit NOT NULL,
                    UpdatedUtc datetime2(3) NULL
                );
                ALTER TABLE omp.Artifacts ADD AppId int NULL, Version nvarchar(50) NULL,
                    TargetName nvarchar(200) NULL, Sha256 nvarchar(128) NULL;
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
                    UpdatedUtc datetime2(3) NULL;
                """);
        }
        catch
        {
            _database.Dispose();
            throw;
        }
    }

    public void Dispose() => _database.Dispose();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ApplyDefinition_SeedsTheEnabledStateAndKeepsTheOperatorsChange(bool definitionState)
    {
        await ApplyDefinitionAsync(1, "First name", definitionState);
        Assert.Equal(("First name", definitionState), ReadNameAndState("omp.Modules"));
        Assert.Equal(("First name", definitionState), ReadNameAndState("omp.Apps"));

        Execute("UPDATE omp.Modules SET IsEnabled = 1 - IsEnabled; UPDATE omp.Apps SET IsEnabled = 1 - IsEnabled;");
        await ApplyDefinitionAsync(2, "Second name", definitionState);

        Assert.Equal(("Second name", !definitionState), ReadNameAndState("omp.Modules"));
        Assert.Equal(("Second name", !definitionState), ReadNameAndState("omp.Apps"));
    }

    [Fact]
    public async Task ApplyLatestModuleArtifacts_IgnoresANewerPackageThatCannotRunTheApp()
    {
        const int workerArtifactId = 10;
        await ApplyDefinitionAsync(1, "Worker", isEnabled: true);
        var appId = Convert.ToInt32(Scalar("SELECT AppId FROM omp.Apps;"));
        InsertArtifact(workerArtifactId, "worker", "1.0.0", appId);
        InsertArtifact(11, "channel-type", "2.0.0", appId);
        var appInstanceId = _database.InsertAppInstanceForApp(appId, artifactId: null);

        await _repository.ApplyLatestModuleArtifactsAsync(ModuleKey, CancellationToken.None);

        Assert.Equal(workerArtifactId, _database.GetAppInstanceArtifactId(appInstanceId));
    }

    [Fact]
    public async Task ClaimJob_WhenAnotherJobHasExpired_ReleasesOnlyTheFindingsQueuedForIt()
    {
        var expiredJobId = InsertRunningJob(leaseMinutes: -5);
        var runningJobId = InsertRunningJob(leaseMinutes: 5);
        var queued = InsertFinding("queued", MaintenanceFindingStatuses.CleanupQueued, expiredJobId);
        var cleaned = InsertFinding("cleaned", MaintenanceFindingStatuses.Cleaned, expiredJobId);
        var otherJobs = InsertFinding("other", MaintenanceFindingStatuses.CleanupQueued, runningJobId);

        var claimed = await _repository.TryClaimNextHostAgentJobAsync(HostKey, "OMP.HostAgent.Test", 60, CancellationToken.None);

        Assert.Null(claimed);
        Assert.Equal(
            HostAgentJobStatuses.Failed,
            (byte)Scalar("SELECT Status FROM omp.HostAgentJobs WHERE HostAgentJobId = @id;", new SqlParameter("@id", expiredJobId)));
        Assert.Equal(MaintenanceFindingStatuses.Failed, FindingStatus(queued));
        Assert.Equal(MaintenanceFindingStatuses.Cleaned, FindingStatus(cleaned));
        Assert.Equal(MaintenanceFindingStatuses.CleanupQueued, FindingStatus(otherJobs));
    }

    [Fact]
    public async Task ReleaseQueuedCleanupFindings_LeavesAFindingThatAnotherJobHasTakenOver()
    {
        var endedJobId = InsertRunningJob(leaseMinutes: 5);
        var newJobId = InsertRunningJob(leaseMinutes: 5);
        var own = InsertFinding("own", MaintenanceFindingStatuses.CleanupQueued, endedJobId);
        var unreferenced = InsertFinding("unreferenced", MaintenanceFindingStatuses.CleanupQueued, cleanupJobId: null);
        var takenOver = InsertFinding("taken-over", MaintenanceFindingStatuses.CleanupQueued, newJobId);
        var unrelated = InsertFinding("unrelated", MaintenanceFindingStatuses.CleanupQueued, cleanupJobId: null);

        await _repository.ReleaseQueuedCleanupFindingsAsync(
            endedJobId, [own, unreferenced, takenOver], "The job ended.", CancellationToken.None);

        Assert.Equal(MaintenanceFindingStatuses.Failed, FindingStatus(own));
        Assert.Equal(MaintenanceFindingStatuses.Failed, FindingStatus(unreferenced));
        Assert.Equal(MaintenanceFindingStatuses.CleanupQueued, FindingStatus(takenOver));
        Assert.Equal(MaintenanceFindingStatuses.CleanupQueued, FindingStatus(unrelated));
    }

    [Fact]
    public void CoreSeedScript_GetsTheExistingPrincipalType()
    {
        const string script = """
            DECLARE @BootstrapPortalAdminPrincipal nvarchar(256) = N'__BOOTSTRAP_PORTAL_ADMIN_PRINCIPAL__';
            DECLARE @BootstrapPortalAdminPrincipalType nvarchar(50) = N'ADUser';
            """;

        var patched = OmpHostArtifactRepository.ApplyBootstrapPortalAdminPrincipal(script, @"CONTOSO\OMP Portal Admins", "ADGroup");

        Assert.Contains(@"DECLARE @BootstrapPortalAdminPrincipal nvarchar(256) = N'CONTOSO\OMP Portal Admins';", patched, StringComparison.Ordinal);
        Assert.Contains("DECLARE @BootstrapPortalAdminPrincipalType nvarchar(50) = N'ADGroup';", patched, StringComparison.Ordinal);
        Assert.DoesNotContain("N'ADUser'", patched, StringComparison.Ordinal);
    }

    private async Task ApplyDefinitionAsync(int documentId, string displayName, bool isEnabled)
    {
        var definition = JsonSerializer.Serialize(new
        {
            module = new { displayName, isEnabled },
            apps = new[] { new { appKey = AppKey, displayName, appType = "Worker", isEnabled } }
        });
        Execute(
            "INSERT omp.ModuleDefinitionDocuments(ModuleDefinitionDocumentId, ModuleKey, DefinitionJson) VALUES(@id, @key, @json);",
            new SqlParameter("@id", documentId),
            new SqlParameter("@key", ModuleKey),
            new SqlParameter("@json", definition));
        await _repository.ApplyImportedModuleDefinitionAsync(documentId, CancellationToken.None);
    }

    private (string DisplayName, bool IsEnabled) ReadNameAndState(string table)
    {
        using var connection = new SqlConnection(_database.ConnectionString);
        connection.Open();
        using var command = new SqlCommand($"SELECT DisplayName, IsEnabled FROM {table};", connection);
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        return (reader.GetString(0), reader.GetBoolean(1));
    }

    private void InsertArtifact(int artifactId, string packageType, string version, int appId)
        => Execute(
            "INSERT omp.Artifacts(ArtifactId, PackageType, IsEnabled, AppId, Version, Sha256) VALUES(@id, @type, 1, @app, @version, N'00');",
            new SqlParameter("@id", artifactId),
            new SqlParameter("@type", packageType),
            new SqlParameter("@app", appId),
            new SqlParameter("@version", version));

    private long InsertRunningJob(int leaseMinutes)
        => Convert.ToInt64(Scalar(
            """
            INSERT omp.HostAgentJobs(HostId, JobType, Status, AttemptCount, MaxAttempts, LeaseUntilUtc, LeaseToken)
            VALUES(@host, @type, @status, 3, 3, DATEADD(minute, @lease, SYSUTCDATETIME()), NEWID());
            SELECT CAST(SCOPE_IDENTITY() AS bigint);
            """,
            new SqlParameter("@host", _hostId),
            new SqlParameter("@type", HostAgentJobTypes.MaintenanceCleanup),
            new SqlParameter("@status", HostAgentJobStatuses.Running),
            new SqlParameter("@lease", leaseMinutes)));

    private long InsertFinding(string key, byte status, long? cleanupJobId)
    {
        var findingId = _database.InsertMaintenanceFinding(key, _hostId);
        Execute(
            "UPDATE omp.MaintenanceFindings SET Status = @status, CleanupHostAgentJobId = @job WHERE MaintenanceFindingId = @id;",
            new SqlParameter("@status", status),
            new SqlParameter("@job", (object?)cleanupJobId ?? DBNull.Value),
            new SqlParameter("@id", findingId));
        return findingId;
    }

    private byte FindingStatus(long findingId)
        => (byte)Scalar(
            "SELECT Status FROM omp.MaintenanceFindings WHERE MaintenanceFindingId = @id;",
            new SqlParameter("@id", findingId));

    private object Scalar(string sql, params SqlParameter[] parameters)
    {
        using var connection = new SqlConnection(_database.ConnectionString);
        connection.Open();
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddRange(parameters);
        return command.ExecuteScalar()!;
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
