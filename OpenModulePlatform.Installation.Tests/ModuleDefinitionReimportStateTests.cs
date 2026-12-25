using Microsoft.Data.SqlClient;
using OpenModulePlatform.Artifacts;

namespace OpenModulePlatform.Installation.Tests;

/// <summary>
/// Importing a definition again keeps what the operator changed and only fills in what is missing.
/// </summary>
[Collection(InstallOutputTestCollection.Name)]
public sealed class ModuleDefinitionReimportStateTests : IClassFixture<ModuleDefinitionImportFixture>, IDisposable
{
    private const string ConfigPath = "appsettings.Site.json";

    private readonly string _key = "reimport_" + Guid.NewGuid().ToString("N");
    private readonly string _payloadRoot = Path.Join(Path.GetTempPath(), "omp-definition-reimport-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_payloadRoot))
        {
            Directory.Delete(_payloadRoot, recursive: true);
        }
    }

    [Fact]
    public async Task New_rows_get_the_values_of_the_definition()
    {
        await ArrangeInstanceAsync();
        await ImportAsync();

        Assert.Equal(1, await CountAsync("omp.AppInstances", "HostId IS NULL AND TargetHostTemplateId IS NULL AND RoutePath = N'/definition' AND InstallationName = N'definition-name' AND IsEnabled = 1 AND IsAllowed = 1 AND DesiredState = 1"));
        Assert.Equal(1, await CountAsync("omp.InstanceTemplateAppInstances", "InstanceTemplateHostId IS NULL AND TargetHostTemplateId IS NULL AND RoutePath = N'/definition' AND InstallationName = N'definition-name' AND IsEnabled = 1 AND IsAllowed = 1 AND DesiredState = 1"));
        Assert.Equal(4, await CountParentRowsAsync(isEnabled: true));
    }

