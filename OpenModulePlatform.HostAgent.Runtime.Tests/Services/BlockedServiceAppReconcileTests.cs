using Microsoft.Data.SqlClient;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

/// <summary>
/// A service app instance that is no longer allowed must reach the HostAgent as stop-and-retain,
/// and the acknowledgement must match the state that was read.
/// </summary>
public sealed class BlockedServiceAppReconcileTests : IDisposable
{
    private const string HostKey = "service-host";

    private readonly OmpHostArtifactRepositoryTestDatabase _database = new();
    private readonly OmpHostArtifactRepository _repository;

    public BlockedServiceAppReconcileTests()
    {
        try
        {
            _repository = new OmpHostArtifactRepository(_database.CreateFactory());
            var hostId = _database.InsertHost(HostKey);
            var appInstanceId = _database.InsertAppInstance(Guid.NewGuid(), "service-app", hostId);
            Execute("""
                ALTER TABLE omp.AppInstances ADD TargetHostTemplateId int NULL, InstallPath nvarchar(500) NULL,
                    InstallationName nvarchar(150) NULL, SortOrder int NOT NULL DEFAULT(0);
                ALTER TABLE omp.HostAppDeploymentStates ADD LastCheckedUtc datetime2(3) NULL,
                    UpdatedUtc datetime2(3) NULL, LastError nvarchar(max) NULL, LastWarning nvarchar(max) NULL;
                CREATE TABLE omp.HostDeploymentAssignments(HostId uniqueidentifier, HostTemplateId int, IsActive bit);
                UPDATE omp.Artifacts SET PackageType = N'service-app';
                """);
            Execute(
                @"INSERT omp.HostAppDeploymentStates(HostId, AppInstanceId, RuntimeName, TargetPath) VALUES(@host, @app, N'test-service', N'C:\services\test');",
                new SqlParameter("@host", hostId),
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
    [InlineData(true, false, 1, 2)]
    [InlineData(true, false, 2, 2)]
    [InlineData(true, false, 0, 0)]
    [InlineData(false, false, 1, 1)]
    [InlineData(true, true, 2, 2)]
    public async Task InactiveInstance_IsReturnedWithTheStateToApply(
        bool isEnabled, bool isAllowed, int desiredState, int expectedState)
    {
        SetInstance(isEnabled, isAllowed, desiredState);

        var candidate = Assert.Single(
            await _repository.GetDisabledServiceAppServicesAsync(HostKey, 100, CancellationToken.None));

        Assert.Equal(isEnabled, candidate.IsEnabled);
        Assert.Equal(expectedState, (int)candidate.DesiredState);
    }

    [Fact]
    public async Task ActiveInstance_IsNotReturned()
        => Assert.Empty(await _repository.GetDisabledServiceAppServicesAsync(HostKey, 100, CancellationToken.None));

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 2)]
    public async Task StopAcknowledgement_AppliesOnlyWhileTheInstanceIsStillBlocked(bool allowedAgain, int expectedDeploymentState)
    {
        SetInstance(isEnabled: true, isAllowed: false, desiredState: 1);
        var candidate = Assert.Single(
            await _repository.GetDisabledServiceAppServicesAsync(HostKey, 100, CancellationToken.None));
        if (allowedAgain)
        {
            SetInstance(isEnabled: true, isAllowed: true, desiredState: 1);
        }

        await _repository.PublishInactiveServiceAppResultAsync(HostKey, candidate, removed: false, CancellationToken.None);

        using var connection = new SqlConnection(_database.ConnectionString);
        connection.Open();
        using var command = new SqlCommand("SELECT DeploymentState FROM omp.HostAppDeploymentStates;", connection);
        Assert.Equal(expectedDeploymentState, Convert.ToInt32(command.ExecuteScalar()));
    }

    private void SetInstance(bool isEnabled, bool isAllowed, int desiredState)
        => Execute(
            "UPDATE omp.AppInstances SET IsEnabled = @enabled, IsAllowed = @allowed, DesiredState = @state;",
            new SqlParameter("@enabled", isEnabled),
            new SqlParameter("@allowed", isAllowed),
            new SqlParameter("@state", desiredState));

    private void Execute(string sql, params SqlParameter[] parameters)
    {
        using var connection = new SqlConnection(_database.ConnectionString);
        connection.Open();
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddRange(parameters);
        command.ExecuteNonQuery();
    }
}
