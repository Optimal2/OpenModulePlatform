using OpenModulePlatform.Portal.Security;
using OpenModulePlatform.Portal.Services;

namespace OpenModulePlatform.Portal.Tests.Services;

public sealed class RbacAccessRuleProtectionFixture : PortalScriptsTestDatabase
{
    public RbacAccessRuleProtectionFixture()
        : base("RbacAccessRules")
    {
    }
}

public sealed class RbacAccessRuleProtectionTests(RbacAccessRuleProtectionFixture fixture)
    : IClassFixture<RbacAccessRuleProtectionFixture>
{
    [Fact]
    public async Task DeleteRole_LastWidgetRule_BecomesAdministratorRule()
    {
        var roleId = await AddRoleAsync();
        var otherRoleId = await AddRoleAsync();
        var onlyRule = await AddWidgetAsync();
        var sharedRule = await AddWidgetAsync();
        await AddWidgetRoleAsync(onlyRule, roleId);
        await AddWidgetRoleAsync(sharedRule, roleId);
        await AddWidgetRoleAsync(sharedRule, otherRoleId);

        Assert.True(await CreateRepository().DeleteRoleAsync(roleId, CancellationToken.None));

        Assert.Equal(OmpPortalPermissions.Admin, Assert.Single(await WidgetRulesAsync(onlyRule)));
        Assert.Equal($"role:{otherRoleId}", Assert.Single(await WidgetRulesAsync(sharedRule)));
    }

    [Fact]
    public async Task DeletePermission_LastWidgetAndAppRule_BecomesAdministratorRule()
    {
        var permissionId = await AddPermissionAsync();
        var otherName = NewName();
        var otherPermissionId = await AddPermissionAsync(otherName);
        var onlyWidget = await AddWidgetAsync();
        var sharedWidget = await AddWidgetAsync();
        await AddWidgetPermissionAsync(onlyWidget, permissionId);
        await AddWidgetPermissionAsync(sharedWidget, permissionId);
        await AddWidgetPermissionAsync(sharedWidget, otherPermissionId);
        var onlyApp = await AddAppAsync();
        var sharedApp = await AddAppAsync();
        await AddAppPermissionAsync(onlyApp, permissionId);
        await AddAppPermissionAsync(sharedApp, permissionId);
        await AddAppPermissionAsync(sharedApp, otherPermissionId);

        Assert.True(await CreateRepository().DeletePermissionAsync(permissionId, CancellationToken.None));

        Assert.Equal(OmpPortalPermissions.Admin, Assert.Single(await WidgetRulesAsync(onlyWidget)));
        Assert.Equal(otherName, Assert.Single(await WidgetRulesAsync(sharedWidget)));
        Assert.Equal(OmpPortalPermissions.Admin, Assert.Single(await AppRulesAsync(onlyApp)));
        Assert.Equal(otherName, Assert.Single(await AppRulesAsync(sharedApp)));
    }

    [Theory]
    [InlineData(OmpPortalPermissions.Admin)]
    [InlineData(OmpPortalPermissions.View)]
    public async Task BuiltInPermission_CannotBeRenamedOrDeleted(string name)
    {
        var permissionId = await EnsurePermissionAsync(name);
        var repository = CreateRepository();

        await Assert.ThrowsAsync<InvalidOperationException>(() => repository.SavePermissionAsync(
            new PermissionEditData { PermissionId = permissionId, Name = NewName(), Description = "changed" },
            CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => repository.DeletePermissionAsync(permissionId, CancellationToken.None));
        Assert.Equal(name, await PermissionNameAsync(permissionId));

        await repository.SavePermissionAsync(
            new PermissionEditData { PermissionId = permissionId, Name = name, Description = "New description" },
            CancellationToken.None);
        Assert.Equal("New description", await fixture.ScalarAsync<string>(
            "SELECT Description FROM omp.Permissions WHERE PermissionId = @id;", ("@id", permissionId)));
    }

    [Fact]
    public async Task RemovePermission_KeepsAdministratorPermissionOnPortalAdminsOnly()
    {
        var adminPermissionId = await EnsurePermissionAsync(OmpPortalPermissions.Admin);
        var portalAdmins = await fixture.ScalarAsync<int>(
            """
            IF NOT EXISTS (SELECT 1 FROM omp.Roles WHERE Name = N'PortalAdmins')
                INSERT INTO omp.Roles(Name) VALUES(N'PortalAdmins');
            SELECT RoleId FROM omp.Roles WHERE Name = N'PortalAdmins';
            """);
        var otherRole = await AddRoleAsync();
        var otherPermission = await AddPermissionAsync();
        var repository = CreateRepository();
        await repository.AddPermissionToRoleAsync(portalAdmins, adminPermissionId, CancellationToken.None);
        await repository.AddPermissionToRoleAsync(portalAdmins, otherPermission, CancellationToken.None);
        await repository.AddPermissionToRoleAsync(otherRole, adminPermissionId, CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => repository.RemovePermissionFromRoleAsync(portalAdmins, adminPermissionId, CancellationToken.None));
        await repository.RemovePermissionFromRoleAsync(portalAdmins, otherPermission, CancellationToken.None);
        await repository.RemovePermissionFromRoleAsync(otherRole, adminPermissionId, CancellationToken.None);

        Assert.Equal(1, await RoleLinkCountAsync(portalAdmins, adminPermissionId));
        Assert.Equal(0, await RoleLinkCountAsync(portalAdmins, otherPermission));
        Assert.Equal(0, await RoleLinkCountAsync(otherRole, adminPermissionId));
    }

    private RbacAdminRepository CreateRepository() => new(fixture.CreateConnectionFactory());

    private static string NewName() => "Test." + Guid.NewGuid().ToString("N");

    private Task<int> AddRoleAsync()
        => fixture.ScalarAsync<int>(
            "INSERT INTO omp.Roles(Name) VALUES(@name); SELECT CAST(SCOPE_IDENTITY() AS int);", ("@name", NewName()));

    private Task<int> AddPermissionAsync(string? name = null)
        => fixture.ScalarAsync<int>(
            "INSERT INTO omp.Permissions(Name) VALUES(@name); SELECT CAST(SCOPE_IDENTITY() AS int);",
            ("@name", name ?? NewName()));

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

    private Task<int> AddWidgetAsync()
        => fixture.ScalarAsync<int>(
            """
            INSERT INTO omp_portal.widgets(widget_key, title, widget_type) VALUES(@key, N'Test widget', N'portal');
            SELECT CAST(SCOPE_IDENTITY() AS int);
            """,
            ("@key", NewName()));

    private Task<int> AddAppAsync()
        => fixture.ScalarAsync<int>(
            """
            INSERT INTO omp.Modules(ModuleKey, DisplayName, ModuleType, SchemaName)
            VALUES(@key, N'Test module', N'WebAppModule', N'test');
            DECLARE @moduleId int = CAST(SCOPE_IDENTITY() AS int);
            INSERT INTO omp.Apps(ModuleId, AppKey, DisplayName, AppType)
            VALUES(@moduleId, @key, N'Test app', N'WebApp');
            SELECT CAST(SCOPE_IDENTITY() AS int);
            """,
            ("@key", NewName()));

    private Task AddWidgetRoleAsync(int widgetId, int roleId)
        => fixture.ExecuteAsync(
            "INSERT INTO omp_portal.widget_permissions(widget_id, role_id) VALUES(@widget, @role);",
            ("@widget", widgetId), ("@role", roleId));

    private Task AddWidgetPermissionAsync(int widgetId, int permissionId)
        => fixture.ExecuteAsync(
            "INSERT INTO omp_portal.widget_permissions(widget_id, permission_id) VALUES(@widget, @permission);",
            ("@widget", widgetId), ("@permission", permissionId));

    private Task AddAppPermissionAsync(int appId, int permissionId)
        => fixture.ExecuteAsync(
            "INSERT INTO omp.AppPermissions(AppId, PermissionId) VALUES(@app, @permission);",
            ("@app", appId), ("@permission", permissionId));

    private Task<IReadOnlyList<string>> WidgetRulesAsync(int widgetId)
        => fixture.ReadStringsAsync(
            """
            SELECT COALESCE(p.Name, CONCAT(N'role:', wp.role_id))
            FROM omp_portal.widget_permissions wp
            LEFT JOIN omp.Permissions p ON p.PermissionId = wp.permission_id
            WHERE wp.widget_id = @widget;
            """,
            ("@widget", widgetId));

    private Task<IReadOnlyList<string>> AppRulesAsync(int appId)
        => fixture.ReadStringsAsync(
            """
            SELECT p.Name
            FROM omp.AppPermissions ap
            INNER JOIN omp.Permissions p ON p.PermissionId = ap.PermissionId
            WHERE ap.AppId = @app;
            """,
            ("@app", appId));

    private Task<int> RoleLinkCountAsync(int roleId, int permissionId)
        => fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM omp.RolePermissions WHERE RoleId = @role AND PermissionId = @permission;",
            ("@role", roleId), ("@permission", permissionId));
}
