using OpenModulePlatform.Installation;
using OpenModulePlatform.Installer.Core;
using OpenModulePlatform.Installer.Install;

namespace OpenModulePlatform.Installer.Tests;

/// <summary>
/// Pins the installer's end of WP1: the shared chain surfaces runtime access
/// findings, and the final summary warning (with account name and admin SQL)
/// reaches the installer's own progress sink.
/// </summary>
public sealed class RuntimeAccessSummaryTests
{
    [Fact]
    public async Task Shared_chain_with_sql_disabled_returns_no_findings()
    {
        var account = ServiceAccountClassifier.Classify(null, "SERVER01");
        var evaluation = new PrerequisiteEvaluation(
            [],
            IsServerOs: true,
            [],
            HostingBundleRequired: false,
            HostingBundleRepairRequired: false,
            HostingBundleInstallerPath: null,
            RequiredRuntimeMajor: 10,
            account);
        var config = new BootstrapConfig
        {
            Sql = new SqlBootstrapOptions { Enabled = false },
            ArtifactStoreRoot = Path.Join(Path.GetTempPath(), "omp-installer-tests", Guid.NewGuid().ToString("N")),
            HostAgent = new HostAgentInstallOptions { Enabled = false },
        };
        var request = new InstallRequest(config, @"C:\pkg\hosts\prod\bootstrap.json", @"C:\pkg", evaluation, "s3cret");

        var findings = await InstallOrchestrator.RunSharedInstallChainAsync(
            request,
            new ListInstallProgress(),
            CancellationToken.None);

        Assert.Empty(findings);
        Assert.Empty(RuntimeDatabaseAccessReport.BuildFinalSummaryLines(
            config.Sql.Database, findings, RuntimeDatabaseAccessPolicy.RequiresExecuteGrant));
    }

    [Fact]
    public void Final_summary_warning_reaches_the_installer_progress_sink()
    {
        var progress = new ListInstallProgress();
        var findings = new List<RuntimeDatabaseAccessFinding>
        {
            new(@"CONTOSO\svc-webapp", RuntimeDatabaseAccessState.LoginMissing, "No SQL Server login exists."),
            new(@"CONTOSO\svc-blind", RuntimeDatabaseAccessState.NotReadable, "could not be verified; unmeasured"),
        };

        RuntimeDatabaseAccessReport.WriteFinalSummary(
            progress, "OpenModulePlatform", findings, RuntimeDatabaseAccessPolicy.RequiresExecuteGrant);

        var text = string.Join(Environment.NewLine, progress.Lines);
        Assert.Contains("WARNING", text, StringComparison.Ordinal);
        Assert.Contains(@"CONTOSO\svc-webapp", text, StringComparison.Ordinal);
        Assert.Contains("CREATE LOGIN", text, StringComparison.Ordinal);
        Assert.Contains("CREATE USER", text, StringComparison.Ordinal);
        Assert.Contains("db_datareader", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(@"CONTOSO\svc-blind", text, StringComparison.Ordinal);
    }
}
