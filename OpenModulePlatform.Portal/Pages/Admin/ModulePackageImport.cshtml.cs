// File: OpenModulePlatform.Portal/Pages/Admin/ModulePackageImport.cshtml.cs
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Localization;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenModulePlatform.Portal.Localization;
using OpenModulePlatform.Portal.Models;
using OpenModulePlatform.Portal.Services;
using OpenModulePlatform.Web.Shared.ActivityLog;
using OpenModulePlatform.Web.Shared.Options;
using OpenModulePlatform.Web.Shared.Services;

namespace OpenModulePlatform.Portal.Pages.Admin;

/// <summary>
/// Imports and exports OMP portable objects through universal module packages.
/// </summary>
public sealed class ModulePackageImportModel : OmpPortalPageModel
{
    private const int MaxStatusMessageLength = 1800;
    private const string UniversalImportResultCacheKeyPrefix = "ModulePackageImport:UniversalImportResult:";
    private static readonly TimeSpan UniversalImportResultCacheDuration = TimeSpan.FromMinutes(20);
    private static readonly Regex ModuleImportMessagePattern = new(
        // The suffix group is anchored to the known service-built sentence stems (the
        // definition-SQL outcome and the SQL-phase warnings). A future message whose tail
        // starts differently falls through to the whole-message P() lookup, which is the
        // same English fallback those messages had before the suffix existed.
        @"^Module\s+(.+?)\s+([^;\s]+);\s+artifacts imported or replaced:\s+(\d+);\s+failed artifacts:\s+(\d+)\.(?<suffix>(?: (?:Definition SQL|Schema drift healed|Schema repair INCOMPLETE).*)?)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex HostConfigurationMessagePattern = new(
        @"^Host\s+(.+?)\s+([^;\s]+)\.$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex ConfigOverlayMessagePattern = new(
        @"^Overlay\s+(.+?)\s+([^;\s]+);\s+configuration files:\s+(\d+)\.$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex DashboardWidgetMessagePattern = new(
        @"^Created:\s+(\d+);\s+updated:\s+(\d+);\s+skipped:\s+(\d+);\s+permission rows:\s+(\d+)\.$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex WidgetRuntimeDataMessagePattern = new(
        @"^Data documents:\s+(\d+);\s+binary rows inserted:\s+(\d+);\s+binary rows reused:\s+(\d+)\.$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly OmpAdminRepository _repo;
    private readonly PortableModulePackageService _packages;
    private readonly PortalDashboardWidgetPackageService _widgets;
    private readonly ConfigOverlayObjectService _configObjects;
    private readonly PortalDeploymentLockService _deploymentLocks;
    private readonly IMemoryCache _cache;
    private readonly IStringLocalizer<PortalResource> _portalLocalizer;
    private readonly ActivityLogWriter _activityLog;

    // An import that has started runs to its end even if the browser disconnects: stopping
    // halfway would leave a package partly imported. Only an application shutdown stops it.
    private readonly CancellationToken _importToken;

    public ModulePackageImportModel(
        IOptions<WebAppOptions> options,
        RbacService rbac,
        OmpAdminRepository repo,
        PortableModulePackageService packages,
        PortalDashboardWidgetPackageService widgets,
        ConfigOverlayObjectService configObjects,
        PortalDeploymentLockService deploymentLocks,
        IMemoryCache cache,
        IStringLocalizer<PortalResource> portalLocalizer,
        ActivityLogWriter activityLog,
        IHostApplicationLifetime? applicationLifetime = null)
        : base(options, rbac)
    {
        _repo = repo;
        _packages = packages;
        _widgets = widgets;
        _configObjects = configObjects;
        _deploymentLocks = deploymentLocks;
        _cache = cache;
        _portalLocalizer = portalLocalizer;
        _activityLog = activityLog;
        _importToken = applicationLifetime?.ApplicationStopping ?? CancellationToken.None;
    }

    [BindProperty]
    public UniversalUploadInputModel UniversalUploadInput { get; set; } = new();

    [BindProperty]
    public UniversalStagedImportInputModel UniversalStagedInput { get; set; } = new();

    [BindProperty]
    public UniversalExportInputModel UniversalExportInput { get; set; } = new();

    [BindProperty(SupportsGet = true)]
    public string? UniversalImportResultId { get; set; }

    public IReadOnlyList<ModuleDefinitionDocumentRow> AppliedDefinitions { get; private set; } = [];

    public IReadOnlyList<ArtifactRow> ArtifactRows { get; private set; } = [];

    public IReadOnlyList<DashboardWidgetAdminRow> WidgetRows { get; private set; } = [];

    public IReadOnlyList<HostConfigurationDocumentRow> HostConfigurationRows { get; private set; } = [];

    public IReadOnlyList<ConfigOverlayDocumentRow> ConfigOverlayRows { get; private set; } = [];

    public UniversalPackagePreviewResult? UniversalPreview { get; private set; }

    public string ActivePanel { get; private set; } = "import-universal";

    [TempData]
    public string? StatusMessage { get; set; }

    public string? InlineStatusMessage { get; private set; }

    public IReadOnlyList<UniversalImportResultViewModel> UniversalImportResults { get; private set; } = [];

    public int UniversalImportDetailCount => UniversalImportResults.Sum(static result => result.Items.Count);

    public string FormatUniversalItemKind(string? kind)
        => NormalizeUniversalToken(kind) switch
        {
            "moduledefinition" or "module-definition" => P("Module definition"),
            "artifactpackage" or "artifact-package" => P("Artifact package"),
            "hostconfiguration" or "host-configuration" => P("Host configuration"),
            "configoverlay" or "config-overlay" => P("Config overlay"),
            "dashboardwidget" or "dashboard-widget" => P("Dashboard widget"),
            "widgetruntimedata" or "widget-data" => P("Widget runtime data"),
            "unknown" => P("Unknown"),
            _ => kind ?? string.Empty
        };

    public string FormatUniversalImportStatus(string? status)
        => NormalizeUniversalToken(status) switch
        {
            "applied" => P("Applied"),
            "stored" => P("Stored"),
            "imported" => P("Imported"),
            "replaced" => P("Replaced"),
            "updated" => P("Updated"),
            "skipped" => P("Skipped"),
            "failed" => P("Failed"),
            _ => status ?? string.Empty
        };

    public string FormatUniversalImportMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return string.Empty;
        }

