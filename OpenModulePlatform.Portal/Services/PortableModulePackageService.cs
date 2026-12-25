using OpenModulePlatform.ModuleDefinitions;
// File: OpenModulePlatform.Portal/Services/PortableModulePackageService.cs
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using OpenModulePlatform.Artifacts;
using OpenModulePlatform.Portal.Models;
using OpenModulePlatform.Portal.Options;

namespace OpenModulePlatform.Portal.Services;

/// <summary>
/// Imports and exports portable deployment packages, including universal module
/// packages and legacy module-definition-plus-artifact package bundles.
/// </summary>
public sealed class PortableModulePackageService
{
    private const int BufferSize = 1024 * 128;
    private const int MaxDefinitionBytes = 1024 * 1024 * 5;
    private const string ModuleDefinitionFolder = "module-definitions";
    private const string ArtifactsFolder = "artifacts";
    private const string HostConfigurationsFolder = "host-configs";
    private const string ConfigOverlaysFolder = "config-overlays";
    private const string WidgetsFolder = "widgets";
    private const string WidgetDataFolder = "widget-data";

    private static readonly Regex MetadataTokenPattern = new(
        "^[A-Za-z0-9][A-Za-z0-9._+-]*$",
        RegexOptions.Compiled);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        WriteIndented = true
    };

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private readonly OmpAdminRepository _repo;
    private readonly ArtifactUploadOptions _options;
    private readonly PortalDashboardWidgetPackageService _widgets;
    private readonly PortalWidgetRuntimeDataPackageService _widgetRuntimeData;
    private readonly ILogger<PortableModulePackageService> _logger;

    public PortableModulePackageService(
        OmpAdminRepository repo,
        IOptions<ArtifactUploadOptions> options,
        PortalDashboardWidgetPackageService widgets,
        PortalWidgetRuntimeDataPackageService widgetRuntimeData,
        ILogger<PortableModulePackageService> logger)
    {
        _repo = repo;
        _options = options.Value;
        _widgets = widgets;
        _widgetRuntimeData = widgetRuntimeData;
        _logger = logger;
    }

    public IReadOnlyList<AvailablePortableModulePackage> GetAvailablePackages()
    {
        var definitionsRoot = ResolveOptionalRoot(_options.AvailableModuleDefinitionsRoot);
        var artifactsRoot = ResolveOptionalRoot(_options.AvailableArtifactsRoot);
        var artifactFiles = EnumerateLibraryFiles(artifactsRoot, "*.zip")
                .Select(TryReadArtifactPackageFile)
                .Where(static item => item is not null)
                .Select(static item => item!)
                .ToList();

        var definitions = EnumerateLibraryFiles(definitionsRoot, "*.json")
            .Select(static path => new AvailableModuleDefinitionFile(path, TryReadDefinitionSummary(path)))
            .Where(static file => file.Summary is not null)
            .GroupBy(static file => file.Summary!.ModuleKey, StringComparer.OrdinalIgnoreCase)
            .Select(static group => group
                .OrderByDescending(static file => file.Summary!.DefinitionVersion, ArtifactVersionComparer.Instance)
                .ThenBy(static file => file.Path, StringComparer.OrdinalIgnoreCase)
                .First())
            // Platform core first: its setup adds the columns other modules' initialize
            // scripts write to. See ModuleDefinitionApplyOrder.
            .OrderBy(static file => ModuleDefinitionApplyOrder.GetApplyRank(file.Summary!.ModuleKey))
            .ThenBy(static file => file.Summary!.ModuleKey, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (definitions.Count == 0)
        {
            return [];
        }

        var packages = new List<AvailablePortableModulePackage>();
        foreach (var definitionFile in definitions)
        {
            var definition = definitionFile.Summary!;

            // The shared available library may intentionally contain historical
            // artifact files. The operator-facing package row should represent
            // the latest installable package for each artifact slot.
            var artifacts = SelectLatestArtifactFilesBySlot(artifactFiles
                .Where(file => file.ModuleKey.Equals(definition.ModuleKey, StringComparison.OrdinalIgnoreCase))
                .Where(file => IsCompatibleWithDefinition(file, definition.CompatibleArtifacts)));

            packages.Add(new AvailablePortableModulePackage(
                definition.ModuleKey,
                definition.DefinitionVersion,
                Path.GetFileName(definitionFile.Path),
                artifacts));
        }

        return packages;
    }

    private static IReadOnlyList<string> EnumerateLibraryFiles(string root, string searchPattern)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
        {
            return [];
        }

        try
        {
            return Directory.EnumerateFiles(root, searchPattern, SearchOption.TopDirectoryOnly).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // The package library is optional on this page. Operators should be
            // able to import uploaded files even when the shared library is
            // temporarily unavailable or the IIS runtime account lacks access.
            return [];
        }
    }

    public async Task<PortableModulePackageImportResult> ImportFromLibraryAsync(
        string moduleDefinitionFileName,
        PortableModulePackageImportOptions options,
        CancellationToken ct)
    {
        var definitionsRoot = RequireConfiguredRoot(_options.AvailableModuleDefinitionsRoot, "AvailableModuleDefinitionsRoot");
        var artifactsRoot = RequireConfiguredRoot(_options.AvailableArtifactsRoot, "AvailableArtifactsRoot");
        var definitionPath = ResolveChildFile(definitionsRoot, moduleDefinitionFileName, ".json");
        var definition = await ReadDefinitionAsync(
            definitionPath,
            Path.GetFileName(definitionPath),
            ct,
            definitionsRoot);

        var artifactPaths = Directory.Exists(artifactsRoot)
            ? SelectLatestArtifactPathsBySlot(Directory
                .EnumerateFiles(artifactsRoot, $"{definition.ModuleKey}__*.zip", SearchOption.TopDirectoryOnly)
                .Select(static path => (Path: path, Artifact: TryReadArtifactPackageFile(path)))
                .Where(item => item.Artifact is not null
                    && IsCompatibleWithDefinition(item.Artifact, definition.CompatibleArtifacts))
                .Select(static item => (item.Path, Artifact: item.Artifact!)))
            : [];

        return await ImportAsync(definition, artifactPaths, options, quickImportState: null, ct);
    }

    public async Task<PortableModulePackageImportResult> ImportUploadsAsync(
        IFormFile? bundleFile,
        IFormFile? definitionFile,
        IReadOnlyList<IFormFile> artifactFiles,
        PortableModulePackageImportOptions options,
        CancellationToken ct)
    {
        var tempRoot = CreateTempRoot("portal-module-package-upload");

        try
        {
            if (bundleFile is not null && bundleFile.Length > 0)
            {
                var bundlePath = Path.Join(tempRoot, Path.GetFileName(bundleFile.FileName));
                await CopyUploadToFileAsync(bundleFile, bundlePath, _options.MaxUploadBytes, ct);
                var extractedRoot = Path.Join(tempRoot, "bundle");
                // ZipFile.ExtractToDirectory applies no entry cap and no size cap of any kind,
                // which made this the one extraction site in the codebase that bypassed
                // ArtifactPackageExtractionLimits -- the sibling call further down already goes
                // through the R7-S8-hardened reader. A ~10 MB bundle could expand to ~10 GB in
                // %TEMP% as the Portal app pool (R8-P2-3).
                ArtifactPackageExtractor.ExtractZipWithLimits(
                    bundlePath,
                    extractedRoot,
                    ArtifactPackageExtractionLimits.Default);

                var definitionPath = FindSingleModuleDefinitionFile(extractedRoot);
                var definition = await ReadDefinitionAsync(
                    definitionPath,
                    Path.GetFileName(definitionPath),
                    ct,
                    extractedRoot);
                var packagePaths = Directory.EnumerateFiles(extractedRoot, "*.zip", SearchOption.AllDirectories)
                    .Where(path => !Path.GetFullPath(path).Equals(Path.GetFullPath(bundlePath), StringComparison.OrdinalIgnoreCase))
                    .OrderBy(static path => path, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                return await ImportAsync(definition, packagePaths, options, quickImportState: null, ct);
            }

            if (definitionFile is null || definitionFile.Length == 0)
            {
                throw new InvalidOperationException("Select either one portable module package zip or one module definition JSON file.");
            }

            var definitionUploadPath = Path.Join(tempRoot, Path.GetFileName(definitionFile.FileName));
            await CopyUploadToFileAsync(definitionFile, definitionUploadPath, MaxDefinitionBytes, ct);
            var uploadedDefinition = await ReadDefinitionAsync(
                definitionUploadPath,
                Path.GetFileName(definitionFile.FileName),
                ct);

            var packageUploadPaths = new List<string>();
            foreach (var file in artifactFiles.Where(static file => file.Length > 0))
            {
                if (!file.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("Artifact package uploads must be .zip files.");
                }

                var packagePath = Path.Join(tempRoot, "artifacts", Path.GetFileName(file.FileName));
                await CopyUploadToFileAsync(file, packagePath, _options.MaxUploadBytes, ct);
                packageUploadPaths.Add(packagePath);
            }

            return await ImportAsync(uploadedDefinition, packageUploadPaths, options, quickImportState: null, ct);
        }
        finally
        {
            TryDelete(tempRoot);
        }
    }

    public async Task<IReadOnlyList<PortableModulePackageArtifactImportResult>> ImportArtifactUploadsAsync(
        IReadOnlyList<IFormFile> artifactFiles,
        PortableModulePackageImportOptions options,
        CancellationToken ct)
    {
        if (artifactFiles.Count == 0 || artifactFiles.All(static file => file.Length == 0))
        {
            throw new InvalidOperationException("Select at least one artifact package zip.");
        }

        var tempRoot = CreateTempRoot("portal-artifact-package-upload");
        try
        {
            var packageUploadPaths = new List<string>();
            foreach (var file in artifactFiles.Where(static file => file.Length > 0))
            {
                if (!file.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("Artifact package uploads must be .zip files.");
                }

                var packagePath = Path.Join(tempRoot, Path.GetFileName(file.FileName));
                await CopyUploadToFileAsync(file, packagePath, _options.MaxUploadBytes, ct);
                packageUploadPaths.Add(packagePath);
            }

            var plans = packageUploadPaths
                .Select(path => new ArtifactImportPlan(path, TryReadArtifactPackageFile(path), null))
                .ToArray();
            var activationKeys = options.UseArtifactsImmediately
                ? SelectLatestActivationKeys(plans)
                : [];

            var results = new List<PortableModulePackageArtifactImportResult>();
            foreach (var plan in plans)
            {
                if (plan.Identity is null)
                {
                    results.Add(new PortableModulePackageArtifactImportResult(
                        Path.GetFileName(plan.Path),
                        "Failed",
                        "The artifact package filename does not follow the standard module__app__packageType__target__version.zip format.",
                        null));
                    continue;
                }

                var activateArtifact = activationKeys.Contains(BuildArtifactActivationKey(plan.Identity));
                var artifactOptions = options with { UseArtifactsImmediately = activateArtifact };
                var result = await ImportArtifactPackageAsync(plan.Identity, plan.Path, artifactOptions, ct);
                if (options.UseArtifactsImmediately
                    && !activateArtifact
                    && result.Status is "Imported" or "Replaced" or "Skipped")
                {
                    result = result with
                    {
                        Message = AppendWarning(
                            result.Message ?? string.Empty,
                            "The artifact was kept as a historical package and was not selected because a newer artifact for the same app slot was uploaded in the same batch.")
                    };
                }

                results.Add(result);
            }

            return results;
        }
        finally
        {
            TryDelete(tempRoot);
        }
    }

    public async Task<UniversalPackageImportResult> ImportUniversalPackageUploadAsync(
        IFormFile? packageFile,
        PortableModulePackageImportOptions options,
        bool replaceExistingConfigObjects,
        CancellationToken ct)
    {
        if (packageFile is null || packageFile.Length == 0)
        {
            throw new InvalidOperationException("Select one universal module package zip.");
        }

        if (!packageFile.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Universal module package uploads must be .zip files.");
        }

        var tempRoot = CreateTempRoot("portal-universal-module-package-upload");
        try
        {
            var packagePath = Path.Join(tempRoot, Path.GetFileName(packageFile.FileName));
            await CopyUploadToFileAsync(packageFile, packagePath, _options.MaxUploadBytes, ct);
            return await ImportUniversalPackageFileAsync(
                packagePath,
                options,
                replaceExistingConfigObjects,
                selectedItemPaths: null,
                ct);
        }
        finally
        {
            TryDelete(tempRoot);
        }
    }

    public async Task<UniversalPackagePreviewResult> StageUniversalPackageUploadForPreviewAsync(
        IFormFile? packageFile,
        CancellationToken ct)
    {
        if (packageFile is null || packageFile.Length == 0)
        {
            throw new InvalidOperationException("Select one universal module package zip.");
        }

        if (!packageFile.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Universal module package uploads must be .zip files.");
        }

        CleanupOldStagedUniversalPackages();
        var token = $"{Guid.NewGuid():N}.zip";
        var packagePath = Path.Join(GetUniversalPackageStagingRoot(), token);
        Directory.CreateDirectory(Path.GetDirectoryName(packagePath)!);
        await CopyUploadToFileAsync(packageFile, packagePath, _options.MaxUploadBytes, ct);

        try
        {
            var preview = PreviewUniversalPackageFile(packagePath, token);
            return preview;
        }
        catch
        {
            TryDelete(packagePath);
            throw;
        }
    }

    public async Task<UniversalPackageImportResult> ImportStagedUniversalPackageAsync(
        string token,
        IReadOnlyList<string> selectedItemPaths,
        PortableModulePackageImportOptions options,
        bool replaceExistingConfigObjects,
        CancellationToken ct)
    {
        var packagePath = ResolveStagedUniversalPackagePath(token);
        if (!File.Exists(packagePath))
        {
            throw new FileNotFoundException("The staged universal module package was not found. Upload and preview the package again.", token);
        }

        if (selectedItemPaths.Count == 0)
        {
            throw new InvalidOperationException("Select at least one universal package item to import.");
        }

        try
        {
            return await ImportUniversalPackageFileAsync(
                packagePath,
                options,
                replaceExistingConfigObjects,
                selectedItemPaths
                    .Select(NormalizeUniversalPackageSelectionPath)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase),
                ct);
        }
        finally
        {
            TryDelete(packagePath);
        }
    }

    private UniversalPackagePreviewResult PreviewUniversalPackageFile(
        string packagePath,
        string token)
    {
        var extractionRoot = CreateTempRoot("portal-universal-module-package-preview");
        try
        {
            var package = new UniversalModulePackageReader().ExtractToDirectory(packagePath, extractionRoot);
            var items = package.Items
                .Select(static item => new UniversalPackagePreviewItem(
                    item.Kind.ToString(),
                    item.Path,
                    item.SourceName))
                .ToArray();
            return new UniversalPackagePreviewResult(
                token,
                package.SourceName,
                package.PackageKey,
                package.PackageVersion,
                package.DisplayName,
                package.TargetHostProfile,
                items);
        }
        finally
        {
            TryDelete(extractionRoot);
        }
    }

    private async Task<UniversalPackageImportResult> ImportUniversalPackageFileAsync(
        string packagePath,
        PortableModulePackageImportOptions options,
        bool replaceExistingConfigObjects,
        IReadOnlySet<string>? selectedItemPaths,
        CancellationToken ct)
    {
        var extractionRoot = CreateTempRoot("portal-universal-module-package-extract");
        try
        {
            var package = new UniversalModulePackageReader().ExtractToDirectory(packagePath, extractionRoot);
            var packageItems = selectedItemPaths is null
                ? package.Items
                : package.Items.Where(item => selectedItemPaths.Contains(item.Path)).ToArray();
            var quickImportState = options.QuickImport
                ? await QuickImportState.CreateAsync(_repo, ct)
                : null;
            var results = new List<UniversalPackageImportItemResult>();
            var processedArtifactPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var artifactItems = packageItems
                .Where(static item => item.Kind == UniversalModulePackageItemKind.ArtifactPackage)
                .ToArray();

            // Platform core first, as in the HostAgent import: its setup adds the columns other
            // modules' initialize scripts write to. See ModuleDefinitionApplyOrder.
            foreach (var item in packageItems
                         .Where(static item => item.Kind == UniversalModulePackageItemKind.ModuleDefinition)
                         .OrderBy(static item => ModuleDefinitionApplyOrder.GetApplyRankForPath(item.Path))
                         .ThenBy(static item => item.Path, StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var definition = await ReadDefinitionAsync(
                        item.ExtractedPath,
                        item.SourceName,
                        ct,
                        package.ExtractionRoot);
                    // The version comparison alone is not a statement about the database, so
                    // the schema witness is the second condition for skipping. R12-G3: it
                    // used to see schemas and tables only, which is why a package that added
                    // a column or an index to an existing table could be reported green here
                    // and never reach any database. The skip message now says which of the
                    // two conditions was checked, so a green line cannot be misread as
                    // "nothing needed doing" when nothing was looked at.
                    var missingObjectsByScriptKey = quickImportState is not null
                        ? await _repo.GetMissingRequiredObjectsByScriptKeyAsync(definition.DefinitionJson, ct)
                        : null;
                    var hasMissingRequiredObjects = missingObjectsByScriptKey is { Count: > 0 };
                    // An equal-version re-import must NOT skip here: the installed
                    // scripts may never have run, and only
                    // the full import below runs scripts that lack a successful
                    // execution for their current content. Skipping stays for a
                    // strictly newer installed version, whose scripts belong to
                    // that version.
                    if (quickImportState?.TryGetModuleDefinitionSkipMessage(definition, out var skipMessage) == true
                        && !RequiresPreApplySqlRepairs(definition)
                        && !hasMissingRequiredObjects
                        && quickImportState.IsInstalledModuleDefinitionVersionStrictlyNewer(definition))
                    {
                        results.Add(new UniversalPackageImportItemResult(
                            "module-definition",
                            item.Path,
                            "Skipped",
                            skipMessage
                                + " The declared database objects and the module validation probe report no drift."));
                        continue;
                    }

                    var matchingArtifactItems = artifactItems
                        .Where(artifactItem => TryReadArtifactPackageFile(artifactItem.ExtractedPath) is { } artifact
                            && artifact.ModuleKey.Equals(definition.ModuleKey, StringComparison.OrdinalIgnoreCase))
                        .ToArray();
                    var importResult = await ImportAsync(
                        definition,
                        matchingArtifactItems.Select(static artifactItem => artifactItem.ExtractedPath).ToArray(),
                        options,
                        quickImportState,
                        ct,
                        throwOnDefinitionSqlFailure: false);

                    foreach (var artifactItem in matchingArtifactItems)
                    {
                        processedArtifactPaths.Add(artifactItem.ExtractedPath);
                    }

                    var moduleResultMessage = $"Module {importResult.ModuleKey} {importResult.DefinitionVersion}; artifacts imported or replaced: {importResult.ImportedArtifactCount}; failed artifacts: {importResult.FailedArtifactCount}.";
                    // The SQL outcome sentence must always follow the base line: an import
                    // whose scripts did not run used to render the exact same green "Applied"
                    // text as one whose scripts did.
                    if (!string.IsNullOrWhiteSpace(importResult.DefinitionSqlOutcome))
                    {
                        moduleResultMessage = AppendWarning(moduleResultMessage, importResult.DefinitionSqlOutcome);
                    }

                    foreach (var warning in importResult.Warnings)
                    {
                        moduleResultMessage = AppendWarning(moduleResultMessage, warning);
                    }

                    // A SQL failure after the artifacts imported marks the module-definition
                    // item Failed WITHOUT throwing, so the artifact results below stay the
                    // import that actually performed them instead of a second pass through
                    // the standalone artifact loop.
                    results.Add(importResult.DefinitionSqlError is null
                        ? new UniversalPackageImportItemResult(
                            "module-definition",
                            item.Path,
                            importResult.IsSchemaIncomplete
                                ? "Failed"
                                : importResult.Applied ? "Applied" : "Stored",
                            moduleResultMessage)
                        : new UniversalPackageImportItemResult(
                            "module-definition",
                            item.Path,
                            "Failed",
                            AppendWarning(
                                moduleResultMessage,
                                $"Definition SQL failed after artifact import: {importResult.DefinitionSqlError}")));

                    foreach (var artifactResult in importResult.Artifacts)
                    {
                        results.Add(new UniversalPackageImportItemResult(
                            "artifact-package",
                            artifactResult.FileName,
                            artifactResult.Status,
                            artifactResult.Message));
                    }
                }
                catch (Exception ex) when (IsExpectedUniversalImportFailure(ex))
                {
                    results.Add(new UniversalPackageImportItemResult(
                        "module-definition",
                        item.Path,
                        "Failed",
                        ex.Message));
                }
            }

            foreach (var item in artifactItems.Where(item => !processedArtifactPaths.Contains(item.ExtractedPath)))
            {
                results.Add(await ImportUniversalArtifactItemAsync(item, options, quickImportState, ct));
            }

            foreach (var item in packageItems.Where(static item => item.Kind == UniversalModulePackageItemKind.HostConfiguration))
            {
                results.Add(await ImportUniversalHostConfigurationItemAsync(item, replaceExistingConfigObjects, quickImportState, ct));
            }

            foreach (var item in packageItems.Where(static item => item.Kind == UniversalModulePackageItemKind.ConfigOverlay))
            {
                results.Add(await ImportUniversalConfigOverlayItemAsync(item, replaceExistingConfigObjects, quickImportState, ct));
            }

            foreach (var item in packageItems.Where(static item => item.Kind == UniversalModulePackageItemKind.DashboardWidget))
            {
                results.Add(await ImportUniversalWidgetItemAsync(item, options, ct));
            }

            foreach (var item in packageItems.Where(static item => item.Kind == UniversalModulePackageItemKind.WidgetRuntimeData))
            {
                results.Add(await ImportUniversalWidgetRuntimeDataItemAsync(item, ct));
            }

            foreach (var item in packageItems.Where(static item => item.Kind == UniversalModulePackageItemKind.Unknown))
            {
                results.Add(new UniversalPackageImportItemResult(
                    "unknown",
                    item.Path,
                    "Skipped",
                    "The item kind is not supported."));
            }

            foreach (var skipped in results.Where(static item => item.Status == "Skipped"))
            {
                _logger.LogWarning(
                    "Universal module package item import skipped. Kind={Kind}, Path={Path}, Status={Status}, Message={Message}",
                    skipped.Kind,
                    skipped.Path,
                    skipped.Status,
                    skipped.Message);
            }

            return new UniversalPackageImportResult(
                package.SourceName,
                package.PackageKey,
                package.PackageVersion,
                package.TargetHostProfile,
                results);
        }
        finally
        {
            TryDelete(extractionRoot);
        }
    }

    private async Task<UniversalPackageImportItemResult> ImportUniversalArtifactItemAsync(
        PortableUniversalModulePackageItem item,
        PortableModulePackageImportOptions options,
        QuickImportState? quickImportState,
        CancellationToken ct)
    {
        try
        {
            var artifact = TryReadArtifactPackageFile(item.ExtractedPath);
            if (artifact is null)
            {
                return new UniversalPackageImportItemResult(
                    "artifact-package",
                    item.Path,
                    "Failed",
                    "The artifact package filename does not follow the standard module__app__packageType__target__version.zip format.");
            }

            if (quickImportState?.TryGetArtifactSkipMessage(artifact, out var skipMessage) == true
                && !await IsPackageConfigurationMissingAsync(quickImportState, artifact, item.ExtractedPath, ct))
            {
                return new UniversalPackageImportItemResult(
                    "artifact-package",
                    item.Path,
                    "Skipped",
                    skipMessage);
            }

            var result = await ImportArtifactPackageAsync(artifact, item.ExtractedPath, options, ct);
            return new UniversalPackageImportItemResult(
                "artifact-package",
                item.Path,
                result.Status,
                result.Message);
        }
        catch (Exception ex) when (IsExpectedUniversalImportFailure(ex))
        {
            return new UniversalPackageImportItemResult("artifact-package", item.Path, "Failed", ex.Message);
        }
    }

    private async Task<UniversalPackageImportItemResult> ImportUniversalHostConfigurationItemAsync(
        PortableUniversalModulePackageItem item,
        bool replaceExisting,
        QuickImportState? quickImportState,
        CancellationToken ct)
    {
        try
        {
            var reader = new ConfigOverlayPackageReader();
            var hostConfiguration = await reader.ReadHostConfigurationAsync(
                item.ExtractedPath,
                item.SourceName,
                ct);
            if (quickImportState?.TryGetHostConfigurationSkipMessage(hostConfiguration, out var skipMessage) == true)
            {
                return new UniversalPackageImportItemResult(
                    "host-configuration",
                    item.Path,
                    "Skipped",
                    skipMessage);
            }

            var result = await _repo.SaveImportedHostConfigurationAsync(
                hostConfiguration,
                replaceExisting,
                ct);
            return new UniversalPackageImportItemResult(
                "host-configuration",
                item.Path,
                result.WasIdentical ? "Skipped" : result.Replaced ? "Replaced" : result.Created ? "Imported" : "Updated",
                $"Host {hostConfiguration.HostKey} {hostConfiguration.ConfigurationVersion}.");
        }
        catch (Exception ex) when (IsExpectedUniversalImportFailure(ex))
        {
            return new UniversalPackageImportItemResult("host-configuration", item.Path, "Failed", ex.Message);
        }
    }

    private async Task<UniversalPackageImportItemResult> ImportUniversalConfigOverlayItemAsync(
        PortableUniversalModulePackageItem item,
        bool replaceExisting,
        QuickImportState? quickImportState,
        CancellationToken ct)
    {
        try
        {
            var reader = new ConfigOverlayPackageReader();
            var overlay = await reader.ReadConfigOverlayAsync(
                item.ExtractedPath,
                item.SourceName,
                ct);
            if (quickImportState?.TryGetConfigOverlaySkipMessage(overlay, out var skipMessage) == true)
            {
                return new UniversalPackageImportItemResult(
                    "config-overlay",
                    item.Path,
                    "Skipped",
                    skipMessage);
            }

            var result = await _repo.SaveImportedConfigOverlayAsync(
                overlay,
                replaceExisting,
                ct);
            var message = $"Overlay {overlay.HostKey}/{overlay.OverlayKey} {overlay.OverlayVersion}; configuration files: {overlay.ConfigurationFiles.Count}.";
            if (overlay.SqlScriptCount > 0)
            {
                message = AppendWarning(message, ConfigOverlayPackageReader.ConfigOverlaySqlScriptsWarning);
            }

            return new UniversalPackageImportItemResult(
                "config-overlay",
                item.Path,
                result.WasIdentical ? "Skipped" : result.Replaced ? "Replaced" : result.Created ? "Imported" : "Updated",
                message);
        }
        catch (Exception ex) when (IsExpectedUniversalImportFailure(ex))
        {
            return new UniversalPackageImportItemResult("config-overlay", item.Path, "Failed", ex.Message);
        }
    }

    private async Task<UniversalPackageImportItemResult> ImportUniversalWidgetItemAsync(
        PortableUniversalModulePackageItem item,
        PortableModulePackageImportOptions options,
        CancellationToken ct)
    {
        try
        {
            await using var stream = File.OpenRead(item.ExtractedPath);
            var result = await _widgets.ImportAsync(
                stream,
                item.SourceName,
                options.ReplaceExistingDashboardWidgets,
                options.QuickImport,
                ct);
            var status = result.CreatedCount + result.UpdatedCount > 0
                ? "Imported"
                : "Skipped";
            return new UniversalPackageImportItemResult(
                "dashboard-widget",
                item.Path,
                status,
                $"Created: {result.CreatedCount}; updated: {result.UpdatedCount}; skipped: {result.SkippedCount}; permission rows: {result.PermissionRowCount}.");
        }
        catch (Exception ex) when (IsExpectedUniversalImportFailure(ex))
        {
            return new UniversalPackageImportItemResult("dashboard-widget", item.Path, "Failed", ex.Message);
        }
    }

    private async Task<UniversalPackageImportItemResult> ImportUniversalWidgetRuntimeDataItemAsync(
        PortableUniversalModulePackageItem item,
        CancellationToken ct)
    {
        try
        {
            var result = await _widgetRuntimeData.ImportAsync(item.ExtractedPath, ct);
            return new UniversalPackageImportItemResult(
                "widget-data",
                item.Path,
                "Imported",
                $"Data documents: {result.DataDocumentCount}; binary rows inserted: {result.InsertedBinaryDataCount}; binary rows reused: {result.ReusedBinaryDataCount}.");
        }
        catch (Exception ex) when (IsExpectedUniversalImportFailure(ex))
        {
            return new UniversalPackageImportItemResult("widget-data", item.Path, "Failed", ex.Message);
        }
    }

    public async Task<PortableModulePackageExportResult> ExportModulePackageAsync(
        string moduleKey,
        bool includeAllArtifactVersions,
        CancellationToken ct)
    {
        var definition = await _repo.GetAppliedModuleDefinitionDocumentAsync(moduleKey, ct)
            ?? throw new InvalidOperationException($"No applied module definition exists for module '{moduleKey}'.");
        if (string.IsNullOrWhiteSpace(definition.DefinitionJson))
        {
            throw new InvalidOperationException($"Applied module definition '{moduleKey}' has no JSON content to export.");
        }

        var artifactRows = await _repo.GetModuleArtifactPackagesAsync(moduleKey, includeAllArtifactVersions, ct);
        var storeRoot = RequireConfiguredRoot(_options.ArtifactStoreRoot, "ArtifactStoreRoot");
        var tempRoot = CreateTempRoot("portal-module-package-export");
        var packageFileName = $"{SanitizePathSegment(moduleKey)}__module-package__{SanitizePathSegment(definition.DefinitionVersion)}.zip";
        var downloadRoot = Path.Join(Path.GetTempPath(), "OpenModulePlatform", "portal-module-package-downloads");
        Directory.CreateDirectory(downloadRoot);
        var packagePath = Path.Join(downloadRoot, $"{Guid.NewGuid():N}-{packageFileName}");

        try
        {
            using (var archive = ZipFile.Open(packagePath, ZipArchiveMode.Create))
            {
                var universalItems = new JsonArray();
                var definitionEntryName = $"{ModuleDefinitionFolder}/{SanitizePathSegment(moduleKey)}.module-definition.json";
                var definitionEntry = archive.CreateEntry(
                    definitionEntryName,
                    CompressionLevel.Optimal);
                await using (var entryStream = definitionEntry.Open())
                await using (var writer = new StreamWriter(entryStream, new UTF8Encoding(false)))
                {
                    await writer.WriteAsync(definition.DefinitionJson.AsMemory(), ct);
                }

                universalItems.Add(CreateUniversalPackageItem("module-definition", definitionEntryName, definition.DefinitionVersion));

                foreach (var artifact in artifactRows)
                {
                    if (string.IsNullOrWhiteSpace(artifact.RelativePath)
                        || string.IsNullOrWhiteSpace(artifact.TargetName))
                    {
                        continue;
                    }

                    var normalizedRelativePath = NormalizeRelativePath(artifact.RelativePath);
                    if (normalizedRelativePath is null)
                    {
                        continue;
                    }

                    var payloadPath = ResolveUnderRoot(storeRoot, normalizedRelativePath);
                    if (!Directory.Exists(payloadPath))
                    {
                        continue;
                    }

                    var configurationFiles = await _repo.GetArtifactConfigurationFileContentsAsync(artifact.ArtifactId, ct);
                    var artifactPackagePath = Path.Join(
                        tempRoot,
                        $"{Guid.NewGuid():N}.artifact.zip");

                    new ArtifactPackageWriter().CreateFromPayloadDirectory(
                        payloadPath,
                        artifactPackagePath,
                        configurationFiles
                            .Select(file => new ArtifactPackageConfigurationFile(file.RelativePath, file.FileContent))
                            .ToArray());

                    var artifactFileName = CreateArtifactPackageFileName(
                        artifact.ModuleKey,
                        artifact.AppKey,
                        artifact.PackageType,
                        artifact.TargetName,
                        artifact.Version);
                    var artifactEntryName = $"{ArtifactsFolder}/{artifactFileName}";
                    archive.CreateEntryFromFile(
                        artifactPackagePath,
                        artifactEntryName,
                        CompressionLevel.Optimal);
                    universalItems.Add(CreateUniversalPackageItem("artifact-package", artifactEntryName, artifact.Version));
                    File.Delete(artifactPackagePath);
                }

                await WriteUniversalPackageManifestAsync(
                    archive,
                    moduleKey,
                    definition.DefinitionVersion,
                    $"Module package for {moduleKey}",
                    universalItems,
                    ct);
            }

            TryDelete(tempRoot);
            return new PortableModulePackageExportResult(packagePath, packageFileName);
        }
        catch
        {
            TryDelete(tempRoot);
            TryDelete(packagePath);
            throw;
        }
    }

    public async Task<PackageLibraryExportResult> ExportModulePackageToLibraryAsync(
        string moduleKey,
        bool includeAllArtifactVersions,
        CancellationToken ct)
    {
        var definition = await _repo.GetAppliedModuleDefinitionDocumentAsync(moduleKey, ct)
            ?? throw new InvalidOperationException($"No applied module definition exists for module '{moduleKey}'.");
        if (string.IsNullOrWhiteSpace(definition.DefinitionJson))
        {
            throw new InvalidOperationException($"Applied module definition '{moduleKey}' has no JSON content to export.");
        }

        var definitionsRoot = RequireConfiguredRoot(_options.AvailableModuleDefinitionsRoot, "AvailableModuleDefinitionsRoot");
        var artifactsRoot = RequireConfiguredRoot(_options.AvailableArtifactsRoot, "AvailableArtifactsRoot");
        Directory.CreateDirectory(definitionsRoot);
        Directory.CreateDirectory(artifactsRoot);

        var definitionFileName = $"{SanitizePathSegment(moduleKey)}.module-definition.json";
        var definitionPath = ResolveUnderRoot(definitionsRoot, definitionFileName);
        await File.WriteAllTextAsync(definitionPath, definition.DefinitionJson, Utf8NoBom, ct);

        var artifactRows = await _repo.GetModuleArtifactPackagesAsync(moduleKey, includeAllArtifactVersions, ct);
        var exportedArtifacts = 0;
        var skippedArtifacts = 0;
        var messages = new List<string>();

        foreach (var artifact in artifactRows)
        {
            PortableModulePackageExportResult? export = null;
            try
            {
                export = await ExportArtifactPackageAsync(artifact.ArtifactId, ct);
                var targetPath = ResolveUnderRoot(artifactsRoot, export.FileName);
                Directory.CreateDirectory(Path.GetDirectoryName(targetPath) ?? artifactsRoot);
                File.Copy(export.PackagePath, targetPath, overwrite: true);
                exportedArtifacts++;
            }
            catch (InvalidOperationException ex)
            {
                skippedArtifacts++;
                messages.Add($"{artifact.AppKey} {artifact.PackageType} {artifact.Version}: {ex.Message}");
            }
            finally
            {
                if (export is not null)
                {
                    TryDelete(export.PackagePath);
                }
            }
        }

        return new PackageLibraryExportResult(
            moduleKey,
            definition.DefinitionVersion,
            definitionFileName,
            artifactRows.Count,
            exportedArtifacts,
            skippedArtifacts,
            messages);
    }

    public async Task<PortableModulePackageExportResult> ExportUniversalPackageAsync(
        UniversalPackageExportRequest request,
        CancellationToken ct)
    {
        var packageKey = string.IsNullOrWhiteSpace(request.PackageKey)
            ? "omp-universal"
            : request.PackageKey.Trim();
        var packageVersion = string.IsNullOrWhiteSpace(request.PackageVersion)
            ? DateTime.UtcNow.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture)
            : request.PackageVersion.Trim();
        var displayName = string.IsNullOrWhiteSpace(request.DisplayName)
            ? "OpenModulePlatform universal package"
            : request.DisplayName.Trim();
        var targetHostProfile = NullIfWhiteSpace(request.TargetHostProfile);
        var tempRoot = CreateTempRoot("portal-universal-package-export");
        var downloadRoot = Path.Join(Path.GetTempPath(), "OpenModulePlatform", "portal-universal-package-downloads");
        Directory.CreateDirectory(downloadRoot);

        var packageFileName = $"{SanitizePathSegment(packageKey)}__{SanitizePathSegment(packageVersion)}.zip";
        var packagePath = Path.Join(downloadRoot, $"{Guid.NewGuid():N}-{packageFileName}");
        var omittedArtifacts = new List<string>();

        try
        {
            using (var archive = ZipFile.Open(packagePath, ZipArchiveMode.Create))
            {
                var items = new JsonArray();
                var usedEntryNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var exportedArtifactIds = new HashSet<int>();
                var missingRequiredArtifacts = new List<string>();

                foreach (var moduleKey in request.ModuleKeys
                             .Where(static key => !string.IsNullOrWhiteSpace(key))
                             .Select(static key => key.Trim())
                             .Distinct(StringComparer.OrdinalIgnoreCase)
                             .OrderBy(static key => key, StringComparer.OrdinalIgnoreCase))
                {
                    var definition = await _repo.GetAppliedModuleDefinitionDocumentAsync(moduleKey, ct)
                        ?? throw new InvalidOperationException($"No applied module definition exists for module '{moduleKey}'.");
                    if (string.IsNullOrWhiteSpace(definition.DefinitionJson))
                    {
                        throw new InvalidOperationException($"Applied module definition '{moduleKey}' has no JSON content to export.");
                    }

                    var definitionEntryName = $"{ModuleDefinitionFolder}/{SanitizePathSegment(moduleKey)}.module-definition.json";
                    await AddTextEntryAsync(archive, usedEntryNames, definitionEntryName, definition.DefinitionJson, ct);
                    items.Add(CreateUniversalPackageItem("module-definition", definitionEntryName, definition.DefinitionVersion));

                    if (request.IncludeArtifactsForSelectedModules)
                    {
                        var moduleArtifacts = await _repo.GetModuleArtifactPackagesAsync(
                            moduleKey,
                            request.IncludeAllArtifactVersions,
                            ct);
                        var requiredArtifactIds = (request.IncludeAllArtifactVersions
                                ? await _repo.GetModuleArtifactPackagesAsync(moduleKey, false, ct)
                                : moduleArtifacts)
                            .Select(static artifact => artifact.ArtifactId)
                            .Concat(request.ArtifactIds)
                            .ToHashSet();
                        foreach (var artifact in moduleArtifacts.Where(artifact => !exportedArtifactIds.Contains(artifact.ArtifactId)))
                        {
                            exportedArtifactIds.Add(artifact.ArtifactId);
                            if (await AddArtifactPackageEntryAsync(
                                    archive,
                                    usedEntryNames,
                                    artifact.ArtifactId,
                                    artifact.ModuleKey,
                                    artifact.AppKey,
                                    artifact.PackageType,
                                    artifact.TargetName,
                                    artifact.Version,
                                    artifact.RelativePath,
                                    tempRoot,
                                    skipMissingPayload: true,
                                    ct) is { } artifactEntryName)
                            {
                                items.Add(CreateUniversalPackageItem("artifact-package", artifactEntryName, artifact.Version));
                            }
                            else
                            {
                                (requiredArtifactIds.Contains(artifact.ArtifactId) ? missingRequiredArtifacts : omittedArtifacts)
                                    .Add($"{artifact.ModuleKey}/{artifact.AppKey} {artifact.Version} ({artifact.PackageType}, {artifact.TargetName ?? "no target name"})");
                            }
                        }
                    }
                }

                if (missingRequiredArtifacts.Count > 0)
                {
                    throw new InvalidOperationException(
                        "The package would be incomplete. These artifacts are in use or selected, but their files are missing from the artifact store or their registration has no valid path or target name: "
                        + string.Join("; ", missingRequiredArtifacts)
                        + ". Import the artifact packages again, or export the modules without artifacts.");
                }

                foreach (var artifactId in request.ArtifactIds.Distinct().Order())
                {
                    if (!exportedArtifactIds.Add(artifactId))
                    {
                        continue;
                    }

                    var artifact = await _repo.GetArtifactAsync(artifactId, ct)
                        ?? throw new InvalidOperationException($"Artifact {artifactId} was not found.");
                    var artifactEntryName = await AddArtifactPackageEntryAsync(
                        archive,
                        usedEntryNames,
                        artifact.ArtifactId,
                        artifact.ModuleKey,
                        artifact.AppKey,
                        artifact.PackageType,
                        artifact.TargetName,
                        artifact.Version,
                        artifact.RelativePath,
                        tempRoot,
                        skipMissingPayload: false,
                        ct);
                    if (artifactEntryName is not null)
                    {
                        items.Add(CreateUniversalPackageItem("artifact-package", artifactEntryName, artifact.Version));
                    }
                }

                foreach (var documentId in request.HostConfigurationDocumentIds.Distinct().Order())
                {
                    var row = await _repo.GetHostConfigurationJsonAsync(documentId, ct)
                        ?? throw new InvalidOperationException($"Host configuration {documentId} was not found.");
                    var entryName = BuildHostSpecificEntryName(
                        HostConfigurationsFolder,
                        row.HostKey,
                        $"{row.HostKey}__host-config__{row.ConfigurationVersion}.json");
                    await AddTextEntryAsync(archive, usedEntryNames, entryName, row.Json, ct);
                    items.Add(CreateUniversalPackageItem("host-config", entryName, row.ConfigurationVersion));
                }

                foreach (var documentId in request.ConfigOverlayDocumentIds.Distinct().Order())
                {
                    var row = await _repo.GetConfigOverlayExportJsonAsync(documentId, ct)
                        ?? throw new InvalidOperationException($"Config overlay {documentId} was not found.");
                    items.Add(await AddConfigOverlayEntryAsync(archive, usedEntryNames, row, ct));
                }

                if (request.WidgetIds.Count > 0)
                {
                    var widgets = await _widgets.ExportWidgetsAsync(request.WidgetIds, ct);
                    var entryName = $"{WidgetsFolder}/{Path.GetFileName(widgets.FileName)}";
                    await AddBytesEntryAsync(archive, usedEntryNames, entryName, widgets.Content, ct);
                    items.Add(CreateUniversalPackageItem("dashboard-widget", entryName, widgets.PackageVersion));

                    if (request.IncludeWidgetRuntimeData)
                    {
                        var runtimeData = await _widgetRuntimeData.ExportAsync(request.WidgetIds, widgets.PackageVersion, ct);
                        if (runtimeData is not null)
                        {
                            var runtimeDataEntryName = $"{WidgetDataFolder}/{Path.GetFileName(runtimeData.FileName)}";
                            AddFileEntry(archive, usedEntryNames, runtimeData.PackagePath, runtimeDataEntryName);
                            items.Add(CreateUniversalPackageItem("widget-data", runtimeDataEntryName, runtimeData.PackageVersion));
                            TryDelete(Path.GetDirectoryName(runtimeData.PackagePath)!);
                        }
                    }
                }

                if (items.Count == 0)
                {
                    throw new InvalidOperationException("Select at least one object to export.");
                }

                await WriteUniversalPackageManifestAsync(
                    archive,
                    packageKey,
                    packageVersion,
                    displayName,
                    items,
                    ct,
                    request.Description,
                    targetHostProfile);
            }

            if (omittedArtifacts.Count > 0)
            {
                _logger.LogWarning(
                    "Universal package export omitted historical artifacts whose payload is missing. PackageKey={PackageKey}, PackageVersion={PackageVersion}, Artifacts={Artifacts}",
                    packageKey,
                    packageVersion,
                    string.Join("; ", omittedArtifacts));
            }

            TryDelete(tempRoot);
            return new PortableModulePackageExportResult(packagePath, packageFileName)
            {
                OmittedArtifacts = omittedArtifacts
            };
        }
        catch
        {
            TryDelete(tempRoot);
            TryDelete(packagePath);
            throw;
        }
    }

    public async Task<PortableModulePackageExportResult> ExportArtifactPackageAsync(
        int artifactId,
        CancellationToken ct)
    {
        var artifact = await _repo.GetArtifactAsync(artifactId, ct)
            ?? throw new InvalidOperationException("The selected artifact was not found.");
        if (string.IsNullOrWhiteSpace(artifact.RelativePath))
        {
            throw new InvalidOperationException("The selected artifact has no relative payload path.");
        }

        if (string.IsNullOrWhiteSpace(artifact.TargetName))
        {
            throw new InvalidOperationException("The selected artifact has no target name and cannot be exported as a standard artifact package.");
        }

        var normalizedRelativePath = NormalizeRelativePath(artifact.RelativePath);
        if (normalizedRelativePath is null)
        {
            throw new InvalidOperationException("The selected artifact has an invalid relative payload path.");
        }

        var storeRoot = RequireConfiguredRoot(_options.ArtifactStoreRoot, "ArtifactStoreRoot");
        var payloadPath = ResolveUnderRoot(storeRoot, normalizedRelativePath);
        if (!Directory.Exists(payloadPath))
        {
            throw new InvalidOperationException($"Artifact payload path does not exist: '{payloadPath}'.");
        }

        var packageFileName = CreateArtifactPackageFileName(
            artifact.ModuleKey,
            artifact.AppKey,
            artifact.PackageType,
            artifact.TargetName,
            artifact.Version);
        var downloadRoot = Path.Join(Path.GetTempPath(), "OpenModulePlatform", "portal-artifact-package-downloads");
        Directory.CreateDirectory(downloadRoot);
        var packagePath = Path.Join(downloadRoot, $"{Guid.NewGuid():N}-{packageFileName}");

        try
        {
            var configurationFiles = await _repo.GetArtifactConfigurationFileContentsAsync(artifact.ArtifactId, ct);
            new ArtifactPackageWriter().CreateFromPayloadDirectory(
                payloadPath,
                packagePath,
                configurationFiles
                    .Select(file => new ArtifactPackageConfigurationFile(file.RelativePath, file.FileContent))
                    .ToArray());

            return new PortableModulePackageExportResult(packagePath, packageFileName);
        }
        catch
        {
            TryDelete(packagePath);
            throw;
        }
    }

    private async Task<PortableModulePackageImportResult> ImportAsync(
        ModuleDefinitionDocumentEditData definition,
        IReadOnlyList<string> artifactPaths,
        PortableModulePackageImportOptions options,
        QuickImportState? quickImportState,
        CancellationToken ct,
        bool throwOnDefinitionSqlFailure = true)
    {
        // Saving overwrites the stored row, and the row of the applied version is what the
        // installation runs on. Refuse before anything is written when the new content would
        // not also be applied.
        if (options.ReplaceExistingModuleDefinition
            && !options.ApplyModuleDefinition
            && await _repo.GetAppliedModuleDefinitionDocumentAsync(definition.ModuleKey, ct) is { } current
            && string.Equals(current.DefinitionVersion, definition.DefinitionVersion, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(current.DefinitionSha256, definition.DefinitionSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "This module definition version is currently applied. Select Apply immediately to replace it, or use a new definition version.");
        }

        var appliedDefinition = await _repo.GetAppliedModuleDefinitionDocumentAsync(definition.ModuleKey, ct);
        var keepNewerAppliedDefinition = appliedDefinition is not null
            && ArtifactVersionComparer.Compare(appliedDefinition.DefinitionVersion, definition.DefinitionVersion) > 0;

        var replaceExisting = options.ReplaceExistingModuleDefinition
            || (options.QuickImport && RequiresPreApplySqlRepairs(definition));
        var runsPreApplyRepairs = options.ExecuteSqlRepairs && RequiresPreApplySqlRepairs(definition);
        var appliesDefinition = options.ApplyModuleDefinition && !keepNewerAppliedDefinition;

        ModuleDefinitionSaveResult saveResult;
        var applied = false;
        var repairCount = 0;
        var warnings = new List<string>();

        if (appliesDefinition && !runsPreApplyRepairs)
        {
            // One transaction, so a failed apply leaves the stored definition unchanged.
            var (savedDefinition, applyResult) = await _repo.SaveAndApplyModuleDefinitionDocumentAsync(
                definition,
                replaceExisting,
                options.AllowTemporaryIncompatibleArtifacts,
                ct);
            saveResult = savedDefinition
                ?? throw new InvalidOperationException(
                    "The definition is not compatible with one or more currently selected artifacts. Confirm temporary incompatibility if the matching artifact update is the next step.");
            applied = applyResult.Applied;
        }
        else
        {
            saveResult = await _repo.SaveModuleDefinitionDocumentAsync(definition, replaceExisting, ct);

            // Platform-core schema repairs run between the save and the apply. They must run even
            // when the definition itself will not be applied (installed version >= package version).
            if (runsPreApplyRepairs)
            {
                var repairResult = await _repo.ExecuteModuleDefinitionSqlRepairsAsync(
                    saveResult.ModuleDefinitionDocumentId,
                    ct);
                repairCount += repairResult.ExecutedCount;
            }

            if (appliesDefinition)
            {
                var applyResult = await _repo.ApplyModuleDefinitionDocumentAsync(
                    saveResult.ModuleDefinitionDocumentId,
                    options.AllowTemporaryIncompatibleArtifacts,
                    ct);
                applied = applyResult.Applied;
            }
        }

        // Non-core SQL runs AFTER the artifact loop below, so seed scripts that read
        // omp.Artifacts (a module seed script's @Version probe) see the versions this package
        // carries; the artifact loop only needs the applied definition structure.

        var plans = CreateArtifactImportPlans(definition, artifactPaths);
        var activationKeys = SelectLatestActivationKeys(plans);
        var artifactResults = new List<PortableModulePackageArtifactImportResult>();
        foreach (var plan in plans)
        {
            if (plan.Identity is null || !string.IsNullOrWhiteSpace(plan.SkipMessage))
            {
                artifactResults.Add(new PortableModulePackageArtifactImportResult(
                    Path.GetFileName(plan.Path),
                    "Skipped",
                    plan.SkipMessage ?? "The artifact package filename does not follow the standard module__app__packageType__target__version.zip format.",
                    null));
                continue;
            }

            if (quickImportState?.TryGetArtifactSkipMessage(plan.Identity, out var quickSkipMessage) == true
                && !await IsPackageConfigurationMissingAsync(quickImportState, plan.Identity, plan.Path, ct))
            {
                artifactResults.Add(new PortableModulePackageArtifactImportResult(
                    Path.GetFileName(plan.Path),
                    "Skipped",
                    quickSkipMessage,
                    null));
                continue;
            }

            var activateArtifact = options.UseArtifactsImmediately
                && activationKeys.Contains(BuildArtifactActivationKey(plan.Identity));
            var artifactOptions = options with { UseArtifactsImmediately = activateArtifact };
            var result = await ImportArtifactPackageAsync(plan.Identity, plan.Path, artifactOptions, ct);
            if (options.UseArtifactsImmediately
                && !activateArtifact
                && result.Status is "Imported" or "Replaced" or "Skipped")
            {
                result = result with
                {
                    Message = AppendWarning(
                        result.Message ?? string.Empty,
                        "The artifact was kept as a historical package and was not selected because a newer compatible artifact for the same app slot exists in this module package.")
                };
            }

            artifactResults.Add(result);
        }

        // The definition's own SQL runs after this package's artifact rows are registered.
        // Seed scripts discover "the latest artifact version" from omp.Artifacts, and script
        // execution is version-gated, so a seed that ran before the registration recorded
        // the PREVIOUS import's version and never re-ran to correct it (measured on
        // a development host 2026-08-25: ChannelTypeVersions one import behind). The HostAgent
        // folder import orders the same way in ArtifactZipImportService.
        //
        // The same version gate is why a FAILED artifact item defers the SQL entirely:
        // running it now would record a Succeeded execution over the pre-failure artifact
        // state, and re-importing the repaired artifact under the unchanged definition
        // would never re-run it. Deferring records no execution, so the next clean import
        // runs the scripts.
        var failedArtifactCount = artifactResults.Count(static item => item.Status == "Failed");
        string? definitionSqlError = null;
        var definitionSqlDeferred = false;
        var isAppliedDefinition = !keepNewerAppliedDefinition
            && (applied
                || (appliedDefinition is not null
                    && ArtifactVersionComparer.Compare(appliedDefinition.DefinitionVersion, definition.DefinitionVersion) == 0));
        var healedScriptCount = 0;
        IReadOnlyList<string> missingBefore = [];
        IReadOnlyList<string>? stillMissing = null;
        if (options.ExecuteSqlRepairs && !RequiresPreApplySqlRepairs(definition) && failedArtifactCount > 0)
        {
            definitionSqlDeferred = true;
            warnings.Add(
                $"Definition SQL deferred: {failedArtifactCount} artifact package(s) failed to import; "
                + "the SQL scripts run on the next import once every artifact imports cleanly.");
        }
        else
        {
            // The filter leaves the exception untouched for the legacy single-module import
            // paths (throwOnDefinitionSqlFailure stays true there). The universal package
            // loop passes false: it must receive the artifact results this method already
            // produced, or its standalone fall-through would import the same artifacts a
            // second time and report the fresh import as an identical skip.
            try
            {
                if (options.ExecuteSqlRepairs)
                {
                    await using var repairScope = await _repo.BeginModuleDefinitionSqlRepairAsync(ct);
                    // For non-core modules, verify the declared required objects (schemas, tables,
                    // columns, indexes, constraints, triggers) plus the definition's own validation
                    // probe, and re-run only the idempotent scripts whose objects are missing. This
                    // heals stale schema even when the installed definition version is newer than or
                    // equal to the package (R12-G3).
                    if (!RequiresPreApplySqlRepairs(definition))
                    {
                        var missingByScript = await _repo.GetMissingRequiredObjectsByScriptKeyAsync(
                            definition.DefinitionJson,
                            ct);
                        var healedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        if (missingByScript.Count > 0)
                        {
                            var scriptKeys = missingByScript.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
                            var repairResult = await _repo.ExecuteModuleDefinitionSqlRepairsAsync(
                                saveResult.ModuleDefinitionDocumentId,
                                scriptKeys,
                                ct, repairScope.Connection);
                            repairCount += repairResult.ExecutedCount;
                            healedScriptCount = repairResult.ExecutedCount;
                            healedKeys.UnionWith(scriptKeys);
                            missingBefore = missingByScript.SelectMany(static item => item.Value).ToArray();
                        }

                        // The heal above ran only the scripts with missing declared
                        // objects. Row-only initialization is invisible to that
                        // witness, so run every script that the
                        // script gate still marks as needing execution -- minus the
                        // healed ones, which just ran. This also covers an
                        // equal-version re-import whose scripts never ran: the
                        // strictly-newer-installed gate stays (an older package
                        // version never runs its scripts here).
                        if (isAppliedDefinition)
                        {
                            var pendingKeys = (await _repo.GetPendingDefinitionScriptsAsync(
                                saveResult.ModuleDefinitionDocumentId, repairScope.Connection, ct))
                                .Where(key => !healedKeys.Contains(key))
                                .ToHashSet(StringComparer.OrdinalIgnoreCase);
                            if (pendingKeys.Count > 0)
                            {
                                var pendingResult = await _repo.ExecuteModuleDefinitionSqlRepairsAsync(
                                    saveResult.ModuleDefinitionDocumentId,
                                    pendingKeys,
                                    ct, repairScope.Connection);
                                repairCount += pendingResult.ExecutedCount;
                                warnings.Add(
                                    $"Executed {pendingResult.ExecutedCount} additional definition script(s) with no successful execution for their current content for module '{definition.ModuleKey}': {string.Join(", ", pendingKeys)}.");
                            }
                        }

                        // Measure again before claiming it healed: a repair that silently failed
                        // must not read like one that worked. The pending scripts have run by now,
                        // so an object one of them creates counts.
                        if (missingBefore.Count > 0)
                        {
                            stillMissing = await GetMissingRequiredObjectsAsync(definition, ct);
                        }
                    }
                    await ModuleDefinitionSqlCompletion.VerifyAsync(repairScope.Connection,
                        saveResult.ModuleDefinitionDocumentId, definition.ModuleKey, definition.DefinitionVersion,
                        await _repo.GetPendingDefinitionScriptsAsync(saveResult.ModuleDefinitionDocumentId, repairScope.Connection, ct),
                        _logger, ct);
                }
            }
            catch (Exception ex) when (!throwOnDefinitionSqlFailure && IsExpectedUniversalImportFailure(ex))
            {
                definitionSqlError = ex.Message;
            }
        }

        // Match HostAgent's insert-only reconciliation, including version-skipped
        // definitions. A post-commit sync failure must not prevent artifact pointer fill.
        if (options.ExecuteSqlRepairs && definitionSqlError is null && !definitionSqlDeferred)
        {
            int? attemptedPortalEntries = null;
            try
            {
                var addedPortalEntries = await _repo.InsertMissingPortalAppEntriesAsync(
                    ct, count => attemptedPortalEntries = count);
                if (addedPortalEntries > 0)
                {
                    _logger.LogInformation(
                        "Added {Count} missing Portal app home entries after importing module '{ModuleKey}'.",
                        addedPortalEntries, definition.ModuleKey);
                }
            }
            catch (Exception ex) when (IsExpectedUniversalImportFailure(ex))
            {
                warnings.Add(
                    $"Portal entry sync failed after SQL for module '{definition.ModuleKey}': {ex.Message} "
                    + "The next import retries it.");
                _logger.LogWarning(
                    ex,
                    "Portal entry sync failed after module-definition SQL; the definition SQL itself succeeded. Module={ModuleKey}, AttemptedEntries={AttemptedEntries}. The next import retries it.",
                    definition.ModuleKey, attemptedPortalEntries);
            }
        }

        // Rows the definition's SQL just created missed the per-artifact auto-apply above
        // (it ran before the SQL). Fill them from the newest hash-bearing artifact per app,
        // the same way the HostAgent folder import does after its SQL phase. The SQL has
        // already committed, so a failure here is reported, never allowed to fail the import.
        // It also moves rows that point at an older version, so it follows the same option as
        // the per-artifact auto-apply.
        if (options.UseArtifactsImmediately && definitionSqlError is null && !definitionSqlDeferred)
        {
            try
            {
                var reapplied = await _repo.ApplyLatestModuleArtifactsAsync(definition.ModuleKey, ct);
                if (reapplied.TotalRowsUpdated > 0)
                {
                    warnings.Add(
                        $"Artifact pointers filled after SQL for module '{definition.ModuleKey}': "
                        + $"{reapplied.TemplateAppRowsUpdated} template, {reapplied.AppInstanceRowsUpdated} app instance, "
                        + $"{reapplied.WorkerInstanceRowsUpdated} worker, {reapplied.HostAgentDesiredRowsUpdated} host agent.");
                }

                if (!string.IsNullOrWhiteSpace(reapplied.ConfigurationCarryMessage))
                {
                    warnings.Add(reapplied.ConfigurationCarryMessage);
                    _logger.LogInformation(
                        "Configuration rows carried onto module artifacts before pointer moves. Module={ModuleKey}, RowsCarried={RowsCarried}, Detail={Detail}",
                        definition.ModuleKey,
                        reapplied.ConfigurationRowsCarried,
                        reapplied.ConfigurationCarryMessage);
                }

                if (stillMissing is { Count: > 0 })
                {
                    // A module's validation script may probe the pointers filled just above.
                    stillMissing = await GetMissingRequiredObjectsAsync(definition, ct);
                }
            }
            catch (Exception ex) when (IsExpectedUniversalImportFailure(ex))
            {
                warnings.Add(
                    $"Artifact pointer re-apply after SQL failed for module '{definition.ModuleKey}': {ex.Message} "
                    + "The next import repeats it.");
                _logger.LogWarning(
                    ex,
                    "Artifact pointer re-apply failed after module-definition SQL; the definition SQL itself succeeded. Module={ModuleKey}",
                    definition.ModuleKey);
            }
        }

        var isSchemaIncomplete = false;
        if (stillMissing is { Count: 0 })
        {
            warnings.Add(
                $"Schema drift healed: re-executed {healedScriptCount} script(s) for module '{definition.ModuleKey}'. "
                + $"Objects that were missing and are now present: {string.Join(", ", missingBefore)}.");
        }
        else if (stillMissing is not null)
        {
            warnings.Add(
                $"Schema repair INCOMPLETE for module '{definition.ModuleKey}': re-executed {healedScriptCount} script(s), "
                + $"but {stillMissing.Count} required object(s) are STILL missing: {string.Join(", ", stillMissing)}. "
                + "The import is recorded, but this module's storage is not in the state its definition declares.");

            // The same rule as the HostAgent folder import: an older package may declare objects
            // that a newer installed version removed on purpose, and a declaration this platform
            // version cannot probe is reported without failing the item.
            isSchemaIncomplete = isAppliedDefinition
                && stillMissing.Any(static item => !item.StartsWith("unverifiable ", StringComparison.Ordinal));
        }

        return new PortableModulePackageImportResult(
            definition.ModuleKey,
            definition.DefinitionVersion,
            saveResult.ModuleDefinitionDocumentId,
            applied,
            repairCount,
            artifactResults)
        {
            Warnings = warnings,
            DefinitionSqlError = definitionSqlError,
            IsSchemaIncomplete = isSchemaIncomplete,
            DefinitionSqlOutcome = await BuildDefinitionSqlOutcomeAsync(
                definition,
                saveResult.ModuleDefinitionDocumentId,
                options,
                applied,
                keepNewerAppliedDefinition,
                repairCount,
                definitionSqlDeferred,
                definitionSqlError,
                ct)
        };
    }

    private async Task<IReadOnlyList<string>> GetMissingRequiredObjectsAsync(
        ModuleDefinitionDocumentEditData definition,
        CancellationToken ct)
        => (await _repo.GetMissingRequiredObjectsByScriptKeyAsync(definition.DefinitionJson, ct))
            .SelectMany(static item => item.Value)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    /// <summary>
    /// Builds the one sentence that tells apart "the definition's SQL scripts ran",
    /// "they were deliberately skipped, and here is why" and "the definition declares
    /// scripts but none ran and nothing explains it". Until this existed, all three
    /// rendered as the same green "Applied" line -- that silence is how five module
    /// versions shipped without their seed scripts ever running.
    /// </summary>
    private async Task<string?> BuildDefinitionSqlOutcomeAsync(
        ModuleDefinitionDocumentEditData definition,
        int moduleDefinitionDocumentId,
        PortableModulePackageImportOptions options,
        bool applied,
        bool keepNewerAppliedDefinition,
        int repairCount,
        bool definitionSqlDeferred,
        string? definitionSqlError,
        CancellationToken ct)
    {
        var declaredScriptCount = CountDeclaredExecutableSqlScripts(definition.DefinitionJson);
        if (declaredScriptCount == 0 || definitionSqlError is not null)
        {
            // No scripts to report on, or the SQL phase failed and the failure text
            // already carries the outcome.
            return null;
        }

        if (repairCount > 0)
        {
            return $"Definition SQL scripts executed: {repairCount}.";
        }

        if (!options.ExecuteSqlRepairs)
        {
            return $"Definition SQL scripts declared: {declaredScriptCount}; none executed: SQL repairs were disabled for this import.";
        }

        if (definitionSqlDeferred)
        {
            // The deferral warning already states the reason and when the scripts run.
            return null;
        }

        if (!applied)
        {
            return keepNewerAppliedDefinition
                ? $"Definition SQL scripts declared: {declaredScriptCount}; none executed: a newer definition version is already applied, and its scripts belong to that version."
                : $"Definition SQL scripts declared: {declaredScriptCount}; none executed: the definition was stored but not applied.";
        }

        // Applied, repairs enabled, nothing deferred, zero executions. The legitimate
        // case is a re-import whose scripts already have a successful execution record
        // for this exact content. Everything else must be spelled out -- and split by
        // whether the gate says the script can run at all: a script that CAN run but
        // did not means the import is incomplete, while a script the gate blocks (or
        // one without embedded SQL) can never run through Portal, which is an expected
        // state the operator still needs to see.
        var checks = await _repo.GetModuleDefinitionSqlChecksAsync(moduleDefinitionDocumentId, ct);
        var withoutRecord = checks
            .Where(static check => !check.IsValidation && !check.HasSuccessfulExecution)
            .ToList();
        if (withoutRecord.Count == 0)
        {
            return "Definition SQL scripts: none executed; every declared script already has a successful execution record for this content.";
        }

        var states = string.Join(
            ", ",
            withoutRecord.Select(static check => $"{check.Key}: {check.Status}"));
        return withoutRecord.Any(static check => check.NeedsExecution)
            ? $"Definition SQL scripts declared: {declaredScriptCount}; NONE were executed. "
                + $"Script states without a successful execution record: {states}. "
                + "Treat this import as incomplete until the runnable scripts have run."
            : $"Definition SQL scripts declared: {declaredScriptCount}; NONE were executed: "
                + $"no declared script can run through Portal ({states}).";
    }

    /// <summary>
    /// Counts the definition's executable SQL scripts (everything except validation
    /// probes, which are never run as repairs). Mirrors IsValidationScript in
    /// OmpAdminRepository.
    /// </summary>
    private static int CountDeclaredExecutableSqlScripts(string? definitionJson)
    {
        if (string.IsNullOrWhiteSpace(definitionJson))
        {
            return 0;
        }

        try
        {
            if (JsonNode.Parse(definitionJson) is not JsonObject root
                || root["sqlScripts"] is not JsonArray scripts)
            {
                return 0;
            }

            var count = 0;
            foreach (var item in scripts)
            {
                if (item is not JsonObject script)
                {
                    continue;
                }

                var phase = script["phase"]?.GetValue<string>();
                var execution = script["execution"]?.GetValue<string>();
                if (string.Equals(phase, "validate", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(phase, "validation", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(execution, "validate", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(execution, "validation", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                count++;
            }

            return count;
        }
        catch (JsonException)
        {
            return 0;
        }
    }

    private static bool RequiresPreApplySqlRepairs(ModuleDefinitionDocumentEditData definition)
    {
        // Platform core schema changes may be required by the apply step itself.
        // Run embedded idempotent repairs before applying that definition so old
        // installations can bridge schema gaps such as newly introduced columns.
        return string.Equals(definition.ModuleKey, "omp_core", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<PortableModulePackageArtifactImportResult> ImportArtifactPackageAsync(
        ArtifactPackageFile identity,
        string packagePath,
        PortableModulePackageImportOptions options,
        CancellationToken ct)
    {
        var appOptions = await _repo.GetArtifactAppOptionsAsync(ct);
        var app = appOptions.FirstOrDefault(option =>
            option.ModuleKey.Equals(identity.ModuleKey, StringComparison.OrdinalIgnoreCase)
            && option.AppKey.Equals(identity.AppKey, StringComparison.OrdinalIgnoreCase));
        if (app is null)
        {
            return new PortableModulePackageArtifactImportResult(
                identity.FileName,
                "Failed",
                $"The module/app '{identity.ModuleKey}/{identity.AppKey}' is not registered. Apply the module definition first.",
                null);
        }

        ArtifactCompatibilitySlot compatibility;
        try
        {
            compatibility = await _repo.RequireCompatibleArtifactSlotAsync(
                app.AppId,
                identity.Version,
                identity.PackageType,
                identity.TargetName,
                ct);
        }
        catch (InvalidOperationException ex)
        {
            return new PortableModulePackageArtifactImportResult(identity.FileName, "Skipped", ex.Message, null);
        }

        var storeRoot = RequireConfiguredRoot(_options.ArtifactStoreRoot, "ArtifactStoreRoot");
        var tempRoot = CreateTempRoot("portal-artifact-package-import");
        var stagingPath = Path.Join(tempRoot, "artifact");
        var backupPath = Path.Join(tempRoot, "backup");
        var movedExistingToBackup = false;
        var movedArtifactToFinal = false;
        var adoptedExistingContent = false;
        var keepTempRoot = false;
        var finalPath = string.Empty;

        try
        {
            var package = new ArtifactPackageExtractor(ValidateArtifactEntryIsNotRuntimeConfiguration)
                .Extract(packagePath, stagingPath);
            ValidateModuleDefinitionRequirement(package, compatibility);
            var contentHash = await ComputeDirectorySha256Async(package.ArtifactContentPath, ct);

            var existingIdentity = await _repo.FindArtifactByIdentityAsync(
                app.AppId,
                identity.Version,
                identity.PackageType,
                identity.TargetName,
                ct);

            if (existingIdentity is not null)
            {
                // The registered hash may predate the ordinal path ordering; unchanged content
                // registered that way is identical content, not a conflict.
                var registeredHashMatch = await ArtifactRegisteredHash.MatchAsync(
                    package.ArtifactContentPath,
                    contentHash,
                    existingIdentity.Sha256,
                    ct);
                if (registeredHashMatch == ArtifactRegisteredHashMatch.LegacyPathOrdering)
                {
                    _logger.LogInformation(
                        "Imported artifact content matches the registered hash through the legacy (case-insensitive) path ordering of the directory hash. ArtifactId={ArtifactId}, Version={Version}. The content is unchanged; omp.Artifacts.Sha256 was registered before the ordering became ordinal and has not been recomputed.",
                        existingIdentity.ArtifactId,
                        existingIdentity.Version);
                }

                var existingMetadataHashMatches = registeredHashMatch != ArtifactRegisteredHashMatch.Mismatch;
                var existingMetadataHashMissing = string.IsNullOrWhiteSpace(existingIdentity.Sha256);
                if (!existingMetadataHashMatches && !existingMetadataHashMissing)
                {
                    if (!options.ReplaceExistingArtifacts)
                    {
                        return new PortableModulePackageArtifactImportResult(
                            identity.FileName,
                            "Failed",
                            $"An artifact with the same identity already exists with different content. Artifact: {app.AppKey} {identity.Version} ({identity.PackageType}, {identity.TargetName}). Existing SHA-256: {existingIdentity.Sha256}. Incoming SHA-256: {contentHash}. Bump the component version, rebuild the universal package, and re-import.",
                            existingIdentity.ArtifactId);
                    }
                }
                else
                {
                    var existingRelativePathSource = existingIdentity.RelativePath
                        ?? BuildRelativePath(compatibility, identity.TargetName, identity.PackageType, identity.Version);
                    var existingRelativePath = NormalizeRelativePath(existingRelativePathSource)
                        ?? throw new InvalidOperationException("The existing artifact relative path is invalid.");
                    finalPath = ResolveUnderRoot(storeRoot, existingRelativePath);

                    var restoredMissingContent = false;
                    if (File.Exists(finalPath))
                    {
                        return new PortableModulePackageArtifactImportResult(
                            identity.FileName,
                            "Failed",
                            $"The existing artifact path is a file, not a directory: {existingRelativePath}",
                            existingIdentity.ArtifactId);
                    }

                    if (Directory.Exists(finalPath))
                    {
                        var existingContentHash = await ComputeDirectorySha256Async(finalPath, ct);
                        if (!string.Equals(existingContentHash, contentHash, StringComparison.OrdinalIgnoreCase))
                        {
                            var mismatchMessage = existingMetadataHashMissing
                                ? $"The existing artifact metadata has no content hash, and the artifact store path contains different content. Artifact: {app.AppKey} {identity.Version} ({identity.PackageType}, {identity.TargetName}). Path: {existingRelativePath}. Existing content SHA-256: {existingContentHash}. Incoming SHA-256: {contentHash}. Bump the component version, rebuild the universal package, and re-import."
                                : $"The existing artifact metadata matches this package, but the artifact store path contains different content. Artifact: {app.AppKey} {identity.Version} ({identity.PackageType}, {identity.TargetName}). Path: {existingRelativePath}. Expected SHA-256 (metadata): {existingIdentity.Sha256}. Actual SHA-256 (disk): {existingContentHash}. Bump the component version, rebuild the universal package, and re-import.";
                            return new PortableModulePackageArtifactImportResult(
                                identity.FileName,
                                "Failed",
                                mismatchMessage,
                                existingIdentity.ArtifactId);
                        }
                    }
                    else
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
                        MoveFromTemporaryFolder(package.ArtifactContentPath, finalPath);
                        movedArtifactToFinal = true;
                        restoredMissingContent = true;
                    }

                    var completedMissingMetadata = false;
                    if (existingMetadataHashMissing)
                    {
                        try
                        {
                            await _repo.SaveArtifactAsync(
                                new ArtifactEditData
                                {
                                    ArtifactId = existingIdentity.ArtifactId,
                                    AppId = app.AppId,
                                    Version = identity.Version,
                                    PackageType = identity.PackageType,
                                    TargetName = identity.TargetName,
                                    RelativePath = existingRelativePath,
                                    Sha256 = contentHash,
                                    IsEnabled = true
                                },
                                ct);
                            completedMissingMetadata = true;
                        }
                        catch (SqlException ex)
                        {
                            if (movedArtifactToFinal)
                            {
                                TryDelete(finalPath);
                            }

                            return new PortableModulePackageArtifactImportResult(
                                identity.FileName,
                                "Failed",
                                $"The existing artifact metadata row could not be completed: {ex.Message}",
                                existingIdentity.ArtifactId);
                        }
                    }

                    // The restored files match the registered hash, so a later failure must
                    // leave them in place.
                    movedArtifactToFinal = false;

                    var existingWarning = string.Empty;
                    var configurationFileCount = 0;
                    if (package.ConfigurationFiles.Count > 0)
                    {
                        try
                        {
                            // Resumes the carry-forward when a previous import died
                            // after registering this identity but before its
                            // configuration rows were written.
                            var (replacedCount, resumedCarryForward) = await _repo.ReplaceArtifactConfigurationFilesResumingCarryForwardAsync(
                                existingIdentity.ArtifactId,
                                package.ConfigurationFiles,
                                ct);
                            configurationFileCount = replacedCount;
                            var resumedCarryForwardMessage = resumedCarryForward.BuildImportMessage();
                            if (!string.IsNullOrWhiteSpace(resumedCarryForwardMessage))
                            {
                                existingWarning = AppendWarning(existingWarning, resumedCarryForwardMessage);
                            }
                        }
                        catch (SqlException ex)
                        {
                            existingWarning = AppendWarning(
                                existingWarning,
                                $"The existing artifact content matched, but configuration files from the package could not be saved: {ex.Message}");
                        }
                    }
                    else if (options.CopyConfigurationFilesFromPreviousVersion)
                    {
                        try
                        {
                            // A previous import committed this identity and died before
                            // the continuity copy ran; the retry resumes it when no
                            // rows exist yet.
                            var resumedCopy = await _repo.CopyConfigurationFilesFromContinuitySourceIfEmptyAsync(
                                existingIdentity.ArtifactId,
                                ct);
                            if (resumedCopy is { CopiedCount: > 0 })
                            {
                                configurationFileCount = resumedCopy.CopiedCount;
                                existingWarning = AppendWarning(
                                    existingWarning,
                                    $"Resumed an interrupted import: copied {resumedCopy.CopiedCount} configuration file row(s) from the previous version" +
                                    (resumedCopy.SourceVersion is null ? "." : $" ({resumedCopy.SourceVersion})."));
                            }
                        }
                        catch (SqlException ex)
                        {
                            existingWarning = AppendWarning(
                                existingWarning,
                                $"The existing artifact content matched, but previous configuration files could not be copied: {ex.Message}");
                        }
                    }

                    if (options.UseArtifactsImmediately)
                    {
                        try
                        {
                            await _repo.ApplyArtifactToMatchingApplicationsAsync(existingIdentity.ArtifactId, ct);
                        }
                        catch (SqlException ex)
                        {
                            existingWarning = AppendWarning(
                                existingWarning,
                                $"The existing artifact was found, but it could not be selected as desired version automatically: {ex.Message}");
                        }
                    }

                    var status = configurationFileCount > 0 || restoredMissingContent || completedMissingMetadata
                        ? "Updated"
                        : "Skipped";
                    var message = configurationFileCount > 0
                        ? $"The same artifact identity and content already exists. Updated {configurationFileCount} configuration file row(s)."
                        : completedMissingMetadata
                            ? "The artifact identity already existed without a stored content hash. Completed its metadata from this package."
                            : "The same artifact identity and content already exists.";
                    if (restoredMissingContent)
                    {
                        message = AppendWarning(
                            message,
                            $"Restored missing artifact files below the artifact store path: {existingRelativePath}");
                    }

                    return new PortableModulePackageArtifactImportResult(
                        identity.FileName,
                        status,
                        AppendWarning(
                            message,
                            existingWarning),
                        existingIdentity.ArtifactId);
                }
            }

            if (existingIdentity is not null && !options.ReplaceExistingArtifacts)
            {
                return new PortableModulePackageArtifactImportResult(
                    identity.FileName,
                    "Failed",
                    $"An artifact with the same identity already exists with different content. Artifact: {app.AppKey} {identity.Version} ({identity.PackageType}, {identity.TargetName}). Existing SHA-256: {existingIdentity.Sha256}. Incoming SHA-256: {contentHash}. Bump the component version, rebuild the universal package, and re-import.",
                    existingIdentity.ArtifactId);
            }

            var relativePathSource = existingIdentity?.RelativePath
                ?? BuildRelativePath(compatibility, identity.TargetName, identity.PackageType, identity.Version);
            var relativePath = NormalizeRelativePath(relativePathSource)
                ?? throw new InvalidOperationException("The resolved artifact relative path is invalid.");
            finalPath = ResolveUnderRoot(storeRoot, relativePath);

            if (existingIdentity is null && (Directory.Exists(finalPath) || File.Exists(finalPath)))
            {
                if (File.Exists(finalPath))
                {
                    return new PortableModulePackageArtifactImportResult(
                        identity.FileName,
                        "Failed",
                        $"The target artifact path already exists as a file: {relativePath}",
                        null);
                }

                var existingContentHash = await ComputeDirectorySha256Async(finalPath, ct);
                if (!string.Equals(existingContentHash, contentHash, StringComparison.OrdinalIgnoreCase))
                {
                    return new PortableModulePackageArtifactImportResult(
                        identity.FileName,
                        "Failed",
                        $"The target artifact path already exists with different content. Artifact: {app.AppKey} {identity.Version} ({identity.PackageType}, {identity.TargetName}). Path: {relativePath}. Existing SHA-256: {existingContentHash}. Incoming SHA-256: {contentHash}. Bump the component version, rebuild the universal package, and re-import.",
                        null);
                }

                adoptedExistingContent = true;
            }

            if (!adoptedExistingContent)
            {
                if (existingIdentity is null)
                {
                    var duplicate = await _repo.FindArtifactBySha256Async(contentHash, ct);
                    // Same component + identical content is a legitimate empty-diff version bump
                    // (deterministic builds + lockstep bumps) and must import as a new version, or
                    // the module deploy-set splits across versions. Only identical content under a
                    // DIFFERENT component is skipped (a repackaging mistake). Mirrors the HostAgent
                    // import gate.
                    if (duplicate is not null
                        && (duplicate.AppId != app.AppId
                            || !string.Equals(duplicate.PackageType, identity.PackageType, StringComparison.OrdinalIgnoreCase)))
                    {
                        return new PortableModulePackageArtifactImportResult(
                            identity.FileName,
                            "Skipped",
                            $"Identical extracted content already exists as artifact {duplicate.ArtifactId}.",
                            duplicate.ArtifactId);
                    }
                }

                Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
                if (existingIdentity is not null && (Directory.Exists(finalPath) || File.Exists(finalPath)))
                {
                    MoveExistingArtifactToBackup(finalPath, backupPath);
                    movedExistingToBackup = true;
                }

                MoveFromTemporaryFolder(package.ArtifactContentPath, finalPath);
                movedArtifactToFinal = true;
            }

            int artifactId;
            try
            {
                // Not cancellable: the store already holds the new files, and the registered
                // hash has to follow them.
                artifactId = await _repo.SaveArtifactAsync(
                    new ArtifactEditData
                    {
                        ArtifactId = existingIdentity?.ArtifactId ?? 0,
                        AppId = app.AppId,
                        Version = identity.Version,
                        PackageType = identity.PackageType,
                        TargetName = identity.TargetName,
                        RelativePath = relativePath,
                        Sha256 = contentHash,
                        IsEnabled = true
                    },
                    CancellationToken.None);
            }
            catch (SqlException ex)
            {
                return new PortableModulePackageArtifactImportResult(
                    identity.FileName,
                    "Failed",
                    RollBackStore($"The artifact metadata could not be saved: {ex.Message}"),
                    null);
            }

            // The saved hash describes the new files, so a later failure must leave them in place.
            movedExistingToBackup = false;
            movedArtifactToFinal = false;

            var warning = adoptedExistingContent
                ? "Existing artifact files were adopted because the target path already contained identical content."
                : string.Empty;
            if (package.ConfigurationFiles.Count > 0)
            {
                try
                {
                    if (existingIdentity is null)
                    {
                        // New registration: replace + carry-forward atomically so
                        // a crash between them cannot drop the previous version's
                        // operator edits on a later re-import (R4-D4).
                        var (_, carryForward) = await _repo.ReplaceAndCarryForwardArtifactConfigurationFilesAsync(
                            artifactId,
                            package.ConfigurationFiles,
                            ct);
                        var carryForwardMessage = carryForward.BuildImportMessage();
                        if (!string.IsNullOrWhiteSpace(carryForwardMessage))
                        {
                            warning = AppendWarning(warning, carryForwardMessage);
                        }
                    }
                    else
                    {
                        // Existing-identity re-import: plain replace, no carry-forward,
                        // unless an interrupted import left the identity without rows.
                        var (_, resumedCarryForward) = await _repo.ReplaceArtifactConfigurationFilesResumingCarryForwardAsync(
                            artifactId,
                            package.ConfigurationFiles,
                            ct);
                        var resumedCarryForwardMessage = resumedCarryForward.BuildImportMessage();
                        if (!string.IsNullOrWhiteSpace(resumedCarryForwardMessage))
                        {
                            warning = AppendWarning(warning, resumedCarryForwardMessage);
                        }
                    }
                }
                catch (SqlException ex)
                {
                    warning = AppendWarning(
                        warning,
                        $"The artifact was imported, but configuration files from the package could not be saved: {ex.Message}");
                }
            }
            else if (existingIdentity is null && options.CopyConfigurationFilesFromPreviousVersion)
            {
                try
                {
                    await _repo.CopyConfigurationFilesFromContinuitySourceAsync(
                        artifactId,
                        ct);
                }
                catch (SqlException ex)
                {
                    warning = AppendWarning(
                        warning,
                        $"The artifact was imported, but previous configuration files could not be copied: {ex.Message}");
                }
            }

            if (options.UseArtifactsImmediately)
            {
                try
                {
                    var applied = await _repo.ApplyArtifactToMatchingApplicationsAsync(artifactId, ct);
                    if (!string.IsNullOrWhiteSpace(applied.ConfigurationCarryMessage))
                    {
                        warning = AppendWarning(warning, applied.ConfigurationCarryMessage);
                    }
                }
                catch (SqlException ex)
                {
                    warning = AppendWarning(
                        warning,
                        $"The artifact was imported, but it could not be selected as desired version automatically: {ex.Message}");
                }
            }

            return new PortableModulePackageArtifactImportResult(
                identity.FileName,
                existingIdentity is null ? "Imported" : "Replaced",
                string.IsNullOrWhiteSpace(warning) ? null : warning,
                artifactId);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException)
        {
            if (ex is ArtifactBackupRetainedException)
            {
                keepTempRoot = true;
                _logger.LogError(
                    ex,
                    "The previous artifact files could not be restored after a failed replacement. ArtifactPath={ArtifactPath}, BackupPath={BackupPath}",
                    finalPath,
                    backupPath);
            }

            return new PortableModulePackageArtifactImportResult(
                identity.FileName,
                "Failed",
                RollBackStore(ex.Message),
                null);
        }
        catch
        {
            RollBackStore(string.Empty);
            throw;
        }
        finally
        {
            if (!keepTempRoot)
            {
                TryDelete(tempRoot);
            }
        }

        // Puts the store back to what omp.Artifacts still describes. Returns the failure
        // message, extended when the previous files could not be put back.
        string RollBackStore(string failureMessage)
        {
            if (movedExistingToBackup)
            {
                movedExistingToBackup = false;
                movedArtifactToFinal = false;
                if (TryRestoreExistingArtifactBackup(backupPath, finalPath))
                {
                    return failureMessage;
                }

                keepTempRoot = true;
                _logger.LogError(
                    "The previous artifact files could not be restored after a failed replacement. ArtifactPath={ArtifactPath}, BackupPath={BackupPath}",
                    finalPath,
                    backupPath);
                return AppendWarning(failureMessage, BuildRetainedBackupMessage(backupPath));
            }

            if (movedArtifactToFinal)
            {
                movedArtifactToFinal = false;
                TryDelete(finalPath);
            }

            return failureMessage;
        }
    }

    /// <summary>
    /// Whether the package ships configuration files that the installed artifact of the same
    /// version has no row for. The artifact row is committed before its configuration rows, so
    /// an import that was interrupted in between leaves exactly this state.
    /// </summary>
    private async Task<bool> IsPackageConfigurationMissingAsync(
        QuickImportState quickImportState,
        ArtifactPackageFile identity,
        string packagePath,
        CancellationToken ct)
    {
        if (quickImportState.FindSameVersionArtifactId(identity) is not { } artifactId)
        {
            return false;
        }

        var packagePaths = ReadPackageConfigurationPaths(packagePath);
        if (packagePaths.Count == 0)
        {
            return false;
        }

        var registeredPaths = (await _repo.GetArtifactConfigurationFilesAsync(artifactId, ct))
            .Select(static file => NormalizeRelativePath(file.RelativePath))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return packagePaths.Any(path => !registeredPaths.Contains(path));
    }

    private static IReadOnlyList<string> ReadPackageConfigurationPaths(string packagePath)
    {
        try
        {
            using var archive = ZipFile.OpenRead(packagePath);
            var manifestEntry = archive.Entries.FirstOrDefault(static entry =>
                entry.FullName.Equals(ArtifactPackageExtractor.ManifestEntryName, StringComparison.OrdinalIgnoreCase));
            if (manifestEntry is null || manifestEntry.Length > MaxDefinitionBytes)
            {
                return [];
            }

            using var stream = manifestEntry.Open();
            if (GetJsonObjectProperty(JsonNode.Parse(stream), "configurationFiles") is not JsonArray files)
            {
                return [];
            }

            return files
                .Select(static file => NormalizeRelativePath(GetJsonStringProperty(file, "relativePath")))
                .OfType<string>()
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            // An unreadable package cannot complete the installed artifact.
            return [];
        }
    }

    private static async Task<ModuleDefinitionDocumentEditData> ReadDefinitionAsync(
        string path,
        string sourceName,
        CancellationToken ct,
        string? externalSqlRoot = null)
    {
        var fileInfo = new FileInfo(path);
        if (fileInfo.Length > MaxDefinitionBytes)
        {
            throw new InvalidOperationException($"The module definition exceeds the limit of {MaxDefinitionBytes} bytes.");
        }

        var jsonText = await File.ReadAllTextAsync(path, Encoding.UTF8, ct);
        var root = JsonNode.Parse(jsonText)
            ?? throw new InvalidOperationException("The module definition JSON file is empty.");
        if (!string.IsNullOrWhiteSpace(externalSqlRoot))
        {
            root = ModuleDefinitionPackageNormalizer.NormalizeExternalSqlFiles(
                root,
                path,
                externalSqlRoot);
        }

        var moduleKey = GetJsonStringProperty(root, "moduleKey");
        var definitionVersion = GetJsonStringProperty(root, "definitionVersion");
        if (string.IsNullOrWhiteSpace(moduleKey) || string.IsNullOrWhiteSpace(definitionVersion))
        {
            throw new InvalidOperationException("Module definition JSON must contain moduleKey and definitionVersion.");
        }

        var normalizedJson = root.ToJsonString(JsonOptions);
        var sha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedJson))).ToLowerInvariant();

        return new ModuleDefinitionDocumentEditData
        {
            ModuleKey = moduleKey,
            DefinitionVersion = definitionVersion,
            FormatVersion = GetJsonIntProperty(root, "formatVersion", 1),
            DefinitionJson = normalizedJson,
            DefinitionSha256 = sha256,
            SourceName = Truncate(sourceName, 400),
            CompatibleArtifacts = ReadCompatibleArtifacts(root)
        };
    }

    private static IReadOnlyList<ModuleDefinitionCompatibilityEditData> ReadCompatibleArtifacts(JsonNode root)
    {
        if (GetJsonObjectProperty(root, "compatibleArtifacts") is not JsonArray items)
        {
            return [];
        }

        var entries = new List<ModuleDefinitionCompatibilityEditData>();
        foreach (var item in items.OfType<JsonObject>())
        {
            var appKey = GetJsonStringProperty(item, "appKey");
            var packageType = GetJsonStringProperty(item, "packageType");
            if (string.IsNullOrWhiteSpace(appKey) || string.IsNullOrWhiteSpace(packageType))
            {
                throw new InvalidOperationException("Each compatibleArtifacts item must contain appKey and packageType.");
            }

            entries.Add(new ModuleDefinitionCompatibilityEditData
            {
                AppKey = appKey,
                PackageType = packageType,
                TargetName = NullIfWhiteSpace(GetJsonStringProperty(item, "targetName")),
                RelativePathTemplate = NullIfWhiteSpace(GetJsonStringProperty(item, "relativePathTemplate")),
                MinArtifactVersion = NullIfWhiteSpace(GetJsonStringProperty(item, "minVersion")),
                MaxArtifactVersion = NullIfWhiteSpace(GetJsonStringProperty(item, "maxVersion"))
            });
        }

        return entries;
    }

    private static IReadOnlyList<ArtifactImportPlan> CreateArtifactImportPlans(
        ModuleDefinitionDocumentEditData definition,
        IReadOnlyList<string> artifactPaths)
    {
        var plans = new List<ArtifactImportPlan>();
        foreach (var artifactPath in artifactPaths)
        {
            var identity = TryReadArtifactPackageFile(artifactPath);
            if (identity is null)
            {
                plans.Add(new ArtifactImportPlan(
                    artifactPath,
                    null,
                    "The artifact package filename does not follow the standard module__app__packageType__target__version.zip format."));
                continue;
            }

            if (!identity.ModuleKey.Equals(definition.ModuleKey, StringComparison.OrdinalIgnoreCase))
            {
                plans.Add(new ArtifactImportPlan(
                    artifactPath,
                    identity,
                    $"The artifact belongs to module '{identity.ModuleKey}', not '{definition.ModuleKey}'."));
                continue;
            }

            if (!IsCompatibleWithDefinition(identity, definition.CompatibleArtifacts))
            {
                plans.Add(new ArtifactImportPlan(
                    artifactPath,
                    identity,
                    $"Artifact version {identity.Version} is not compatible with module definition '{definition.ModuleKey}' version {definition.DefinitionVersion}."));
                continue;
            }

            plans.Add(new ArtifactImportPlan(artifactPath, identity, null));
        }

        return plans;
    }

    private static HashSet<string> SelectLatestActivationKeys(IReadOnlyList<ArtifactImportPlan> plans)
    {
        return plans
            .Where(static plan => plan.Identity is not null && string.IsNullOrWhiteSpace(plan.SkipMessage))
            .GroupBy(static plan => BuildArtifactSlotKey(plan.Identity!), StringComparer.OrdinalIgnoreCase)
            .Select(static group => group
                .OrderByDescending(static plan => plan.Identity!.Version, ArtifactVersionComparer.Instance)
                .First())
            .Select(static plan => BuildArtifactActivationKey(plan.Identity!))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<ArtifactPackageFile> SelectLatestArtifactFilesBySlot(IEnumerable<ArtifactPackageFile> artifacts)
    {
        return artifacts
            .GroupBy(static artifact => BuildArtifactSlotKey(artifact), StringComparer.OrdinalIgnoreCase)
            .Select(static group => group
                .OrderByDescending(static artifact => artifact.Version, ArtifactVersionComparer.Instance)
                .ThenBy(static artifact => artifact.FileName, StringComparer.OrdinalIgnoreCase)
                .First())
            .OrderBy(static artifact => artifact.AppKey, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static artifact => artifact.PackageType, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static artifact => artifact.TargetName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static IReadOnlyList<string> SelectLatestArtifactPathsBySlot(
        IEnumerable<(string Path, ArtifactPackageFile Artifact)> artifacts)
    {
        return artifacts
            .GroupBy(static artifact => BuildArtifactSlotKey(artifact.Artifact), StringComparer.OrdinalIgnoreCase)
            .Select(static group => group
                .OrderByDescending(static artifact => artifact.Artifact.Version, ArtifactVersionComparer.Instance)
                .ThenBy(static artifact => artifact.Path, StringComparer.OrdinalIgnoreCase)
                .First())
            .OrderBy(static artifact => artifact.Artifact.AppKey, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static artifact => artifact.Artifact.PackageType, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static artifact => artifact.Artifact.TargetName, StringComparer.OrdinalIgnoreCase)
            .Select(static artifact => artifact.Path)
            .ToList();
    }

    private static string FindSingleModuleDefinitionFile(string root)
    {
        var candidates = Directory.EnumerateFiles(root, "*.json", SearchOption.AllDirectories)
            .Where(path => TryReadDefinitionSummary(path) is not null)
            .ToList();

        return candidates.Count switch
        {
            1 => candidates[0],
            0 => throw new InvalidOperationException("The package zip contains no module definition JSON file."),
            _ => throw new InvalidOperationException("The package zip contains multiple module definition JSON files.")
        };
    }

    private static ModuleDefinitionSummary? TryReadDefinitionSummary(string path)
    {
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8));
            if (root is null)
            {
                return null;
            }

            var moduleKey = GetJsonStringProperty(root, "moduleKey");
            var definitionVersion = GetJsonStringProperty(root, "definitionVersion");
            return string.IsNullOrWhiteSpace(moduleKey) || string.IsNullOrWhiteSpace(definitionVersion)
                ? null
                : new ModuleDefinitionSummary(moduleKey, definitionVersion, ReadCompatibleArtifacts(root));
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static ArtifactPackageFile? TryReadArtifactPackageFile(string path)
    {
        var fileName = Path.GetFileName(path);
        if (!fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var name = Path.GetFileNameWithoutExtension(fileName);
        var parts = name.Split("__", StringSplitOptions.None);
        if (parts.Length != 5
            || parts.Any(part => part.Length == 0 || !MetadataTokenPattern.IsMatch(part)))
        {
            return null;
        }

        return new ArtifactPackageFile(fileName, parts[0], parts[1], parts[2], parts[3], parts[4]);
    }

    private static async Task<string> ComputeDirectorySha256Async(string path, CancellationToken ct)
    {
        OmpReparsePointGuard.EnsureNotReparsePoint(path, "Artifact path");
        using var sha = SHA256.Create();
        var files = Directory.EnumerateFiles(path, "*", OmpReparsePointGuard.RecursiveNoFollow)
            .OrderBy(file => Path.GetRelativePath(path, file), StringComparer.Ordinal)
            .ToList();

        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(path, file).Replace('\\', '/');
            var relativeBytes = Encoding.UTF8.GetBytes(relative);
            sha.TransformBlock(relativeBytes, 0, relativeBytes.Length, null, 0);
            sha.TransformBlock([0], 0, 1, null, 0);

            await using var stream = File.OpenRead(file);
            var buffer = new byte[BufferSize];
            int read;
            while ((read = await stream.ReadAsync(buffer, ct)) > 0)
            {
                sha.TransformBlock(buffer, 0, read, null, 0);
            }
        }

        sha.TransformFinalBlock([], 0, 0);
        return Convert.ToHexString(sha.Hash!).ToLowerInvariant();
    }

    private static async Task CopyUploadToFileAsync(
        IFormFile file,
        string path,
        long maxBytes,
        CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var totalBytes = 0L;
        var effectiveMaxBytes = maxBytes > 0 ? maxBytes : ArtifactUploadOptions.DefaultMaxUploadBytes;
        var buffer = new byte[BufferSize];

        await using var source = file.OpenReadStream();
        await using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);

        int read;
        while ((read = await source.ReadAsync(buffer, ct)) > 0)
        {
            totalBytes += read;
            if (totalBytes > effectiveMaxBytes)
            {
                throw new InvalidOperationException($"The uploaded file exceeds the configured limit of {effectiveMaxBytes} bytes.");
            }

            await target.WriteAsync(buffer.AsMemory(0, read), ct);
        }
    }

    private static void ValidateArtifactEntryIsNotRuntimeConfiguration(string normalizedEntryName)
    {
        var fileName = normalizedEntryName.Split('/').LastOrDefault() ?? string.Empty;
        if (RuntimeConfigurationFiles.IsRuntimeConfigurationFileName(fileName))
        {
            throw new InvalidOperationException(
                $"The artifact zip contains runtime configuration file '{normalizedEntryName}'. Put runtime configuration in the artifact package configuration-files section instead.");
        }
    }

    private static string BuildRelativePath(
        ArtifactCompatibilitySlot compatibility,
        string targetName,
        string packageType,
        string version)
    {
        if (string.IsNullOrWhiteSpace(compatibility.RelativePathTemplate))
        {
            return BuildDefaultRelativePath(targetName, packageType, version);
        }

        return compatibility.RelativePathTemplate.Trim()
            .Replace("{moduleKey}", SanitizePathSegment(compatibility.ModuleKey), StringComparison.OrdinalIgnoreCase)
            .Replace("{appKey}", SanitizePathSegment(compatibility.AppKey), StringComparison.OrdinalIgnoreCase)
            .Replace("{targetName}", SanitizePathSegment(targetName), StringComparison.OrdinalIgnoreCase)
            .Replace("{packageType}", GetPackagePathSegment(packageType), StringComparison.OrdinalIgnoreCase)
            .Replace("{version}", SanitizePathSegment(version), StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildDefaultRelativePath(string targetName, string packageType, string version)
    {
        var sanitizedTarget = SanitizePathSegment(targetName);
        var packageSegment = GetPackagePathSegment(packageType);
        var rootSegment = sanitizedTarget;
        var typedTargetSuffix = "-" + packageSegment;

        if (packageSegment is "web" or "service"
            && sanitizedTarget.EndsWith(typedTargetSuffix, StringComparison.OrdinalIgnoreCase))
        {
            rootSegment = sanitizedTarget[..^typedTargetSuffix.Length];
        }
        else if (packageSegment == "service"
            && sanitizedTarget.EndsWith("-backend", StringComparison.OrdinalIgnoreCase))
        {
            rootSegment = sanitizedTarget[..^"-backend".Length];
            packageSegment = "backend";
        }

        return $"{rootSegment}/{packageSegment}/{SanitizePathSegment(version)}";
    }

    private static string GetPackagePathSegment(string packageType)
        => packageType.Trim().ToLowerInvariant() switch
        {
            "web-app" => "web",
            "service-app" => "service",
            "host-agent" => "hostagent",
            "worker-host" => "host",
            "worker" => "worker",
            "worker-plugin" => "worker",
            "channel-type" => "channel-type",
            var value => SanitizePathSegment(value)
        };

    // R8-P2-16..23: the parts come from database rows and were interpolated straight
    // into a file name. The shared builder sanitizes every one of them.
    private static string CreateArtifactPackageFileName(
        string moduleKey,
        string appKey,
        string packageType,
        string targetName,
        string version)
        => OmpArtifactNaming.CreateArtifactPackageFileName(moduleKey, appKey, packageType, targetName, version);

    private static JsonObject CreateUniversalPackageItem(string kind, string path, string? version = null)
    {
        var item = new JsonObject
        {
            ["kind"] = kind,
            ["path"] = path
        };
        if (!string.IsNullOrWhiteSpace(version))
        {
            item["version"] = version.Trim();
        }

        return item;
    }

    private async Task<string?> AddArtifactPackageEntryAsync(
        ZipArchive archive,
        HashSet<string> usedEntryNames,
        int artifactId,
        string moduleKey,
        string appKey,
        string packageType,
        string? targetName,
        string version,
        string? relativePath,
        string tempRoot,
        bool skipMissingPayload,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(relativePath)
            || string.IsNullOrWhiteSpace(targetName))
        {
            if (skipMissingPayload)
            {
                return null;
            }

            throw new InvalidOperationException($"Artifact {artifactId} cannot be exported because its payload path or target name is missing.");
        }

        var normalizedRelativePath = NormalizeRelativePath(relativePath);
        if (normalizedRelativePath is null)
        {
            if (skipMissingPayload)
            {
                return null;
            }

            throw new InvalidOperationException($"Artifact {artifactId} has an invalid relative payload path.");
        }

        var storeRoot = RequireConfiguredRoot(_options.ArtifactStoreRoot, "ArtifactStoreRoot");
        var payloadPath = ResolveUnderRoot(storeRoot, normalizedRelativePath);
        if (!Directory.Exists(payloadPath))
        {
            if (skipMissingPayload)
            {
                return null;
            }

            throw new InvalidOperationException($"Artifact payload path does not exist: '{payloadPath}'.");
        }

        var artifactPackagePath = Path.Join(
            tempRoot,
            $"{Guid.NewGuid():N}.artifact.zip");
        var configurationFiles = await _repo.GetArtifactConfigurationFileContentsAsync(artifactId, ct);
        new ArtifactPackageWriter().CreateFromPayloadDirectory(
            payloadPath,
            artifactPackagePath,
            configurationFiles
                .Select(file => new ArtifactPackageConfigurationFile(file.RelativePath, file.FileContent))
                .ToArray());

        var artifactFileName = CreateArtifactPackageFileName(
            moduleKey,
            appKey,
            packageType,
            targetName,
            version);
        var artifactEntryName = $"{ArtifactsFolder}/{artifactFileName}";
        AddFileEntry(archive, usedEntryNames, artifactPackagePath, artifactEntryName);
        File.Delete(artifactPackagePath);
        return artifactEntryName;
    }

    private static async Task AddTextEntryAsync(
        ZipArchive archive,
        HashSet<string> usedEntryNames,
        string entryName,
        string content,
        CancellationToken ct)
        => await AddBytesEntryAsync(
            archive,
            usedEntryNames,
            entryName,
            Utf8NoBom.GetBytes(content),
            ct);

    private static async Task AddBytesEntryAsync(
        ZipArchive archive,
        HashSet<string> usedEntryNames,
        string entryName,
        byte[] content,
        CancellationToken ct)
    {
        var normalizedEntryName = NormalizeUniversalPackageSelectionPath(entryName);
        if (!usedEntryNames.Add(normalizedEntryName))
        {
            return;
        }

        var entry = archive.CreateEntry(normalizedEntryName, CompressionLevel.Optimal);
        await using var stream = entry.Open();
        await stream.WriteAsync(content.AsMemory(), ct);
    }

    private static void AddFileEntry(
        ZipArchive archive,
        HashSet<string> usedEntryNames,
        string sourcePath,
        string entryName)
    {
        var normalizedEntryName = NormalizeUniversalPackageSelectionPath(entryName);
        if (!usedEntryNames.Add(normalizedEntryName))
        {
            return;
        }

        archive.CreateEntryFromFile(
            sourcePath,
            normalizedEntryName,
            CompressionLevel.Optimal);
    }

    private static string BuildHostSpecificEntryName(
        string objectFolder,
        string hostKey,
        string fileName)
        => $"{objectFolder}/{SanitizePathSegment(hostKey)}/{Path.GetFileName(fileName)}";

    internal static async Task<JsonObject> AddConfigOverlayEntryAsync(
        ZipArchive archive,
        HashSet<string> usedEntryNames,
        (string OverlayKey, string HostKey, string HostScope, string OverlayVersion, string Json) row,
        CancellationToken ct)
    {
        // The stored '*' sentinel is JSON metadata, never a filesystem name.
        // Keep AllHosts entries at a different depth so a real host named
        // 'all-hosts' cannot collide with an installation-wide overlay.
        var entryName = ConfigOverlayHostScopeNames.Parse(row.HostScope) == ConfigOverlayHostScope.AllHosts
            ? $"{ConfigOverlaysFolder}/all-hosts/documents/all-hosts__{SanitizePathSegment(row.OverlayKey)}__overlay__{SanitizePathSegment(row.OverlayVersion)}.json"
            : BuildHostSpecificEntryName(
                ConfigOverlaysFolder,
                row.HostKey,
                $"{SanitizePathSegment(row.HostKey)}__{SanitizePathSegment(row.OverlayKey)}__overlay__{SanitizePathSegment(row.OverlayVersion)}.json");
        await AddTextEntryAsync(archive, usedEntryNames, entryName, row.Json, ct);
        return CreateUniversalPackageItem("config-overlay", entryName, row.OverlayVersion);
    }

    internal static async Task WriteUniversalPackageManifestAsync(
        ZipArchive archive,
        string packageKey,
        string packageVersion,
        string displayName,
        JsonArray items,
        CancellationToken ct,
        string? description = null,
        string? targetHostProfile = null)
    {
        var manifest = new JsonObject
        {
            ["formatVersion"] = 1,
            ["objectType"] = "universal-module-package",
            ["packageKey"] = packageKey,
            ["packageVersion"] = packageVersion,
            ["displayName"] = displayName,
            ["description"] = NullIfWhiteSpace(description),
            ["targetHostProfile"] = NullIfWhiteSpace(targetHostProfile),
            ["items"] = items
        };

        var entry = archive.CreateEntry(
            UniversalModulePackageReader.ManifestEntryName,
            CompressionLevel.Optimal);
        await using var stream = entry.Open();
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        await writer.WriteAsync(manifest.ToJsonString(JsonOptions).AsMemory(), ct);
    }

    private static string? NormalizeRelativePath(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return null;
        }

        var normalized = relativePath.Trim().Replace('\\', '/').Trim('/');
        if (normalized.Length == 0
            || normalized.Contains(':', StringComparison.Ordinal)
            || normalized.IndexOf('\0') >= 0)
        {
            return null;
        }

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var invalidFileNameChars = Path.GetInvalidFileNameChars();
        if (segments.Length == 0
            || segments.Any(segment => segment is "." or "..")
            || segments.Any(segment => segment.IndexOfAny(invalidFileNameChars) >= 0))
        {
            return null;
        }

        return string.Join('/', segments);
    }

    private static string NormalizeUniversalPackageSelectionPath(string value)
    {
        var normalized = value.Trim().Replace('\\', '/').Trim('/');
        if (normalized.Length == 0
            || normalized.Contains(':', StringComparison.Ordinal)
            || normalized.IndexOf('\0') >= 0)
        {
            throw new InvalidOperationException("Universal package item paths must be relative paths.");
        }

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var invalidFileNameChars = Path.GetInvalidFileNameChars();
        if (segments.Length == 0
            || segments.Any(static segment => segment is "." or "..")
            || segments.Any(segment => segment.IndexOfAny(invalidFileNameChars) >= 0))
        {
            throw new InvalidOperationException("Universal package item paths must stay inside the package.");
        }

        return string.Join('/', segments);
    }

    private static string GetUniversalPackageStagingRoot()
    {
        var root = Path.Join(Path.GetTempPath(), "OpenModulePlatform", "portal-universal-package-staging");
        Directory.CreateDirectory(root);
        return root;
    }

    private static string ResolveStagedUniversalPackagePath(string token)
    {
        var cleanToken = Path.GetFileName(token);
        if (string.IsNullOrWhiteSpace(cleanToken)
            || !cleanToken.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The staged universal package token is invalid.");
        }

        var root = GetUniversalPackageStagingRoot();
        var path = Path.GetFullPath(Path.Join(root, cleanToken));
        var normalizedRoot = Path.EndsInDirectorySeparator(root)
            ? Path.GetFullPath(root)
            : Path.GetFullPath(root) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(normalizedRoot, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The staged universal package token is invalid.");
        }

        return path;
    }

    private static void CleanupOldStagedUniversalPackages()
    {
        var root = GetUniversalPackageStagingRoot();
        try
        {
            foreach (var path in Directory.EnumerateFiles(root, "*.zip", SearchOption.TopDirectoryOnly))
            {
                var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(path);
                if (age > TimeSpan.FromHours(6))
                {
                    TryDelete(path);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // Staging cleanup is best-effort; explicit import still validates the selected token.
        }
    }

    private static string ResolveUnderRoot(string rootPath, string relativePath)
    {
        var fullRoot = Path.GetFullPath(rootPath);
        var fullPath = Path.GetFullPath(Path.Join(fullRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var normalizedRoot = Path.EndsInDirectorySeparator(fullRoot)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;

        if (!fullPath.StartsWith(normalizedRoot, comparison))
        {
            throw new InvalidOperationException("The path escapes the configured root.");
        }

        return fullPath;
    }

    private static string ResolveChildFile(string root, string fileName, string extension)
    {
        var cleanName = Path.GetFileName(fileName);
        if (!cleanName.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Expected a {extension} file.");
        }

        var path = ResolveUnderRoot(root, cleanName);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("The requested package file was not found.", path);
        }

        return path;
    }

    private static string RequireConfiguredRoot(string path, string optionName)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidOperationException($"ArtifactUpload:{optionName} is not configured.");
        }

        var fullPath = Path.GetFullPath(path.Trim());

        // R8-P2-13. The Portal writes uploaded artifacts into the same store root the HostAgent
        // hardened itself against, and had no reparse guard on any of it -- so a junction planted
        // on the store root or a directory inside it redirected the whole upload, as the Portal
        // app pool. Every caller resolves its root through here, so one check covers them all.
        OmpReparsePointGuard.EnsureNotReparsePoint(fullPath, $"ArtifactUpload:{optionName}");
        Directory.CreateDirectory(fullPath);
        return fullPath;
    }

    private static string ResolveOptionalRoot(string path)
        => string.IsNullOrWhiteSpace(path) ? string.Empty : Path.GetFullPath(path.Trim());

    private static string CreateTempRoot(string name)
    {
        var path = Path.Join(Path.GetTempPath(), "OpenModulePlatform", name, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    // R10-T1: delegates to the shared implementation. R8-P2-16..23 moved this to
    // OmpArtifactNaming and converted two of the four copies; these two were missed, and
    // the shared version also strips separators and '..' segments that this one let
    // through -- GetInvalidFileNameChars covers separators on Windows but not everywhere,
    // and never covered '..'.
    private static string SanitizePathSegment(string value)
        => OmpArtifactNaming.SanitizePathSegment(value);

    /// <summary>
    /// Moves a registered artifact out of the store. When the move fails, the artifact is
    /// complete in the store again; if that is not possible, the complete copy stays at
    /// <paramref name="backupPath"/> and <see cref="ArtifactBackupRetainedException"/> is thrown.
    /// </summary>
    private static void MoveExistingArtifactToBackup(string finalPath, string backupPath)
    {
        TryDelete(backupPath);
        if (TryMoveWithinVolume(finalPath, backupPath))
        {
            return;
        }

        CopyFileOrDirectory(finalPath, backupPath);
        try
        {
            if (File.Exists(finalPath))
            {
                File.Delete(finalPath);
            }
            else
            {
                Directory.Delete(finalPath, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A recursive delete removes everything it can before it reports a locked file, so
            // the backup is the only complete copy until the removed files are back.
            try
            {
                CopyMissingFiles(backupPath, finalPath);
            }
            catch (Exception copyBackError) when (copyBackError is IOException or UnauthorizedAccessException)
            {
                throw new ArtifactBackupRetainedException(
                    $"{ex.Message} {BuildRetainedBackupMessage(backupPath)}",
                    ex);
            }

            TryDelete(backupPath);
            throw;
        }
    }

    private static bool TryRestoreExistingArtifactBackup(string backupPath, string finalPath)
    {
        try
        {
            TryDelete(finalPath);
            if (Directory.Exists(finalPath) || File.Exists(finalPath))
            {
                // A copy into what is left would mix the new and the previous files.
                return false;
            }

            MoveFromTemporaryFolder(backupPath, finalPath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string BuildRetainedBackupMessage(string backupPath)
        => $"The previous artifact files could not be restored to the artifact store. A complete copy is kept in '{backupPath}'.";

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
            else if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best effort cleanup after failed imports/exports.
        }
        catch (UnauthorizedAccessException)
        {
            // Best effort cleanup after failed imports/exports.
        }
    }

    /// <summary>
    /// Moves content out of the temporary import folder. Across volumes the move is complete
    /// when the copy is: a source that cannot be deleted goes with the temporary folder.
    /// </summary>
    private static void MoveFromTemporaryFolder(string source, string destination)
    {
        if (TryMoveWithinVolume(source, destination))
        {
            return;
        }

        CopyFileOrDirectory(source, destination);
        TryDelete(source);
    }

    /// <summary>
    /// Moves a path without copying. Returns false when source and destination are on
    /// different volumes.
    /// </summary>
    private static bool TryMoveWithinVolume(string source, string destination)
    {
        var isFile = File.Exists(source);
        if (!isFile && !Directory.Exists(source))
        {
            throw new DirectoryNotFoundException($"Source path was not found: {source}");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        if (!HaveSameRoot(source, destination))
        {
            return false;
        }

        if (isFile)
        {
            File.Move(source, destination);
        }
        else
        {
            Directory.Move(source, destination);
        }

        return true;
    }

    private static void CopyFileOrDirectory(string source, string destination)
    {
        try
        {
            if (File.Exists(source))
            {
                File.Copy(source, destination, overwrite: false);
            }
            else
            {
                CopyDirectory(source, destination);
            }
        }
        catch
        {
            TryDelete(destination);
            throw;
        }
    }

    /// <summary>
    /// Copies back the files that a partly completed delete removed from
    /// <paramref name="target"/>.
    /// </summary>
    private static void CopyMissingFiles(string completeCopy, string target)
    {
        if (File.Exists(completeCopy))
        {
            if (!File.Exists(target))
            {
                File.Copy(completeCopy, target, overwrite: false);
            }

            return;
        }

        Directory.CreateDirectory(target);
        foreach (var directory in Directory.EnumerateDirectories(completeCopy, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Join(target, Path.GetRelativePath(completeCopy, directory)));
        }

        foreach (var file in Directory.EnumerateFiles(completeCopy, "*", SearchOption.AllDirectories))
        {
            var targetFile = Path.Join(target, Path.GetRelativePath(completeCopy, file));
            if (!File.Exists(targetFile))
            {
                File.Copy(file, targetFile, overwrite: false);
            }
        }
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var relativeDirectory in Directory
            .EnumerateDirectories(source, "*", SearchOption.AllDirectories)
            .Select(directory => Path.GetRelativePath(source, directory)))
        {
            Directory.CreateDirectory(Path.Join(destination, relativeDirectory));
        }

        foreach (var relativeFile in Directory
            .EnumerateFiles(source, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(source, file)))
        {
            var targetFile = Path.Join(destination, relativeFile);
            Directory.CreateDirectory(Path.GetDirectoryName(targetFile)!);
            File.Copy(Path.Join(source, relativeFile), targetFile, overwrite: false);
        }
    }

    private static bool HaveSameRoot(string first, string second)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        return string.Equals(
            Path.GetPathRoot(Path.GetFullPath(first)),
            Path.GetPathRoot(Path.GetFullPath(second)),
            comparison);
    }

    private static JsonNode? GetJsonObjectProperty(JsonNode? node, string propertyName)
    {
        if (node is not JsonObject obj)
        {
            return null;
        }

        return obj.FirstOrDefault(property => property.Key.Equals(propertyName, StringComparison.OrdinalIgnoreCase)).Value;
    }

    private static string GetJsonStringProperty(JsonNode? node, string propertyName)
    {
        var value = GetJsonObjectProperty(node, propertyName);
        return value is JsonValue jsonValue && jsonValue.TryGetValue<string>(out var text)
            ? text.Trim()
            : string.Empty;
    }

    private static int GetJsonIntProperty(JsonNode? node, string propertyName, int defaultValue)
    {
        var value = GetJsonObjectProperty(node, propertyName);
        if (value is not JsonValue jsonValue)
        {
            return defaultValue;
        }

        if (jsonValue.TryGetValue<int>(out var number))
        {
            return number;
        }

        return jsonValue.TryGetValue<string>(out var text)
            && int.TryParse(text, out var parsed)
            ? parsed
            : defaultValue;
    }

    private static string? NullIfWhiteSpace(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool IsCompatibleWithDefinition(
        ArtifactPackageFile artifact,
        IReadOnlyList<ModuleDefinitionCompatibilityEditData> compatibility)
        => compatibility.Any(slot =>
            slot.AppKey.Equals(artifact.AppKey, StringComparison.OrdinalIgnoreCase)
            && slot.PackageType.Equals(artifact.PackageType, StringComparison.OrdinalIgnoreCase)
            && string.Equals(slot.TargetName ?? string.Empty, artifact.TargetName, StringComparison.OrdinalIgnoreCase)
            && IsVersionInRange(artifact.Version, slot.MinArtifactVersion, slot.MaxArtifactVersion));

    private static void ValidateModuleDefinitionRequirement(
        ArtifactPackageExtractionResult package,
        ArtifactCompatibilitySlot compatibility)
    {
        if (string.IsNullOrWhiteSpace(package.MinModuleDefinitionVersion))
        {
            return;
        }

        if (ArtifactVersionComparer.Compare(compatibility.DefinitionVersion, package.MinModuleDefinitionVersion) < 0)
        {
            throw new InvalidOperationException(
                $"Artifact package requires module definition '{compatibility.ModuleKey}' version {package.MinModuleDefinitionVersion} or later. " +
                $"The currently applied definition is {compatibility.DefinitionVersion}.");
        }
    }

    private static bool IsExpectedUniversalImportFailure(Exception exception)
        => exception is InvalidOperationException
            or InvalidDataException
            or JsonException
            or IOException
            or SqlException
            or UnauthorizedAccessException
            or System.Security.SecurityException;

    private static string BuildArtifactSlotKey(ArtifactPackageFile artifact)
        => string.Join('\u001f', artifact.ModuleKey, artifact.AppKey, artifact.PackageType, artifact.TargetName);

    private static string BuildArtifactActivationKey(ArtifactPackageFile artifact)
        => string.Join('\u001f', BuildArtifactSlotKey(artifact), artifact.Version);

    private static bool IsVersionInRange(string version, string? minVersion, string? maxVersion)
    {
        if (!string.IsNullOrWhiteSpace(minVersion)
            && ArtifactVersionComparer.Compare(version, minVersion) < 0)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(maxVersion)
            && ArtifactVersionComparer.Compare(version, maxVersion) > 0)
        {
            return false;
        }

        return true;
    }

    private static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength];

    private static string AppendWarning(string current, string next)
        => string.IsNullOrWhiteSpace(current) ? next : current + " " + next;

    private sealed class ArtifactBackupRetainedException(string message, Exception innerException)
        : IOException(message, innerException);

    private sealed record AvailableModuleDefinitionFile(
        string Path,
        ModuleDefinitionSummary? Summary);

    private sealed record ModuleDefinitionSummary(
        string ModuleKey,
        string DefinitionVersion,
        IReadOnlyList<ModuleDefinitionCompatibilityEditData> CompatibleArtifacts);

    private sealed record ArtifactImportPlan(
        string Path,
        ArtifactPackageFile? Identity,
        string? SkipMessage);

    private sealed class QuickImportState
    {
        private readonly Dictionary<string, string> _moduleDefinitionVersions;
        private readonly Dictionary<string, string> _artifactVersions;
        private readonly Dictionary<string, int> _artifactIds;
        private readonly Dictionary<string, string> _hostConfigurationVersions;
        private readonly Dictionary<string, string> _configOverlayVersions;

        private QuickImportState(
            Dictionary<string, string> moduleDefinitionVersions,
            Dictionary<string, string> artifactVersions,
            Dictionary<string, int> artifactIds,
            Dictionary<string, string> hostConfigurationVersions,
            Dictionary<string, string> configOverlayVersions)
        {
            _moduleDefinitionVersions = moduleDefinitionVersions;
            _artifactVersions = artifactVersions;
            _artifactIds = artifactIds;
            _hostConfigurationVersions = hostConfigurationVersions;
            _configOverlayVersions = configOverlayVersions;
        }

        public static async Task<QuickImportState> CreateAsync(OmpAdminRepository repo, CancellationToken ct)
        {
            var moduleDefinitionVersions = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var row in await repo.GetModuleDefinitionDocumentsAsync(ct))
            {
                AddLatest(moduleDefinitionVersions, BuildKey(row.ModuleKey), row.DefinitionVersion);
            }

            var artifactVersions = new Dictionary<string, string>(StringComparer.Ordinal);
            var artifactIds = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var row in await repo.GetArtifactsAsync(ct))
            {
                AddLatest(
                    artifactVersions,
                    BuildKey(row.ModuleKey, row.AppKey, row.PackageType, row.TargetName),
                    row.Version);
                artifactIds[BuildKey(row.ModuleKey, row.AppKey, row.PackageType, row.TargetName, row.Version)] = row.ArtifactId;
            }

            var hostConfigurationVersions = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var row in await repo.GetHostConfigurationDocumentsAsync(ct))
            {
                AddLatest(hostConfigurationVersions, BuildKey(row.HostKey), row.ConfigurationVersion);
            }

            var configOverlayVersions = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var row in await repo.GetConfigOverlayDocumentsAsync(ct))
            {
                AddLatest(configOverlayVersions, BuildKey(row.HostKey, row.OverlayKey), row.OverlayVersion);
            }

            return new QuickImportState(
                moduleDefinitionVersions,
                artifactVersions,
                artifactIds,
                hostConfigurationVersions,
                configOverlayVersions);
        }

        public bool TryGetModuleDefinitionSkipMessage(ModuleDefinitionDocumentEditData definition, out string message)
            => TryGetSkipMessage(
                _moduleDefinitionVersions,
                BuildKey(definition.ModuleKey),
                definition.DefinitionVersion,
                $"module definition {definition.ModuleKey}",
                out message);

        /// <summary>
        /// Whether the installed module definition version is strictly newer
        /// than the package version. Only then may a quick import skip the
        /// definition: an equal version falls through to the full import so
        /// scripts without a successful execution for their current content
        /// still run.
        /// </summary>
        public bool IsInstalledModuleDefinitionVersionStrictlyNewer(ModuleDefinitionDocumentEditData definition)
            => _moduleDefinitionVersions.TryGetValue(BuildKey(definition.ModuleKey), out var installedVersion)
                && ArtifactVersionComparer.Compare(installedVersion, definition.DefinitionVersion) > 0;

        public bool TryGetArtifactSkipMessage(ArtifactPackageFile artifact, out string message)
            => TryGetSkipMessage(
                _artifactVersions,
                BuildKey(artifact.ModuleKey, artifact.AppKey, artifact.PackageType, artifact.TargetName),
                artifact.Version,
                $"artifact {artifact.ModuleKey}/{artifact.AppKey}/{artifact.PackageType}/{artifact.TargetName}",
                out message);

        /// <summary>
        /// The installed artifact with exactly the package version, when that is also the
        /// newest installed version of the app slot. Null when a newer version is installed.
        /// </summary>
        public int? FindSameVersionArtifactId(ArtifactPackageFile artifact)
            => _artifactVersions.TryGetValue(
                    BuildKey(artifact.ModuleKey, artifact.AppKey, artifact.PackageType, artifact.TargetName),
                    out var installedVersion)
                && ArtifactVersionComparer.Compare(installedVersion, artifact.Version) == 0
                && _artifactIds.TryGetValue(
                    BuildKey(artifact.ModuleKey, artifact.AppKey, artifact.PackageType, artifact.TargetName, artifact.Version),
                    out var artifactId)
                    ? artifactId
                    : null;

        public bool TryGetHostConfigurationSkipMessage(PortableHostConfigurationDocument hostConfiguration, out string message)
            => TryGetSkipMessage(
                _hostConfigurationVersions,
                BuildKey(hostConfiguration.HostKey),
                hostConfiguration.ConfigurationVersion,
                $"host configuration {hostConfiguration.HostKey}",
                out message);

        public bool TryGetConfigOverlaySkipMessage(PortableConfigOverlayDocument overlay, out string message)
            => TryGetSkipMessage(
                _configOverlayVersions,
                BuildKey(overlay.HostKey, overlay.OverlayKey),
                overlay.OverlayVersion,
                $"config overlay {overlay.HostKey}/{overlay.OverlayKey}",
                out message);

        private static bool TryGetSkipMessage(
            IReadOnlyDictionary<string, string> installedVersions,
            string key,
            string packageVersion,
            string label,
            out string message)
        {
            if (installedVersions.TryGetValue(key, out var installedVersion)
            && ArtifactVersionComparer.Compare(installedVersion, packageVersion) >= 0)
            {
                message = $"Quick import skipped {label} because package version {packageVersion} is not newer than installed version {installedVersion}.";
                return true;
            }

            message = string.Empty;
            return false;
        }

        private static void AddLatest(Dictionary<string, string> versions, string key, string version)
        {
            if (string.IsNullOrWhiteSpace(version))
            {
                return;
            }

        if (!versions.TryGetValue(key, out var currentVersion)
            || ArtifactVersionComparer.Compare(version, currentVersion) > 0)
            {
                versions[key] = version;
            }
        }

        private static string BuildKey(params string?[] parts)
            => string.Join('\u001f', parts.Select(NormalizeKeyPart));

        private static string NormalizeKeyPart(string? value)
            => value?.Trim().ToUpperInvariant() ?? string.Empty;
    }

}

public sealed record PortableModulePackageImportOptions(
    bool ApplyModuleDefinition,
    bool ExecuteSqlRepairs,
    bool AllowTemporaryIncompatibleArtifacts,
    bool ReplaceExistingModuleDefinition,
    bool ReplaceExistingArtifacts,
    bool ReplaceExistingDashboardWidgets,
    bool CopyConfigurationFilesFromPreviousVersion,
    bool UseArtifactsImmediately,
    bool QuickImport = false);

public sealed record AvailablePortableModulePackage(
    string ModuleKey,
    string DefinitionVersion,
    string ModuleDefinitionFileName,
    IReadOnlyList<ArtifactPackageFile> ArtifactFiles);

public sealed record ArtifactPackageFile(
    string FileName,
    string ModuleKey,
    string AppKey,
    string PackageType,
    string TargetName,
    string Version);

public sealed record PortableModulePackageImportResult(
    string ModuleKey,
    string DefinitionVersion,
    int ModuleDefinitionDocumentId,
    bool Applied,
    int SqlRepairCount,
    IReadOnlyList<PortableModulePackageArtifactImportResult> Artifacts)
{
    public int ImportedArtifactCount => Artifacts.Count(item => item.Status is "Imported" or "Replaced" or "Updated");

    public int FailedArtifactCount => Artifacts.Count(item => item.Status == "Failed");

    /// <summary>
    /// Set when the definition's SQL phase failed after the artifacts were imported and
    /// the caller asked for the failure to be reported instead of thrown, so the artifact
    /// results above stay attached to the import that actually performed them.
    /// </summary>
    public string? DefinitionSqlError { get; init; }

    /// <summary>
    /// True when this definition is the applied one and objects it requires are still missing
    /// after its scripts ran. The warnings name the objects.
    /// </summary>
    public bool IsSchemaIncomplete { get; init; }

    /// <summary>
    /// One sentence that states what happened to the definition's declared SQL scripts:
    /// how many executed, or the reason none did. Null only when the definition declares
    /// no executable scripts or the SQL failure text already carries the outcome.
    /// </summary>
    public string? DefinitionSqlOutcome { get; init; }

    /// <summary>
    /// Human-readable warnings about schema drift or other recoverable issues encountered during import.
    /// </summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

public sealed record PortableModulePackageArtifactImportResult(
    string FileName,
    string Status,
    string? Message,
    int? ArtifactId);

public sealed record PortableModulePackageExportResult(
    string PackagePath,
    string FileName)
{
    /// <summary>
    /// Historical artifacts of the selected modules that are not in the package because their
    /// payload is missing. An artifact that is in use fails the export instead.
    /// </summary>
    public IReadOnlyList<string> OmittedArtifacts { get; init; } = [];
}

public sealed record PackageLibraryExportResult(
    string ModuleKey,
    string DefinitionVersion,
    string ModuleDefinitionFileName,
    int ArtifactCount,
    int ExportedArtifactCount,
    int SkippedArtifactCount,
    IReadOnlyList<string> Messages);

public sealed record UniversalPackageExportRequest(
    string PackageKey,
    string PackageVersion,
    string DisplayName,
    string? Description,
    string? TargetHostProfile,
    IReadOnlyList<string> ModuleKeys,
    bool IncludeArtifactsForSelectedModules,
    bool IncludeAllArtifactVersions,
    IReadOnlyList<int> ArtifactIds,
    IReadOnlyList<int> HostConfigurationDocumentIds,
    IReadOnlyList<int> ConfigOverlayDocumentIds,
    IReadOnlyList<int> WidgetIds,
    bool IncludeWidgetRuntimeData);

public sealed record UniversalPackagePreviewResult(
    string Token,
    string SourceName,
    string? PackageKey,
    string? PackageVersion,
    string? DisplayName,
    string? TargetHostProfile,
    IReadOnlyList<UniversalPackagePreviewItem> Items);

public sealed record UniversalPackagePreviewItem(
    string Kind,
    string Path,
    string SourceName);

public sealed record UniversalPackageImportResult(
    string SourceName,
    string? PackageKey,
    string? PackageVersion,
    string? TargetHostProfile,
    IReadOnlyList<UniversalPackageImportItemResult> Items)
{
    public int ImportedCount => Items.Count(static item =>
        item.Status is "Applied" or "Stored" or "Imported" or "Replaced" or "Updated");

    public int FailedCount => Items.Count(static item => item.Status == "Failed");

    public int SkippedCount => Items.Count(static item => item.Status == "Skipped");
}

public sealed record UniversalPackageImportItemResult(
    string Kind,
    string Path,
    string Status,
    string? Message);
