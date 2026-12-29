using OpenModulePlatform.Portal.Services;

namespace OpenModulePlatform.Portal.Tests.Services;

/// <summary>
/// The HostAgent artifact has no app or worker instance. It is in use because a host's desired
/// state or an enabled host requirement points to it, and both the package export and the
/// compatibility check must count those references.
/// </summary>
public sealed class OmpAdminRepositoryHostArtifactReferenceTests
    : IClassFixture<HostArtifactReferenceTestFixture>
{
    private readonly HostArtifactReferenceTestFixture _fixture;
    private readonly OmpAdminRepository _repository;

    public OmpAdminRepositoryHostArtifactReferenceTests(HostArtifactReferenceTestFixture fixture)
    {
        _fixture = fixture;
        _repository = fixture.CreatePortalRepository();
    }

    [Fact]
    public async Task Current_packages_include_only_the_artifacts_that_hosts_reference()
    {
        var seed = await _fixture.SeedAsync();

        var packages = await _repository.GetModuleArtifactPackagesAsync(
            seed.ModuleKey,
            includeAllVersions: false,
            CancellationToken.None);

        Assert.Equal(
            [seed.DesiredArtifactId, seed.RequiredArtifactId],
            packages.Select(row => row.ArtifactId).Order());
    }

    [Fact]
    public async Task Current_references_name_the_host_reference_that_uses_the_artifact()
    {
        var seed = await _fixture.SeedAsync();

        var references = await _repository.GetCurrentArtifactReferencesForModuleAsync(
            seed.ModuleKey,
            CancellationToken.None);

        Assert.Equal(2, references.Count);
        var desired = Assert.Single(references, row => row.ArtifactId == seed.DesiredArtifactId);
        Assert.Equal("HostAgent desired state", desired.ReferenceKind);
        Assert.Equal(seed.HostId, Guid.Parse(desired.ReferenceKey));
        var required = Assert.Single(references, row => row.ArtifactId == seed.RequiredArtifactId);
        Assert.Equal("Host requirement", required.ReferenceKind);
    }
}

public sealed class HostArtifactReferenceTestFixture() : CoreSchemaTestDatabase("HostArtifactReference")
{
    public OmpAdminRepository CreatePortalRepository() => new(CreateConnectionFactory());

    /// <summary>
    /// Seeds a module of its own with five HostAgent versions: one desired by a host, one in an
    /// enabled host requirement, one in a disabled requirement, one in a disabled desired state
    /// and one that nothing references.
    /// </summary>
    public async Task<Seed> SeedAsync()
    {
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var moduleKey = "host_ref_" + suffix;
        var hostId = Guid.NewGuid();
        var appId = await ScalarAsync<int>(
            @"
INSERT INTO omp.Modules (ModuleKey, DisplayName, ModuleType, SchemaName)
VALUES (@moduleKey, @moduleKey, N'core', N'omp');
INSERT INTO omp.Apps (ModuleId, AppKey, DisplayName, AppType)
VALUES (CAST(SCOPE_IDENTITY() AS int), N'host_agent', N'HostAgent', N'HostAgent');
SELECT CAST(SCOPE_IDENTITY() AS int);",
            ("@moduleKey", moduleKey));
        var desiredArtifactId = await InsertArtifactAsync(appId, "1.0.0");
        var requiredArtifactId = await InsertArtifactAsync(appId, "1.0.1");
        var disabledArtifactId = await InsertArtifactAsync(appId, "1.0.2");
        await InsertArtifactAsync(appId, "1.0.3");
        var retiredArtifactId = await InsertArtifactAsync(appId, "1.0.4");

        await ExecuteAsync(
            @"
DECLARE @instanceId uniqueidentifier = NEWID();
DECLARE @retiredHostId uniqueidentifier = NEWID();
INSERT INTO omp.Instances (InstanceId, InstanceKey, DisplayName) VALUES (@instanceId, @hostKey, @hostKey);
INSERT INTO omp.Hosts (HostId, InstanceId, HostKey) VALUES (@hostId, @instanceId, @hostKey);
INSERT INTO omp.Hosts (HostId, InstanceId, HostKey) VALUES (@retiredHostId, @instanceId, CONCAT(@hostKey, N'-retired'));
INSERT INTO omp.HostAgentDesiredStates (HostId, ArtifactId, IsEnabled)
VALUES (@hostId, @desiredArtifactId, 1), (@retiredHostId, @retiredArtifactId, 0);
INSERT INTO omp.HostArtifactRequirements (HostId, ArtifactId, RequirementKey, IsEnabled)
VALUES (@hostId, @requiredArtifactId, N'enabled', 1),
       (@hostId, @disabledArtifactId, N'disabled', 0);",
            ("@hostKey", "host-ref-" + suffix),
            ("@hostId", hostId),
            ("@desiredArtifactId", desiredArtifactId),
            ("@requiredArtifactId", requiredArtifactId),
            ("@disabledArtifactId", disabledArtifactId),
            ("@retiredArtifactId", retiredArtifactId));

        return new Seed(moduleKey, hostId, desiredArtifactId, requiredArtifactId);
    }

    private Task<int> InsertArtifactAsync(int appId, string version)
        => ScalarAsync<int>(
            @"
INSERT INTO omp.Artifacts (AppId, Version, PackageType, TargetName, RelativePath)
VALUES (@appId, @version, N'host-agent', N'host-agent', CONCAT(N'host-agent/', @version));
SELECT CAST(SCOPE_IDENTITY() AS int);",
            ("@appId", appId),
            ("@version", version));

    public sealed record Seed(string ModuleKey, Guid HostId, int DesiredArtifactId, int RequiredArtifactId);
}
