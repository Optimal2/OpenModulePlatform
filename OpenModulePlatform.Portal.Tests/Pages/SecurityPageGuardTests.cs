using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpenModulePlatform.Portal.Pages.Admin.Rbac;
using OpenModulePlatform.Portal.Security;
using OpenModulePlatform.Portal.Services;
using OpenModulePlatform.Portal.Tests.Services;
using OpenModulePlatform.Web.Shared.ActivityLog;
using PortalSqlConnectionFactory = OpenModulePlatform.Web.Shared.Services.SqlConnectionFactory;

namespace OpenModulePlatform.Portal.Tests.Pages;

public sealed class SecurityPageGuardFixture : PortalScriptsTestDatabase
{
    public SecurityPageGuardFixture()
        : base("SecurityPageGuards")
    {
    }
}

/// <summary>
/// The security pages against a real database: a refused change to a built-in permission is
/// answered with a message, and every stored role assignment gets an activity entry.
/// </summary>
public sealed class SecurityPageGuardTests(SecurityPageGuardFixture fixture)
    : IClassFixture<SecurityPageGuardFixture>
{
    [Fact]
    public Task RenamingBuiltInPermission_ShowsMessage()
        => PageHandlerHarness.InEnglishAsync(async () =>
        {
            var permissionId = await EnsurePermissionAsync(OmpPortalPermissions.Admin);
            var model = CreatePermissionModel(permissionId, "Test.Renamed");

            Assert.IsType<PageResult>(await model.OnPost(CancellationToken.None));

            var error = Assert.Single(model.ModelState[string.Empty]!.Errors);
            Assert.Equal("Built-in permissions cannot be renamed.", error.ErrorMessage);
            Assert.Equal(OmpPortalPermissions.Admin, await PermissionNameAsync(permissionId));
        });

    [Fact]
    public Task ChangingLetterCaseOfBuiltInPermission_IsSaved()
        => PageHandlerHarness.InEnglishAsync(async () =>
        {
            var permissionId = await EnsurePermissionAsync(OmpPortalPermissions.View);
            var name = OmpPortalPermissions.View.ToLowerInvariant();
            var model = CreatePermissionModel(permissionId, name);

            Assert.IsType<RedirectResult>(await model.OnPost(CancellationToken.None));

            Assert.True(model.ModelState.IsValid);
            Assert.Equal(name, await PermissionNameAsync(permissionId));
        });

    [Fact]
    public Task DeletingBuiltInPermission_ShowsMessage()
        => PageHandlerHarness.InEnglishAsync(async () =>
        {
            var permissionId = await EnsurePermissionAsync(OmpPortalPermissions.Admin);
            var model = CreatePermissionModel(permissionId, string.Empty);

            var result = Assert.IsType<RedirectResult>(await model.OnPostDelete(CancellationToken.None));

            Assert.Equal($"/admin/security/permissionedit?id={permissionId}", result.Url);
            Assert.Equal("Built-in permissions cannot be deleted.", model.StatusMessage);
            Assert.Equal(OmpPortalPermissions.Admin, await PermissionNameAsync(permissionId));
        });

    [Fact]
    public Task RemovingAdministratorPermissionFromPortalAdmins_ShowsMessage()
        => PageHandlerHarness.InEnglishAsync(async () =>
        {
            var permissionId = await EnsurePermissionAsync(OmpPortalPermissions.Admin);
            var roleId = await fixture.ScalarAsync<int>(
                """
                IF NOT EXISTS (SELECT 1 FROM omp.Roles WHERE Name = N'PortalAdmins')
                    INSERT INTO omp.Roles(Name) VALUES(N'PortalAdmins');
                SELECT RoleId FROM omp.Roles WHERE Name = N'PortalAdmins';
                """);
            var repository = new RbacAdminRepository(fixture.CreateConnectionFactory());
            await repository.AddPermissionToRoleAsync(roleId, permissionId, CancellationToken.None);
            var model = CreateRoleModel(roleId, repository);

            var result = Assert.IsType<RedirectResult>(
                await model.OnPostRemovePermission(permissionId, CancellationToken.None));

            Assert.Equal($"/admin/security/role?roleId={roleId}", result.Url);
            Assert.Equal("This permission cannot be removed from the built-in role.", model.StatusMessage);
            Assert.Equal(1, await fixture.ScalarAsync<int>(
                "SELECT COUNT(*) FROM omp.RolePermissions WHERE RoleId = @role AND PermissionId = @permission;",
                ("@role", roleId), ("@permission", permissionId)));
            Assert.Empty(await RoleEntriesAsync(roleId));
        });

    [Fact]
    public Task AddingPrincipals_LogsTheStoredOnesWhenALaterOneThrows()
        => PageHandlerHarness.InEnglishAsync(async () =>
        {
            const string stored = "S-1-5-21-1000000001-1000000002-1000000003-2001";
            const string failing = "S-1-5-21-1000000001-1000000002-1000000003-2002";
            var roleId = await AddRoleAsync();
            // A SID is stored without a lookup, so each principal opens exactly one connection.
            var factory = new PortalSqlConnectionFactory(new ConfigurationBuilder()
                .Add(new SingleUseConnectionString(fixture.ConnectionString))
                .Build());
            var model = CreateRoleModel(roleId, new RbacAdminRepository(factory));

            await Assert.ThrowsAsync<InvalidOperationException>(() => model.OnPostAddPrincipal(
                "ADGroup",
                $"{stored}\n{failing}",
                selectedOmpUserIds: null,
                preserveAdPrincipal: false,
                CancellationToken.None));

            Assert.Equal(stored, Assert.Single(await PrincipalsAsync(roleId)));
            var entry = Assert.Single(await RoleEntriesAsync(roleId));
            Assert.Equal("role.principals_added", entry.Event);
            var principal = Assert.Single(entry.Data!.Value.GetProperty("principals").EnumerateArray());
            Assert.Equal($"ADGroup:{stored}", principal.GetString());
        });

    [Fact]
    public Task MovingAdPrincipals_LogsEachCreatedAssignment()
        => PageHandlerHarness.InEnglishAsync(async () =>
        {
            var firstRole = await AddRoleAsync();
            var secondRole = await AddRoleAsync();
            var principal = @"TESTDOMAIN\user-" + Guid.NewGuid().ToString("N");
            var userId = await fixture.ScalarAsync<int>(
                """
                IF NOT EXISTS (SELECT 1 FROM omp.auth_providers WHERE display_name = N'AD')
                    INSERT INTO omp.auth_providers(display_name) VALUES(N'AD');
                INSERT INTO omp.users(display_name) VALUES(N'Test user');
                DECLARE @userId int = CAST(SCOPE_IDENTITY() AS int);
                INSERT INTO omp.user_auth(user_id, provider_id, provider_user_key)
                SELECT @userId, provider_id, @principal FROM omp.auth_providers WHERE display_name = N'AD';
                INSERT INTO omp.RolePrincipals(RoleId, PrincipalType, Principal)
                VALUES(@firstRole, N'ADUser', @principal), (@secondRole, N'ADUser', @principal);
                SELECT @userId;
                """,
                ("@principal", principal), ("@firstRole", firstRole), ("@secondRole", secondRole));

            var first = PrepareMigrationModel();
            Assert.IsType<PageResult>(await first.OnPostExecute(CancellationToken.None));
            var second = PrepareMigrationModel();
            Assert.IsType<PageResult>(await second.OnPostExecute(CancellationToken.None));

            // The second run creates nothing, so it adds no entries.
            Assert.Empty(second.Report!.Created);
            foreach (var roleId in new[] { firstRole, secondRole })
            {
                var entry = Assert.Single(await RoleEntriesAsync(roleId));
                Assert.Equal("role.principals_added", entry.Event);
                Assert.Equal("role.principals_added", entry.MessageKey);
                Assert.Equal(1, entry.Args!.Value.GetProperty("added").GetInt32());
                Assert.Equal("OmpUser", entry.Args!.Value.GetProperty("principalType").GetString());
                Assert.Equal(roleId, entry.Args!.Value.GetProperty("roleId").GetInt32());
                var added = Assert.Single(entry.Data!.Value.GetProperty("principals").EnumerateArray());
                Assert.Equal($"OmpUser:{userId}", added.GetString());
                Assert.Equal(principal, entry.Data!.Value.GetProperty("sourcePrincipal").GetString());
            }
        });

    private PermissionEditModel CreatePermissionModel(int permissionId, string name)
    {
        var model = PageHandlerHarness.Prepare(new PermissionEditModel(
            PageHandlerHarness.AnonymousOptions(),
            null!,
            new RbacAdminRepository(fixture.CreateConnectionFactory())));
        model.Input = new PermissionEditModel.InputModel { PermissionId = permissionId, Name = name };
        return model;
    }

    private RoleModel CreateRoleModel(int roleId, RbacAdminRepository repository)
    {
        var model = PageHandlerHarness.Prepare(new RoleModel(
            PageHandlerHarness.AnonymousOptions(), null!, repository, CreateActivityLog()));
        model.Input = new RoleModel.InputModel { RoleId = roleId };
        return model;
    }

    private AdPrincipalMigrationModel PrepareMigrationModel()
    {
        var model = PageHandlerHarness.Prepare(new AdPrincipalMigrationModel(
            PageHandlerHarness.AnonymousOptions(),
            null!,
            new AdRolePrincipalMigrationRepository(fixture.CreateConnectionFactory()),
            CreateActivityLog()));
        model.ConfirmExecute = true;
        return model;
    }

    private ActivityLogWriter CreateActivityLog()
        => new(
            fixture.CreateConnectionFactory(),
            new ActivityLogOptions { SchemaName = "omp_portal", ModuleKey = "omp_portal", AppKey = "omp-portal-web" },
            NullLogger<ActivityLogWriter>.Instance);

    private async Task<IReadOnlyList<ActivityEnvelope>> RoleEntriesAsync(int roleId)
    {
        var id = roleId.ToString(CultureInfo.InvariantCulture);
        return (await fixture.ReadStringsAsync("SELECT Entry FROM omp_portal.ActivityLog ORDER BY ActivityLogId;"))
            .Select(ActivityLogJson.TryParse)
            .OfType<ActivityEnvelope>()
            .Where(entry => entry.Subject?.Type == "role" && entry.Subject.Id == id)
            .ToArray();
    }

    private Task<IReadOnlyList<string>> PrincipalsAsync(int roleId)
        => fixture.ReadStringsAsync(
            "SELECT Principal FROM omp.RolePrincipals WHERE RoleId = @role;", ("@role", roleId));

    private Task<int> AddRoleAsync()
        => fixture.ScalarAsync<int>(
            "INSERT INTO omp.Roles(Name) VALUES(@name); SELECT CAST(SCOPE_IDENTITY() AS int);",
            ("@name", "Test." + Guid.NewGuid().ToString("N")));

    private Task<int> EnsurePermissionAsync(string name)
        => fixture.ScalarAsync<int>(
            """
            IF NOT EXISTS (SELECT 1 FROM omp.Permissions WHERE Name = @name)
                INSERT INTO omp.Permissions(Name) VALUES(@name);
            SELECT PermissionId FROM omp.Permissions WHERE Name = @name;
            """,
            ("@name", name));

    private Task<string> PermissionNameAsync(int permissionId)
        => fixture.ScalarAsync<string>(
            "SELECT Name FROM omp.Permissions WHERE PermissionId = @id;", ("@id", permissionId));

    /// <summary>Returns the connection string once; the next connection then fails to open.</summary>
    private sealed class SingleUseConnectionString(string connectionString) : ConfigurationProvider, IConfigurationSource
    {
        private bool _used;

        public IConfigurationProvider Build(IConfigurationBuilder builder) => this;

        public override bool TryGet(string key, out string? value)
        {
            value = null;
            if (_used || !string.Equals(key, "ConnectionStrings:OmpDb", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            _used = true;
            value = connectionString;
            return true;
        }
    }
}
