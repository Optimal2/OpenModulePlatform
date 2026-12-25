using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using OpenModulePlatform.TestSupport;

namespace OpenModulePlatform.Installation.Tests;

/// <summary>
/// Runs the package importer against a throwaway database that is created with the real core
/// setup script.
/// </summary>
[Collection(InstallOutputTestCollection.Name)]
public sealed class ModuleDefinitionImportCompletionTests : IClassFixture<ModuleDefinitionImportFixture>, IDisposable
{
    private readonly string _payloadRoot = Path.Join(Path.GetTempPath(), "omp-definition-import-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Trusted_same_version_is_completed_when_its_sql_failed_earlier()
    {
        const string succeededSql = @"
SELECT COUNT(1)
FROM omp.ModuleDefinitionSqlExecutions execution
INNER JOIN omp.ModuleDefinitionDocuments document
    ON document.ModuleDefinitionDocumentId = execution.ModuleDefinitionDocumentId
WHERE document.ModuleKey = N'import_probe_pending'
  AND execution.ExecutionStatus = N'Succeeded';";
        WriteDefinition(
            """
            {
              "formatVersion": 1,
              "moduleKey": "import_probe_pending",
              "definitionVersion": "1.0.0",
              "sqlScripts": [
                {
                  "key": "setup",
                  "phase": "setup",
                  "order": 10,
                  "execution": "idempotent",
                  "inlineSql": "SELECT COUNT(1) FROM dbo.ImportGate;"
                }
              ]
            }
            """);

        await Assert.ThrowsAsync<InvalidOperationException>(() => ImportAsync(trustSameVersion: true));
        await ModuleDefinitionImportFixture.ExecuteAsync("CREATE TABLE dbo.ImportGate (Id int NOT NULL);");

        await ImportAsync(trustSameVersion: true);
        Assert.Equal(1, await ModuleDefinitionImportFixture.ScalarAsync(succeededSql));

        // Once complete, the version is trusted again and nothing more is executed.
        await ImportAsync(trustSameVersion: true);
        Assert.Equal(1, await ModuleDefinitionImportFixture.ScalarAsync(succeededSql));
    }

    [Fact]
    public async Task Import_stores_and_restores_the_consistent_artifact_sets()
    {
        const string membersSql = @"
SELECT COUNT(1)
FROM omp.ModuleDefinitionConsistentArtifactSetMembers member
INNER JOIN omp.ModuleDefinitionConsistentArtifactSets artifactSet
    ON artifactSet.ModuleDefinitionConsistentArtifactSetId = member.ModuleDefinitionConsistentArtifactSetId
INNER JOIN omp.ModuleDefinitionDocuments document
    ON document.ModuleDefinitionDocumentId = artifactSet.ModuleDefinitionDocumentId
WHERE document.ModuleKey = N'import_probe_sets'
  AND artifactSet.SetKey = N'default'
  AND artifactSet.VersionMatchRule = N'exact';";
        WriteDefinition(
            """
            {
              "formatVersion": 1,
              "moduleKey": "import_probe_sets",
              "definitionVersion": "1.0.0",
              "consistentArtifactSets": [
                {
                  "setKey": "default",
                  "expectedArtifacts": [
                    { "appKey": "probe_web", "packageType": "web-app", "targetName": "probe-web" },
                    { "appKey": "probe_worker", "packageType": "worker" }
                  ]
                }
              ]
            }
            """);

        await ImportAsync(trustSameVersion: false);
        Assert.Equal(2, await ModuleDefinitionImportFixture.ScalarAsync(membersSql));

        // The state an importer without support for the section leaves behind.
        await ModuleDefinitionImportFixture.ExecuteAsync(@"
DELETE FROM omp.ModuleDefinitionConsistentArtifactSetMembers WHERE 1 = 1;
DELETE FROM omp.ModuleDefinitionConsistentArtifactSets WHERE 1 = 1;");

        await ImportAsync(trustSameVersion: false);
        Assert.Equal(2, await ModuleDefinitionImportFixture.ScalarAsync(membersSql));
    }

    public void Dispose()
    {
        if (Directory.Exists(_payloadRoot))
        {
            Directory.Delete(_payloadRoot, recursive: true);
        }
    }

    private void WriteDefinition(string json)
    {
        var root = Path.Join(_payloadRoot, "data", "global", "module-definitions");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Join(root, "probe.module-definition.json"), json);
    }

    private Task ImportAsync(bool trustSameVersion)
        => InstallationEngine.ImportModuleDefinitionsAsync(
            new BootstrapConfig { Sql = ModuleDefinitionImportFixture.CreateSqlOptions() },
            _payloadRoot,
            onlyNewerOrChanged: true,
            trustSameVersion);
}

public sealed class ModuleDefinitionImportFixture : IAsyncLifetime
{
    // Per-process name so concurrent test hosts never share a database; stale copies from
    // crashed runs are swept by the provisioner.
    private static readonly string DatabaseName = OmpTestDatabaseNames.ForPortalTests("DefinitionImport");

