// File: OpenModulePlatform.Portal/Pages/Admin/PortalEntries.cshtml.cs
using OpenModulePlatform.Portal.Models;
using OpenModulePlatform.Portal.Services;
using OpenModulePlatform.Web.Shared.Options;
using OpenModulePlatform.Web.Shared.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using OpenModulePlatform.Portal.Localization;

namespace OpenModulePlatform.Portal.Pages.Admin;

public sealed class PortalEntriesModel : OmpPortalPageModel
{
    private readonly PortalEntryService _portalEntries;
    private readonly PortalEntryIFrameStandaloneHelperService _iframeStandaloneHelper;

    public PortalEntriesModel(
        IOptions<WebAppOptions> options,
        RbacService rbac,
        PortalEntryService portalEntries,
        PortalEntryIFrameStandaloneHelperService iframeStandaloneHelper)
        : base(options, rbac)
    {
        _portalEntries = portalEntries;
        _iframeStandaloneHelper = iframeStandaloneHelper;
    }

    public InputModel Input { get; set; } = new();

    public EditInputModel EditInput { get; set; } = new();

    [BindProperty]
    public List<LayoutEntryInput> LayoutEntries { get; set; } = [];

    [TempData]
    public string? StatusMessage { get; set; }

    public IReadOnlyList<PortalEntryAdminRow> Rows { get; private set; } = [];

    public IReadOnlyDictionary<int, int> RowDepths { get; private set; } = new Dictionary<int, int>();

    public IReadOnlyList<OptionItem> ParentOptions { get; private set; } = [];

    public PortalEntryIFrameStandaloneHelperOptions IFrameStandaloneHelper { get; private set; } = new([], []);

    public bool OpenCreatePanel { get; private set; }

    public int? OpenEditorPortalEntryId { get; private set; }

    public async Task<IActionResult> OnGet(CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
        {
            return guard;
        }

        await LoadAsync(ct);
        SetTitles("Navigation");
        Input.IsEnabled = true;
        return Page();
    }

    public async Task<IActionResult> OnPostCreate([Bind(Prefix = nameof(Input))] InputModel input, CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
        {
            return guard;
        }

        Input = input;
        OpenCreatePanel = true;
        await LoadAsync(ct);
        SetTitles("Navigation");
        await ApplyCreateIFrameStandaloneTargetAsync(ct);
        ValidateCreateInput();

        if (!ModelState.IsValid)
        {
            return Page();
        }

        await _portalEntries.CreateAsync(
            new PortalEntryCreateData
            {
                DisplayName = Input.DisplayName.Trim(),
                ParentEntryId = Input.ParentEntryId,
                Description = Clean(Input.Description),
                LogoUrl = Clean(Input.LogoUrl),
                IconKey = Clean(Input.IconKey),
                TargetUrl = Clean(Input.TargetUrl),
                TargetEntryKey = Clean(Input.TargetEntryKey),
                IsEnabled = Input.IsEnabled,
                DefaultSortOrder = Input.DefaultSortOrder
            },
            ct);

        StatusMessage = T("Custom link created.");
        return RedirectToPage("/Admin/PortalEntries");
    }

    public async Task<IActionResult> OnPostUpdate([Bind(Prefix = nameof(EditInput))] EditInputModel input, CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
        {
            return guard;
        }

        EditInput = input;
        OpenEditorPortalEntryId = input.PortalEntryId;
        await LoadAsync(ct);
        SetTitles("Navigation");

        var existing = Rows.FirstOrDefault(row => row.PortalEntryId == input.PortalEntryId);
        if (existing is null)
        {
            return NotFound();
        }

        await ApplyEditIFrameStandaloneTargetAsync(ct);
        ValidateEditInput(existing);
        if (await _portalEntries.WouldCreateCycleAsync(EditInput.PortalEntryId, EditInput.ParentEntryId, ct))
        {
            ModelState.AddModelError($"{nameof(EditInput)}.{nameof(EditInput.ParentEntryId)}", T("The selected parent would create a navigation cycle."));
        }

        if (!ModelState.IsValid)
        {
            return Page();
        }

        var updated = await _portalEntries.UpdateAsync(
            new PortalEntryEditData
            {
                PortalEntryId = EditInput.PortalEntryId,
                ParentEntryId = EditInput.ParentEntryId,
                DisplayName = EditInput.DisplayName.Trim(),
                Description = Clean(EditInput.Description),
                LogoUrl = Clean(EditInput.LogoUrl),
                IconKey = Clean(EditInput.IconKey),
                TargetUrl = Clean(EditInput.TargetUrl),
                TargetEntryKey = Clean(EditInput.TargetEntryKey),
                IsEnabled = EditInput.IsEnabled,
                DefaultSortOrder = EditInput.DefaultSortOrder
            },
            ct);

        if (!updated)
        {
            return NotFound();
        }

        StatusMessage = T("Navigation entry updated.");
        return RedirectToPage("/Admin/PortalEntries");
    }

