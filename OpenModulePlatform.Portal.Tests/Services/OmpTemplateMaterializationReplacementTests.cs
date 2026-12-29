using Microsoft.Data.SqlClient;

namespace OpenModulePlatform.Portal.Tests.Services;

/// <summary>
/// Separate database for the replacement tests, so they never share (and drop)
/// the database of <see cref="OmpTemplateMaterializationTests"/>.
/// </summary>
public sealed class TemplateMaterializationReplacementTestFixture : TemplateMaterializationTestFixture
{
    public TemplateMaterializationReplacementTestFixture()
        : base("TemplateMaterializationReplacement")
    {
    }
}

/// <summary>
/// Proves that omp.MaterializeInstanceTemplate turns off the runtime row of a
/// template row that was disabled, renamed or deleted before it inserts the row
/// that takes its place. The apps are single-instance web apps, because those
/// are the ones TR_AppInstances_ValidateActivePlacement restricts to one active
/// row per placement.
/// </summary>
public sealed class OmpTemplateMaterializationReplacementTests : IClassFixture<TemplateMaterializationReplacementTestFixture>
{
    private readonly TemplateMaterializationReplacementTestFixture _fixture;

    public OmpTemplateMaterializationReplacementTests(TemplateMaterializationReplacementTestFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task DisabledTemplateApp_ReplacedByAnotherKeyInTheSamePlacement_Materializes()
    {
        var seed = await SeedAsync("replace-disabled");
        await _fixture.MaterializeAsync(instanceKey: seed.InstanceKey);

        await _fixture.SetTemplateAppInstanceEnabledAsync(seed.TemplateAppInstanceId, false);
        await _fixture.InsertTemplateAppInstanceAsync(seed.TemplateModuleInstanceId, seed.AppId, "content2");
        var run = await _fixture.MaterializeAsync(instanceKey: seed.InstanceKey);

        Assert.Equal(2, run.AppInstanceChanges);
        Assert.False(await _fixture.GetAppInstanceEnabledAsync(seed.InstanceKey, "mod", "content"));
        Assert.True(await _fixture.GetAppInstanceEnabledAsync(seed.InstanceKey, "mod", "content2"));
    }

    [Fact]
    public async Task RenamedTemplateApp_TurnsOffTheOldKeyAndMaterializesTheNewOne()
    {
        var seed = await SeedAsync("rename-app");
        await _fixture.MaterializeAsync(instanceKey: seed.InstanceKey);

        await ExecuteAsync(
            "UPDATE omp.InstanceTemplateAppInstances SET AppInstanceKey = N'content2' WHERE InstanceTemplateAppInstanceId = @id;",
            new SqlParameter("@id", seed.TemplateAppInstanceId));
        var run = await _fixture.MaterializeAsync(instanceKey: seed.InstanceKey);

        Assert.Equal(2, run.AppInstanceChanges);
        Assert.False(await _fixture.GetAppInstanceEnabledAsync(seed.InstanceKey, "mod", "content"));
        Assert.True(await _fixture.GetAppInstanceEnabledAsync(seed.InstanceKey, "mod", "content2"));

        // The renamed row is settled: another run changes nothing.
        var idleRun = await _fixture.MaterializeAsync(instanceKey: seed.InstanceKey);
        Assert.Equal(0, idleRun.AppInstanceChanges);
    }

    [Fact]
    public async Task RenamedTemplateAppWithoutARecordedSource_NamesTheRowToTurnOff()
    {
        var seed = await SeedAsync("rename-unrecorded");
        await _fixture.MaterializeAsync(instanceKey: seed.InstanceKey);

        // A row from before the source column looks the same as a hand-created one.
        await ExecuteAsync(
            """
            UPDATE omp.AppInstances
            SET SourceTemplateAppInstanceId = NULL
            WHERE SourceTemplateAppInstanceId = @id;
            """,
            new SqlParameter("@id", seed.TemplateAppInstanceId));
        await ExecuteAsync(
            "UPDATE omp.InstanceTemplateAppInstances SET AppInstanceKey = N'content2' WHERE InstanceTemplateAppInstanceId = @id;",
            new SqlParameter("@id", seed.TemplateAppInstanceId));

        var error = await Assert.ThrowsAsync<SqlException>(
            () => _fixture.MaterializeAsync(instanceKey: seed.InstanceKey));
        Assert.Equal(51052, error.Number);
        Assert.Contains("'content2' needs the placement of the active app instance 'content'", error.Message, StringComparison.Ordinal);

        await ExecuteAsync(
            """
            UPDATE ai
            SET IsEnabled = 0
            FROM omp.AppInstances ai
            INNER JOIN omp.ModuleInstances mi ON mi.ModuleInstanceId = ai.ModuleInstanceId
            WHERE mi.InstanceId = @instanceId;
            """,
            new SqlParameter("@instanceId", seed.InstanceId));
        await _fixture.MaterializeAsync(instanceKey: seed.InstanceKey);
        Assert.True(await _fixture.GetAppInstanceEnabledAsync(seed.InstanceKey, "mod", "content2"));
    }

    [Fact]
    public async Task RenamedTemplateModule_TurnsOffTheAppUnderTheOldModuleKey()
    {
        var seed = await SeedAsync("rename-module");
        await _fixture.MaterializeAsync(instanceKey: seed.InstanceKey);

        await ExecuteAsync(
            "UPDATE omp.InstanceTemplateModuleInstances SET ModuleInstanceKey = N'mod2' WHERE InstanceTemplateModuleInstanceId = @id;",
            new SqlParameter("@id", seed.TemplateModuleInstanceId));
        await _fixture.MaterializeAsync(instanceKey: seed.InstanceKey);

        Assert.False(await _fixture.GetAppInstanceEnabledAsync(seed.InstanceKey, "mod", "content"));
        Assert.True(await _fixture.GetAppInstanceEnabledAsync(seed.InstanceKey, "mod2", "content"));
    }

    [Fact]
    public async Task DeletedTemplateApp_TurnsOffItsRowOnce_AndLeavesHandCreatedRowsUntouched()
    {
        var seed = await SeedAsync("delete-app");
        var handAppId = await InsertSingleInstanceWebAppAsync(seed.ModuleId, "delete-app-hand");
        var handModuleInstanceId = await _fixture.InsertHandCreatedModuleInstanceAsync(seed.InstanceId, seed.ModuleId, "hand-mod");
        await _fixture.InsertHandCreatedAppInstanceAsync(handModuleInstanceId, handAppId, "hand-app");
        await _fixture.MaterializeAsync(instanceKey: seed.InstanceKey);

        await ExecuteAsync(
            "DELETE FROM omp.InstanceTemplateAppInstances WHERE InstanceTemplateAppInstanceId = @id;",
            new SqlParameter("@id", seed.TemplateAppInstanceId));
        var run = await _fixture.MaterializeAsync(instanceKey: seed.InstanceKey);

        Assert.Equal(1, run.AppInstanceChanges);
        Assert.False(await _fixture.GetAppInstanceEnabledAsync(seed.InstanceKey, "mod", "content"));
        Assert.True(await _fixture.GetAppInstanceEnabledAsync(seed.InstanceKey, "hand-mod", "hand-app"));

        // No template row manages the row any more, so an operator may turn it on again.
        await ExecuteAsync(
            @"
UPDATE ai
SET IsEnabled = 1
FROM omp.AppInstances ai
INNER JOIN omp.ModuleInstances mi ON mi.ModuleInstanceId = ai.ModuleInstanceId
WHERE mi.InstanceId = @instanceId
  AND ai.AppInstanceKey = N'content';",
            new SqlParameter("@instanceId", seed.InstanceId));
        await _fixture.MaterializeAsync(instanceKey: seed.InstanceKey);

        Assert.True(await _fixture.GetAppInstanceEnabledAsync(seed.InstanceKey, "mod", "content"));
        Assert.True(await _fixture.GetAppInstanceEnabledAsync(seed.InstanceKey, "hand-mod", "hand-app"));
    }

    [Fact]
    public async Task InstanceMovedToAnotherTemplate_KeepsTheRowsOfThePreviousTemplate()
    {
        var seed = await SeedAsync("switch-template");
        await _fixture.MaterializeAsync(instanceKey: seed.InstanceKey);

        var otherTemplateId = await _fixture.InsertTemplateAsync("switch-template-other");
        await ExecuteAsync(
            "UPDATE omp.Instances SET InstanceTemplateId = @templateId WHERE InstanceId = @instanceId;",
            new SqlParameter("@templateId", otherTemplateId),
            new SqlParameter("@instanceId", seed.InstanceId));
        await _fixture.MaterializeAsync(instanceKey: seed.InstanceKey);
        await _fixture.MaterializeAsync(instanceKey: seed.InstanceKey);

        Assert.True(await _fixture.GetAppInstanceEnabledAsync(seed.InstanceKey, "mod", "content"));
    }

    private sealed record Seed(
        string InstanceKey,
        Guid InstanceId,
        int ModuleId,
        int AppId,
        int TemplateModuleInstanceId,
        int TemplateAppInstanceId);

    private async Task<Seed> SeedAsync(string name)
    {
        var instanceKey = name + "-instance";
        var templateId = await _fixture.InsertTemplateAsync(name);
        var moduleId = await _fixture.InsertModuleAsync(name + "-module");
        var appId = await InsertSingleInstanceWebAppAsync(moduleId, name + "-app");
        var templateModuleInstanceId = await _fixture.InsertTemplateModuleInstanceAsync(templateId, moduleId, "mod");
        var templateAppInstanceId = await _fixture.InsertTemplateAppInstanceAsync(templateModuleInstanceId, appId, "content");
        var instanceId = await _fixture.InsertInstanceAsync(instanceKey, templateId);
        return new Seed(instanceKey, instanceId, moduleId, appId, templateModuleInstanceId, templateAppInstanceId);
    }

    private async Task<int> InsertSingleInstanceWebAppAsync(int moduleId, string appKey)
    {
        await using var conn = new SqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(
            @"
INSERT INTO omp.Apps (ModuleId, AppKey, DisplayName, AppType, AllowMultipleActiveInstances)
VALUES (@moduleId, @appKey, @appKey, N'WebApp', 0);
SELECT CAST(SCOPE_IDENTITY() AS int);",
            conn);
        cmd.Parameters.AddWithValue("@moduleId", moduleId);
        cmd.Parameters.AddWithValue("@appKey", appKey);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }

    private async Task ExecuteAsync(string sql, params SqlParameter[] parameters)
    {
        await using var conn = new SqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddRange(parameters);
        Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
    }
}
