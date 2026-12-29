// File: OpenModulePlatform.Portal/Pages/Admin/Navigation.cshtml.cs
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using OpenModulePlatform.Portal.Models;
using OpenModulePlatform.Portal.Services;
using OpenModulePlatform.Web.Shared.Options;
using OpenModulePlatform.Web.Shared.Services;

namespace OpenModulePlatform.Portal.Pages.Admin;

public sealed class NavigationModel : OmpPortalPageModel
{
    private readonly LinkBoxRepository _linkBoxes;
    private readonly AppCatalogService _catalog;

    public NavigationModel(
        IOptions<WebAppOptions> options,
        RbacService rbac,
        LinkBoxRepository linkBoxes,
        AppCatalogService catalog)
        : base(options, rbac)
    {
        _linkBoxes = linkBoxes;
        _catalog = catalog;
    }

    // Registered boxes plus any box keys that only exist as stray item rows.
    public IReadOnlyList<LinkBoxRow> Boxes { get; private set; } = Array.Empty<LinkBoxRow>();
    public string SelectedBoxKey { get; private set; } = PortalLinkBoxes.AdminQuickLinksKey;
    public LinkBoxRow? SelectedBox { get; private set; }
    public IReadOnlyList<LinkBoxItemRow> Links { get; private set; } = Array.Empty<LinkBoxItemRow>();
    public IReadOnlyList<string> PermissionNames { get; private set; } = Array.Empty<string>();
    public long? EditingLinkId { get; private set; }

    // App entry keys ("app:<id>:home") offered as link targets: such links
    // resolve to the app's address at render time and only show for users
    // with access to the app, mirroring the portal entries.
    public sealed record AppTarget(string Key, string Label);
    public IReadOnlyList<AppTarget> AppTargets { get; private set; } = Array.Empty<AppTarget>();

    // Group legend for the selected box: distinct groups in order of first
    // appearance with their link count and the tint number the shared LinkBox
    // component will assign (same first-appearance rule, four tints cycling).
    public sealed record GroupInfo(string Group, int Count, int Tint);
    public IReadOnlyList<GroupInfo> Groups { get; private set; } = Array.Empty<GroupInfo>();
    public int UngroupedCount { get; private set; }

    [BindProperty]
    public BoxSettingsInput BoxInput { get; set; } = new();

    [BindProperty]
    public LinkInput Input { get; set; } = new();

    [TempData]
    public string? StatusMessage { get; set; }

    public async Task<IActionResult> OnGetAsync(string? box, long? editId, CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
        {
            return guard;
        }

        await LoadAsync(box, editId, ct);
        SetTitles("Navigation");
        return Page();
    }

    public async Task<IActionResult> OnPostSaveBoxAsync(string box, CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
        {
            return guard;
        }

        await LoadAsync(box, null, ct);
        ValidateBoxInput();
        if (!ModelState.IsValid)
        {
            SetTitles("Navigation");
            return Page();
        }

        await _linkBoxes.UpsertBoxAsync(
            SelectedBoxKey,
            BoxInput.Title.Trim(),
            string.IsNullOrWhiteSpace(BoxInput.RequiredPermission) ? null : BoxInput.RequiredPermission.Trim(),
            ct);

        StatusMessage = T("Box saved.");
        return RedirectToPage("Navigation", new { box = SelectedBoxKey });
    }

    public async Task<IActionResult> OnPostAddAsync(string box, CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
        {
            return guard;
        }

        await LoadAsync(box, null, ct);
        ValidateLinkInput();
        if (!ModelState.IsValid)
        {
            SetTitles("Navigation");
            return Page();
        }

        // Adding to an unregistered (stray) box key registers the shell so the
        // box shows up as a first-class entry from then on.
        if (SelectedBox is null)
        {
            await _linkBoxes.UpsertBoxAsync(SelectedBoxKey, SelectedBoxKey, null, ct);
        }

        await _linkBoxes.AddItemAsync(
            SelectedBoxKey,
            Input.Label.Trim(),
            Input.Url.Trim(),
            string.IsNullOrWhiteSpace(Input.Group) ? null : Input.Group.Trim(),
            string.IsNullOrWhiteSpace(Input.RequiredPermission) ? null : Input.RequiredPermission.Trim(),
            ct);

        StatusMessage = T("Link added.");
        return RedirectToPage("Navigation", new { box = SelectedBoxKey });
    }

