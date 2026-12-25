// File: OpenModulePlatform.Portal/Services/RbacAdminRepository.cs
using OpenModulePlatform.Portal.Security;
using OpenModulePlatform.Web.Shared.Services;
using Microsoft.Data.SqlClient;
using System.Data;
using System.Globalization;

namespace OpenModulePlatform.Portal.Services;

/// <summary>
/// Provides Portal-facing RBAC administration over the core OMP security tables.
/// </summary>
/// <remarks>
/// <para>
/// This repository intentionally keeps the RBAC model simple at the Portal layer:
/// roles and permissions are treated as first-class entities, while role-permission
/// and role-principal links are managed from the role screen where the operator
/// already has the relevant context.
/// </para>
/// <para>
/// The implementation uses explicit SQL rather than a generic abstraction so that the
/// table shape remains easy to understand and adjust while the schema is still evolving.
/// </para>
/// </remarks>
public sealed class RbacAdminRepository
{
    // Parameter sizes follow the omp schema (sql/1-setup-openmoduleplatform.sql).
    private const int NameColumnLength = 200;
    private const int DescriptionColumnLength = 500;
    private const int PrincipalTypeColumnLength = 50;
    private const int PrincipalColumnLength = 256;
    private const int ProviderUserKeyColumnLength = 1000;
    // Search terms are matched against display_name (200) or Principal (256).
    private const int SearchTermParameterLength = 256;

    private static bool IsBuiltInRoleName(string? name)
        => string.Equals(name, "PortalAdmins", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "Everyone", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "AuthenticatedUsers", StringComparison.OrdinalIgnoreCase);

    // The Portal checks these permissions by name, so renaming or deleting one locks users out.
    private static bool IsBuiltInPermissionName(string? name)
        => string.Equals(name, OmpPortalPermissions.Admin, StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, OmpPortalPermissions.View, StringComparison.OrdinalIgnoreCase);

    private readonly SqlConnectionFactory _db;

    public RbacAdminRepository(SqlConnectionFactory db)
    {
        _db = db;
    }

    /// <summary>
    /// Returns all roles together with lightweight usage counts.
    /// </summary>
    public async Task<IReadOnlyList<RoleRow>> GetRolesAsync(CancellationToken ct)
    {
        const string sql = @"
SELECT r.RoleId,
       r.Name,
       r.Description,
       (SELECT COUNT(1)
        FROM omp.RolePermissions rp
        WHERE rp.RoleId = r.RoleId) AS PermissionCount,
       (SELECT COUNT(1)
        FROM omp.RolePrincipals rpr
        WHERE rpr.RoleId = r.RoleId) AS PrincipalCount
FROM omp.Roles r
ORDER BY r.Name;";

        var rows = new List<RoleRow>();

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        await using var cmd = new SqlCommand(sql, conn);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);

        while (await rdr.ReadAsync(ct))
        {
            rows.Add(new RoleRow
            {
                RoleId = rdr.GetInt32(0),
                Name = rdr.GetString(1),
                Description = rdr.IsDBNull(2) ? null : rdr.GetString(2),
                PermissionCount = rdr.GetInt32(3),
                PrincipalCount = rdr.GetInt32(4)
            });
        }

