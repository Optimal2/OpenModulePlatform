using System.Text.RegularExpressions;
using OpenModulePlatform.TestSupport;

namespace OpenModulePlatform.Portal.Tests.Services;

/// <summary>
/// The Content initialize script runs again for every new module definition version, so its
/// UPDATE statements must leave operator-owned columns alone.
/// </summary>
public sealed class ContentWebAppSeedOwnershipTests
{
    private static readonly string Script = OmpRepositoryFiles.ReadRepositoryTextFile(
        "OpenModulePlatform.Web.ContentWebAppModule", "Sql", "2-initialize-content-webapp.sql");

    [Theory]
    [InlineData("omp.Modules")]
    [InlineData("omp.Apps")]
    [InlineData("omp.ModuleInstances")]
    [InlineData("omp.AppInstances")]
    [InlineData("omp.InstanceTemplateAppInstances")]
    public void Rerun_DoesNotOverwriteOperatorOwnedColumns(string table)
    {
        var assignments = ReadUpdateAssignments(table);

        Assert.Contains("DisplayName", assignments.Keys);
        Assert.DoesNotContain("IsEnabled", assignments.Keys);
        Assert.DoesNotContain("IsAllowed", assignments.Keys);
        Assert.DoesNotContain("DesiredState", assignments.Keys);
        Assert.DoesNotContain("HostId", assignments.Keys);
        Assert.DoesNotContain("InstanceTemplateHostId", assignments.Keys);
    }

    [Theory]
    [InlineData("omp.AppInstances")]
    [InlineData("omp.InstanceTemplateAppInstances")]
    public void Rerun_FillsDeploymentColumnsOnlyWhenMissing(string table)
    {
        var assignments = ReadUpdateAssignments(table);

        Assert.StartsWith("COALESCE(NULLIF(RoutePath, N''),", assignments["RoutePath"], StringComparison.Ordinal);
        Assert.StartsWith("COALESCE(NULLIF(InstallationName, N''),", assignments["InstallationName"], StringComparison.Ordinal);
    }

    // The script keeps one assignment per line.
    private static Dictionary<string, string> ReadUpdateAssignments(string table)
    {
        var update = Assert.Single(Regex.Matches(
            Script,
            @"\bUPDATE\s+" + Regex.Escape(table) + @"\s+SET\s+(?<body>.*?)\bWHERE\b",
            RegexOptions.Singleline | RegexOptions.CultureInvariant));

        return Regex.Matches(
                update.Groups["body"].Value,
                @"^\s*(?<column>\w+)\s*=\s*(?<value>[^\r\n]+)",
                RegexOptions.Multiline | RegexOptions.CultureInvariant)
            .ToDictionary(
                static match => match.Groups["column"].Value,
                static match => match.Groups["value"].Value,
                StringComparer.Ordinal);
    }
}
