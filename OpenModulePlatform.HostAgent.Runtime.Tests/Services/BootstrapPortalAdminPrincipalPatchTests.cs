using System.Text.RegularExpressions;
using OpenModulePlatform.HostAgent.Runtime.Services;
using OpenModulePlatform.TestSupport;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

/// <summary>
/// The repository's own bootstrap scripts, patched with an existing PortalAdmins principal.
/// </summary>
public sealed class BootstrapPortalAdminPrincipalPatchTests
{
    private const string GroupPrincipal = @"CONTOSO\OMP Portal Admins";

    [Fact]
    public void CoreSetupScript_KeepsTheLegacyUserMigration()
    {
        var script = OmpRepositoryFiles.ReadRepositoryTextFile("sql", "1-setup-openmoduleplatform.sql");
        // The placeholder check constraint is what makes an import patch this script at all.
        Assert.Contains("__BOOTSTRAP_PORTAL_ADMIN_PRINCIPAL__", script, StringComparison.Ordinal);

        var patched = OmpHostArtifactRepository.ApplyBootstrapPortalAdminPrincipal(script, GroupPrincipal, "ADGroup");

        Assert.Matches(new Regex(@"SET PrincipalType = N'ADUser'\s+WHERE PrincipalType = N'User';"), patched);
        Assert.Contains("currentPrincipal.PrincipalType = N'ADUser'", patched, StringComparison.Ordinal);
    }

    [Fact]
    public void PortalInitializeScript_LooksUpAndInsertsAGroupPrincipal()
    {
        var script = OmpRepositoryFiles.ReadRepositoryTextFile("OpenModulePlatform.Portal", "sql", "2-initialize-omp-portal.sql");

        var patched = OmpHostArtifactRepository.ApplyBootstrapPortalAdminPrincipal(script, GroupPrincipal, "ADGroup");

        Assert.Contains($"DECLARE @BootstrapPortalAdminPrincipal nvarchar(256) = N'{GroupPrincipal}';", patched, StringComparison.Ordinal);
        Assert.Matches(new Regex(@"PrincipalType = N'ADGroup'\s+AND Principal = @BootstrapPortalAdminPrincipal"), patched);
        Assert.Contains("VALUES(@PortalAdminsRoleId, N'ADGroup', @BootstrapPortalAdminPrincipal)", patched, StringComparison.Ordinal);
        Assert.DoesNotContain("N'ADUser'", patched, StringComparison.Ordinal);
    }

    [Fact]
    public void PrincipalEndingInDollar_IsInsertedLiterally()
    {
        var script = OmpRepositoryFiles.ReadRepositoryTextFile("sql", "2-initialize-openmoduleplatform.sql");

        var patched = OmpHostArtifactRepository.ApplyBootstrapPortalAdminPrincipal(script, @"CONTOSO\OMPHOST01$", "ADUser");

        Assert.Contains(@"DECLARE @BootstrapPortalAdminPrincipal nvarchar(256) = N'CONTOSO\OMPHOST01$';", patched, StringComparison.Ordinal);
    }
}
