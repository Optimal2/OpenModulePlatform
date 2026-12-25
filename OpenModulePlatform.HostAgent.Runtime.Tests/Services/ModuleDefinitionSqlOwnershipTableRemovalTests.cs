using OpenModulePlatform.ModuleDefinitions;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

/// <summary>
/// Removing a platform-owned configuration table, or its rows, is refused in the forms the text
/// guards cannot see: DROP and TRUNCATE inside dynamic SQL, and ALTER SCHEMA ... TRANSFER anywhere.
/// </summary>
public sealed class ModuleDefinitionSqlOwnershipTableRemovalTests
{
    [Theory]
    [InlineData("DROP TABLE omp.ArtifactConfigurationFiles;", "omp.ArtifactConfigurationFiles")]
    [InlineData("DROP TABLE IF EXISTS [omp].[ConfigOverlayDocuments];", "omp.ConfigOverlayDocuments")]
    [InlineData("DROP TABLE module.Settings, omp.ConfigOverlayConfigurationFiles;", "omp.ConfigOverlayConfigurationFiles")]
    [InlineData("DROP TABLE ArtifactConfigurationFiles;", "omp.ArtifactConfigurationFiles")]
    [InlineData("TRUNCATE TABLE OMP.configoverlaydocuments;", "omp.ConfigOverlayDocuments")]
    [InlineData("ALTER SCHEMA module TRANSFER omp.ConfigOverlayDocuments;", "omp.ConfigOverlayDocuments")]
    [InlineData("ALTER SCHEMA module TRANSFER OBJECT::omp.ConfigOverlayDocuments;", "omp.ConfigOverlayDocuments")]
    public void DynamicSql_ThatRemovesAnOwnedTable_IsRefused(string statement, string table)
    {
        foreach (var sql in DynamicForms(statement))
        {
            var violation = Assert.Single(ModuleDefinitionSqlOwnership.Analyze(sql));
            Assert.Equal(table, violation.Table);
        }
    }

    [Fact]
    public void DirectSchemaTransfer_OfAnOwnedTable_IsRefused()
    {
        var violation = Assert.Single(ModuleDefinitionSqlOwnership.Analyze(
            "ALTER SCHEMA module TRANSFER omp.ConfigOverlayDocuments;"));

        Assert.Equal("omp.ConfigOverlayDocuments", violation.Table);
    }

    [Theory]
    [InlineData("DROP TABLE omp.ArtifactConfigurationFiles;")]
    [InlineData("TRUNCATE TABLE omp.ArtifactConfigurationFiles;")]
    public void DirectRemoval_IsLeftToTheTextGuards(string sql)
    {
        // ModuleDefinitionSqlSafetyContract asserts that every import gate refuses these.
        Assert.Empty(ModuleDefinitionSqlOwnership.Analyze(sql));
    }

    [Theory]
    [InlineData("DROP TABLE IF EXISTS module.Settings;")]
    [InlineData("DROP TABLE module.ArtifactConfigurationFiles;")]
    [InlineData("TRUNCATE TABLE module.Settings;")]
    [InlineData("ALTER SCHEMA module TRANSFER other.Settings;")]
    public void DynamicSql_OnModuleTables_IsAllowed(string statement)
    {
        foreach (var sql in DynamicForms(statement))
        {
            Assert.Empty(ModuleDefinitionSqlOwnership.Analyze(sql));
        }
    }

    private static string[] DynamicForms(string statement) =>
    [
        $"EXEC(N'{statement}');",
        $"EXEC sys.sp_executesql N'{statement}';",
        $"DECLARE @sql nvarchar(max) = N'{statement}'; EXEC(@sql);",
        $"EXEC(N'EXEC(N''{statement}'');');",
    ];
}