    public async Task<IActionResult> OnPostUpdateAsync(string box, CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
        {
            return guard;
        }

        await LoadAsync(box, Input.LinkBoxItemId, ct);
        ValidateLinkInput();
        if (!ModelState.IsValid)
        {
            SetTitles("Navigation");
            return Page();
        }

        await _linkBoxes.UpdateItemAsync(
            Input.LinkBoxItemId,
            Input.Label.Trim(),
            Input.Url.Trim(),
            string.IsNullOrWhiteSpace(Input.Group) ? null : Input.Group.Trim(),
            string.IsNullOrWhiteSpace(Input.RequiredPermission) ? null : Input.RequiredPermission.Trim(),
            ct);

        StatusMessage = T("Link saved.");
        return RedirectToPage("Navigation", new { box = SelectedBoxKey });
    }

    public async Task<IActionResult> OnPostReorderAsync(string box, string? order, CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
        {
            return guard;
        }

        var orderedIds = (order ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(item => long.TryParse(item, out var id) ? id : (long?)null)
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .ToArray();

        if (orderedIds.Length > 0)
        {
            await _linkBoxes.UpdateSortOrdersAsync(box, orderedIds, ct);
            StatusMessage = T("Order saved.");
        }

        return RedirectToPage("Navigation", new { box });
    }

    public async Task<IActionResult> OnPostRenameGroupAsync(string box, string oldGroup, string? newGroup, CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
        {
            return guard;
        }

        var trimmed = newGroup?.Trim();
        if (!string.IsNullOrWhiteSpace(trimmed) && trimmed.Length > 100)
        {
            await LoadAsync(box, null, ct);
            ModelState.AddModelError(string.Empty, T("Group can be at most 100 characters."));
            SetTitles("Navigation");
            return Page();
        }

        if (!string.IsNullOrWhiteSpace(oldGroup))
        {
            await _linkBoxes.RenameGroupAsync(box, oldGroup, string.IsNullOrWhiteSpace(trimmed) ? null : trimmed, ct);
            StatusMessage = T("Group renamed.");
        }

        return RedirectToPage("Navigation", new { box });
    }

    public async Task<IActionResult> OnPostDeleteAsync(string box, long id, CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
        {
            return guard;
        }

        await _linkBoxes.DeleteItemAsync(id, ct);
        StatusMessage = T("Link removed.");
        return RedirectToPage("Navigation", new { box });
    }

    private async Task LoadAsync(string? box, long? editId, CancellationToken ct)
    {
        var registered = await _linkBoxes.GetBoxesAsync(ct);
        var boxes = new List<LinkBoxRow>(registered);
        var knownKeys = boxes
            .Select(item => item.BoxKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // HashSet.Add returns true only for a key not already present, which
        // also de-duplicates repeats within the stray-key sequence itself.
        var strayKeys = (await _linkBoxes.GetBoxKeysAsync(ct)).Where(knownKeys.Add);
        boxes.AddRange(strayKeys.Select(strayKey => new LinkBoxRow { BoxKey = strayKey, Title = strayKey }));

        Boxes = boxes;
        SelectedBoxKey = boxes.FirstOrDefault(item => string.Equals(item.BoxKey, box, StringComparison.OrdinalIgnoreCase))?.BoxKey
            ?? boxes.FirstOrDefault()?.BoxKey
            ?? PortalLinkBoxes.AdminQuickLinksKey;
        SelectedBox = registered.FirstOrDefault(item => string.Equals(item.BoxKey, SelectedBoxKey, StringComparison.OrdinalIgnoreCase));
        Links = await _linkBoxes.GetItemsAsync(SelectedBoxKey, ct);
        PermissionNames = await _linkBoxes.GetPermissionNamesAsync(ct);
        AppTargets = AppCatalogService.ExcludeSwitchedOff(await _catalog.GetEnabledWebAppsAsync(ct))
            .Select(app => new AppTarget(PortalEntryService.BuildAppEntryKey(app.AppInstanceId), app.DisplayName))
            .OrderBy(target => target.Label, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var groups = new List<GroupInfo>();
        foreach (var link in Links)
        {
            if (string.IsNullOrWhiteSpace(link.GroupKey))
            {
                UngroupedCount++;
                continue;
            }

            var existing = groups.FindIndex(item => string.Equals(item.Group, link.GroupKey, StringComparison.OrdinalIgnoreCase));
            if (existing >= 0)
            {
                groups[existing] = groups[existing] with { Count = groups[existing].Count + 1 };
            }
            else
            {
                groups.Add(new GroupInfo(link.GroupKey, 1, (groups.Count % 4) + 1));
            }
        }

        Groups = groups;
        EditingLinkId = Links.Any(link => link.LinkBoxItemId == editId) ? editId : null;

        var hasFormInput = Request.HasFormContentType && Request.Form.ContainsKey("Input.Label");
        if (EditingLinkId is not null && !hasFormInput)
        {
            var editRow = Links.First(link => link.LinkBoxItemId == EditingLinkId);
            Input = new LinkInput
            {
                LinkBoxItemId = editRow.LinkBoxItemId,
                Label = editRow.Label,
                Url = editRow.Url,
                Group = editRow.GroupKey,
                RequiredPermission = editRow.RequiredPermission
            };
        }

        if (!Request.HasFormContentType || !Request.Form.ContainsKey("BoxInput.Title"))
        {
            BoxInput = new BoxSettingsInput
            {
                Title = SelectedBox?.Title ?? SelectedBoxKey,
                RequiredPermission = SelectedBox?.RequiredPermission
            };
        }
    }

    private void ValidateBoxInput()
    {
        if (string.IsNullOrWhiteSpace(BoxInput.Title))
        {
            ModelState.AddModelError("BoxInput.Title", T("Title is required."));
        }
        else if (BoxInput.Title.Trim().Length > 200)
        {
            ModelState.AddModelError("BoxInput.Title", T("Title can be at most 200 characters."));
        }

        ValidatePermission(BoxInput.RequiredPermission, "BoxInput.RequiredPermission");
    }

    private void ValidateLinkInput()
    {
        if (string.IsNullOrWhiteSpace(Input.Label))
        {
            ModelState.AddModelError("Input.Label", T("Label is required."));
        }
        else if (Input.Label.Trim().Length > 200)
        {
            ModelState.AddModelError("Input.Label", T("Label can be at most 200 characters."));
        }

        var url = Input.Url?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(url))
        {
            ModelState.AddModelError("Input.Url", T("URL is required."));
        }
        else if (url.Length > 400)
        {
            ModelState.AddModelError("Input.Url", T("URL can be at most 400 characters."));
        }
        else if (!IsSafeRelativeUrl(url) && !PortalEntryService.IsAppEntryKey(url))
        {
            ModelState.AddModelError("Input.Url", T("Only relative URLs within this site or app links are allowed."));
        }

        if (!string.IsNullOrWhiteSpace(Input.Group) && Input.Group.Trim().Length > 100)
        {
            ModelState.AddModelError("Input.Group", T("Group can be at most 100 characters."));
        }

        ValidatePermission(Input.RequiredPermission, "Input.RequiredPermission");
    }

    private void ValidatePermission(string? permission, string fieldName)
    {
        if (!string.IsNullOrWhiteSpace(permission)
            && !PermissionNames.Contains(permission.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            ModelState.AddModelError(fieldName, T("Unknown permission."));
        }
    }

    // Same-origin guard: only app-relative paths are storable, so a stored
    // link can never navigate off-site or smuggle a scheme (open redirect /
    // javascript: XSS). Rendering prefixes "~" for virtual app paths.
    private static bool IsSafeRelativeUrl(string url)
    {
        return url.StartsWith('/')
            && !url.StartsWith("//", StringComparison.Ordinal)
            && !url.StartsWith("/\\", StringComparison.Ordinal)
            && Uri.TryCreate(url, UriKind.Relative, out _);
    }

    public sealed class BoxSettingsInput
    {
        public string Title { get; set; } = string.Empty;
        public string? RequiredPermission { get; set; }
    }

    public sealed class LinkInput
    {
        public long LinkBoxItemId { get; set; }
        public string Label { get; set; } = string.Empty;
        public string Url { get; set; } = string.Empty;
        public string? Group { get; set; }
        public string? RequiredPermission { get; set; }
    }
}