    public async Task<IActionResult> OnPostLayout(CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
        {
            return guard;
        }

        RemoveModelStatePrefix(nameof(Input));
        RemoveModelStatePrefix(nameof(EditInput));

        if (LayoutEntries.Count == 0)
        {
            ModelState.AddModelError(string.Empty, T("No navigation entries were submitted."));
        }

        if (!ModelState.IsValid)
        {
            await LoadAsync(ct);
            SetTitles("Navigation");
            return Page();
        }

        try
        {
            await _portalEntries.UpdateLayoutAsync(
                LayoutEntries.Select(entry => new PortalEntryLayoutUpdate
                {
                    PortalEntryId = entry.PortalEntryId,
                    ParentEntryId = entry.ParentEntryId,
                    IsEnabled = entry.IsEnabled,
                    SortOrder = entry.SortOrder
                }).ToArray(),
                ct);
        }
        catch (InvalidOperationException ex)
        {
            ModelState.AddModelError(string.Empty, PortalTextLocalizer.Display(PortalLocalizer, ex.Message));
            await LoadAsync(ct);
            SetTitles("Navigation");
            return Page();
        }

        StatusMessage = T("All modules saved.");
        return RedirectToPage("/Admin/PortalEntries");
    }

    public async Task<IActionResult> OnPostDelete(int portalEntryId, CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
        {
            return guard;
        }

        var result = await _portalEntries.DeleteAsync(portalEntryId, ct);
        StatusMessage = result switch
        {
            PortalEntryDeleteResult.Deleted => T("Navigation entry removed."),
            PortalEntryDeleteResult.NotAllowed => T("Seeded navigation entries cannot be deleted. Use visibility to hide them."),
            _ => T("Navigation entry was not found.")
        };
        return RedirectToPage("/Admin/PortalEntries");
    }

    public async Task<IActionResult> OnPostResetDefaults(CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
        {
            return guard;
        }

        await _portalEntries.ResetDefaultEntriesAsync(ct);
        StatusMessage = T("Default navigation entries regenerated.");
        return RedirectToPage("/Admin/PortalEntries");
    }

    public int GetDepth(PortalEntryAdminRow row)
        => RowDepths.TryGetValue(row.PortalEntryId, out var depth) ? depth : 0;

    public PortalEntryIFrameStandaloneSelection? GetIFrameStandaloneSelection(string? targetUrl)
        => PortalEntryIFrameStandaloneHelperService.ResolveSelection(IFrameStandaloneHelper, targetUrl);

    private static IReadOnlyDictionary<int, int> BuildDepthLookup(IReadOnlyList<PortalEntryAdminRow> rows)
    {
        var rowsById = rows.ToDictionary(item => item.PortalEntryId);
        return rows.ToDictionary(row => row.PortalEntryId, row => CalculateDepth(row, rowsById));
    }

    private static int CalculateDepth(
        PortalEntryAdminRow row,
        IReadOnlyDictionary<int, PortalEntryAdminRow> rowsById)
    {
        var visited = new HashSet<int> { row.PortalEntryId };
        var depth = 0;
        var parentId = row.ParentEntryId;

        while (parentId.HasValue && rowsById.TryGetValue(parentId.Value, out var parent) && visited.Add(parent.PortalEntryId))
        {
            depth++;
            parentId = parent.ParentEntryId;
        }

        return Math.Min(depth, 3);
    }

    private void RemoveModelStatePrefix(string prefix)
    {
        var prefixWithDot = prefix + ".";
        foreach (var key in ModelState.Keys.Where(key => key.StartsWith(prefixWithDot, StringComparison.Ordinal)).ToArray())
        {
            ModelState.Remove(key);
        }
    }