        return rows;
    }

    /// <summary>
    /// Returns all permissions together with a count of referencing roles.
    /// </summary>
    public async Task<IReadOnlyList<PermissionRow>> GetPermissionsAsync(CancellationToken ct)
    {
        const string sql = @"
SELECT p.PermissionId,
       p.Name,
       p.Description,
       (SELECT COUNT(1)
        FROM omp.RolePermissions rp
        WHERE rp.PermissionId = p.PermissionId) AS RoleCount
FROM omp.Permissions p
ORDER BY p.Name;";

        var rows = new List<PermissionRow>();

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        await using var cmd = new SqlCommand(sql, conn);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);

        while (await rdr.ReadAsync(ct))
        {
            rows.Add(new PermissionRow
            {
                PermissionId = rdr.GetInt32(0),
                Name = rdr.GetString(1),
                Description = rdr.IsDBNull(2) ? null : rdr.GetString(2),
                RoleCount = rdr.GetInt32(3)
            });
        }

        return rows;
    }

    public async Task<RoleRow?> GetRoleAsync(int roleId, CancellationToken ct)
    {
        const string sql = @"
SELECT r.RoleId,
       r.Name,
       r.Description,
       (SELECT COUNT(1)
        FROM omp.RolePermissions rp
        WHERE rp.RoleId = r.RoleId) AS PermissionCount,
       (SELECT COUNT(1)
        FROM omp.RolePrincipals rpr
        WHERE rpr.RoleId = r.RoleId) AS PrincipalCount
FROM omp.Roles r
WHERE r.RoleId = @roleId;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@roleId", SqlDbType.Int).Value = roleId;

        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        if (!await rdr.ReadAsync(ct))
        {
            return null;
        }

        return new RoleRow
        {
            RoleId = rdr.GetInt32(0),
            Name = rdr.GetString(1),
            Description = rdr.IsDBNull(2) ? null : rdr.GetString(2),
            PermissionCount = rdr.GetInt32(3),
            PrincipalCount = rdr.GetInt32(4)
        };
    }

    public async Task<PermissionRow?> GetPermissionAsync(int permissionId, CancellationToken ct)
    {
        const string sql = @"
SELECT p.PermissionId,
       p.Name,
       p.Description,
       (SELECT COUNT(1)
        FROM omp.RolePermissions rp
        WHERE rp.PermissionId = p.PermissionId) AS RoleCount
FROM omp.Permissions p
WHERE p.PermissionId = @permissionId;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@permissionId", SqlDbType.Int).Value = permissionId;

        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        if (!await rdr.ReadAsync(ct))
        {
            return null;
        }

        return new PermissionRow
        {
            PermissionId = rdr.GetInt32(0),
            Name = rdr.GetString(1),
            Description = rdr.IsDBNull(2) ? null : rdr.GetString(2),
            RoleCount = rdr.GetInt32(3)
        };
    }

    /// <summary>
    /// Returns the permissions that are currently linked to a role.
    /// </summary>
    public async Task<IReadOnlyList<RolePermissionRow>> GetRolePermissionsAsync(int roleId, CancellationToken ct)
    {
        const string sql = @"
SELECT rp.RoleId,
       rp.PermissionId,
       p.Name
FROM omp.RolePermissions rp
INNER JOIN omp.Permissions p ON p.PermissionId = rp.PermissionId
WHERE rp.RoleId = @roleId
ORDER BY p.Name;";

        var rows = new List<RolePermissionRow>();

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@roleId", SqlDbType.Int).Value = roleId;

        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            rows.Add(new RolePermissionRow
            {
                RoleId = rdr.GetInt32(0),
                PermissionId = rdr.GetInt32(1),
                PermissionName = rdr.GetString(2)
            });
        }

        return rows;
    }

    /// <summary>
    /// Returns the principals that are currently linked to a role.
    /// </summary>
    public async Task<IReadOnlyList<RolePrincipalRow>> GetRolePrincipalsAsync(int roleId, CancellationToken ct)
    {
        const string sql = @"
SELECT rp.RoleId,
       rp.PrincipalType,
       rp.Principal,
       CASE
           WHEN rp.PrincipalType = N'OmpUser' AND u.user_id IS NOT NULL
               THEN CONCAT(u.display_name, N' (id: ', CONVERT(nvarchar(20), u.user_id), N')')
           ELSE rp.Principal
       END AS DisplayPrincipal
FROM omp.RolePrincipals rp
LEFT JOIN omp.users u
    ON rp.PrincipalType = N'OmpUser'
   AND TRY_CONVERT(int, rp.Principal) = u.user_id
WHERE rp.RoleId = @roleId
ORDER BY rp.PrincipalType,
         DisplayPrincipal;";

        var rows = new List<RolePrincipalRow>();

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@roleId", SqlDbType.Int).Value = roleId;

        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            rows.Add(new RolePrincipalRow
            {
                RoleId = rdr.GetInt32(0),
                PrincipalType = rdr.GetString(1),
                Principal = rdr.GetString(2),
                DisplayPrincipal = rdr.GetString(3)
            });
        }

        return rows;
    }

    /// <summary>
    /// Returns OMP users for lightweight role-principal autocomplete suggestions.
    /// </summary>
    public async Task<IReadOnlyList<PrincipalSuggestion>> SearchOmpUserPrincipalSuggestionsAsync(
        string? term,
        int maxResults,
        CancellationToken ct)
    {
        const string sql = @"
SELECT DISTINCT TOP (@maxResults)
       user_id,
       display_name
FROM omp.users
WHERE account_status = 1
  AND
  (
      @term = ''
      OR display_name LIKE @termPattern
      OR CONVERT(nvarchar(20), user_id) LIKE @termPattern
  )
ORDER BY display_name,
         user_id;";

        var rows = new List<PrincipalSuggestion>();
        term = term?.Trim() ?? string.Empty;

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@maxResults", SqlDbType.Int).Value = maxResults;
        AddNVarChar(cmd, "@term", term, SearchTermParameterLength);
        AddNVarChar(cmd, "@termPattern", OmpSqlPattern.ContainsPattern(term), SearchTermParameterLength);

        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            var userId = rdr.GetInt32(0);
            var displayName = rdr.GetString(1);
            rows.Add(new PrincipalSuggestion(
                userId.ToString(CultureInfo.InvariantCulture),
                $"{displayName} (id: {userId.ToString(CultureInfo.InvariantCulture)})"));
        }

        return rows;
    }

    /// <summary>
    /// Returns active OMP users that are not already linked to the role.
    /// </summary>
    public async Task<IReadOnlyList<OmpUserPrincipalOption>> GetAvailableOmpUserPrincipalOptionsAsync(
        int roleId,
        CancellationToken ct)
    {
        // The linked AD account is shown so an admin can tell two users with the
        // same display name apart; the first enabled AD link wins when there are
        // several (the picker is a display aid, the role stores the OMP user id).
        const string sql = @"
SELECT u.user_id,
       u.display_name,
       ad.provider_user_key AS ad_account
FROM omp.users u
OUTER APPLY
(
    SELECT TOP (1) ua.provider_user_key
    FROM omp.user_auth ua
    INNER JOIN omp.auth_providers ap ON ap.provider_id = ua.provider_id
    WHERE ua.user_id = u.user_id
      AND ap.display_name = N'AD'
      AND ua.auth_status = N'enabled'
    ORDER BY ua.user_auth_id
) ad
WHERE u.account_status = 1
  AND NOT EXISTS
  (
      SELECT 1
      FROM omp.RolePrincipals rp
      WHERE rp.RoleId = @roleId
        AND rp.PrincipalType = N'OmpUser'
        AND TRY_CONVERT(int, rp.Principal) = u.user_id
  )
  AND NOT EXISTS
  (
      SELECT 1
      FROM omp.RolePrincipals rp
      INNER JOIN omp.user_auth ua ON ua.provider_user_key = rp.Principal
      INNER JOIN omp.auth_providers ap ON ap.provider_id = ua.provider_id
      WHERE rp.RoleId = @roleId
        AND rp.PrincipalType = N'ADUser'
        AND ap.display_name = N'AD'
        AND ua.auth_status = N'enabled'
        AND ua.user_id = u.user_id
  )
ORDER BY u.display_name,
         u.user_id;";

        var rows = new List<OmpUserPrincipalOption>();

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@roleId", SqlDbType.Int).Value = roleId;
        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            rows.Add(new OmpUserPrincipalOption(
                rdr.GetInt32(0),
                rdr.GetString(1),
                rdr.IsDBNull(2) ? null : rdr.GetString(2)));
        }

        return rows;
    }

    /// <summary>
    /// Returns existing AD user principals for lightweight role-principal autocomplete suggestions.
    /// </summary>
    public async Task<IReadOnlyList<PrincipalSuggestion>> SearchAdUserPrincipalSuggestionsAsync(
        string? term,
        int maxResults,
        CancellationToken ct)
    {
        const string sql = @"
SELECT DISTINCT TOP (@maxResults)
       Principal
FROM omp.RolePrincipals
WHERE PrincipalType = N'ADUser'
  AND LTRIM(RTRIM(Principal)) <> N''
  AND
  (
      @term = ''
      OR Principal LIKE @termPattern
  )
ORDER BY Principal;";

        var rows = new List<PrincipalSuggestion>();
        term = term?.Trim() ?? string.Empty;

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@maxResults", SqlDbType.Int).Value = maxResults;
        AddNVarChar(cmd, "@term", term, SearchTermParameterLength);
        AddNVarChar(cmd, "@termPattern", OmpSqlPattern.ContainsPattern(term), SearchTermParameterLength);

        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            var principal = rdr.GetString(0).Trim();
            rows.Add(new PrincipalSuggestion(principal, principal));
        }

        return rows;
    }

    /// <summary>
    /// Returns existing AD group principals for lightweight role-principal autocomplete suggestions.
    /// </summary>
    public async Task<IReadOnlyList<PrincipalSuggestion>> SearchAdGroupPrincipalSuggestionsAsync(
        string? term,
        int maxResults,
        CancellationToken ct)
    {
        const string sql = @"
SELECT DISTINCT TOP (@maxResults)
       Principal
FROM omp.RolePrincipals
WHERE PrincipalType = N'ADGroup'
  AND LTRIM(RTRIM(Principal)) <> N''
  AND
  (
      @term = ''
      OR Principal LIKE @termPattern
  )
ORDER BY Principal;";

        var rows = new List<PrincipalSuggestion>();
        term = term?.Trim() ?? string.Empty;

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@maxResults", SqlDbType.Int).Value = maxResults;
        AddNVarChar(cmd, "@term", term, SearchTermParameterLength);
        AddNVarChar(cmd, "@termPattern", OmpSqlPattern.ContainsPattern(term), SearchTermParameterLength);

        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            var principal = rdr.GetString(0).Trim();
            rows.Add(new PrincipalSuggestion(principal, principal));
        }

        return rows;
    }

    public async Task<bool> OmpUserExistsAsync(int userId, CancellationToken ct)
    {
        const string sql = @"
SELECT COUNT(1)
FROM omp.users
WHERE user_id = @userId
  AND account_status = 1;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@userId", SqlDbType.Int).Value = userId;

        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) > 0;
    }

    public async Task<bool> IsAdUserPrincipalLinkedToOmpUserAsync(string principal, CancellationToken ct)
        => (await GetLinkedActiveOmpUsersForAdUserPrincipalAsync(principal, ct)).ActiveUserCount > 0;

    /// <summary>
    /// Resolves an AD user principal to the distinct active OMP users holding an
    /// enabled AD auth link for it. Production uniqueness on omp.user_auth is
    /// (provider_id, provider_user_hash) — a SHA-256 over the RAW key, hence
    /// case-sensitive — while this lookup is collation-based and case-insensitive,
    /// so links such as CONTOSO\anna and CONTOSO\ANNA on two different users both
    /// match. Callers must treat <see cref="AdLinkedActiveOmpUserResolution.ActiveUserCount"/>
    /// greater than one as ambiguous and abstain, the same fail-closed behavior
    /// the sign-in path (OmpAdfsAdAccountLinker.Resolve -> AmbiguousActive) and
    /// the bulk move (AmbiguousLinkedUsers) already have.
    /// </summary>
    public async Task<AdLinkedActiveOmpUserResolution> GetLinkedActiveOmpUsersForAdUserPrincipalAsync(string principal, CancellationToken ct)
    {
        const string sql = @"
SELECT COUNT(DISTINCT u.user_id) AS active_user_count,
       MIN(u.user_id) AS first_active_user_id
FROM omp.user_auth ua
INNER JOIN omp.auth_providers ap ON ap.provider_id = ua.provider_id
INNER JOIN omp.users u ON u.user_id = ua.user_id
WHERE ap.display_name = N'AD'
  AND ua.provider_user_key = @principal
  AND ua.auth_status = N'enabled'
  AND u.account_status = 1;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        await using var cmd = new SqlCommand(sql, conn);
        AddNVarChar(cmd, "@principal", principal, ProviderUserKeyColumnLength);

        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        if (!await rdr.ReadAsync(ct))
        {
            return AdLinkedActiveOmpUserResolution.None;
        }

        var activeUserCount = rdr.GetInt32(0);
        int? uniqueUserId = activeUserCount == 1 && !rdr.IsDBNull(1)
            ? rdr.GetInt32(1)
            : null;
        return new AdLinkedActiveOmpUserResolution(activeUserCount, uniqueUserId);
    }

    /// <summary>
    /// Returns permissions that are not yet linked to the specified role.
    /// </summary>
    public async Task<IReadOnlyList<PermissionRow>> GetAvailablePermissionsForRoleAsync(int roleId, CancellationToken ct)
    {
        const string sql = @"
SELECT p.PermissionId,
       p.Name,
       p.Description,
       CAST(0 AS int) AS RoleCount
FROM omp.Permissions p
WHERE NOT EXISTS
(
    SELECT 1
    FROM omp.RolePermissions rp
    WHERE rp.RoleId = @roleId
      AND rp.PermissionId = p.PermissionId
)
ORDER BY p.Name;";

        var rows = new List<PermissionRow>();

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@roleId", SqlDbType.Int).Value = roleId;

        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            rows.Add(new PermissionRow
            {
                PermissionId = rdr.GetInt32(0),
                Name = rdr.GetString(1),
                Description = rdr.IsDBNull(2) ? null : rdr.GetString(2),
                RoleCount = rdr.GetInt32(3)
            });
        }

        return rows;
    }

    public async Task<int> SaveRoleAsync(RoleEditData input, CancellationToken ct)
    {
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        if (input.RoleId == 0)
        {
            const string sql = @"
INSERT INTO omp.Roles(Name, Description)
VALUES (@Name, @Description);

SELECT CAST(SCOPE_IDENTITY() AS int);";

            await using var cmd = new SqlCommand(sql, conn);
            AddNVarChar(cmd, "@Name", input.Name, NameColumnLength);
            AddNVarChar(cmd, "@Description", input.Description, DescriptionColumnLength);

            return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
        }

        const string updateSql = @"
UPDATE omp.Roles
SET Name = @Name,
    Description = @Description,
    UpdatedUtc = SYSUTCDATETIME()
WHERE RoleId = @RoleId
  AND (Name NOT IN (N'PortalAdmins', N'Everyone', N'AuthenticatedUsers') OR Name = @Name);";

        int affected;
        await using (var update = new SqlCommand(updateSql, conn))
        {
            update.Parameters.Add("@RoleId", SqlDbType.Int).Value = input.RoleId;
            AddNVarChar(update, "@Name", input.Name, NameColumnLength);
            AddNVarChar(update, "@Description", input.Description, DescriptionColumnLength);
            affected = await update.ExecuteNonQueryAsync(ct);
        }

        if (affected == 0)
        {
            const string currentNameSql = "SELECT Name FROM omp.Roles WHERE RoleId = @RoleId;";
            await using var currentName = new SqlCommand(currentNameSql, conn);
            currentName.Parameters.Add("@RoleId", SqlDbType.Int).Value = input.RoleId;
            var roleName = await currentName.ExecuteScalarAsync(ct) as string;
            if (IsBuiltInRoleName(roleName) && !string.Equals(roleName, input.Name, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"The built-in role '{roleName}' cannot be renamed.");
            }
        }

        return input.RoleId;
    }

    public async Task<int> SavePermissionAsync(PermissionEditData input, CancellationToken ct)
    {
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        if (input.PermissionId == 0)
        {
            const string sql = @"
INSERT INTO omp.Permissions(Name, Description)
VALUES (@Name, @Description);

SELECT CAST(SCOPE_IDENTITY() AS int);";

            await using var cmd = new SqlCommand(sql, conn);
            AddNVarChar(cmd, "@Name", input.Name, NameColumnLength);
            AddNVarChar(cmd, "@Description", input.Description, DescriptionColumnLength);

            return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
        }

        const string updateSql = @"
UPDATE omp.Permissions
SET Name = @Name,
    Description = @Description,
    UpdatedUtc = SYSUTCDATETIME()
WHERE PermissionId = @PermissionId
  AND (Name NOT IN (N'OMP.Portal.Admin', N'OMP.Portal.View') OR Name = @Name);";

        int affected;
        await using (var update = new SqlCommand(updateSql, conn))
        {
            update.Parameters.Add("@PermissionId", SqlDbType.Int).Value = input.PermissionId;
            AddNVarChar(update, "@Name", input.Name, NameColumnLength);
            AddNVarChar(update, "@Description", input.Description, DescriptionColumnLength);
            affected = await update.ExecuteNonQueryAsync(ct);
        }

        if (affected == 0)
        {
            const string currentNameSql = "SELECT Name FROM omp.Permissions WHERE PermissionId = @PermissionId;";
            await using var currentName = new SqlCommand(currentNameSql, conn);
            currentName.Parameters.Add("@PermissionId", SqlDbType.Int).Value = input.PermissionId;
            var permissionName = await currentName.ExecuteScalarAsync(ct) as string;
            if (IsBuiltInPermissionName(permissionName)
                && !string.Equals(permissionName, input.Name, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"The built-in permission '{permissionName}' cannot be renamed.");
            }
        }

        return input.PermissionId;
    }

    /// <summary>
    /// Deletes a role and its linking rows in a single transaction.
    /// </summary>
    /// <remarks>R8-P3-9: reports whether the row itself was removed, not whether any of the
    /// cascade statements matched.</remarks>
    public async Task<bool> DeleteRoleAsync(int roleId, CancellationToken ct)
    {
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        await using var tx = await conn.BeginTransactionAsync(ct);
        try
        {
            var roleName = await GetRoleNameForUpdateAsync(conn, (SqlTransaction)tx, roleId, ct);
            if (roleName is null)
            {
                await tx.RollbackAsync(ct);
                return false;
            }

            if (IsBuiltInRoleName(roleName))
            {
                throw new InvalidOperationException($"The built-in role '{roleName}' cannot be deleted.");
            }

            await DeleteByRoleAsync(
                conn,
                (SqlTransaction)tx,
                "DELETE FROM omp.RolePrincipals WHERE RoleId = @RoleId;",
                roleId,
                ct);

            await DeleteByRoleAsync(
                conn,
                (SqlTransaction)tx,
                "DELETE FROM omp.RolePermissions WHERE RoleId = @RoleId;",
                roleId,
                ct);

            await DeleteByRoleAsync(
                conn,
                (SqlTransaction)tx,
                "DELETE FROM omp.banner_targets WHERE role_id = @RoleId;",
                roleId,
                ct);

            await DeleteByRoleAsync(
                conn,
                (SqlTransaction)tx,
                "DELETE FROM omp.config_settings WHERE ConfigRole = @RoleId;",
                roleId,
                ct);

            // A widget without rules is visible to everyone. Where this role is the only rule,
            // an administrator rule takes its place before the role's rows are deleted. The rows
            // stay locked so a concurrent role or permission delete cannot remove the other rules.
            await DeleteByRoleAsync(
                conn,
                (SqlTransaction)tx,
                @"IF OBJECT_ID(N'omp_portal.widget_permissions', N'U') IS NOT NULL
    EXEC sp_executesql N'
INSERT INTO omp_portal.widget_permissions(widget_id, permission_id, role_id)
SELECT DISTINCT removed.widget_id,
       (SELECT PermissionId FROM omp.Permissions WHERE Name = N''OMP.Portal.Admin''),
       NULL
FROM omp_portal.widget_permissions removed WITH (UPDLOCK, HOLDLOCK)
WHERE removed.role_id = @RoleId
  AND NOT EXISTS
  (
      SELECT 1
      FROM omp_portal.widget_permissions remaining WITH (UPDLOCK, HOLDLOCK)
      WHERE remaining.widget_id = removed.widget_id
        AND (remaining.role_id IS NULL OR remaining.role_id <> @RoleId)
  );',
        N'@RoleId int', @RoleId = @RoleId;",
                roleId,
                ct);

            // Two module-owned children were missed, so a role granted read access to a
            // content page could not be deleted (R8-P3-6).
            await DeleteByRoleAsync(
                conn,
                (SqlTransaction)tx,
                @"IF OBJECT_ID(N'omp_portal.widget_permissions', N'U') IS NOT NULL
    EXEC sp_executesql N'DELETE FROM omp_portal.widget_permissions WHERE role_id = @RoleId;',
        N'@RoleId int', @RoleId = @RoleId;",
                roleId,
                ct);

            await DeleteByRoleAsync(
                conn,
                (SqlTransaction)tx,
                @"IF OBJECT_ID(N'omp_content.content_role_access', N'U') IS NOT NULL
    EXEC sp_executesql N'DELETE FROM omp_content.content_role_access WHERE role_id = @RoleId;',
        N'@RoleId int', @RoleId = @RoleId;",
                roleId,
                ct);

            var affected = await DeleteByRoleAsync(
                conn,
                (SqlTransaction)tx,
                "DELETE FROM omp.Roles WHERE RoleId = @RoleId;",
                roleId,
                ct);

            await tx.CommitAsync(ct);
            return affected > 0;
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    /// <summary>
    /// Deletes a permission and any role links in a single transaction.
    /// </summary>
    /// <remarks>R8-P3-9: reports whether the row itself was removed, not whether any of the
    /// cascade statements matched.</remarks>
    public async Task<bool> DeletePermissionAsync(int permissionId, CancellationToken ct)
    {
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        await using var tx = await conn.BeginTransactionAsync(ct);
        try
        {
            var permissionName = await GetPermissionNameForUpdateAsync(conn, (SqlTransaction)tx, permissionId, ct);
            if (permissionName is null)
            {
                await tx.RollbackAsync(ct);
                return false;
            }

            if (IsBuiltInPermissionName(permissionName))
            {
                throw new InvalidOperationException($"The built-in permission '{permissionName}' cannot be deleted.");
            }

            // omp.Permissions has five FK children and there is no ON DELETE CASCADE, so a
            // missing one is a hard error rather than an orphan. Only RolePermissions was
            // cleared here, while the DeleteRoleAsync sibling above already clears
            // config_settings for its own scope column -- the asymmetry was exact: the role
            // path cleared ConfigRole, the permission path never cleared ConfigPermission.
            // With a module installed that syncs its permissions on startup, it creates AppPermissions
            // rows automatically, which made every module permission undeletable (R8-P3-3 /
            // R7-F25).
            await DeleteByPermissionAsync(
                conn,
                (SqlTransaction)tx,
                "DELETE FROM omp.RolePermissions WHERE PermissionId = @PermissionId;",
                permissionId,
                ct);

            // An app or widget without rules is visible to everyone. Where this permission is
            // the only rule, an administrator rule takes its place before the rows are deleted.
            // The rows stay locked so a concurrent delete cannot remove the other rules.
            await DeleteByPermissionAsync(
                conn,
                (SqlTransaction)tx,
                @"INSERT INTO omp.AppPermissions(AppId, PermissionId, RequireAll)
SELECT removed.AppId,
       (SELECT PermissionId FROM omp.Permissions WHERE Name = N'OMP.Portal.Admin'),
       0
FROM omp.AppPermissions removed WITH (UPDLOCK, HOLDLOCK)
WHERE removed.PermissionId = @PermissionId
  AND NOT EXISTS
  (
      SELECT 1
      FROM omp.AppPermissions remaining WITH (UPDLOCK, HOLDLOCK)
      WHERE remaining.AppId = removed.AppId
        AND remaining.PermissionId <> @PermissionId
  );",
                permissionId,
                ct);

            await DeleteByPermissionAsync(
                conn,
                (SqlTransaction)tx,
                "DELETE FROM omp.AppPermissions WHERE PermissionId = @PermissionId;",
                permissionId,
                ct);

            await DeleteByPermissionAsync(
                conn,
                (SqlTransaction)tx,
                "DELETE FROM omp.config_settings WHERE ConfigPermission = @PermissionId;",
                permissionId,
                ct);

            // Module-owned; guarded so the statements are no-ops where the module is absent.
            await DeleteByPermissionAsync(
                conn,
                (SqlTransaction)tx,
                @"IF OBJECT_ID(N'omp_portal.widget_permissions', N'U') IS NOT NULL
    EXEC sp_executesql N'
INSERT INTO omp_portal.widget_permissions(widget_id, permission_id, role_id)
SELECT DISTINCT removed.widget_id,
       (SELECT PermissionId FROM omp.Permissions WHERE Name = N''OMP.Portal.Admin''),
       NULL
FROM omp_portal.widget_permissions removed WITH (UPDLOCK, HOLDLOCK)
WHERE removed.permission_id = @PermissionId
  AND NOT EXISTS
  (
      SELECT 1
      FROM omp_portal.widget_permissions remaining WITH (UPDLOCK, HOLDLOCK)
      WHERE remaining.widget_id = removed.widget_id
        AND (remaining.permission_id IS NULL OR remaining.permission_id <> @PermissionId)
  );',
        N'@PermissionId int', @PermissionId = @PermissionId;",
                permissionId,
                ct);

            await DeleteByPermissionAsync(
                conn,
                (SqlTransaction)tx,
                @"IF OBJECT_ID(N'omp_portal.widget_permissions', N'U') IS NOT NULL
    EXEC sp_executesql N'DELETE FROM omp_portal.widget_permissions WHERE permission_id = @PermissionId;',
        N'@PermissionId int', @PermissionId = @PermissionId;",
                permissionId,
                ct);

            var affected = await DeleteByPermissionAsync(
                conn,
                (SqlTransaction)tx,
                "DELETE FROM omp.Permissions WHERE PermissionId = @PermissionId;",
                permissionId,
                ct);

            await tx.CommitAsync(ct);
            return affected > 0;
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    public async Task AddPermissionToRoleAsync(int roleId, int permissionId, CancellationToken ct)
    {
        const string sql = @"
IF NOT EXISTS
(
    SELECT 1
    FROM omp.RolePermissions
    WHERE RoleId = @RoleId
      AND PermissionId = @PermissionId
)
BEGIN
    INSERT INTO omp.RolePermissions(RoleId, PermissionId)
    VALUES (@RoleId, @PermissionId);

    UPDATE omp.Roles
    SET UpdatedUtc = SYSUTCDATETIME()
    WHERE RoleId = @RoleId;
END";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@RoleId", SqlDbType.Int).Value = roleId;
        cmd.Parameters.Add("@PermissionId", SqlDbType.Int).Value = permissionId;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task RemovePermissionFromRoleAsync(int roleId, int permissionId, CancellationToken ct)
    {
        const string sql = @"
DELETE FROM omp.RolePermissions
WHERE RoleId = @RoleId
  AND PermissionId = @PermissionId;

IF @@ROWCOUNT > 0
BEGIN
    UPDATE omp.Roles
    SET UpdatedUtc = SYSUTCDATETIME()
    WHERE RoleId = @RoleId;
END";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            var roleName = await GetRoleNameForUpdateAsync(conn, tx, roleId, ct);
            if (string.Equals(roleName, "PortalAdmins", StringComparison.OrdinalIgnoreCase))
            {
                var permissionName = await GetPermissionNameForUpdateAsync(conn, tx, permissionId, ct);
                if (string.Equals(permissionName, OmpPortalPermissions.Admin, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"The permission '{permissionName}' cannot be removed from the built-in role '{roleName}'.");
                }
            }

            await using var cmd = new SqlCommand(sql, conn, tx);
            cmd.Parameters.Add("@RoleId", SqlDbType.Int).Value = roleId;
            cmd.Parameters.Add("@PermissionId", SqlDbType.Int).Value = permissionId;
            await cmd.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    public async Task<bool> AddPrincipalToRoleAsync(
        int roleId,
        string principalType,
        string principal,
        CancellationToken ct)
    {
        const string sql = @"
IF NOT EXISTS
(
    SELECT 1
    FROM omp.RolePrincipals
    WHERE RoleId = @RoleId
      AND PrincipalType = @PrincipalType
      AND Principal = @Principal
)
BEGIN
    INSERT INTO omp.RolePrincipals(RoleId, PrincipalType, Principal)
    VALUES (@RoleId, @PrincipalType, @Principal);

    UPDATE omp.Roles
    SET UpdatedUtc = SYSUTCDATETIME()
    WHERE RoleId = @RoleId;

    SELECT CAST(1 AS bit);
END
ELSE
BEGIN
    SELECT CAST(0 AS bit);
END";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@RoleId", SqlDbType.Int).Value = roleId;
        AddNVarChar(cmd, "@PrincipalType", principalType, PrincipalTypeColumnLength);
        AddNVarChar(cmd, "@Principal", principal, PrincipalColumnLength);

        var result = await cmd.ExecuteScalarAsync(ct);
        return result is bool added && added;
    }

    public async Task RemovePrincipalFromRoleAsync(
        int roleId,
        string principalType,
        string principal,
        CancellationToken ct)
    {
        const string sql = @"
DELETE FROM omp.RolePrincipals
WHERE RoleId = @RoleId
  AND PrincipalType = @PrincipalType
  AND Principal = @Principal;

IF @@ROWCOUNT > 0
BEGIN
    UPDATE omp.Roles
    SET UpdatedUtc = SYSUTCDATETIME()
    WHERE RoleId = @RoleId;
END";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            var roleName = await GetRoleNameForUpdateAsync(conn, tx, roleId, ct);
            if (IsBuiltInRoleName(roleName))
            {
                const string countSql = @"
SELECT COUNT(1)
FROM omp.RolePrincipals WITH (UPDLOCK, HOLDLOCK)
WHERE RoleId = @RoleId;";
                await using var count = new SqlCommand(countSql, conn, tx);
                count.Parameters.Add("@RoleId", SqlDbType.Int).Value = roleId;
                var principalCount = Convert.ToInt32(await count.ExecuteScalarAsync(ct));

                const string targetExistsSql = @"
SELECT COUNT(1)
FROM omp.RolePrincipals WITH (UPDLOCK, HOLDLOCK)
WHERE RoleId = @RoleId
  AND PrincipalType = @PrincipalType
  AND Principal = @Principal;";
                await using var targetExists = new SqlCommand(targetExistsSql, conn, tx);
                targetExists.Parameters.Add("@RoleId", SqlDbType.Int).Value = roleId;
                AddNVarChar(targetExists, "@PrincipalType", principalType, PrincipalTypeColumnLength);
                AddNVarChar(targetExists, "@Principal", principal, PrincipalColumnLength);
                var targetExistsCount = Convert.ToInt32(await targetExists.ExecuteScalarAsync(ct));
                if (principalCount == 1 && targetExistsCount == 1)
                {
                    throw new InvalidOperationException($"The last principal of the built-in role '{roleName}' cannot be removed.");
                }
            }

            await using var cmd = new SqlCommand(sql, conn, tx);
            cmd.Parameters.Add("@RoleId", SqlDbType.Int).Value = roleId;
            AddNVarChar(cmd, "@PrincipalType", principalType, PrincipalTypeColumnLength);
            AddNVarChar(cmd, "@Principal", principal, PrincipalColumnLength);

            await cmd.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    private static async Task<string?> GetRoleNameForUpdateAsync(
        SqlConnection conn,
        SqlTransaction tx,
        int roleId,
        CancellationToken ct)
    {
        const string sql = "SELECT Name FROM omp.Roles WITH (UPDLOCK, HOLDLOCK) WHERE RoleId = @RoleId;";
        await using var cmd = new SqlCommand(sql, conn, tx);
        cmd.Parameters.Add("@RoleId", SqlDbType.Int).Value = roleId;
        return await cmd.ExecuteScalarAsync(ct) as string;
    }

    private static async Task<string?> GetPermissionNameForUpdateAsync(
        SqlConnection conn,
        SqlTransaction tx,
        int permissionId,
        CancellationToken ct)
    {
        const string sql = "SELECT Name FROM omp.Permissions WITH (UPDLOCK, HOLDLOCK) WHERE PermissionId = @PermissionId;";
        await using var cmd = new SqlCommand(sql, conn, tx);
        cmd.Parameters.Add("@PermissionId", SqlDbType.Int).Value = permissionId;
        return await cmd.ExecuteScalarAsync(ct) as string;
    }

    private static async Task<int> DeleteByRoleAsync(
        SqlConnection conn,
        SqlTransaction tx,
        string sql,
        int roleId,
        CancellationToken ct)
    {
        await using var cmd = new SqlCommand(sql, conn, tx);
        cmd.Parameters.Add("@RoleId", SqlDbType.Int).Value = roleId;
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<int> DeleteByPermissionAsync(
        SqlConnection conn,
        SqlTransaction tx,
        string sql,
        int permissionId,
        CancellationToken ct)
    {
        await using var cmd = new SqlCommand(sql, conn, tx);
        cmd.Parameters.Add("@PermissionId", SqlDbType.Int).Value = permissionId;
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Adds an nvarchar parameter sized to its column. A longer value keeps its own
    /// length instead of being truncated by SqlClient, so an over-long write still
    /// fails and an over-long lookup still finds nothing, exactly as before.
    /// </summary>
    private static void AddNVarChar(SqlCommand cmd, string name, string? value, int columnLength)
    {
        var size = value is not null && value.Length > columnLength ? value.Length : columnLength;
        cmd.Parameters.Add(name, SqlDbType.NVarChar, size).Value = (object?)value ?? DBNull.Value;
    }
}

/// <summary>
/// Lightweight role row used in list and detail views.
/// </summary>
public sealed class RoleRow
{
    public int RoleId { get; set; }

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    public int PermissionCount { get; set; }

    public int PrincipalCount { get; set; }
}

/// <summary>
/// Lightweight permission row used in list and detail views.
/// </summary>
public sealed class PermissionRow
{
    public int PermissionId { get; set; }

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    public int RoleCount { get; set; }
}

/// <summary>
/// Link row between a role and a permission.
/// </summary>
public sealed class RolePermissionRow
{
    public int RoleId { get; set; }

    public int PermissionId { get; set; }

    public string PermissionName { get; set; } = string.Empty;
}

/// <summary>
/// Link row between a role and a principal.
/// </summary>
public sealed class RolePrincipalRow
{
    public int RoleId { get; set; }

    public string PrincipalType { get; set; } = string.Empty;

    public string Principal { get; set; } = string.Empty;

    public string DisplayPrincipal { get; set; } = string.Empty;
}

public sealed record PrincipalSuggestion(string Value, string Label);

/// <summary>An active OMP user a role does not have yet, as shown in the role page's user picker.</summary>
public sealed record OmpUserPrincipalOption(int UserId, string DisplayName, string? AdAccount);

/// <summary>
/// The result of resolving an AD user principal to actively linked OMP users.
/// <see cref="UniqueUserId"/> is only set when exactly one active user resolved;
/// an <see cref="ActiveUserCount"/> greater than one is an ambiguity and callers
/// must abstain rather than pick a user.
/// </summary>
public sealed record AdLinkedActiveOmpUserResolution(int ActiveUserCount, int? UniqueUserId)
{
    public static readonly AdLinkedActiveOmpUserResolution None = new(0, null);
}

/// <summary>
/// Mutable edit model for a role.
/// </summary>
public sealed class RoleEditData
{
    public int RoleId { get; set; }

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }
}

/// <summary>
/// Mutable edit model for a permission.
/// </summary>
public sealed class PermissionEditData
{
    public int PermissionId { get; set; }

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }
}
