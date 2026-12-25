// File: OpenModulePlatform.Portal/Pages/Admin/Rbac/Role.cshtml.cs
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using OpenModulePlatform.Portal.Localization;
using Microsoft.Extensions.Options;
using OpenModulePlatform.Portal.Models;
using OpenModulePlatform.Portal.Services;
using OpenModulePlatform.Web.Shared.ActivityLog;
using OpenModulePlatform.Web.Shared.Options;
using OpenModulePlatform.Web.Shared.Services;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Security.Principal;
using System.Text.RegularExpressions;

namespace OpenModulePlatform.Portal.Pages.Admin.Rbac;

/// <summary>
/// Edits a role and its related permission and principal assignments.
/// Role-centric editing keeps RBAC administration aligned with how operators typically reason about access.
/// </summary>
public sealed class RoleModel : Pages.Admin.OmpPortalPageModel
{
    private static readonly Regex NamePattern = new(
        "^[A-Za-z0-9][A-Za-z0-9._-]{0,199}$",
        RegexOptions.Compiled);

    private static readonly Regex OmpUserPrincipalLabelPattern = new(
        @"\(id:\s*(\d+)\)\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly RbacAdminRepository _repo;
    private readonly ActivityLogWriter _activityLog;

    public RoleModel(
        IOptions<WebAppOptions> options,
        RbacService rbac,
        RbacAdminRepository repo,
        ActivityLogWriter activityLog)
        : base(options, rbac)
    {
        _repo = repo;
        _activityLog = activityLog;
    }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    [BindProperty]
    public string? NewPrincipal { get; set; }

    [BindProperty]
    public string? ReturnUrl { get; set; }

    [TempData]
    public string? StatusMessage { get; set; }

    public string OriginalName { get; private set; } = string.Empty;

    public string OriginalDescription { get; private set; } = string.Empty;

    public bool IsCreate => Input.RoleId == 0;

    public IReadOnlyList<RolePermissionRow> Permissions { get; private set; } = [];

    public IReadOnlyList<RolePrincipalRow> Principals { get; private set; } = [];

    public IReadOnlyList<OptionItem> AvailablePermissionOptions { get; private set; } = [];

    public IReadOnlyList<OmpUserPrincipalOption> OmpUserOptions { get; private set; } = [];

    public IReadOnlyList<PrincipalTypeOptionItem> PrincipalTypeOptions =>
    [
        new() { Value = "OmpUser", Label = T("OMP user") },
        new() { Value = "ADUser", Label = T("AD user") },
        new() { Value = "ADGroup", Label = T("AD group") }
    ];

    public async Task<IActionResult> OnGet(int? roleId, CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
        {
            return guard;
        }

        if (!roleId.HasValue)
        {
            SetOriginalValues(null, null);
            SetTitles("Create role");
            return Page();
        }

        var role = await _repo.GetRoleAsync(roleId.Value, ct);
        if (role is null)
        {
            return NotFound();
        }

        Input = new InputModel
        {
            RoleId = role.RoleId,
            Name = role.Name,
            Description = role.Description
        };

        SetOriginalValues(role.Name, role.Description);
        await LoadDetailsAsync(ct);
        SetTitles("Edit role");
        return Page();
    }

    public async Task<IActionResult> OnPost(CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
        {
            return guard;
        }

        ValidateRole();
        if (!ModelState.IsValid)
        {
            await ReloadExistingRoleStateAsync(ct);
            SetTitles(IsCreate ? "Create role" : "Edit role");
            return Page();
        }

        try
        {
            var roleId = await _repo.SaveRoleAsync(
                new RoleEditData
                {
                    RoleId = Input.RoleId,
                    Name = Input.Name.Trim(),
                    Description = Clean(Input.Description)
                },
                ct);

            await _activityLog.WriteAsync(new ActivityEntry
            {
                Event = IsCreate ? "role.created" : "role.updated",
                MessageKey = IsCreate ? "role.created" : "role.updated",
                Summary = $"{(IsCreate ? "Created" : "Updated")} role '{Input.Name.Trim()}' (#{roleId})",
                Subject = new ActivitySubject("role", roleId.ToString(System.Globalization.CultureInfo.InvariantCulture), Input.Name.Trim()),
                Args = new Dictionary<string, object?> { ["name"] = Input.Name.Trim(), ["roleId"] = roleId }
            }, User, ct);
            StatusMessage = IsCreate ? T("Role created.") : T("Role updated.");
            return RedirectAfterSave(roleId);
        }
        catch (InvalidOperationException)
        {
            await ReloadExistingRoleStateAsync(ct);
            SetTitles(IsCreate ? "Create role" : "Edit role");
            ModelState.AddModelError(string.Empty, T("Built-in roles cannot be renamed."));
            return Page();
        }
        catch (SqlException ex)
        {
            await ReloadExistingRoleStateAsync(ct);
            SetTitles(IsCreate ? "Create role" : "Edit role");
            ModelState.AddModelError(
                string.Empty,
                T(ToFriendlySqlMessage(ex, "The role could not be saved.")));

            return Page();
        }
    }

    public async Task<IActionResult> OnPostAddPermission(int permissionId, CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
        {
            return guard;
        }

        if (Input.RoleId <= 0)
        {
            return RedirectToSecurityRoles();
        }

        if (permissionId <= 0)
        {
            await LoadDetailsAsync(ct);
            SetTitles("Edit role");
            ModelState.AddModelError(string.Empty, T("Select a permission to add."));
            return Page();
        }

        await _repo.AddPermissionToRoleAsync(Input.RoleId, permissionId, ct);
        await WriteRoleEventAsync("role.permission_added", $"Added permission #{permissionId} to role #{Input.RoleId}",
            data: new Dictionary<string, object?> { ["permissionId"] = permissionId },
            args: new Dictionary<string, object?> { ["permissionId"] = permissionId }, ct);
        StatusMessage = T("Permission added to role.");
        return RedirectToSecurityRole(Input.RoleId);
    }

    public async Task<IActionResult> OnPostRemovePermission(int permissionId, CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
        {
            return guard;
        }

        if (Input.RoleId <= 0)
        {
            return RedirectToSecurityRoles();
        }

        try
        {
            await _repo.RemovePermissionFromRoleAsync(Input.RoleId, permissionId, ct);
        }
        catch (InvalidOperationException)
        {
            StatusMessage = T("This permission cannot be removed from the built-in role.");
            return RedirectToSecurityRole(Input.RoleId);
        }

        await WriteRoleEventAsync("role.permission_removed", $"Removed permission #{permissionId} from role #{Input.RoleId}",
            data: new Dictionary<string, object?> { ["permissionId"] = permissionId },
            args: new Dictionary<string, object?> { ["permissionId"] = permissionId }, ct);
        StatusMessage = T("Permission removed from role.");
        return RedirectToSecurityRole(Input.RoleId);
    }

    public async Task<IActionResult> OnPostAddPrincipal(
        string principalType,
        string? principal,
        int[]? selectedOmpUserIds,
        bool preserveAdPrincipal,
        CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
        {
            return guard;
        }

        if (Input.RoleId <= 0)
        {
            return RedirectToSecurityRoles();
        }

        var candidates = BuildPrincipalCandidates(principalType, principal, selectedOmpUserIds, preserveAdPrincipal);
        if (candidates.Count == 0)
        {
            await LoadDetailsAsync(ct);
            SetTitles("Edit role");
            ModelState.AddModelError(
                string.Empty, T("Select at least one principal to add."));
            NewPrincipal = principal;
            return Page();
        }

        var result = new PrincipalBatchResult();
        try
        {
            await AddPrincipalCandidatesAsync(candidates, result, ct);
        }
        finally
        {
            // Each principal is committed on its own, so the ones already stored are logged
            // even when a later one fails or the request is cancelled.
            if (result.Added > 0)
            {
                // The principal list is audit detail (data); the template only needs the count and the type.
                await WriteRoleEventAsync("role.principals_added", $"Added {result.Added} principal(s) of type '{principalType}' to role #{Input.RoleId}",
                    data: new Dictionary<string, object?> { ["principalType"] = principalType, ["added"] = result.Added, ["candidates"] = candidates.Count, ["principals"] = result.AddedPrincipals.ToArray() },
                    args: new Dictionary<string, object?> { ["added"] = result.Added, ["principalType"] = principalType }, CancellationToken.None);
            }
        }

        StatusMessage = BuildPrincipalBatchStatusMessage(result);
        return RedirectToSecurityRole(Input.RoleId);
    }

    public async Task<IActionResult> OnPostRemovePrincipal(string principalType, string principal, CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
        {
            return guard;
        }

        if (Input.RoleId <= 0)
        {
            return RedirectToSecurityRoles();
        }

        try
        {
            await _repo.RemovePrincipalFromRoleAsync(Input.RoleId, principalType, principal, ct);
        }
        catch (InvalidOperationException)
        {
            StatusMessage = T("The last principal of a built-in role cannot be removed.");
            return RedirectToSecurityRole(Input.RoleId);
        }

        await WriteRoleEventAsync("role.principal_removed", $"Removed principal '{principal}' ({principalType}) from role #{Input.RoleId}",
            data: new Dictionary<string, object?> { ["principalType"] = principalType, ["principal"] = principal },
            args: new Dictionary<string, object?> { ["principal"] = principal, ["principalType"] = principalType }, ct);
        StatusMessage = T("Principal removed from role.");
        return RedirectToSecurityRole(Input.RoleId);
    }

    /// <summary>
    /// Returns lightweight autocomplete suggestions for known role principals.
    /// </summary>
    public async Task<IActionResult> OnGetPrincipalSuggestions(string principalType, string? term, CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
        {
            return guard;
        }

        principalType = Clean(principalType) ?? string.Empty;
        term = Clean(term) ?? string.Empty;

        if (string.Equals(principalType, "OmpUser", StringComparison.OrdinalIgnoreCase))
        {
            var suggestions = await _repo.SearchOmpUserPrincipalSuggestionsAsync(term, 12, ct);
            return new JsonResult(suggestions);
        }

        if (string.Equals(principalType, "ADUser", StringComparison.OrdinalIgnoreCase))
        {
            var suggestions = await _repo.SearchAdUserPrincipalSuggestionsAsync(term, 12, ct);
            return new JsonResult(suggestions);
        }

        if (string.Equals(principalType, "ADGroup", StringComparison.OrdinalIgnoreCase))
        {
            var suggestions = await _repo.SearchAdGroupPrincipalSuggestionsAsync(term, 12, ct);
            return new JsonResult(suggestions);
        }

        return new JsonResult(Array.Empty<PrincipalSuggestion>());
    }

    // The Portal pilots envelope version 2: every role event carries its event
    // key as the message key and exactly the values in its summary as arguments
    // (plus the role id every summary names). Data stays the audit detail.
    private Task WriteRoleEventAsync(string eventKey, string summary, Dictionary<string, object?>? data, Dictionary<string, object?>? args, CancellationToken ct)
    {
        args = new Dictionary<string, object?>(args ?? new Dictionary<string, object?>()) { ["roleId"] = Input.RoleId };
        return _activityLog.WriteAsync(new ActivityEntry
        {
            Event = eventKey,
            MessageKey = eventKey,
            Summary = summary,
            Subject = new ActivitySubject("role", Input.RoleId.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            Data = data,
            Args = args
        }, User, ct);
    }

    public async Task<IActionResult> OnPostDelete(CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
        {
            return guard;
        }

        if (Input.RoleId <= 0)
        {
            return RedirectToSecurityRoles();
        }

        try
        {
            await _repo.DeleteRoleAsync(Input.RoleId, ct);
            await WriteRoleEventAsync("role.deleted", $"Deleted role #{Input.RoleId}", data: null, args: null, ct);
            StatusMessage = T("Role deleted.");
            return RedirectToSecurityRoles();
        }
        catch (InvalidOperationException)
        {
            StatusMessage = T("Built-in roles cannot be deleted.");
            return RedirectToSecurityRole(Input.RoleId);
        }
        catch (SqlException ex)
        {
            await ReloadRoleStateAfterDeleteFailureAsync(ct);
            SetTitles("Edit role");
            ModelState.AddModelError(
                string.Empty,
                T(ToFriendlySqlMessage(ex, "The role could not be deleted.")));

            return Page();
        }
    }

    private async Task ReloadExistingRoleStateAsync(CancellationToken ct)
    {
        if (IsCreate)
        {
            SetOriginalValues(null, null);
            return;
        }

        await LoadOriginalValuesAsync(ct);
        await LoadDetailsAsync(ct);
    }

    private async Task ReloadRoleStateAfterDeleteFailureAsync(CancellationToken ct)
    {
        ModelState.Clear();

        var role = await _repo.GetRoleAsync(Input.RoleId, ct);
        if (role is not null)
        {
            Input = new InputModel
            {
                RoleId = role.RoleId,
                Name = role.Name,
                Description = role.Description
            };
            SetOriginalValues(role.Name, role.Description);
        }
        else
        {
            SetOriginalValues(null, null);
        }

        await LoadDetailsAsync(ct);
    }

    private async Task LoadDetailsAsync(CancellationToken ct)
    {
        Permissions = await _repo.GetRolePermissionsAsync(Input.RoleId, ct);
        Principals = await _repo.GetRolePrincipalsAsync(Input.RoleId, ct);

        AvailablePermissionOptions = (await _repo.GetAvailablePermissionsForRoleAsync(Input.RoleId, ct))
            .Select(
                x => new OptionItem
                {
                    Value = x.PermissionId.ToString(),
                    Label = x.Name
                })
            .ToArray();

        OmpUserOptions = await _repo.GetAvailableOmpUserPrincipalOptionsAsync(Input.RoleId, ct);
    }

    private void ValidateRole()
    {
        if (!NamePattern.IsMatch(Input.Name ?? string.Empty))
        {
            ModelState.AddModelError(
                nameof(Input.Name), T("Role name must be 1-200 characters and contain only letters, digits, dash, underscore or dot."));
        }
    }

    private static string? Clean(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private async Task<NormalizedPrincipalResult> NormalizePrincipalAsync(
        PrincipalCandidate candidate,
        CancellationToken ct)
    {
        var principalType = candidate.PrincipalType;
        var principal = candidate.Principal;

        if (!IsSupportedPrincipalType(principalType))
        {
            return new NormalizedPrincipalResult(null, null, "Select a supported principal type.");
        }

        if (string.Equals(principalType, "ADGroup", StringComparison.OrdinalIgnoreCase))
        {
            return new NormalizedPrincipalResult("ADGroup", NormalizeAdGroupPrincipal(principal));
        }

        if (string.Equals(principalType, "ADUser", StringComparison.OrdinalIgnoreCase))
        {
            var linkedUsers = candidate.PreserveLiteral
                ? AdLinkedActiveOmpUserResolution.None
                : await _repo.GetLinkedActiveOmpUsersForAdUserPrincipalAsync(principal, ct);
            return DecideAdUserNormalization(principal, linkedUsers, candidate.PreserveLiteral);
        }

        if (!string.Equals(principalType, "OmpUser", StringComparison.OrdinalIgnoreCase))
        {
            return new NormalizedPrincipalResult(principalType, principal);
        }

        if (!TryParseOmpUserPrincipal(principal, out var userId))
        {
            return new NormalizedPrincipalResult(
                null,
                null,
                "Select an OMP user from the suggestions or enter a valid user ID.");
        }

        if (!await _repo.OmpUserExistsAsync(userId, ct))
        {
            return new NormalizedPrincipalResult(
                null,
                null,
                "Select an OMP user from the suggestions or enter a valid user ID.");
        }

        return new NormalizedPrincipalResult("OmpUser", userId.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Decides how an entered AD user principal is stored. An AD user with exactly
    /// one actively linked OMP user is stored as the OMP user by default, because the
    /// OMP user id stays stable when the AD account is renamed. The rewrite is
    /// reported back to the operator via <see cref="NormalizedPrincipalResult.RewrittenFrom"/>,
    /// and the operator can decline it with the preserve-literal option
    /// (campaign ad-principalformen-hela-vagen-adfs-till-rbac, DEL 2).
    /// When the principal resolves to more than one active OMP user the rewrite
    /// abstains and the ambiguity is reported instead — fail-closed, with the same
    /// wording as the bulk move's AmbiguousLinkedUsers reason, so no role is ever
    /// assigned on a guess (follow-up phase 2, finding 1).
    /// </summary>
    internal static NormalizedPrincipalResult DecideAdUserNormalization(
        string principal,
        AdLinkedActiveOmpUserResolution linkedUsers,
        bool preserveLiteralAdPrincipal)
    {
        if (preserveLiteralAdPrincipal)
        {
            return new NormalizedPrincipalResult("ADUser", principal);
        }

        if (linkedUsers.ActiveUserCount > 1)
        {
            return new NormalizedPrincipalResult(
                null,
                null,
                "The principal resolves to more than one active OMP user, so nothing was added. Resolve the duplicate AD links first.");
        }

        if (linkedUsers.UniqueUserId is not int linkedUserId)
        {
            return new NormalizedPrincipalResult("ADUser", principal);
        }

        return new NormalizedPrincipalResult(
            "OmpUser",
            linkedUserId.ToString(CultureInfo.InvariantCulture),
            RewrittenFrom: principal);
    }

    private static IReadOnlyList<PrincipalCandidate> BuildPrincipalCandidates(
        string principalType,
        string? principal,
        int[]? selectedOmpUserIds,
        bool preserveAdPrincipal)
    {
        principalType = Clean(principalType) ?? string.Empty;
        var candidates = new List<PrincipalCandidate>();

        if (string.Equals(principalType, "OmpUser", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var userId in (selectedOmpUserIds ?? []).Where(static id => id > 0))
            {
                candidates.Add(new PrincipalCandidate("OmpUser", userId.ToString(CultureInfo.InvariantCulture)));
            }

            return candidates;
        }

        var preserveLiteral = preserveAdPrincipal &&
            string.Equals(principalType, "ADUser", StringComparison.OrdinalIgnoreCase);
        foreach (var row in SplitPrincipalLines(principal))
        {
            candidates.Add(new PrincipalCandidate(principalType, row, preserveLiteral));
        }

        return candidates;
    }

    private async Task AddPrincipalCandidatesAsync(
        IReadOnlyList<PrincipalCandidate> candidates,
        PrincipalBatchResult result,
        CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var candidate in candidates)
        {
            NormalizedPrincipalResult normalized;
            try
            {
                normalized = await NormalizePrincipalAsync(candidate, ct);
            }
            catch (SqlException ex)
            {
                result.Fail(candidate.Principal, T(ToFriendlySqlMessage(ex, "The principal could not be resolved.")));
                continue;
            }

            if (!string.IsNullOrWhiteSpace(normalized.ErrorMessage)
                || string.IsNullOrWhiteSpace(normalized.PrincipalType)
                || string.IsNullOrWhiteSpace(normalized.Principal))
            {
                result.Fail(candidate.Principal, T(normalized.ErrorMessage ?? "The principal could not be resolved."));
                continue;
            }

            if (normalized.Principal.Length > 256)
            {
                result.Fail(candidate.Principal, T("Principal is too long."));
                continue;
            }

            // Unit separator cannot occur in the normalized principal type values and is
            // not valid in Windows principal names, so it avoids collisions for batch de-duplication.
            var normalizedKey = $"{normalized.PrincipalType}\u001f{normalized.Principal}";
            if (!seen.Add(normalizedKey))
            {
                result.Skipped++;
                continue;
            }

            if (normalized.RewrittenFrom is not null)
            {
                result.Rewrites.Add((normalized.RewrittenFrom, normalized.Principal));
            }

            try
            {
                var added = await _repo.AddPrincipalToRoleAsync(
                    Input.RoleId,
                    normalized.PrincipalType,
                    normalized.Principal,
                    ct);

                if (added)
                {
                    result.Added++;
                    result.AddedPrincipals.Add($"{normalized.PrincipalType}:{normalized.Principal}");
                }
                else
                {
                    result.Skipped++;
                }
            }
            catch (SqlException ex)
            {
                if (ex.Number is 2601 or 2627)
                {
                    result.Skipped++;
                    continue;
                }

                result.Fail(candidate.Principal, T(ToFriendlySqlMessage(ex, "The principal could not be added.")));
            }
        }
    }

    private string BuildPrincipalBatchStatusMessage(PrincipalBatchResult result)
    {
        var parts = new List<string>
        {
            string.Format(CultureInfo.CurrentCulture, T("Added {0} principal(s)."), result.Added),
            string.Format(CultureInfo.CurrentCulture, T("Skipped {0} duplicate or already assigned principal(s)."), result.Skipped)
        };

        if (result.Rewrites.Count > 0)
        {
            var rewritePreview = string.Join(
                "; ",
                result.Rewrites.Take(5).Select(
                    rewrite => $"{rewrite.FromPrincipal} → OMP user {rewrite.ToPrincipal}"));
            if (result.Rewrites.Count > 5)
            {
                rewritePreview += "; ...";
            }

            parts.Add(string.Format(
                CultureInfo.CurrentCulture,
                T("Rewrote {0} AD user principal(s) to the linked OMP user (the OMP user id stays stable if the AD account is renamed): {1}"),
                result.Rewrites.Count,
                rewritePreview));
        }

        if (result.Failures.Count > 0)
        {
            var failurePreview = string.Join("; ", result.Failures.Take(5));
            if (result.Failures.Count > 5)
            {
                failurePreview += "; ...";
            }

            parts.Add(string.Format(CultureInfo.CurrentCulture, T("Failed {0}: {1}"), result.Failures.Count, failurePreview));
        }

        return string.Join(" ", parts);
    }

    private static IEnumerable<string> SplitPrincipalLines(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            yield break;
        }

        foreach (var trimmed in value.Split(["\r\n", "\n", "\r"], StringSplitOptions.None)
                     .Select(static line => line.Trim())
                     .Where(static line => !string.IsNullOrWhiteSpace(line)))
        {
            yield return trimmed;
        }
    }

    private static bool IsSupportedPrincipalType(string principalType)
        => string.Equals(principalType, "OmpUser", StringComparison.OrdinalIgnoreCase)
            || string.Equals(principalType, "ADUser", StringComparison.OrdinalIgnoreCase)
            || string.Equals(principalType, "ADGroup", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeAdGroupPrincipal(string principal)
    {
        principal = principal.Trim();
        if (principal.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase) ||
            !OperatingSystem.IsWindows())
        {
            return principal;
        }

        foreach (var candidate in GetAdGroupPrincipalCandidates(principal))
        {
            try
            {
                // NTAccount.Translate can contact a domain controller. The candidate list is
                // deliberately tiny so role saves fail soft rather than block on broad lookup work.
                if (new NTAccount(candidate).Translate(typeof(SecurityIdentifier)) is SecurityIdentifier sid)
                {
                    return sid.Value;
                }
            }
            catch (SystemException)
            {
                // Translate reports an unknown name as IdentityNotMappedException and a failed
                // lookup as Win32Exception; both are SystemExceptions.
                // Keep the entered value. Domain groups can still match by translated
                // DOMAIN\Group names in the Windows login token when SID lookup is not
                // available from this host.
            }
        }

        return principal;
    }

    private static IEnumerable<string> GetAdGroupPrincipalCandidates(string principal)
    {
        yield return principal;

        if (!principal.Contains('\\') && !string.IsNullOrWhiteSpace(Environment.MachineName))
        {
            // Bare group names are tried as local machine groups after the original value.
            // Domain principals should be entered as DOMAIN\Name or as a SID to avoid ambiguity.
            yield return Environment.MachineName + "\\" + principal;
        }
    }

    private static bool TryParseOmpUserPrincipal(string value, out int userId)
    {
        value = value.Trim();
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out userId) &&
            userId > 0)
        {
            return true;
        }

        var match = OmpUserPrincipalLabelPattern.Match(value);
        return match.Success &&
            int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out userId) &&
            userId > 0;
    }