    [Fact]
    public async Task Operator_state_placement_route_and_artifact_survive_a_second_import()
    {
        await ArrangeInstanceAsync();
        await ImportAsync();
        var usedId = await InsertArtifactAsync("1.0.0");
        await InsertArtifactAsync("2.0.0");
        await ModuleDefinitionImportFixture.ExecuteAsync($@"
UPDATE omp.Modules SET IsEnabled = 0 WHERE ModuleKey = N'{_key}';
UPDATE omp.Apps SET IsEnabled = 0 WHERE AppKey = N'{_key}';
UPDATE omp.ModuleInstances SET IsEnabled = 0 WHERE ModuleInstanceKey = N'{_key}';
UPDATE omp.InstanceTemplateModuleInstances SET IsEnabled = 0 WHERE ModuleInstanceKey = N'{_key}';
UPDATE omp.AppInstances
SET HostId = (SELECT HostId FROM omp.Hosts WHERE HostKey = N'{_key}'),
    RoutePath = N'/operator', InstallationName = N'operator-name', ArtifactId = {usedId},
    IsEnabled = 0, IsAllowed = 0, DesiredState = 0
WHERE AppInstanceKey = N'{_key}';
UPDATE omp.InstanceTemplateAppInstances
SET TargetHostTemplateId = (SELECT HostTemplateId FROM omp.HostTemplates WHERE TemplateKey = N'{_key}'),
    RoutePath = N'/operator', InstallationName = N'operator-name', DesiredArtifactId = {usedId},
    IsEnabled = 0, IsAllowed = 0, DesiredState = 0
WHERE AppInstanceKey = N'{_key}';");

        await ImportAsync();

        Assert.Equal(1, await CountAsync("omp.AppInstances", $"HostId = (SELECT HostId FROM omp.Hosts WHERE HostKey = N'{_key}') AND RoutePath = N'/operator' AND InstallationName = N'operator-name' AND ArtifactId = {usedId} AND IsEnabled = 0 AND IsAllowed = 0 AND DesiredState = 0"));
        Assert.Equal(1, await CountAsync("omp.InstanceTemplateAppInstances", $"TargetHostTemplateId = (SELECT HostTemplateId FROM omp.HostTemplates WHERE TemplateKey = N'{_key}') AND RoutePath = N'/operator' AND InstallationName = N'operator-name' AND DesiredArtifactId = {usedId} AND IsEnabled = 0 AND IsAllowed = 0 AND DesiredState = 0"));
        Assert.Equal(4, await CountParentRowsAsync(isEnabled: false));
    }

    [Fact]
    public async Task Empty_deployment_values_are_filled_by_a_second_import()
    {
        await ArrangeInstanceAsync();
        await ImportAsync();
        var artifactId = await InsertArtifactAsync("1.0.0");
        await ModuleDefinitionImportFixture.ExecuteAsync($@"
UPDATE omp.AppInstances SET RoutePath = N'', InstallationName = NULL, ArtifactId = NULL, PublicUrl = N'https://operator.invalid' WHERE AppInstanceKey = N'{_key}';
UPDATE omp.InstanceTemplateAppInstances SET RoutePath = N'', InstallationName = NULL, DesiredArtifactId = NULL, PublicUrl = N'https://operator.invalid' WHERE AppInstanceKey = N'{_key}';");

        await ImportAsync();

        Assert.Equal(1, await CountAsync("omp.AppInstances", $"RoutePath = N'/definition' AND InstallationName = N'definition-name' AND ArtifactId = {artifactId} AND PublicUrl = N'https://operator.invalid'"));
        Assert.Equal(1, await CountAsync("omp.InstanceTemplateAppInstances", $"RoutePath = N'/definition' AND InstallationName = N'definition-name' AND DesiredArtifactId = {artifactId} AND PublicUrl = N'https://operator.invalid'"));
    }

    [Fact]
    public async Task A_disabled_app_can_still_register_its_artifacts()
    {
        await ArrangeInstanceAsync();
        await ImportAsync();
        await ModuleDefinitionImportFixture.ExecuteAsync($@"
UPDATE omp.Modules SET IsEnabled = 0 WHERE ModuleKey = N'{_key}';
UPDATE omp.Apps SET IsEnabled = 0 WHERE AppKey = N'{_key}';");
        var sql = ModuleDefinitionImportFixture.CreateSqlOptions();
        await using var connection = new SqlConnection(InstallationEngine.BuildConnectionString(sql, sql.Database));
        await connection.OpenAsync();

        Assert.NotNull(await InstallationEngine.ResolveArtifactAppIdAsync(connection, _key, _key));
    }

    [Fact]
    public async Task A_changed_package_file_over_an_operator_edit_is_named_in_the_message()
    {
        await ArrangeInstanceAsync();
        await ImportAsync();
        var artifactId = await InsertArtifactAsync("1.0.0");
        await RegisterConfigurationAsync("{ \"Theme\": \"first\" }");
        await ModuleDefinitionImportFixture.ExecuteAsync(
            $"UPDATE omp.ArtifactConfigurationFiles SET FileContent = N'operator' WHERE ArtifactId = {artifactId};");

        var lines = await CaptureOutputAsync(() => RegisterConfigurationAsync("{ \"Theme\": \"second\" }"));

        Assert.Contains(lines, static line => line.Contains(ConfigPath, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Messages_from_a_script_are_written_to_the_install_output()
    {
        var sql = ModuleDefinitionImportFixture.CreateSqlOptions();

        var lines = await CaptureOutputAsync(() => InstallationEngine.ExecuteSqlBatchesAsync(
            sql,
            sql.Database,
            $"USE [{sql.Database}];\nPRINT N'printed text';\nRAISERROR(N'informational text', 10, 1);",
            "probe.sql"));

        Assert.Equal(["  printed text", "  informational text"], lines);
    }

    private static async Task<List<string>> CaptureOutputAsync(Func<Task> action)
    {
        var original = InstallOutput.Current;
        var sink = new CollectingProgress();
        try
        {
            InstallOutput.Current = sink;
            await action();
        }
        finally
        {
            InstallOutput.Current = original;
        }

        return sink.Lines;
    }

    private Task RegisterConfigurationAsync(string content)
        => InstallationEngine.RegisterPreparedArtifactConfigurationFilesAsync(
            new BootstrapConfig { Sql = ModuleDefinitionImportFixture.CreateSqlOptions() },
            [new PreparedArtifactConfigurationFiles(_key + "/1.0.0", [new ArtifactPackageConfigurationFile(ConfigPath, content)])]);

    private Task ArrangeInstanceAsync()
        => ModuleDefinitionImportFixture.ExecuteAsync($@"
DECLARE @instanceId uniqueidentifier = NEWID();
INSERT INTO omp.Instances (InstanceId, InstanceKey, DisplayName) VALUES (@instanceId, N'{_key}', N'{_key}');
INSERT INTO omp.Hosts (HostId, InstanceId, HostKey) VALUES (NEWID(), @instanceId, N'{_key}');
INSERT INTO omp.InstanceTemplates (TemplateKey, DisplayName) VALUES (N'{_key}', N'{_key}');
INSERT INTO omp.HostTemplates (TemplateKey, DisplayName) VALUES (N'{_key}', N'{_key}');");

    private Task<int> InsertArtifactAsync(string version)
        => ModuleDefinitionImportFixture.ScalarAsync($@"
INSERT INTO omp.Artifacts (AppId, Version, PackageType, TargetName, RelativePath, IsEnabled)
SELECT AppId, N'{version}', N'web-app', N'site', N'{_key}/{version}', 1 FROM omp.Apps WHERE AppKey = N'{_key}';
SELECT CAST(SCOPE_IDENTITY() AS int);");

    private Task<int> CountAsync(string table, string condition)
        => ModuleDefinitionImportFixture.ScalarAsync($"SELECT COUNT(1) FROM {table} WHERE AppInstanceKey = N'{_key}' AND {condition};");

    private Task<int> CountParentRowsAsync(bool isEnabled)
    {
        var value = isEnabled ? 1 : 0;
        return ModuleDefinitionImportFixture.ScalarAsync($@"
SELECT (SELECT COUNT(1) FROM omp.Modules WHERE ModuleKey = N'{_key}' AND IsEnabled = {value})
     + (SELECT COUNT(1) FROM omp.Apps WHERE AppKey = N'{_key}' AND IsEnabled = {value})
     + (SELECT COUNT(1) FROM omp.ModuleInstances WHERE ModuleInstanceKey = N'{_key}' AND IsEnabled = {value})
     + (SELECT COUNT(1) FROM omp.InstanceTemplateModuleInstances WHERE ModuleInstanceKey = N'{_key}' AND IsEnabled = {value});");
    }

    private async Task ImportAsync()
    {
        var root = Path.Join(_payloadRoot, "data", "global", "module-definitions");
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(
            Path.Join(root, "probe.module-definition.json"),
            """
            {
              "formatVersion": 1,
              "moduleKey": "@KEY@",
              "definitionVersion": "1.0.0",
              "module": { "displayName": "Probe", "moduleType": "WebAppModule", "schemaName": "probe" },
              "apps": [
                { "appKey": "@KEY@", "displayName": "Probe", "appType": "WebApp" }
              ],
              "integrity": {
                "requiredOmpRows": {
                  "moduleInstances": [
                    { "instanceKey": "@KEY@", "moduleInstanceKey": "@KEY@" }
                  ],
                  "instanceTemplateModuleInstances": [
                    { "instanceTemplateKey": "@KEY@", "moduleInstanceKey": "@KEY@" }
                  ],
                  "appInstances": [
                    { "instanceKey": "@KEY@", "moduleInstanceKey": "@KEY@", "appInstanceKey": "@KEY@", "appKey": "@KEY@", "routePath": "/definition", "installationName": "definition-name" }
                  ],
                  "instanceTemplateAppInstances": [
                    { "instanceTemplateKey": "@KEY@", "moduleInstanceKey": "@KEY@", "appInstanceKey": "@KEY@", "appKey": "@KEY@", "routePath": "/definition", "installationName": "definition-name" }
                  ]
                }
              }
            }
            """.Replace("@KEY@", _key, StringComparison.Ordinal));

        await InstallationEngine.ImportModuleDefinitionsAsync(
            new BootstrapConfig { Sql = ModuleDefinitionImportFixture.CreateSqlOptions() },
            _payloadRoot,
            onlyNewerOrChanged: false,
            trustSameVersion: false);
    }

    private sealed class CollectingProgress : IInstallProgress
    {
        public List<string> Lines { get; } = [];

        public void Info(string message) => Lines.Add(message);

        public void Error(string message) => Lines.Add(message);
    }
}