        var moduleMatch = ModuleImportMessagePattern.Match(message);
        if (moduleMatch.Success)
        {
            // The base sentence localizes; the optional suffix carries the definition-SQL
            // outcome and warning sentences, which are service-built and have no resx entry.
            return string.Format(
                System.Globalization.CultureInfo.CurrentCulture,
                P("Module {0} {1}; artifacts imported or replaced: {2}; failed artifacts: {3}."),
                moduleMatch.Groups[1].Value,
                moduleMatch.Groups[2].Value,
                moduleMatch.Groups[3].Value,
                moduleMatch.Groups[4].Value)
                + moduleMatch.Groups["suffix"].Value;
        }

        var hostMatch = HostConfigurationMessagePattern.Match(message);
        if (hostMatch.Success)
        {
            return string.Format(
                System.Globalization.CultureInfo.CurrentCulture,
                P("Host {0} {1}."),
                hostMatch.Groups[1].Value,
                hostMatch.Groups[2].Value);
        }

        var overlayMatch = ConfigOverlayMessagePattern.Match(message);
        if (overlayMatch.Success)
        {
            return string.Format(
                System.Globalization.CultureInfo.CurrentCulture,
                P("Overlay {0} {1}; configuration files: {2}."),
                overlayMatch.Groups[1].Value,
                overlayMatch.Groups[2].Value,
                overlayMatch.Groups[3].Value);
        }

        var widgetMatch = DashboardWidgetMessagePattern.Match(message);
        if (widgetMatch.Success)
        {
            return string.Format(
                System.Globalization.CultureInfo.CurrentCulture,
                P("Created: {0}; updated: {1}; skipped: {2}; permission rows: {3}."),
                widgetMatch.Groups[1].Value,
                widgetMatch.Groups[2].Value,
                widgetMatch.Groups[3].Value,
                widgetMatch.Groups[4].Value);
        }

