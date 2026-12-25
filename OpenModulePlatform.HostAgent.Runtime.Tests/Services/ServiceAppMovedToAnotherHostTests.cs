using Microsoft.Data.SqlClient;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

/// <summary>
/// A service app instance that is placed on another host must be removed from the host it left,
/// and only from that host.
/// </summary>
public sealed class ServiceAppMovedToAnotherHostTests : IDisposable
{
    private const string OldHostKey = "old-host";
    private const string NewHostKey = "new-host";

    private readonly OmpHostArtifactRepositoryTestDatabase _database = new();
    private readonly OmpHostArtifactRepository _repository;
    private readonly Guid _oldHostId;
    private readonly Guid _newHostId;

    public ServiceAppMovedToAnotherHostTests()
    {
        try
        {
            _repository = new OmpHostArtifactRepository(_database.CreateFactory());
            _oldHostId = _database.InsertHost(OldHostKey);
            _newHostId = _database.InsertHost(NewHostKey);
            var appInstanceId = _database.InsertAppInstance(Guid.NewGuid(), "service-app", _newHostId);
            Execute("""
                ALTER TABLE omp.AppInstances ADD TargetHostTemplateId int NULL, InstallPath nvarchar(500) NULL,
                    InstallationName nvarchar(150) NULL, SortOrder int NOT NULL DEFAULT(0);
                ALTER TABLE omp.HostAppDeploymentStates ADD LastCheckedUtc datetime2(3) NULL,
                    UpdatedUtc datetime2(3) NULL, LastError nvarchar(max) NULL, LastWarning nvarchar(max) NULL;
                CREATE TABLE omp.HostDeploymentAssignments(HostId uniqueidentifier, HostTemplateId int, IsActive bit);
                UPDATE omp.Artifacts SET PackageType = N'service-app';
                """);
            // Both hosts have deployed the instance: the old one before the move, the new one after it.
            Execute(
                @"INSERT omp.HostAppDeploymentStates(HostId, AppInstanceId, RuntimeName, TargetPath)
SELECT HostId, @app, N'test-service', N'C:\services\test' FROM omp.Hosts;",
                new SqlParameter("@app", appInstanceId));
        }
        catch
        {
            _database.Dispose();
            throw;
        }
    }

    public void Dispose() => _database.Dispose();

    [Theory]
    [InlineData(true, true, 1)]
    [InlineData(true, false, 1)]
    [InlineData(true, true, 2)]
    [InlineData(false, true, 1)]
    public async Task OldHost_IsToldToRemoveTheService(bool isEnabled, bool isAllowed, int desiredState)
    {
        Execute(
            "UPDATE omp.AppInstances SET IsEnabled = @enabled, IsAllowed = @allowed, DesiredState = @state;",
            new SqlParameter("@enabled", isEnabled),
            new SqlParameter("@allowed", isAllowed),
            new SqlParameter("@state", desiredState));

        var candidate = Assert.Single(
            await _repository.GetDisabledServiceAppServicesAsync(OldHostKey, 100, CancellationToken.None));

        Assert.Equal(0, (int)candidate.DesiredState);
    }

    [Fact]
    public async Task NewHost_KeepsTheService()
        => Assert.Empty(await _repository.GetDisabledServiceAppServicesAsync(NewHostKey, 100, CancellationToken.None));

    [Fact]
    public async Task TemplatePlacement_RemovesOnlyFromTheHostWithoutAnActiveAssignment()
    {
        Execute(
            """
            UPDATE omp.AppInstances SET HostId = NULL, TargetHostTemplateId = 1;
            INSERT omp.HostDeploymentAssignments(HostId, HostTemplateId, IsActive) VALUES(@old, 1, 0), (@new, 1, 1);
            """,
            new SqlParameter("@old", _oldHostId),
            new SqlParameter("@new", _newHostId));

        Assert.Single(await _repository.GetDisabledServiceAppServicesAsync(OldHostKey, 100, CancellationToken.None));
        Assert.Empty(await _repository.GetDisabledServiceAppServicesAsync(NewHostKey, 100, CancellationToken.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemovalResult_DeletesOnlyTheOldHostsRecordWhileTheInstanceIsElsewhere(bool movedBack)
    {
        var candidate = Assert.Single(
            await _repository.GetDisabledServiceAppServicesAsync(OldHostKey, 100, CancellationToken.None));
        if (movedBack)
        {
            Execute("UPDATE omp.AppInstances SET HostId = @old;", new SqlParameter("@old", _oldHostId));
        }

        await _repository.PublishInactiveServiceAppResultAsync(OldHostKey, candidate, removed: true, CancellationToken.None);

        Assert.Equal(movedBack ? 1 : 0, CountDeploymentStates(_oldHostId));
        Assert.Equal(1, CountDeploymentStates(_newHostId));
    }

    private int CountDeploymentStates(Guid hostId)
    {
        using var connection = new SqlConnection(_database.ConnectionString);
        connection.Open();
        using var command = new SqlCommand("SELECT COUNT(1) FROM omp.HostAppDeploymentStates WHERE HostId = @host;", connection);
        command.Parameters.AddWithValue("@host", hostId);
        return (int)command.ExecuteScalar()!;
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