    /// <summary>
    /// Orders the rows the way the navigation shows them: siblings by stored sort order and
    /// then name, with every child directly after its parent. The layout script renumbers the
    /// rows in page order, so any other order would be saved back as a new layout.
    /// </summary>
    internal static IReadOnlyList<PortalEntryAdminRow> OrderByStoredLayout(IReadOnlyList<PortalEntryAdminRow> rows)
    {
        var sorted = rows
            .OrderBy(entry => entry.DefaultSortOrder)
            .ThenBy(entry => entry.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var ids = sorted.Select(entry => entry.PortalEntryId).ToHashSet();
        var children = sorted
            .Where(entry => entry.ParentEntryId is int parentId && ids.Contains(parentId))
            .ToLookup(entry => entry.ParentEntryId!.Value);
        var added = new HashSet<int>();
        var ordered = new List<PortalEntryAdminRow>(sorted.Length);

        void Add(PortalEntryAdminRow row)
        {
            if (!added.Add(row.PortalEntryId))
            {
                return;
            }

            ordered.Add(row);
            foreach (var child in children[row.PortalEntryId])
            {
                Add(child);
            }
        }

        foreach (var topLevel in sorted.Where(entry => entry.ParentEntryId is not int parentId || !ids.Contains(parentId)))
        {
            Add(topLevel);
        }

        // Rows in a parent cycle have no top-level ancestor and are still missing here.
        foreach (var remaining in sorted)
        {
            Add(remaining);
        }

        return ordered;
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        Rows = OrderByStoredLayout(await _portalEntries.GetAdminRowsAsync(ct));
        RowDepths = BuildDepthLookup(Rows);
        ParentOptions = await _portalEntries.GetParentOptionsAsync(null, ct);
        IFrameStandaloneHelper = await _iframeStandaloneHelper.GetOptionsAsync(ct);
        LayoutEntries = Rows
            .Select((row, index) => new LayoutEntryInput
            {
                PortalEntryId = row.PortalEntryId,
                ParentEntryId = row.ParentEntryId,
                IsEnabled = row.IsEnabled,
                SortOrder = row.DefaultSortOrder == 0 ? (index + 1) * 10 : row.DefaultSortOrder
            })
            .ToList();
    }

    private async Task ApplyCreateIFrameStandaloneTargetAsync(CancellationToken ct)
    {
        if (!Input.CreateIFrameStandaloneEntry)
        {
            return;
        }

        if (!ValidateIFrameStandaloneSelection(
            nameof(Input),
            Input.IFrameStandaloneAppInstanceId,
            Input.IFrameStandaloneUrlId))
        {
            return;
        }

        var targetUrl = await _iframeStandaloneHelper.BuildStandaloneTargetUrlAsync(
            Input.IFrameStandaloneAppInstanceId!.Value,
            Input.IFrameStandaloneUrlId!.Value,
            ct);

        if (targetUrl is null)
        {
            ModelState.AddModelError($"{nameof(Input)}.{nameof(Input.IFrameStandaloneUrlId)}", T("Select a valid iFrame app and URL."));
            return;
        }

        Input.TargetUrl = targetUrl;
        Input.TargetEntryKey = null;
    }

    private async Task ApplyEditIFrameStandaloneTargetAsync(CancellationToken ct)
    {
        if (!EditInput.CreateIFrameStandaloneEntry)
        {
            return;
        }

        if (!ValidateIFrameStandaloneSelection(
            nameof(EditInput),
            EditInput.IFrameStandaloneAppInstanceId,
            EditInput.IFrameStandaloneUrlId))
        {
            return;
        }

        var targetUrl = await _iframeStandaloneHelper.BuildStandaloneTargetUrlAsync(
            EditInput.IFrameStandaloneAppInstanceId!.Value,
            EditInput.IFrameStandaloneUrlId!.Value,
            ct);

        if (targetUrl is null)
        {
            ModelState.AddModelError($"{nameof(EditInput)}.{nameof(EditInput.IFrameStandaloneUrlId)}", T("Select a valid iFrame app and URL."));
            return;
        }

        EditInput.TargetUrl = targetUrl;
        EditInput.TargetEntryKey = null;
    }

    private bool ValidateIFrameStandaloneSelection(string prefix, Guid? appInstanceId, int? urlId)
    {
        var isValid = true;
        if (appInstanceId is not Guid selectedAppInstanceId
            || !IFrameStandaloneHelper.Apps.Any(option => option.AppInstanceId == selectedAppInstanceId))
        {
            ModelState.AddModelError($"{prefix}.IFrameStandaloneAppInstanceId", T("Select a valid iFrame app."));
            isValid = false;
        }

        if (urlId is not int selectedUrlId
            || !IFrameStandaloneHelper.Urls.Any(option => option.UrlId == selectedUrlId))
        {
            ModelState.AddModelError($"{prefix}.IFrameStandaloneUrlId", T("Select a valid iFrame URL."));
            isValid = false;
        }

        return isValid;
    }

    private void ValidateCreateInput()
    {
        Input.DisplayName = Input.DisplayName?.Trim() ?? string.Empty;

        if (!Input.CreateIFrameStandaloneEntry
            && string.IsNullOrWhiteSpace(Input.TargetUrl)
            && string.IsNullOrWhiteSpace(Input.TargetEntryKey))
        {
            ModelState.AddModelError($"{nameof(Input)}.{nameof(Input.TargetUrl)}", T("Enter a target URL or target entry key."));
        }

        if (!string.IsNullOrWhiteSpace(Input.TargetUrl) && !IsSafeTargetUrl(Input.TargetUrl))
        {
            ModelState.AddModelError($"{nameof(Input)}.{nameof(Input.TargetUrl)}", T("Use an absolute http/https URL, a local path starting with /, or a relative path."));
        }

        if (Input.ParentEntryId is int parentEntryId
            && !ParentOptions.Any(option => string.Equals(option.Value, parentEntryId.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)))
        {
            ModelState.AddModelError($"{nameof(Input)}.{nameof(Input.ParentEntryId)}", T("Select a valid parent entry."));
        }
    }

    private void ValidateEditInput(PortalEntryAdminRow existing)
    {
        EditInput.DisplayName = EditInput.DisplayName?.Trim() ?? string.Empty;

        if (!EditInput.CreateIFrameStandaloneEntry
            && !existing.SourceAppInstanceId.HasValue
            && string.IsNullOrWhiteSpace(EditInput.TargetUrl)
            && string.IsNullOrWhiteSpace(EditInput.TargetEntryKey))
        {
            ModelState.AddModelError($"{nameof(EditInput)}.{nameof(EditInput.TargetUrl)}", T("Enter a target URL or target entry key."));
        }

        if (!string.IsNullOrWhiteSpace(EditInput.TargetUrl) && !IsSafeTargetUrl(EditInput.TargetUrl))
        {
            ModelState.AddModelError($"{nameof(EditInput)}.{nameof(EditInput.TargetUrl)}", T("Use an absolute http/https URL, a local path starting with /, or a relative path."));
        }

        if (EditInput.ParentEntryId is int parentEntryId
            && !ParentOptions.Any(option => string.Equals(option.Value, parentEntryId.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)))
        {
            ModelState.AddModelError($"{nameof(EditInput)}.{nameof(EditInput.ParentEntryId)}", T("Select a valid parent entry."));
        }
    }

    private static bool IsSafeTargetUrl(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.Contains('\\', StringComparison.Ordinal))
        {
            return false;
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var absoluteUri))
        {
            return absoluteUri.Scheme is "http" or "https";
        }

