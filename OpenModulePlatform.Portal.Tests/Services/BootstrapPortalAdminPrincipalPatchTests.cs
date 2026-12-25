using OpenModulePlatform.Portal.Services;
using OpenModulePlatform.TestSupport;

namespace OpenModulePlatform.Portal.Tests.Services;

/// <summary>
/// Verifies that re-running initialization scripts from the Portal keeps the principal type of
/// the existing portal administrator.
/// </summary>
public sealed class BootstrapPortalAdminPrincipalPatchTests
{
    private const string GroupPrincipal = @"EXAMPLE\Portal Admins";

    [Fact]
    public void CoreScript_WithGroupPrincipal_DeclaresGroupType()
    {
        var script = OmpRepositoryFiles.ReadRepositoryTextFile("sql", "2-initialize-openmoduleplatform.sql");

        var patched = OmpAdminRepository.PatchBootstrapPortalAdminPrincipal(script, "ADGroup", GroupPrincipal);

        Assert.Contains(
            @"DECLARE @BootstrapPortalAdminPrincipal nvarchar(256) = N'EXAMPLE\Portal Admins';",
            patched,
            StringComparison.Ordinal);
        Assert.Contains(
            "DECLARE @BootstrapPortalAdminPrincipalType nvarchar(50) = N'ADGroup';",
            patched,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// Stored definitions of earlier versions carry the legacy User migration with literal types.
    /// </summary>
    [Fact]
    public void LegacyUserMigration_WithGroupPrincipal_StillTargetsAdUser()
    {
        const string script = @"
DELETE legacy
FROM omp.RolePrincipals legacy
WHERE legacy.PrincipalType = N'User'
  AND EXISTS
  (
      SELECT 1
      FROM omp.RolePrincipals currentPrincipal
      WHERE currentPrincipal.RoleId = legacy.RoleId
        AND currentPrincipal.PrincipalType = N'ADUser'
        AND currentPrincipal.Principal = legacy.Principal
  );

UPDATE omp.RolePrincipals
SET PrincipalType = N'ADUser'
WHERE PrincipalType = N'User';";

        var patched = OmpAdminRepository.PatchBootstrapPortalAdminPrincipal(script, "ADGroup", GroupPrincipal);

        Assert.Equal(script, patched);
    }

    [Fact]
    public void PortalScript_WithGroupPrincipal_ChecksAndInsertsTheGroupType()
    {
        var script = OmpRepositoryFiles.ReadRepositoryTextFile(
            "OpenModulePlatform.Portal",
            "sql",
            "2-initialize-omp-portal.sql");

        var patched = OmpAdminRepository.PatchBootstrapPortalAdminPrincipal(script, "ADGroup", GroupPrincipal);

        Assert.Contains("AND PrincipalType = N'ADGroup'", patched, StringComparison.Ordinal);
        Assert.Contains(
            "VALUES(@PortalAdminsRoleId, N'ADGroup', @BootstrapPortalAdminPrincipal)",
            patched,
            StringComparison.Ordinal);
    }
}