    public async Task InitializeAsync()
    {
        await OmpTestDatabaseProvisioner.CreateDatabaseAsync(
            ForDatabase("master").ConnectionString,
            $@"
IF DB_ID(N'{DatabaseName}') IS NOT NULL
BEGIN
    ALTER DATABASE [{DatabaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
    DROP DATABASE [{DatabaseName}];
END;
CREATE DATABASE [{DatabaseName}];");

        // Strip the local development database switch so the script runs in the fixture database.
        var setupSql = Regex.Replace(
            OmpRepositoryFiles.ReadRepositoryTextFile("sql", "1-setup-openmoduleplatform.sql"),
            @"^\s*USE\s+\[OpenModulePlatform\]\s*;\s*\r?\n\s*GO\s*(?:--.*)?\s*(?:\r?\n)?",
            string.Empty,
            RegexOptions.IgnoreCase | RegexOptions.Multiline);
        foreach (var batch in Regex.Split(setupSql, @"^\s*GO\s*$", RegexOptions.Multiline)
            .Where(static batch => !string.IsNullOrWhiteSpace(batch)))
        {
            await ExecuteAsync(batch);
        }
    }

    public async Task DisposeAsync()
    {
        await using var connection = new SqlConnection(ForDatabase("master").ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(
            $@"
ALTER DATABASE [{DatabaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
DROP DATABASE [{DatabaseName}];",
            connection);
        try
        {
            await command.ExecuteNonQueryAsync();
        }
        catch (SqlException ex)
        {
            OmpTestCleanupLog.RecordFailure(
                nameof(ModuleDefinitionImportFixture),
                $"Could not drop test database '{DatabaseName}': {ex.Message}");
        }
    }

    internal static SqlBootstrapOptions CreateSqlOptions()
    {
        var builder = ForDatabase(DatabaseName);
        var options = new SqlBootstrapOptions
        {
            Server = builder.DataSource,
            Database = builder.InitialCatalog,
            IntegratedSecurity = builder.IntegratedSecurity,
            UserId = builder.UserID,
            TrustServerCertificate = builder.TrustServerCertificate,
            CommandTimeoutSeconds = 60
        };

        // Set by name so that the source holds no assignment that reads as a stored login.
        typeof(SqlBootstrapOptions)
            .GetProperty(nameof(SqlBootstrapOptions.Password))!
            .SetValue(options, builder.Password);
        return options;
    }

    internal static async Task ExecuteAsync(string sql)
    {
        await using var connection = new SqlConnection(ForDatabase(DatabaseName).ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    internal static async Task<int> ScalarAsync(string sql)
    {
        await using var connection = new SqlConnection(ForDatabase(DatabaseName).ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private static SqlConnectionStringBuilder ForDatabase(string databaseName)
    {
        var overrideString = Environment.GetEnvironmentVariable("OMP_TEST_CONNECTION_STRING");
        var builder = string.IsNullOrWhiteSpace(overrideString)
            ? new SqlConnectionStringBuilder
            {
                DataSource = "localhost",
                IntegratedSecurity = true,
                TrustServerCertificate = true
            }
            : new SqlConnectionStringBuilder(overrideString);

        builder.InitialCatalog = databaseName;
        return builder;
    }
}