        var widgetDataMatch = WidgetRuntimeDataMessagePattern.Match(message);
        if (widgetDataMatch.Success)
        {
            return string.Format(
                System.Globalization.CultureInfo.CurrentCulture,
                P("Data documents: {0}; binary rows inserted: {1}; binary rows reused: {2}."),
                widgetDataMatch.Groups[1].Value,
                widgetDataMatch.Groups[2].Value,
                widgetDataMatch.Groups[3].Value);
        }

        return P(message);
    }

    public async Task<IActionResult> OnGet(CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
        {
            return guard;
        }

        SetTitles("Import/export");
        LoadUniversalImportResultFromCache();
        await LoadAsync(ct);
        return Page();
    }

    public async Task<IActionResult> OnPostUpload(CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
        {
            return guard;
        }

        return LegacyPortableFormatDisabled();
    }

    public async Task<IActionResult> OnPostImportUniversal(CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
        {
            return guard;
        }

        SetTitles("Import/export");
        string? sourceName = null;
        try
        {
            var files = GetSelectedPackageFiles();
            if (files.Count == 0)
            {
                throw new InvalidOperationException(T("Select at least one universal module package zip."));
            }

            await using var deploymentLock = await _deploymentLocks.AcquireUniversalImportLockAsync(
                User.Identity?.Name,
                ct);

            var results = new List<UniversalPackageImportResult>(files.Count);
            foreach (var file in files)
            {
                sourceName = file.FileName;
                UniversalPackageImportResult result;
                try
                {
                    result = await _packages.ImportUniversalPackageUploadAsync(
                        file,
                        CreateOptions(UniversalUploadInput),
                        !UniversalUploadInput.QuickImport && UniversalUploadInput.ReplaceExistingConfigObjects,
                        _importToken);
                }
                catch (Exception ex) when (files.Count > 1
                    && ex is IOException or InvalidDataException or InvalidOperationException or JsonException or SqlException or UnauthorizedAccessException)
                {
                    // One unusable file must not hide the results of the others.
                    await WriteUniversalImportFailedEventAsync(file.FileName, ex, CancellationToken.None);
                    results.Add(new UniversalPackageImportResult(
                        file.FileName,
                        null,
                        null,
                        null,
                        [
                            new UniversalPackageImportItemResult(
                                "unknown",
                                file.FileName,
                                "Failed",
                                PortalTextLocalizer.Display(PortalLocalizer, ex.Message))
                        ]));
                    continue;
                }

                results.Add(result);
                await WriteUniversalImportEventAsync(result, CancellationToken.None);
            }

            return ShowUniversalImportResults(results, UniversalUploadInput.QuickImport);
        }
        catch (OperationCanceledException ex) when (sourceName is not null)
        {
            await WriteUniversalImportFailedEventAsync(sourceName, ex, CancellationToken.None);
            throw;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or JsonException or SqlException or UnauthorizedAccessException)
        {
            if (sourceName is not null)
            {
                // Only an attempt on an actual file is an event; "no file selected" is not.
                await WriteUniversalImportFailedEventAsync(sourceName, ex, CancellationToken.None);
            }

            ActivePanel = "import-universal";
            ModelState.AddModelError(string.Empty, PortalTextLocalizer.Display(PortalLocalizer, ex.Message));
            await LoadAsync(ct);
            return Page();
        }
    }

    public async Task<IActionResult> OnPostPreviewUniversal(CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
        {
            return guard;
        }

        SetTitles("Import/export");
        try
        {
            var files = GetSelectedPackageFiles();
            if (files.Count == 0)
            {
                throw new InvalidOperationException(T("Select one universal module package zip to preview."));
            }

            if (files.Count > 1)
            {
                throw new InvalidOperationException(T("Preview supports one universal module package at a time. Use Import all to import multiple packages."));
            }

            UniversalPreview = await _packages.StageUniversalPackageUploadForPreviewAsync(
                files[0],
                ct);
            UniversalStagedInput = UniversalStagedImportInputModel.From(UniversalUploadInput, UniversalPreview.Token);
            ActivePanel = "import-universal";
            await LoadAsync(ct);
            return Page();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or JsonException or SqlException or UnauthorizedAccessException)
        {
            ActivePanel = "import-universal";
            ModelState.AddModelError(string.Empty, PortalTextLocalizer.Display(PortalLocalizer, ex.Message));
            await LoadAsync(ct);
            return Page();
        }
    }

    /// <summary>
    /// An import that threw before producing a result still gets an entry: the admin
    /// clicked Import, so the attempt and its failure belong in the user log. The
    /// exception text stays in the application log; the user log records that the
    /// attempt failed, not why (it is an audit trail, not an error log).
    /// </summary>
    private Task WriteUniversalImportFailedEventAsync(string? sourceName, Exception exception, CancellationToken ct)
        => _activityLog.WriteAsync(new ActivityEntry
        {
            Event = "universal_package.imported",
            // A variant of the same event gets its own template key.
            MessageKey = "universal_package.imported.failed",
            Outcome = ActivityOutcomes.Failed,
            Summary = $"Import of universal package '{sourceName ?? "(staged package)"}' failed",
            Subject = sourceName is null ? null : new ActivitySubject("universal_package", sourceName),
            Data = new Dictionary<string, object?>
            {
                ["error"] = exception.GetType().Name
            },
            Args = new Dictionary<string, object?> { ["sourceName"] = sourceName ?? "(staged package)" }
        }, User, ct);

    private Task WriteUniversalImportEventAsync(UniversalPackageImportResult result, CancellationToken ct)
        => _activityLog.WriteAsync(new ActivityEntry
        {
            Event = "universal_package.imported",
            MessageKey = "universal_package.imported",
            Outcome = result.FailedCount > 0 ? ActivityOutcomes.Failed : ActivityOutcomes.Ok,
            Summary = $"Imported universal package '{result.SourceName}': {result.ImportedCount} imported, {result.SkippedCount} skipped, {result.FailedCount} failed",
            Subject = new ActivitySubject("universal_package", result.PackageKey ?? result.SourceName, result.PackageVersion),
            Data = new Dictionary<string, object?>
            {
                ["packageKey"] = result.PackageKey,
                ["packageVersion"] = result.PackageVersion,
                ["targetHostProfile"] = result.TargetHostProfile,
                ["items"] = result.Items.Count,
                ["imported"] = result.ImportedCount,
                ["skipped"] = result.SkippedCount,
                ["failed"] = result.FailedCount
            },
            Args = new Dictionary<string, object?>
            {
                ["sourceName"] = result.SourceName,
                ["imported"] = result.ImportedCount,
                ["skipped"] = result.SkippedCount,
                ["failed"] = result.FailedCount
            }
        }, User, ct);

    public async Task<IActionResult> OnPostImportStagedUniversal(CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
        {
            return guard;
        }

        SetTitles("Import/export");
        var importStarted = false;
        try
        {
            await using var deploymentLock = await _deploymentLocks.AcquireUniversalImportLockAsync(
                User.Identity?.Name,
                ct);

            importStarted = true;
            var result = await _packages.ImportStagedUniversalPackageAsync(
                UniversalStagedInput.Token,
                UniversalStagedInput.SelectedItemPaths,
                CreateOptions(UniversalStagedInput),
                !UniversalStagedInput.QuickImport && UniversalStagedInput.ReplaceExistingConfigObjects,
                _importToken);

            await WriteUniversalImportEventAsync(result, CancellationToken.None);
            return ShowUniversalImportResults([result], UniversalStagedInput.QuickImport);
        }
        catch (OperationCanceledException ex) when (importStarted)
        {
            await WriteUniversalImportFailedEventAsync(null, ex, CancellationToken.None);
            throw;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or JsonException or SqlException or UnauthorizedAccessException)
        {
            await WriteUniversalImportFailedEventAsync(null, ex, CancellationToken.None);
            ActivePanel = "import-universal";
            ModelState.AddModelError(string.Empty, PortalTextLocalizer.Display(PortalLocalizer, ex.Message));
            await LoadAsync(ct);
            return Page();
        }
    }

    public async Task<IActionResult> OnPostImportArtifacts(CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
        {
            return guard;
        }

        return LegacyPortableFormatDisabled();
    }

    public async Task<IActionResult> OnPostImportWidgets(CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
        {
            return guard;
        }

        return LegacyPortableFormatDisabled();
    }

    public async Task<IActionResult> OnPostImportHostConfiguration(CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
        {
            return guard;
        }

        return LegacyPortableFormatDisabled();
    }

    public async Task<IActionResult> OnPostImportConfigOverlay(CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
        {
            return guard;
        }

        return LegacyPortableFormatDisabled();
    }

    public async Task<IActionResult> OnPostImportAvailable(CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
        {
            return guard;
        }

        return LegacyPortableFormatDisabled();
    }

    public async Task<IActionResult> OnPostImportAvailableHostConfiguration(CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
        {
            return guard;
        }

        return LegacyPortableFormatDisabled();
    }

    public async Task<IActionResult> OnPostImportAvailableConfigOverlay(CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
        {
            return guard;
        }

        return LegacyPortableFormatDisabled();
    }

    public async Task<IActionResult> OnGetExportArtifact(int artifactId, CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
        {
            return guard;
        }

        return LegacyPortableFormatDisabled();
    }

    public async Task<IActionResult> OnGetExportWidgets(int? widgetId, string? moduleKey, CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
        {
            return guard;
        }

        return LegacyPortableFormatDisabled();
    }

    public async Task<IActionResult> OnPostExportUniversal(CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
        {
            return guard;
        }

        try
        {
            var result = await _packages.ExportUniversalPackageAsync(
                UniversalExportInput.ToRequest(),
                ct);
            Response.OnCompleted(DeleteTemporaryExportFileOnCompleted, result.PackagePath);
            if (result.OmittedArtifacts.Count > 0)
            {
                // The response is the file itself, so the text shows on the next page load.
                StatusMessage = BuildOmittedArtifactsStatus(result.OmittedArtifacts);
            }

            return PhysicalFile(result.PackagePath, "application/zip", result.FileName);
        }
        catch (InvalidOperationException ex)
        {
            SetTitles("Import/export");
            ActivePanel = "export-universal";
            ModelState.AddModelError(string.Empty, PortalTextLocalizer.Display(PortalLocalizer, ex.Message));
            await LoadAsync(ct);
            return Page();
        }
    }

    internal string BuildOmittedArtifactsStatus(IReadOnlyList<string> omittedArtifacts)
    {
        var message = string.Format(
            CultureInfo.CurrentCulture,
            P("The last export left out {0} historical artifact version(s) because their files are missing from the artifact store: {1}."),
            omittedArtifacts.Count,
            string.Join("; ", omittedArtifacts));
        return message.Length <= MaxStatusMessageLength
            ? message
            : message[..(MaxStatusMessageLength - 3)] + "...";
    }

    public async Task<IActionResult> OnGetExportHostConfiguration(int documentId, CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
        {
            return guard;
        }

        return LegacyPortableFormatDisabled();
    }

    public async Task<IActionResult> OnGetExportConfigOverlay(int documentId, CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
        {
            return guard;
        }

        return LegacyPortableFormatDisabled();
    }

    public async Task<IActionResult> OnGetExport(
        string moduleKey,
        bool includeAllVersions,
        CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
        {
            return guard;
        }

        return LegacyPortableFormatDisabled();
    }

    public async Task<IActionResult> OnPostExportModuleToLibrary(CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
        {
            return guard;
        }

        return LegacyPortableFormatDisabled();
    }

    private IActionResult LegacyPortableFormatDisabled()
    {
        StatusMessage = P("Only universal module packages are supported for import and export. Use the Universal package workflow.");
        return RedirectToPage("/Admin/ModulePackageImport");
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        var definitions = await _repo.GetModuleDefinitionDocumentsAsync(ct);
        ArtifactRows = await _repo.GetArtifactsAsync(ct);
        HostConfigurationRows = await _repo.GetHostConfigurationDocumentsAsync(ct);
        ConfigOverlayRows = await _repo.GetConfigOverlayDocumentsAsync(ct);
        var widgets = await _widgets.GetWidgetsAsync(null, ct);
        WidgetRows = widgets
            .OrderBy(static row => row.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static row => row.WidgetKey, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        AppliedDefinitions = definitions
            .Where(static row => row.IsApplied)
            .GroupBy(static row => row.ModuleKey, StringComparer.OrdinalIgnoreCase)
            .Select(static group => group
                .OrderByDescending(row => row.AppliedUtc)
                .ThenByDescending(row => row.UpdatedUtc)
                .First())
            .OrderBy(static row => row.ModuleKey, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private IActionResult ShowUniversalImportResults(IReadOnlyList<UniversalPackageImportResult> results, bool quickImport)
    {
        var resultId = Guid.NewGuid().ToString("N");
        var cacheKey = CreateUniversalImportResultCacheKey(resultId);
        _cache.Set(
            cacheKey,
            BuildUniversalImportResultViewModels(results),
            UniversalImportResultCacheDuration);

        StatusMessage = BuildUniversalImportSummary(results, quickImport);
        return RedirectToPage(
            "/Admin/ModulePackageImport",
            new { UniversalImportResultId = resultId });
    }

    private string BuildUniversalImportSummary(UniversalPackageImportResult result)
    {
        var packageName = GetUniversalPackageName(result);
        var message = string.Format(
            System.Globalization.CultureInfo.CurrentCulture,
            P("Imported universal module package {0}. Imported/updated: {1}. Skipped: {2}. Failed: {3}."),
            packageName,
            result.ImportedCount,
            result.SkippedCount,
            result.FailedCount);
        if (!string.IsNullOrWhiteSpace(result.TargetHostProfile))
        {
            message += " " + string.Format(
                System.Globalization.CultureInfo.CurrentCulture,
                P("Target host profile: {0}."),
                result.TargetHostProfile);
        }

        return BoundStatusMessage(message);
    }

    private string BuildUniversalImportSummary(IReadOnlyList<UniversalPackageImportResult> results, bool quickImport)
    {
        var imported = results.Sum(static r => r.ImportedCount);
        var skipped = results.Sum(static r => r.SkippedCount);
        var failed = results.Sum(static r => r.FailedCount);

        var sb = new StringBuilder();
        sb.AppendFormat(
            CultureInfo.CurrentCulture,
            P("Processed {0} universal module packages. Imported/updated: {1}. Skipped: {2}. Failed: {3}."),
            results.Count,
            imported,
            skipped,
            failed);

        var byKind = results
            .SelectMany(static r => r.Items)
            .GroupBy(item => item.Kind)
            .Select(g => new { Kind = g.Key, Imported = g.Count(i => IsImportedStatus(i.Status)), Skipped = g.Count(i => i.Status == "Skipped"), Failed = g.Count(i => i.Status == "Failed") })
            .Where(x => x.Imported > 0 || x.Skipped > 0 || x.Failed > 0)
            .ToList();

        if (byKind.Count > 0)
        {
            sb.Append(' ');
            sb.Append(P("Breakdown by kind: "));
            sb.Append(string.Join("; ", byKind.Select(k =>
            {
                var segments = new List<string>();
                if (k.Imported > 0) segments.Add($"{k.Imported} applied");
                if (k.Skipped > 0) segments.Add($"{k.Skipped} already up to date");
                if (k.Failed > 0) segments.Add($"{k.Failed} failed");
                return $"{FormatUniversalItemKind(k.Kind)}: {string.Join(", ", segments)}";
            })));
            sb.Append('.');
        }

        if (failed > 0)
        {
            var firstFailures = results
                .SelectMany(static r => r.Items)
                .Where(item => item.Status == "Failed")
                .Take(2)
                .Select(item => $"{item.Path}: {item.Message}")
                .ToList();

            sb.Append(' ');
            sb.AppendFormat(
                CultureInfo.CurrentCulture,
                P("First {0} failures (see log for full list): "),
                firstFailures.Count);
            sb.Append(string.Join("; ", firstFailures));
        }

        if (skipped > 0 && imported == 0 && failed == 0)
        {
            sb.Append(' ');
            sb.Append(quickImport
                ? P("All items were already up to date — nothing to do.")
                : P("All items were already up to date. Enable Quick import to skip these automatically next time."));
        }

        return BoundStatusMessage(sb.ToString());
    }

    private static bool IsImportedStatus(string? status)
        => status is "Applied" or "Stored" or "Imported" or "Replaced" or "Updated";

    private void LoadUniversalImportResultFromCache()
    {
        if (string.IsNullOrWhiteSpace(UniversalImportResultId))
        {
            return;
        }

        if (_cache.TryGetValue(
                CreateUniversalImportResultCacheKey(UniversalImportResultId),
                out IReadOnlyList<UniversalImportResultViewModel>? results)
            && results is not null)
        {
            UniversalImportResults = results;
            ActivePanel = "import-universal";
            return;
        }

        InlineStatusMessage = P("The detailed import result is no longer available. Run the import again if you need the row details.");
        ActivePanel = "import-universal";
    }

    private static string CreateUniversalImportResultCacheKey(string resultId)
        => UniversalImportResultCacheKeyPrefix + resultId;

    private static IReadOnlyList<UniversalImportResultViewModel> BuildUniversalImportResultViewModels(
        IReadOnlyList<UniversalPackageImportResult> results)
    {
        return results
            .Select(result => new UniversalImportResultViewModel(
                GetUniversalPackageName(result),
                result.ImportedCount,
                result.SkippedCount,
                result.FailedCount,
                result.TargetHostProfile,
                result.Items
                    .Select(item => new UniversalImportItemViewModel(
                        item.Kind,
                        item.Path,
                        item.Status,
                        item.Message))
                    .ToArray()))
            .ToArray();
    }

    private static string GetUniversalPackageName(UniversalPackageImportResult result)
        => string.IsNullOrWhiteSpace(result.PackageKey)
            ? result.SourceName
            : $"{result.PackageKey} {result.PackageVersion}".Trim();

    private string BoundStatusMessage(string message)
    {
        if (message.Length <= MaxStatusMessageLength)
        {
            return message;
        }

        var suffix = " " + P("The import result was shortened to avoid an oversized browser cookie.");
        var availableLength = Math.Max(0, MaxStatusMessageLength - suffix.Length);
        return message[..availableLength] + suffix;
    }

    private string P(string key)
        => _portalLocalizer[key];

    private static string NormalizeUniversalToken(string? value)
        => string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : value.Trim().ToLowerInvariant();

    private IReadOnlyList<IFormFile> GetSelectedPackageFiles()
        => UniversalUploadInput.PackageFiles
            .Where(static file => file.Length > 0)
            .ToArray();

    private static PortableModulePackageImportOptions CreateOptions(UniversalUploadInputModel input)
        => NormalizeQuickImportOptions(new(
            input.ApplyModuleDefinitions,
            input.ExecuteSqlRepairs,
            input.AllowTemporaryIncompatibleArtifacts,
            input.ReplaceExistingModuleDefinitions,
            input.ReplaceExistingArtifacts,
            input.ReplaceExistingDashboardWidgets,
            input.CopyConfigurationFilesFromPreviousVersion,
            input.UseArtifactsImmediately,
            input.QuickImport));

    private static PortableModulePackageImportOptions CreateOptions(UniversalStagedImportInputModel input)
        => NormalizeQuickImportOptions(new(
            input.ApplyModuleDefinitions,
            input.ExecuteSqlRepairs,
            input.AllowTemporaryIncompatibleArtifacts,
            input.ReplaceExistingModuleDefinitions,
            input.ReplaceExistingArtifacts,
            input.ReplaceExistingDashboardWidgets,
            input.CopyConfigurationFilesFromPreviousVersion,
            input.UseArtifactsImmediately,
            input.QuickImport));

    private static PortableModulePackageImportOptions NormalizeQuickImportOptions(PortableModulePackageImportOptions options)
        => options.QuickImport
            ? options with
            {
                // The service option is singular because one module definition document is imported per package item.
                ReplaceExistingModuleDefinition = false,
                ReplaceExistingArtifacts = false,
                ReplaceExistingDashboardWidgets = false
            }
            : options;

    private static Task DeleteTemporaryExportFileOnCompleted(object state)
    {
        TryDeleteTemporaryFile((string)state);
        return Task.CompletedTask;
    }

    private static void TryDeleteTemporaryFile(string path)
    {
        try
        {
            if (System.IO.File.Exists(path))
            {
                System.IO.File.Delete(path);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup for a temporary export file; a later temp cleanup can remove it if the file is still locked.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup for a temporary export file; failing the completed response would not help the operator.
        }
    }

    public sealed class UniversalUploadInputModel
    {
        public List<IFormFile> PackageFiles { get; set; } = [];

        public bool QuickImport { get; set; } = true;

        public bool ApplyModuleDefinitions { get; set; } = true;

        public bool ExecuteSqlRepairs { get; set; } = true;

        public bool AllowTemporaryIncompatibleArtifacts { get; set; } = true;

        public bool ReplaceExistingModuleDefinitions { get; set; }

        public bool ReplaceExistingArtifacts { get; set; }

        public bool ReplaceExistingDashboardWidgets { get; set; }

        public bool ReplaceExistingConfigObjects { get; set; }

        public bool CopyConfigurationFilesFromPreviousVersion { get; set; } = true;

        public bool UseArtifactsImmediately { get; set; } = true;
    }

    public sealed record UniversalImportResultViewModel(
        string PackageName,
        int ImportedCount,
        int SkippedCount,
        int FailedCount,
        string? TargetHostProfile,
        IReadOnlyList<UniversalImportItemViewModel> Items);

    public sealed record UniversalImportItemViewModel(
        string Kind,
        string Path,
        string Status,
        string? Message);

    public sealed class UniversalStagedImportInputModel
    {
        public string Token { get; set; } = string.Empty;

        public List<string> SelectedItemPaths { get; set; } = [];

        public bool QuickImport { get; set; } = true;

        public bool ApplyModuleDefinitions { get; set; } = true;

        public bool ExecuteSqlRepairs { get; set; } = true;

        public bool AllowTemporaryIncompatibleArtifacts { get; set; } = true;

        public bool ReplaceExistingModuleDefinitions { get; set; }

        public bool ReplaceExistingArtifacts { get; set; }

        public bool ReplaceExistingDashboardWidgets { get; set; }

        public bool ReplaceExistingConfigObjects { get; set; }

        public bool CopyConfigurationFilesFromPreviousVersion { get; set; } = true;

        public bool UseArtifactsImmediately { get; set; } = true;

        public static UniversalStagedImportInputModel From(
            UniversalUploadInputModel input,
            string token)
            => new()
            {
                Token = token,
                QuickImport = input.QuickImport,
                ApplyModuleDefinitions = input.ApplyModuleDefinitions,
                ExecuteSqlRepairs = input.ExecuteSqlRepairs,
                AllowTemporaryIncompatibleArtifacts = input.AllowTemporaryIncompatibleArtifacts,
                ReplaceExistingModuleDefinitions = input.ReplaceExistingModuleDefinitions,
                ReplaceExistingArtifacts = input.ReplaceExistingArtifacts,
                ReplaceExistingDashboardWidgets = input.ReplaceExistingDashboardWidgets,
                ReplaceExistingConfigObjects = input.ReplaceExistingConfigObjects,
                CopyConfigurationFilesFromPreviousVersion = input.CopyConfigurationFilesFromPreviousVersion,
                UseArtifactsImmediately = input.UseArtifactsImmediately
            };
    }

    public sealed class UniversalExportInputModel
    {
        public string PackageKey { get; set; } = "omp-universal";

        public string PackageVersion { get; set; } = CreateDefaultPackageVersion();

        public string DisplayName { get; set; } = "OpenModulePlatform universal package";

        public string? Description { get; set; }

        public string? TargetHostProfile { get; set; }

        public List<string> ModuleKeys { get; set; } = [];

        public bool IncludeArtifactsForSelectedModules { get; set; } = true;

        public bool IncludeAllArtifactVersions { get; set; }

        public List<int> ArtifactIds { get; set; } = [];

        public List<int> HostConfigurationDocumentIds { get; set; } = [];

        public List<int> ConfigOverlayDocumentIds { get; set; } = [];

        public List<int> WidgetIds { get; set; } = [];

        public bool IncludeWidgetRuntimeData { get; set; }

        public UniversalPackageExportRequest ToRequest()
            => new(
                PackageKey,
                PackageVersion,
                DisplayName,
                Description,
                TargetHostProfile,
                ModuleKeys,
                IncludeArtifactsForSelectedModules,
                IncludeAllArtifactVersions,
                ArtifactIds,
                HostConfigurationDocumentIds,
                ConfigOverlayDocumentIds,
                WidgetIds,
                IncludeWidgetRuntimeData);

        private static string CreateDefaultPackageVersion()
            => DateTime.UtcNow.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture);
    }

}
