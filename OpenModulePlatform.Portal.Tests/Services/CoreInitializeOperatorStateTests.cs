using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using OpenModulePlatform.TestSupport;

namespace OpenModulePlatform.Portal.Tests.Services;

public sealed class CoreInitializeOperatorStateFixture : TemplateMaterializationTestFixture
{
    public CoreInitializeOperatorStateFixture()
        : base("CoreInitializeOperatorState")
    {
    }
}

/// <summary>
/// Runs the real core initialization script (sql/2-initialize-openmoduleplatform.sql)
/// repeatedly, the way installs, upgrades and imports do, and checks that a rerun
/// adds what is missing without undoing what an operator has changed. Every test
/// runs inside a transaction that is rolled back, so each starts from an empty
/// core schema.
/// </summary>
public sealed class CoreInitializeOperatorStateTests(CoreInitializeOperatorStateFixture fixture)
    : IClassFixture<CoreInitializeOperatorStateFixture>, IAsyncLifetime
{
    private const string FirstAdmin = @"CONTOSO\first.admin";
    private const string SecondAdmin = @"CONTOSO\second.admin";
    private const string FirstHost = "host-a";
    private const string SecondHost = "host-b";

    private readonly SqlConnection _connection = new(fixture.ConnectionString);
    private SqlTransaction? _transaction;

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        _transaction = (SqlTransaction)await _connection.BeginTransactionAsync();
    }

    public async Task DisposeAsync()
    {
        if (_transaction is not null)
        {
            await _transaction.DisposeAsync();
        }

        await _connection.DisposeAsync();
    }

    [Fact]
    public async Task ConfiguredHostKey_IsRegisteredWhenAnotherHostAlreadyExists()
    {
        await RunInstallerAsync(FirstAdmin, FirstHost);
        await RunInstallerAsync(FirstAdmin, SecondHost);

        Assert.Equal(
            [FirstHost, SecondHost],
            await ReadStringsAsync("SELECT HostKey FROM omp.Hosts WHERE IsEnabled = 1 ORDER BY HostKey;"));
        Assert.Equal(
            ["default-host", "IISHost", "ServiceHost"],
            await ReadStringsAsync(
                """
                SELECT ht.TemplateKey
                FROM omp.HostDeploymentAssignments hda
                INNER JOIN omp.Hosts h ON h.HostId = hda.HostId
                INNER JOIN omp.HostTemplates ht ON ht.HostTemplateId = hda.HostTemplateId
                WHERE h.HostKey = N'host-b'
                  AND hda.IsActive = 1
                ORDER BY ht.TemplateKey;
                """));
        Assert.Equal(
            [SecondHost],
            await ReadStringsAsync("SELECT HostKey FROM omp.InstanceTemplateHosts WHERE HostKey = N'host-b';"));
    }

    [Fact]
    public async Task PlaceholderHost_IsNotCreatedWhenAllRealHostsAreRetired()
    {
        await RunInstallerAsync(FirstAdmin, FirstHost);
        await ExecuteAsync("UPDATE omp.Hosts SET IsEnabled = 0;");

        await RunInstallerAsync(FirstAdmin, hostKey: null);

        Assert.Equal([FirstHost], await ReadStringsAsync("SELECT HostKey FROM omp.Hosts;"));
    }

    [Fact]
    public async Task Rerun_KeepsOperatorSettingsOnTheWorkerManagerTemplateRow()
    {
        await RunInstallerAsync(FirstAdmin, FirstHost);
        Assert.Equal(["1|WorkerManager|OMP.WorkerManager|role"], await ReadWorkerManagerAsync());
        await ExecuteAsync(
            """
            UPDATE omp.InstanceTemplateAppInstances
            SET DesiredState = 0,
                InstallPath = N'CustomPath',
                InstallationName = N'Custom.WorkerManager',
                TargetHostTemplateId = NULL,
                InstanceTemplateHostId = (SELECT InstanceTemplateHostId FROM omp.InstanceTemplateHosts WHERE HostKey = N'host-a')
            WHERE AppInstanceKey = N'omp_workermanager';
            """);

        await RunInstallerAsync(FirstAdmin, FirstHost);

        Assert.Equal(["0|CustomPath|Custom.WorkerManager|host"], await ReadWorkerManagerAsync());
    }

    [Fact]
    public async Task Rerun_KeepsOperatorSettingsOnTheDefaultInstance()
    {
        await RunInstallerAsync(FirstAdmin, FirstHost);
        await ExecuteAsync(
            """
            INSERT INTO omp.InstanceTemplates(TemplateKey, DisplayName) VALUES(N'operator-template', N'Operator template');
            UPDATE omp.Instances
            SET DisplayName = N'Operator name',
                Description = N'Operator description',
                InstanceTemplateId = (SELECT InstanceTemplateId FROM omp.InstanceTemplates WHERE TemplateKey = N'operator-template')
            WHERE InstanceKey = N'default';
            """);

        await RunInstallerAsync(FirstAdmin, FirstHost);

        Assert.Equal(["Operator name|Operator description|operator-template"], await ReadDefaultInstanceAsync());
    }

    [Fact]
    public async Task Rerun_FillsInAMissingTemplateOnTheDefaultInstance()
    {
        await RunInstallerAsync(FirstAdmin, FirstHost);
        await ExecuteAsync("UPDATE omp.Instances SET InstanceTemplateId = NULL WHERE InstanceKey = N'default';");

        await RunInstallerAsync(FirstAdmin, FirstHost);

        Assert.EndsWith("|default", Assert.Single(await ReadDefaultInstanceAsync()), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Rerun_DoesNotRestoreARemovedBootstrapAdministrator()
    {
        await RunInstallerAsync(FirstAdmin, FirstHost);
        Assert.Equal([$"ADUser|{FirstAdmin}"], await ReadPortalAdminsAsync());
        await ReplacePortalAdminsAsync("ADUser", SecondAdmin);

        await RunInstallerAsync(FirstAdmin, FirstHost);

        Assert.Equal([$"ADUser|{SecondAdmin}"], await ReadPortalAdminsAsync());
    }

    [Fact]
    public async Task BootstrapAdministrator_IsInsertedAgainWhenTheRoleIsEmpty()
    {
        await RunInstallerAsync(FirstAdmin, FirstHost);
        await ExecuteAsync("DELETE FROM omp.RolePrincipals;");

        await RunInstallerAsync(FirstAdmin, FirstHost);

        Assert.Equal([$"ADUser|{FirstAdmin}"], await ReadPortalAdminsAsync());
    }

    [Fact]
    public async Task BootstrapAdministrator_IsInsertedAfterAnInstallWithTheSampleProfile()
    {
        const string samplePrincipal = @"DOMAIN\UserOrGroup";
        await RunInstallerAsync(samplePrincipal, FirstHost);

        await RunInstallerAsync(FirstAdmin, FirstHost);

        Assert.Equal(
            [$"ADUser|{FirstAdmin}", $"ADUser|{samplePrincipal}"],
            await ReadPortalAdminsAsync());
    }

    [Fact]
    public async Task InvalidBootstrapPrincipal_IsStillRejectedOnAFirstInstall()
    {
        var exception = await Assert.ThrowsAsync<SqlException>(() => RunInstallerAsync("17", FirstHost));

        Assert.Equal(51006, exception.Number);
    }

    [Theory]
    [InlineData("OmpUser", "17")]
    [InlineData("ADGroup", @"CONTOSO\OMP Admins")]
    [InlineData("ADGroup", "S-1-5-21-1000000000-1000000000-1000000000-1001")]
    public async Task RuntimeImport_ReusingTheStoredAdministratorLeavesThePrincipalsUnchanged(
        string principalType,
        string principal)
    {
        await RunInstallerAsync(FirstAdmin, FirstHost);
        await ReplacePortalAdminsAsync(principalType, principal);

        await RunRuntimeImportAsync(principalType, principal);

        Assert.Equal([$"{principalType}|{principal}"], await ReadPortalAdminsAsync());
    }

    [Fact]
    public async Task RuntimeImport_MigratesLegacyUserPrincipalsToAdUser()
    {
        const string adminGroup = @"CONTOSO\OMP Admins";
        await RunInstallerAsync(FirstAdmin, FirstHost);
        await ReplacePortalAdminsAsync("ADGroup", adminGroup);
        await ExecuteAsync(
            """
            INSERT INTO omp.Roles(Name, Description) VALUES(N'LegacyRole', N'Role with a legacy principal');
            INSERT INTO omp.RolePrincipals(RoleId, PrincipalType, Principal)
            SELECT RoleId, N'User', N'CONTOSO\legacy.user' FROM omp.Roles WHERE Name = N'LegacyRole';
            """);

        await RunRuntimeImportAsync("ADGroup", adminGroup);

        Assert.Equal([@"ADUser|CONTOSO\legacy.user"], await ReadRolePrincipalsAsync("LegacyRole"));
    }

    /// <summary>Patches the literals the way the installer does from the host profile.</summary>
    private Task RunInstallerAsync(string principal, string? hostKey)
    {
        var sql = PatchPrincipal(ReadInitializeScript(), principal);
        if (hostKey is not null)
        {
            sql = ReplaceRequired(
                sql,
                "DECLARE @DefaultHostKey nvarchar(128) = N'sample-host';",
                $"DECLARE @DefaultHostKey nvarchar(128) = N'{hostKey}';");
        }

        return RunScriptAsync(sql);
    }

    /// <summary>
    /// Patches the script the way HostAgent and Portal module-definition imports do:
    /// the stored principal is reused, the type declaration keeps its default, and
    /// literal ADUser comparisons are replaced with the stored type.
    /// </summary>
    private Task RunRuntimeImportAsync(string principalType, string principal)
    {
        var sql = Regex.Replace(
            PatchPrincipal(ReadInitializeScript(), principal),
            @"PrincipalType\s*=\s*N'ADUser'",
            _ => $"PrincipalType = N'{principalType}'",
            RegexOptions.IgnoreCase);
        return RunScriptAsync(sql);
    }

    private static string ReadInitializeScript()
        => OmpRepositoryFiles.ReadRepositoryTextFile("sql", "2-initialize-openmoduleplatform.sql");

    private static string PatchPrincipal(string sql, string principal)
        => ReplaceRequired(
            sql,
            "DECLARE @BootstrapPortalAdminPrincipal nvarchar(256) = N'__BOOTSTRAP_PORTAL_ADMIN_PRINCIPAL__';",
            $"DECLARE @BootstrapPortalAdminPrincipal nvarchar(256) = N'{principal}';");

    private static string ReplaceRequired(string sql, string oldValue, string newValue)
    {
        Assert.Contains(oldValue, sql, StringComparison.Ordinal);
        return sql.Replace(oldValue, newValue, StringComparison.Ordinal);
    }

    private async Task RunScriptAsync(string script)
    {
        var portableSql = Regex.Replace(
            script,
            @"^\s*USE\s+\[OpenModulePlatform\]\s*;\s*\r?\n\s*GO\s*(?:--.*)?\s*(?:\r?\n)?",
            string.Empty,
            RegexOptions.IgnoreCase | RegexOptions.Multiline);

        foreach (var batch in Regex.Split(portableSql, @"^\s*GO\s*$", RegexOptions.Multiline)
            .Where(batch => !string.IsNullOrWhiteSpace(batch)))
        {
            await ExecuteAsync(batch);
        }
    }

    private Task<List<string>> ReadWorkerManagerAsync()
        => ReadStringsAsync(
            """
            SELECT CONCAT(
                DesiredState, N'|', InstallPath, N'|', InstallationName, N'|',
                CASE
                    WHEN InstanceTemplateHostId IS NOT NULL THEN N'host'
                    WHEN TargetHostTemplateId IS NOT NULL THEN N'role'
                    ELSE N'none'
                END)
            FROM omp.InstanceTemplateAppInstances
            WHERE AppInstanceKey = N'omp_workermanager';
            """);

    private Task<List<string>> ReadDefaultInstanceAsync()
        => ReadStringsAsync(
            """
            SELECT CONCAT(i.DisplayName, N'|', i.Description, N'|', it.TemplateKey)
            FROM omp.Instances i
            LEFT JOIN omp.InstanceTemplates it ON it.InstanceTemplateId = i.InstanceTemplateId
            WHERE i.InstanceKey = N'default';
            """);

    private Task<List<string>> ReadPortalAdminsAsync()
        => ReadRolePrincipalsAsync("PortalAdmins");

    private Task<List<string>> ReadRolePrincipalsAsync(string roleName)
        => ReadStringsAsync(
            """
            SELECT CONCAT(rp.PrincipalType, N'|', rp.Principal)
            FROM omp.RolePrincipals rp
            INNER JOIN omp.Roles r ON r.RoleId = rp.RoleId
            WHERE r.Name = @roleName
            ORDER BY rp.PrincipalType, rp.Principal;
            """,
            new SqlParameter("@roleName", roleName));

    private Task ReplacePortalAdminsAsync(string principalType, string principal)
        => ExecuteAsync(
            """
            DELETE rp
            FROM omp.RolePrincipals rp
            INNER JOIN omp.Roles r ON r.RoleId = rp.RoleId
            WHERE r.Name = N'PortalAdmins';

            INSERT INTO omp.RolePrincipals(RoleId, PrincipalType, Principal)
            SELECT RoleId, @principalType, @principal
            FROM omp.Roles
            WHERE Name = N'PortalAdmins';
            """,
            new SqlParameter("@principalType", principalType),
            new SqlParameter("@principal", principal));

    private async Task ExecuteAsync(string sql, params SqlParameter[] parameters)
    {
        await using var command = new SqlCommand(sql, _connection, _transaction);
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<List<string>> ReadStringsAsync(string sql, params SqlParameter[] parameters)
    {
        await using var command = new SqlCommand(sql, _connection, _transaction);
        command.Parameters.AddRange(parameters);
        await using var reader = await command.ExecuteReaderAsync();
        var values = new List<string>();
        while (await reader.ReadAsync())
        {
            values.Add(reader.GetString(0));
        }

        return values;
    }
}
