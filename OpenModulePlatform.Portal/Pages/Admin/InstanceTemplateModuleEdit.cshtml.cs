// File: OpenModulePlatform.Portal/Pages/Admin/InstanceTemplateModuleEdit.cshtml.cs
using System.ComponentModel.DataAnnotations;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using OpenModulePlatform.Portal.Localization;
using Microsoft.Extensions.Options;
using OpenModulePlatform.Portal.Models;
using OpenModulePlatform.Portal.Services;
using OpenModulePlatform.Web.Shared.Options;
using OpenModulePlatform.Web.Shared.Services;

namespace OpenModulePlatform.Portal.Pages.Admin;

/// <summary>
/// Edits a desired module-instance row on the current installation profile.
/// </summary>
public sealed class InstanceTemplateModuleEditModel : OmpPortalPageModel
{
    private static readonly Regex KeyPattern = new(
        "^[A-Za-z0-9][A-Za-z0-9._-]{0,99}$",
        RegexOptions.Compiled);

    private readonly OmpAdminRepository _repo;

    public InstanceTemplateModuleEditModel(
        IOptions<WebAppOptions> options,
        RbacService rbac,
        OmpAdminRepository repo)
        : base(options, rbac)
    {
        _repo = repo;
    }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    public InstanceTemplateRow? Template { get; private set; }

    public IReadOnlyList<OptionItem> ModuleOptions { get; private set; } = [];

    [TempData]
    public string? StatusMessage { get; set; }

    public bool IsCreate => Input.InstanceTemplateModuleInstanceId == 0;

    public async Task<IActionResult> OnGet(int? id, int? templateId, CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
        {
            return guard;
        }

        if (id.HasValue)
        {
            var row = await _repo.GetInstanceTemplateModuleAsync(id.Value, ct);
            if (row is null)
            {
                return NotFound();
            }

            Input = ToInput(row);
        }
        else
        {
            if (!templateId.HasValue)
            {
                return BadRequest();
            }

            Input.InstanceTemplateId = templateId.Value;
            Input.IsEnabled = true;
        }

        await LoadAsync(ct);
        SetTitles(IsCreate ? "Add module instance" : "Edit module instance");
        return Page();
    }

    public async Task<IActionResult> OnPost(CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
        {
            return guard;
        }

        await LoadAsync(ct);
        SetTitles(IsCreate ? "Add module instance" : "Edit module instance");

        ValidateInput();
        if (ModelState.IsValid)
        {
            await ValidateKeyUnchangedAsync(ct);
        }

        if (!ModelState.IsValid)
        {
            return Page();
        }

        try
        {
            var id = await _repo.SaveInstanceTemplateModuleAsync(
                new InstanceTemplateModuleEditData
                {
                    InstanceTemplateModuleInstanceId = Input.InstanceTemplateModuleInstanceId,
                    InstanceTemplateId = Input.InstanceTemplateId,
                    ModuleId = Input.ModuleId,
                    ModuleInstanceKey = Input.ModuleInstanceKey.Trim(),
                    DisplayName = Input.DisplayName.Trim(),
                    Description = Clean(Input.Description),
                    SortOrder = Input.SortOrder,
                    IsEnabled = Input.IsEnabled
                },
                ct);

            StatusMessage = IsCreate ? T("Module instance added.") : T("Module instance updated.");
            return RedirectToPage("/Admin/InstanceTemplateModuleEdit", new { id });
        }
        catch (SqlException ex)
        {
            ModelState.AddModelError(string.Empty, T(ToFriendlySqlMessage(ex)));
            return Page();
        }
    }

    public async Task<IActionResult> OnPostDelete(CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
        {
            return guard;
        }

        var templateId = Input.InstanceTemplateId;

        try
        {
            await _repo.DeleteInstanceTemplateModuleAsync(Input.InstanceTemplateModuleInstanceId, ct);
            StatusMessage = T("Module instance removed.");
            return RedirectToPage("/Admin/InstanceTemplateEdit", new { id = templateId });
        }
        catch (SqlException ex)
        {
            await LoadAsync(ct);
            SetTitles("Edit module instance");
            ModelState.AddModelError(string.Empty, T(ToFriendlySqlMessage(ex)));
            return Page();
        }
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        Template = await _repo.GetInstanceTemplateAsync(Input.InstanceTemplateId, ct);
        if (Template is null)
        {
            ModelState.AddModelError(string.Empty, T("Installation topology was not found."));
        }

        ModuleOptions = await _repo.GetModuleOptionsAsync(ct);
    }

    private void ValidateInput()
    {
        if (Input.InstanceTemplateId <= 0)
        {
            ModelState.AddModelError(nameof(Input.InstanceTemplateId), T("Select an installation."));
        }

        if (Input.ModuleId <= 0)
        {
            ModelState.AddModelError(nameof(Input.ModuleId), T("Select a module."));
        }

        if (!KeyPattern.IsMatch(Input.ModuleInstanceKey ?? string.Empty))
        {
            ModelState.AddModelError(
                nameof(Input.ModuleInstanceKey),
                T("Use a stable key with letters, digits, dash, underscore or dot."));
        }
    }

    // Materialization matches runtime module instances by key. A new key creates a second
    // module instance with its own apps and leaves the rows under the old key enabled.
    private async Task ValidateKeyUnchangedAsync(CancellationToken ct)
    {
        if (IsCreate)
        {
            return;
        }

        var stored = await _repo.GetInstanceTemplateModuleAsync(Input.InstanceTemplateModuleInstanceId, ct);
        if (stored is not null
            && !string.Equals(stored.ModuleInstanceKey, Input.ModuleInstanceKey.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            ModelState.AddModelError(
                nameof(Input.ModuleInstanceKey),
                T("The key of an existing module instance cannot be changed. Disable this module instance and add a new one with the new key instead."));
        }
    }

    private static InputModel ToInput(InstanceTemplateModuleEditData row)
        => new()
        {
            InstanceTemplateModuleInstanceId = row.InstanceTemplateModuleInstanceId,
            InstanceTemplateId = row.InstanceTemplateId,
            ModuleId = row.ModuleId,
            ModuleInstanceKey = row.ModuleInstanceKey,
            DisplayName = row.DisplayName,
            Description = row.Description,
            SortOrder = row.SortOrder,
            IsEnabled = row.IsEnabled
        };

    private static string? Clean(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    // R8-P5-7: delegates to the shared helper; the entity-specific texts are worth
    // keeping, so they stay here as the only page-local part.
    private static string ToFriendlySqlMessage(SqlException ex)
        => PortalTextLocalizer.DescribeSqlError(
            ex,
            "The module instance could not be saved.",
            "A module instance with the same key already exists in this installation.",
            "Delete desired app rows that use this module instance first.");

    public sealed class InputModel
    {
        public int InstanceTemplateModuleInstanceId { get; set; }

        public int InstanceTemplateId { get; set; }

        [Required]
        [Display(Name = "Module")]
        public int ModuleId { get; set; }

        [Required]
        [StringLength(100)]
        [Display(Name = "Module instance key")]
        public string ModuleInstanceKey { get; set; } = string.Empty;

        [Required]
        [StringLength(200)]
        [Display(Name = "Display name")]
        public string DisplayName { get; set; } = string.Empty;

        [StringLength(500)]
        public string? Description { get; set; }

        [Display(Name = "Sort order")]
        public int SortOrder { get; set; }

        [Display(Name = "Enabled")]
        public bool IsEnabled { get; set; } = true;
    }
}