        return true;
    }

    private static string? Clean(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public sealed class InputModel
    {
        [Required]
        [StringLength(200)]
        [Display(Name = "Display name")]
        public string DisplayName { get; set; } = string.Empty;

        [Display(Name = "Parent entry")]
        public int? ParentEntryId { get; set; }

        [StringLength(1000)]
        [Display(Name = "Description")]
        public string? Description { get; set; }

        [StringLength(600)]
        [Display(Name = "Logo URL")]
        public string? LogoUrl { get; set; }

        [StringLength(100)]
        [Display(Name = "Icon key")]
        public string? IconKey { get; set; }

        [StringLength(600)]
        [Display(Name = "Target URL")]
        public string? TargetUrl { get; set; }

        [StringLength(200)]
        [Display(Name = "Target entry key")]
        public string? TargetEntryKey { get; set; }

        [Display(Name = "Create iFrame standalone entry")]
        public bool CreateIFrameStandaloneEntry { get; set; }

        [Display(Name = "Select iFrame app")]
        public Guid? IFrameStandaloneAppInstanceId { get; set; }

        [Display(Name = "Select iFrame URL")]
        public int? IFrameStandaloneUrlId { get; set; }

        [Display(Name = "Enabled")]
        public bool IsEnabled { get; set; } = true;

        [Display(Name = "Default sort order")]
        public int DefaultSortOrder { get; set; } = 1000;
    }

    public sealed class EditInputModel
    {
        public int PortalEntryId { get; set; }

        [Required]
        [StringLength(200)]
        [Display(Name = "Display name")]
        public string DisplayName { get; set; } = string.Empty;

        [Display(Name = "Parent entry")]
        public int? ParentEntryId { get; set; }

        [StringLength(1000)]
        [Display(Name = "Description")]
        public string? Description { get; set; }

        [StringLength(600)]
        [Display(Name = "Logo URL")]
        public string? LogoUrl { get; set; }

        [StringLength(100)]
        [Display(Name = "Icon key")]
        public string? IconKey { get; set; }

        [StringLength(600)]
        [Display(Name = "Target URL")]
        public string? TargetUrl { get; set; }

        [StringLength(200)]
        [Display(Name = "Target entry key")]
        public string? TargetEntryKey { get; set; }

        [Display(Name = "Create iFrame standalone entry")]
        public bool CreateIFrameStandaloneEntry { get; set; }

        [Display(Name = "Select iFrame app")]
        public Guid? IFrameStandaloneAppInstanceId { get; set; }

        [Display(Name = "Select iFrame URL")]
        public int? IFrameStandaloneUrlId { get; set; }

        [Display(Name = "Enabled")]
        public bool IsEnabled { get; set; } = true;

        [Display(Name = "Default sort order")]
        public int DefaultSortOrder { get; set; } = 1000;
    }

    public sealed class LayoutEntryInput
    {
        public int PortalEntryId { get; set; }

        public int? ParentEntryId { get; set; }

        public bool IsEnabled { get; set; }

        public int SortOrder { get; set; }
    }
}
