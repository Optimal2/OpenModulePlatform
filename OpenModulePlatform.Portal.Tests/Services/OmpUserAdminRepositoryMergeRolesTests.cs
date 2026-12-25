using System.Text.Json;
using OpenModulePlatform.Portal.Services;
using OpenModulePlatform.Web.Shared.Security;

namespace OpenModulePlatform.Portal.Tests.Services;

/// <summary>
/// The duplicate ADFS user repair disables an account without moving the roles it holds
/// directly. The preview, the result and the audit entry must name the roles the kept
/// account does not have.
/// </summary>
public sealed class OmpUserAdminRepositoryMergeRolesTests : IClassFixture<MergeRolesTestFixture>
{
    private readonly MergeRolesTestFixture _fixture;
    private readonly OmpUserAdminRepository _repository;

    public OmpUserAdminRepositoryMergeRolesTests(MergeRolesTestFixture fixture)
    {
        _fixture = fixture;
        _repository = fixture.CreateUserAdminRepository();
    }

    [Fact]
    public async Task Preview_and_merge_report_the_roles_that_only_the_duplicate_holds()
    {
        var targetUserId = await _fixture.InsertUserAsync("Kept user");
        var duplicateUserId = await _fixture.InsertUserAsync("Duplicate user");
        await _fixture.InsertAdfsLinkAsync(duplicateUserId);
        var onlyOnDuplicate = await _fixture.InsertRoleAsync(duplicateUserId);
        await _fixture.InsertRoleAsync(duplicateUserId, targetUserId);
        var expected = new MergeAdfsRoleAssignment(onlyOnDuplicate.RoleId, onlyOnDuplicate.Name);

        var preview = await _repository.PreviewMergeAdfsDuplicateUserAsync(
            duplicateUserId,
            targetUserId,
            CancellationToken.None);

        Assert.True(preview.CanMerge);
        Assert.Equal(expected, Assert.Single(preview.DuplicateRolesNotMoved));

        var result = await _repository.MergeAdfsDuplicateUserAsync(
            duplicateUserId,
            targetUserId,
            "tester",
            CancellationToken.None);

        Assert.Equal(MergeAdfsDuplicateUserStatus.Merged, result.Status);
        Assert.Equal(1, result.MovedAuthLinkCount);
        Assert.Equal(expected, Assert.Single(result.DuplicateRolesNotMoved));
        Assert.Equal(1, await _fixture.CountRolesAsync(targetUserId));

        using var audit = JsonDocument.Parse(await _fixture.GetMergeAuditAfterJsonAsync(targetUserId, duplicateUserId));
        var auditedRole = Assert.Single(audit.RootElement.GetProperty("DuplicateRolesNotMoved").EnumerateArray());
        Assert.Equal(onlyOnDuplicate.RoleId, auditedRole.GetProperty("RoleId").GetInt32());
        Assert.Equal(onlyOnDuplicate.Name, auditedRole.GetProperty("Name").GetString());
    }

    [Fact]
    public async Task Nothing_is_reported_when_the_kept_user_has_the_same_roles()
    {
        var targetUserId = await _fixture.InsertUserAsync("Kept user");
        var duplicateUserId = await _fixture.InsertUserAsync("Duplicate user");
        await _fixture.InsertAdfsLinkAsync(duplicateUserId);
        await _fixture.InsertRoleAsync(duplicateUserId, targetUserId);

        var preview = await _repository.PreviewMergeAdfsDuplicateUserAsync(
            duplicateUserId,
            targetUserId,
            CancellationToken.None);

        Assert.True(preview.CanMerge);
        Assert.Empty(preview.DuplicateRolesNotMoved);
    }
}

public sealed class MergeRolesTestFixture() : CoreSchemaTestDatabase("MergeRoles")
{
    public OmpUserAdminRepository CreateUserAdminRepository()
        => new(CreateConnectionFactory(), new LocalPasswordHasher());

    public Task<int> InsertUserAsync(string displayName)
        => ScalarAsync<int>(
            @"
INSERT INTO omp.users (display_name, account_status) VALUES (@displayName, 1);
SELECT CAST(SCOPE_IDENTITY() AS int);",
            ("@displayName", displayName));

    public Task InsertAdfsLinkAsync(int userId)
        => ExecuteAsync(
            @"
IF NOT EXISTS (SELECT 1 FROM omp.auth_providers WHERE display_name = @provider)
    INSERT INTO omp.auth_providers (display_name) VALUES (@provider);
INSERT INTO omp.user_auth (user_id, provider_id, provider_user_key)
SELECT @userId, provider_id, @providerUserKey
FROM omp.auth_providers
WHERE display_name = @provider;",
            ("@provider", OmpAuthDefaults.AdfsProviderDisplayName),
            ("@userId", userId),
            ("@providerUserKey", "adfs-" + Guid.NewGuid().ToString("N")));

    /// <summary>Creates a role and assigns it directly to the given users.</summary>
    public async Task<(int RoleId, string Name)> InsertRoleAsync(params int[] userIds)
    {
        var name = "Role " + Guid.NewGuid().ToString("N");
        var roleId = await ScalarAsync<int>(
            @"
INSERT INTO omp.Roles (Name) VALUES (@name);
SELECT CAST(SCOPE_IDENTITY() AS int);",
            ("@name", name));
        foreach (var userId in userIds)
        {
            await ExecuteAsync(
                @"
INSERT INTO omp.RolePrincipals (RoleId, PrincipalType, Principal)
VALUES (@roleId, N'OmpUser', CONVERT(nvarchar(20), @userId));",
                ("@roleId", roleId),
                ("@userId", userId));
        }

        return (roleId, name);
    }

    public Task<int> CountRolesAsync(int userId)
        => ScalarAsync<int>(
            @"
SELECT COUNT(1)
FROM omp.RolePrincipals
WHERE PrincipalType = N'OmpUser'
  AND Principal = CONVERT(nvarchar(20), @userId);",
            ("@userId", userId));

    public Task<string> GetMergeAuditAfterJsonAsync(int targetUserId, int duplicateUserId)
        => ScalarAsync<string>(
            "SELECT AfterJson FROM omp.AuditLog WHERE Action = N'MergeAdfsDuplicateUser' AND TargetId = @targetId;",
            ("@targetId", $"target={targetUserId};duplicate={duplicateUserId}"));
}
