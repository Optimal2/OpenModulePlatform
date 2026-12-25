using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using OpenModulePlatform.TestSupport;

namespace OpenModulePlatform.Portal.Tests.Services;

/// <summary>
/// The Portal and Auth initialize scripts run again on a live installation when a module
/// definition is imported or repaired. These tests run the shipped scripts repeatedly and check
/// that a rerun keeps what an operator has changed.
/// </summary>
public sealed class PortalAndAuthSeedRerunTests(PortalAndAuthSeedRerunTestFixture fixture)
    : IClassFixture<PortalAndAuthSeedRerunTestFixture>
{
    private const string FirstAdmin = @"CONTOSO\first.admin";
    private const string SamplePrincipal = @"DOMAIN\UserOrGroup";

    [Theory]
    [InlineData("OpenModulePlatform.Portal", "2-initialize-omp-portal.sql", "omp_portal", "", "portal")]
    [InlineData("OpenModulePlatform.Auth", "2-initialize-omp-auth.sql", "omp_auth", "auth", "auth")]
    public async Task Initialize_RunAgain_KeepsOperatorStateRouteAndPlacement(
        string projectFolder,
        string fileName,
        string key,
        string routePath,
        string installationName)
    {
        await fixture.SeedInstanceAsync();
        await fixture.RunInitializeAsync(projectFolder, fileName, FirstAdmin);

        Assert.Equal(
            $"enabled:111|host:|state:111|route:{routePath},{installationName}|template:,,1,{routePath},{installationName}",
            await fixture.ReadStateAsync(key));

        await fixture.ExecuteAsync(
            @"
UPDATE omp.Modules SET IsEnabled = 0 WHERE ModuleKey = @key;
UPDATE omp.Apps SET IsEnabled = 0 WHERE AppKey = @key;
UPDATE omp.ModuleInstances SET IsEnabled = 0 WHERE ModuleInstanceKey = @key;
UPDATE omp.AppInstances
SET IsEnabled = 0,
    IsAllowed = 0,
    DesiredState = 0,
    RoutePath = N'operator-route',
    InstallationName = N'operator-app',
    HostId = (SELECT HostId FROM omp.Hosts WHERE HostKey = N'operator-host')
WHERE AppInstanceKey = @key;
UPDATE omp.InstanceTemplateAppInstances
SET DesiredState = 0,
    RoutePath = N'operator-route',
    InstallationName = N'operator-app',
    InstanceTemplateHostId = (SELECT InstanceTemplateHostId FROM omp.InstanceTemplateHosts WHERE HostKey = N'operator-host')
WHERE AppInstanceKey = @key;",
            ("@key", key));

        await fixture.RunInitializeAsync(projectFolder, fileName, FirstAdmin);

        Assert.Equal(
            "enabled:000|host:operator-host|state:000|route:operator-route,operator-app|template:operator-host,,0,operator-route,operator-app",
            await fixture.ReadStateAsync(key));

        // Placement on a host role is kept too, and a missing route or name is filled in.
        await fixture.ExecuteAsync(
            @"
UPDATE omp.AppInstances SET RoutePath = NULL, InstallationName = N'' WHERE AppInstanceKey = @key;
UPDATE omp.InstanceTemplateAppInstances
SET InstanceTemplateHostId = NULL,
    TargetHostTemplateId = (SELECT HostTemplateId FROM omp.HostTemplates WHERE TemplateKey = N'seed-rerun-role')
WHERE AppInstanceKey = @key;",
            ("@key", key));

        await fixture.RunInitializeAsync(projectFolder, fileName, FirstAdmin);

        Assert.Equal(
            $"enabled:000|host:operator-host|state:000|route:{routePath},{installationName}|template:,seed-rerun-role,0,operator-route,operator-app",
            await fixture.ReadStateAsync(key));
    }

    [Fact]
    public async Task PortalInitialize_AddsTheBootstrapAdministratorOnlyWhileNoRealAdministratorExists()
    {
        await fixture.SeedInstanceAsync();
        await fixture.ReplacePortalAdminsAsync(null, null);

        await RunPortalInitializeAsync(FirstAdmin);
        await RunPortalInitializeAsync(FirstAdmin);
        Assert.Equal($"ADUser|{FirstAdmin}", await fixture.ReadPortalAdminsAsync());

        // A removed administrator is not restored.
        await fixture.ReplacePortalAdminsAsync("ADGroup", @"CONTOSO\OMP Admins");
        await RunPortalInitializeAsync(FirstAdmin);
        Assert.Equal(@"ADGroup|CONTOSO\OMP Admins", await fixture.ReadPortalAdminsAsync());

        // The sample value is not stored a second time as a user, and does not block the real one.
        await fixture.ReplacePortalAdminsAsync("ADGroup", SamplePrincipal);
        await RunPortalInitializeAsync(SamplePrincipal);
        Assert.Equal($"ADGroup|{SamplePrincipal}", await fixture.ReadPortalAdminsAsync());
        await RunPortalInitializeAsync(FirstAdmin);
        Assert.Equal(
            $"ADGroup|{SamplePrincipal},ADUser|{FirstAdmin}",
            await fixture.ReadPortalAdminsAsync());
    }

    private Task RunPortalInitializeAsync(string principal)
        => fixture.RunInitializeAsync("OpenModulePlatform.Portal", "2-initialize-omp-portal.sql", principal);
}