    // R8-P5-7: delegates to the shared helper; the entity-specific duplicate text
    // is worth keeping, so it stays here as the only page-local part.
    private static string ToFriendlySqlMessage(SqlException ex, string fallback)
        => PortalTextLocalizer.DescribeSqlError(ex, fallback, "A role with the same name already exists.");

    private async Task LoadOriginalValuesAsync(CancellationToken ct)
    {
        if (Input.RoleId <= 0)
        {
            SetOriginalValues(null, null);
            return;
        }

        var role = await _repo.GetRoleAsync(Input.RoleId, ct);
        SetOriginalValues(role?.Name, role?.Description);
    }

    private void SetOriginalValues(string? name, string? description)
    {
        OriginalName = name ?? string.Empty;
        OriginalDescription = description ?? string.Empty;
    }

    private RedirectResult RedirectToSecurityRoles()
        => Redirect("/admin/security/roles");

    private RedirectResult RedirectToSecurityRole(int roleId)
        => Redirect($"/admin/security/role?roleId={roleId}");

    private IActionResult RedirectAfterSave(int roleId)
    {
        if (!string.IsNullOrWhiteSpace(ReturnUrl) && Url.IsLocalUrl(ReturnUrl))
        {
            return LocalRedirect(ReturnUrl);
        }

        return RedirectToSecurityRole(roleId);
    }

    public sealed class InputModel
    {
        public int RoleId { get; set; }

        [Required]
        [StringLength(200)]
        [Display(Name = "Role name")]
        public string Name { get; set; } = string.Empty;

        [StringLength(500)]
        public string? Description { get; set; }
    }

    public sealed class PrincipalTypeOptionItem
    {
        public string Value { get; set; } = string.Empty;

        public string Label { get; set; } = string.Empty;

        public bool Disabled { get; set; }
    }

    private sealed record PrincipalCandidate(string PrincipalType, string Principal, bool PreserveLiteral = false);

    internal sealed record NormalizedPrincipalResult(
        string? PrincipalType,
        string? Principal,
        string? ErrorMessage = null,
        string? RewrittenFrom = null);

    private sealed class PrincipalBatchResult
    {
        public int Added { get; set; }

        public int Skipped { get; set; }

        /// <summary>The principals actually stored, as "type:principal", for the activity log.</summary>
        public List<string> AddedPrincipals { get; } = [];

        public List<(string FromPrincipal, string ToPrincipal)> Rewrites { get; } = [];

        public List<string> Failures { get; } = [];

        public void Fail(string principal, string message)
            => Failures.Add($"{principal}: {message}");
    }
}
