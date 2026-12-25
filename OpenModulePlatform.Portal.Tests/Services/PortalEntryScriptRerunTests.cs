namespace OpenModulePlatform.Portal.Tests.Services;

public sealed class PortalEntryScriptRerunFixture : PortalScriptsTestDatabase
{
    public PortalEntryScriptRerunFixture()
        : base("PortalEntryScriptRerun")
    {
    }
}

/// <summary>
/// The Portal's SQL scripts run again with every new module definition version. A rerun
/// adds missing entries but leaves the administrator's saved entries unchanged.
/// </summary>
public sealed class PortalEntryScriptRerunTests(PortalEntryScriptRerunFixture fixture)
    : IClassFixture<PortalEntryScriptRerunFixture>
{
    private const string ReadEntrySql =
        """
        SELECT CONCAT(display_name, N'|', description, N'|', target_url, N'|', target_entry_key, N'|',
                      source_app_instance_id, N'|', parent_entry_id, N'|', is_enabled, N'|', default_sort_order)
        FROM omp_portal.portal_entries
        WHERE entry_key = @key;
        """;

    [Theory]
    [InlineData("1-setup-omp-portal.sql")]
    [InlineData("3-sync-omp-portal-entries.sql")]
    public async Task Rerun_KeepsCustomisedEntriesAndAddsMissingOnes(string script)
    {
        const string childKey = "portal:admin-overview";
        const string missingKey = "portal:admin-users";
        var appInstanceId = await SeedPortalAppInstanceAsync();
        var appKey = $"app:{appInstanceId:N}:home";
        await fixture.RunPortalScriptAsync(script);

        await fixture.ExecuteAsync(
            """
            UPDATE omp_portal.portal_entries
            SET display_name = N'Custom app', description = N'Custom text', is_enabled = 0, default_sort_order = 901
            WHERE entry_key = @app;
            UPDATE omp_portal.portal_entries
            SET display_name = N'Custom child', description = N'Custom text', target_url = N'/custom',
                parent_entry_id = NULL, is_enabled = 0, default_sort_order = 902
            WHERE entry_key = @child;
            DELETE FROM omp_portal.portal_entries WHERE entry_key = @missing;
            """,
            ("@app", appKey), ("@child", childKey), ("@missing", missingKey));
        var app = Assert.Single(await fixture.ReadStringsAsync(ReadEntrySql, ("@key", appKey)));
        var child = Assert.Single(await fixture.ReadStringsAsync(ReadEntrySql, ("@key", childKey)));
        Assert.StartsWith("Custom app|", app, StringComparison.Ordinal);
        Assert.StartsWith("Custom child|", child, StringComparison.Ordinal);

        await fixture.RunPortalScriptAsync(script);

        Assert.Equal(app, Assert.Single(await fixture.ReadStringsAsync(ReadEntrySql, ("@key", appKey))));
        Assert.Equal(child, Assert.Single(await fixture.ReadStringsAsync(ReadEntrySql, ("@key", childKey))));
        Assert.Single(await fixture.ReadStringsAsync(ReadEntrySql, ("@key", missingKey)));
    }

    // Both cases share the database, so the second one reuses the first one's instance.
    private Task<Guid> SeedPortalAppInstanceAsync()
        => fixture.ScalarAsync<Guid>(
            """
            IF NOT EXISTS (SELECT 1 FROM omp.AppInstances WHERE AppInstanceKey = N'omp_portal')
            BEGIN
                DECLARE @instanceId uniqueidentifier = NEWID();
                DECLARE @moduleInstanceId uniqueidentifier = NEWID();
                INSERT INTO omp.Instances(InstanceId, InstanceKey, DisplayName)
                VALUES(@instanceId, N'entry-rerun', N'Entry rerun');
                INSERT INTO omp.Modules(ModuleKey, DisplayName, ModuleType, SchemaName)
                VALUES(N'entry-rerun', N'Entry rerun', N'WebAppModule', N'omp_portal');
                DECLARE @moduleId int = CAST(SCOPE_IDENTITY() AS int);
                INSERT INTO omp.ModuleInstances(ModuleInstanceId, InstanceId, ModuleId, ModuleInstanceKey, DisplayName)
                VALUES(@moduleInstanceId, @instanceId, @moduleId, N'entry-rerun', N'Entry rerun');
                INSERT INTO omp.Apps(ModuleId, AppKey, DisplayName, AppType)
                VALUES(@moduleId, N'entry-rerun', N'Entry rerun', N'Portal');
                DECLARE @appId int = CAST(SCOPE_IDENTITY() AS int);
                INSERT INTO omp.AppInstances(AppInstanceId, ModuleInstanceId, AppId, AppInstanceKey, DisplayName)
                VALUES(NEWID(), @moduleInstanceId, @appId, N'omp_portal', N'OMP Portal');
            END;
            SELECT AppInstanceId FROM omp.AppInstances WHERE AppInstanceKey = N'omp_portal';
            """);
}