public sealed class PortalAndAuthSeedRerunTestFixture() : CoreSchemaTestDatabase("PortalAuthSeedRerun")
{
    public Task SeedInstanceAsync() => ExecuteAsync(
        @"
IF NOT EXISTS (SELECT 1 FROM omp.Roles WHERE Name = N'PortalAdmins')
    INSERT INTO omp.Roles(Name, Description) VALUES(N'PortalAdmins', N'Portal administrators');

IF NOT EXISTS (SELECT 1 FROM omp.Instances WHERE InstanceKey = N'default')
BEGIN
    INSERT INTO omp.InstanceTemplates(TemplateKey, DisplayName) VALUES(N'seed-rerun', N'Seed rerun');
    DECLARE @templateId int = CAST(SCOPE_IDENTITY() AS int);
    INSERT INTO omp.HostTemplates(TemplateKey, DisplayName) VALUES(N'seed-rerun-role', N'Seed rerun role');
    DECLARE @hostTemplateId int = CAST(SCOPE_IDENTITY() AS int);
    INSERT INTO omp.InstanceTemplateHosts(InstanceTemplateId, HostTemplateId, HostKey)
    VALUES(@templateId, @hostTemplateId, N'operator-host');
    DECLARE @instanceId uniqueidentifier = NEWID();
    INSERT INTO omp.Instances(InstanceId, InstanceKey, DisplayName, InstanceTemplateId)
    VALUES(@instanceId, N'default', N'Default', @templateId);
    INSERT INTO omp.Hosts(HostId, InstanceId, HostKey) VALUES(NEWID(), @instanceId, N'operator-host');
END;");

    public Task<string> ReadStateAsync(string key) => ScalarAsync<string>(
        @"
SELECT CONCAT(
    N'enabled:', m.IsEnabled, a.IsEnabled, mi.IsEnabled,
    N'|host:', h.HostKey,
    N'|state:', ai.IsEnabled, ai.IsAllowed, ai.DesiredState,
    N'|route:', ai.RoutePath, N',', ai.InstallationName,
    N'|template:', templateHost.HostKey, N',', hostRole.TemplateKey, N',', templateApp.DesiredState, N',',
    templateApp.RoutePath, N',', templateApp.InstallationName)
FROM omp.Modules m
INNER JOIN omp.Apps a ON a.ModuleId = m.ModuleId
INNER JOIN omp.ModuleInstances mi ON mi.ModuleId = m.ModuleId
INNER JOIN omp.AppInstances ai ON ai.ModuleInstanceId = mi.ModuleInstanceId
INNER JOIN omp.InstanceTemplateModuleInstances templateModule ON templateModule.ModuleId = m.ModuleId
INNER JOIN omp.InstanceTemplateAppInstances templateApp
    ON templateApp.InstanceTemplateModuleInstanceId = templateModule.InstanceTemplateModuleInstanceId
LEFT JOIN omp.Hosts h ON h.HostId = ai.HostId
LEFT JOIN omp.InstanceTemplateHosts templateHost ON templateHost.InstanceTemplateHostId = templateApp.InstanceTemplateHostId
LEFT JOIN omp.HostTemplates hostRole ON hostRole.HostTemplateId = templateApp.TargetHostTemplateId
WHERE m.ModuleKey = @key;",
        ("@key", key));

    public Task<string> ReadPortalAdminsAsync() => ScalarAsync<string>(
        @"
SELECT STRING_AGG(CONCAT(rp.PrincipalType, N'|', rp.Principal), N',') WITHIN GROUP (ORDER BY rp.PrincipalType, rp.Principal)
FROM omp.RolePrincipals rp
INNER JOIN omp.Roles r ON r.RoleId = rp.RoleId
WHERE r.Name = N'PortalAdmins';");

    /// <summary>Leaves the role empty when no principal is given.</summary>
    public Task ReplacePortalAdminsAsync(string? principalType, string? principal) => ExecuteAsync(
        @"
DELETE rp
FROM omp.RolePrincipals rp
INNER JOIN omp.Roles r ON r.RoleId = rp.RoleId
WHERE r.Name = N'PortalAdmins';

IF @principal IS NOT NULL
    INSERT INTO omp.RolePrincipals(RoleId, PrincipalType, Principal)
    SELECT RoleId, @principalType, @principal FROM omp.Roles WHERE Name = N'PortalAdmins';",
        ("@principalType", principalType),
        ("@principal", principal));

    public async Task RunInitializeAsync(string projectFolder, string fileName, string bootstrapPrincipal)
    {
        // The shipped scripts name the default database; run them against the test database.
        var script = Regex.Replace(
            OmpRepositoryFiles.ReadRepositoryTextFile(projectFolder, "sql", fileName),
            @"^\s*USE\s+\[OpenModulePlatform\]\s*;\s*\r?\n\s*GO\s*(?:--.*)?\s*(?:\r?\n)?",
            string.Empty,
            RegexOptions.IgnoreCase | RegexOptions.Multiline);
        Assert.DoesNotMatch(new Regex(@"^\s*USE\s", RegexOptions.IgnoreCase | RegexOptions.Multiline), script);

        // Patched the way the installer does it. The Auth script has no such declaration.
        script = script.Replace(
            "DECLARE @BootstrapPortalAdminPrincipal nvarchar(256) = N'__BOOTSTRAP_PORTAL_ADMIN_PRINCIPAL__';",
            $"DECLARE @BootstrapPortalAdminPrincipal nvarchar(256) = N'{bootstrapPrincipal}';",
            StringComparison.Ordinal);

        // One connection for the whole file: the scripts set session options that later batches need.
        await using var conn = new SqlConnection(ConnectionString);
        await conn.OpenAsync();
        foreach (var batch in Regex.Split(script, @"^\s*GO\s*$", RegexOptions.Multiline)
                     .Where(static batch => !string.IsNullOrWhiteSpace(batch)))
        {
            await using var cmd = new SqlCommand(batch, conn);
            await cmd.ExecuteNonQueryAsync();
        }
    }
}
