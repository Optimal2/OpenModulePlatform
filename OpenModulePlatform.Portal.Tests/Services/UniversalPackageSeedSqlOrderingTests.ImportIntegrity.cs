using System.IO.Compression;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using OpenModulePlatform.Artifacts;
using OpenModulePlatform.Portal.Options;
using OpenModulePlatform.Portal.Services;
using OpenModulePlatform.Web.Shared.Services;

namespace OpenModulePlatform.Portal.Tests.Services;

/// <summary>
/// Portal import and export keep the artifact store, omp.Artifacts and the application
/// pointers consistent when an option is off, an earlier import was interrupted, a
/// replacement fails halfway or a payload is missing.
/// </summary>
/// <remarks>
/// Lives in this class only to share its database fixture (see the WorkerHost part).
/// </remarks>
public sealed partial class UniversalPackageSeedSqlOrderingTests
{
    private static readonly PortableModulePackageImportOptions IntegrityOptions = new(
        ApplyModuleDefinition: true,
        ExecuteSqlRepairs: false,
        AllowTemporaryIncompatibleArtifacts: false,
        ReplaceExistingModuleDefinition: false,
        ReplaceExistingArtifacts: false,
        ReplaceExistingDashboardWidgets: false,
        CopyConfigurationFilesFromPreviousVersion: true,
        UseArtifactsImmediately: false);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PortalImport_MovesPointersToNewerArtifactsOnlyWhenTheOptionIsOn(bool useImmediately)
    {
        var moduleKey = "pointeroption" + (useImmediately ? "on" : "off");
        var (appInstanceId, currentId, newerId) = await ArrangeWebPointerAsync(moduleKey);
        var workRoot = CreateWorkRoot();
        try
        {
            var service = CreatePortalService(Directory.CreateDirectory(Path.Join(workRoot, "store")).FullName);

            var result = await ImportWithOptionsAsync(
                service,
                BuildWebDefinitionPackage(workRoot, moduleKey),
                IntegrityOptions with { UseArtifactsImmediately = useImmediately });

            Assert.DoesNotContain(result.Items, static item => item.Status == "Failed");
            Assert.Equal(
                useImmediately ? newerId : currentId,
                Convert.ToInt32(await EntrySyncScalarAsync(
                    $"SELECT ArtifactId FROM omp.AppInstances WHERE AppInstanceId = '{appInstanceId}';")));
        }
        finally
        {
            await _fixture.ExecuteAsync($"DELETE omp.AppInstances WHERE AppInstanceId = '{appInstanceId}';");
            TryDeleteDirectory(workRoot);
        }
    }

    [Fact]
    public async Task PortalQuickImport_WhenConfigurationRowsAreMissing_CompletesTheInstalledArtifact()
    {
        const string moduleKey = "quickresumeconfig";
        const string schemaName = "omp_quickresumeconfig";
        await ArrangePreviousImportStateAsync(moduleKey, schemaName);
        var workRoot = CreateWorkRoot();
        try
        {
            var service = CreatePortalService(Directory.CreateDirectory(Path.Join(workRoot, "store")).FullName);
            var artifactZip = Path.Join(workRoot, "artifact.zip");
            var payload = Directory.CreateDirectory(Path.Join(workRoot, "payload")).FullName;
            await File.WriteAllTextAsync(Path.Join(payload, "plugin.txt"), "quick resume payload");
            new ArtifactPackageWriter().CreateFromPayloadDirectory(
                payload,
                artifactZip,
                [new ArtifactPackageConfigurationFile("plugin.settings.json", """{"value":1}""")]);
            var packagePath = Path.Join(workRoot, $"omp-universal__{moduleKey}.zip");
            using (var archive = ZipFile.Open(packagePath, ZipArchiveMode.Create))
            {
                WriteTextEntry(archive, UniversalModulePackageReaderManifestName,
                    """{"formatVersion":1,"packageKey":"quick-resume","packageVersion":"1.0.1"}""");
                WriteTextEntry(archive, $"module-definitions/{moduleKey}.module-definition.json",
                    BuildDefinitionJson(moduleKey, schemaName, includeValidationProbe: false, seedSqlOverride: null));
                archive.CreateEntryFromFile(artifactZip, $"artifacts/{ArtifactZipName(moduleKey)}");
            }

            await ImportPortalPackageAsync(service, packagePath, quickImport: true);
            var artifactId = await ReadPackageArtifactIdAsync(moduleKey);
            var countSql = $"SELECT COUNT(1) FROM omp.ArtifactConfigurationFiles WHERE ArtifactId = {artifactId} AND RelativePath = N'plugin.settings.json';";
            Assert.Equal(1, Convert.ToInt32(await EntrySyncScalarAsync(countSql)));

            // The state an import leaves when it stops after the artifact row was committed.
            await _fixture.ExecuteAsync($"DELETE omp.ArtifactConfigurationFiles WHERE ArtifactId = {artifactId};");
            var resumed = await ImportPortalPackageAsync(service, packagePath, quickImport: true);

            Assert.Equal("Updated", Assert.Single(resumed.Items, static item => item.Kind == "artifact-package").Status);
            Assert.Equal(1, Convert.ToInt32(await EntrySyncScalarAsync(countSql)));

            var complete = await ImportPortalPackageAsync(service, packagePath, quickImport: true);
            Assert.Equal("Skipped", Assert.Single(complete.Items, static item => item.Kind == "artifact-package").Status);
        }
        finally
        {
            TryDeleteDirectory(workRoot);
        }
    }

    [Fact]
    public async Task PortalReplace_WhenTheRequestIsCancelledAfterTheFilesMoved_StoreAndHashStayConsistent()
    {
        const string moduleKey = "replacecancel";
        var workRoot = CreateWorkRoot();
        try
        {
            var (storeRoot, livePath, artifactId) = await ArrangeStoredArtifactAsync(workRoot, moduleKey);
            var oldHash = await ReadArtifactSha256Async(artifactId);
            var replacement = BuildReplacementArtifact(workRoot, moduleKey);
            using var cancellation = new CancellationTokenSource();
            var service = CreateHookedPortalService(storeRoot, () =>
            {
                if (ReadLive(livePath, "a.txt") == "new a")
                {
                    cancellation.Cancel();
                }
            });

            try
            {
                await ReplaceArtifactAsync(service, replacement, cancellation.Token);
            }
            catch (OperationCanceledException)
            {
                // The caller may see the cancellation; the stored state is what matters.
            }

            Assert.True(cancellation.IsCancellationRequested, "The import never reached the metadata save.");
            var hashChanged = !string.Equals(oldHash, await ReadArtifactSha256Async(artifactId), StringComparison.OrdinalIgnoreCase);
            Assert.Equal(hashChanged ? "new a" : "old a", ReadLive(livePath, "a.txt"));
        }
        finally
        {
            TryDeleteDirectory(workRoot);
        }
    }

    [Fact]
    public async Task PortalReplace_WhenTheMetadataSaveThrowsAnyException_RestoresThePreviousFiles()
    {
        const string moduleKey = "replacerollback";
        var workRoot = CreateWorkRoot();
        try
        {
            var (storeRoot, livePath, artifactId) = await ArrangeStoredArtifactAsync(workRoot, moduleKey);
            var oldHash = await ReadArtifactSha256Async(artifactId);
            var service = CreateHookedPortalService(storeRoot, () =>
            {
                if (ReadLive(livePath, "a.txt") == "new a")
                {
                    throw new TimeoutException("Injected save failure.");
                }
            });

            await Assert.ThrowsAsync<TimeoutException>(() => ReplaceArtifactAsync(
                service, BuildReplacementArtifact(workRoot, moduleKey), CancellationToken.None));

            Assert.Equal(oldHash, await ReadArtifactSha256Async(artifactId));
            AssertOldPayload(livePath);
        }
        finally
        {
            TryDeleteDirectory(workRoot);
        }
    }

    [Fact]
    public async Task PortalReplace_WhenThePreviousFilesCannotBeRestored_KeepsAndReportsTheBackup()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        const string moduleKey = "replacekeepbackup";
        var workRoot = CreateWorkRoot();
        FileStream? lockedFile = null;
        string? backupPath = null;
        try
        {
            var (storeRoot, livePath, _) = await ArrangeStoredArtifactAsync(workRoot, moduleKey);
            var logger = new EntrySyncTestLogger<PortableModulePackageService>();
            var service = CreateHookedPortalService(
                storeRoot,
                () =>
                {
                    if (lockedFile is null && ReadLive(livePath, "a.txt") == "new a")
                    {
                        lockedFile = new FileStream(Path.Join(livePath, "b.txt"), FileMode.Open, FileAccess.Read, FileShare.Read);
                        throw new TimeoutException("Injected save failure.");
                    }
                },
                logger);

            await Assert.ThrowsAsync<TimeoutException>(() => ReplaceArtifactAsync(
                service, BuildReplacementArtifact(workRoot, moduleKey), CancellationToken.None));

            var error = Assert.Single(logger.Messages, static entry => entry.Level == LogLevel.Error);
            backupPath = Regex.Match(error.Text, "BackupPath=(.+)$").Groups[1].Value;
            AssertOldPayload(backupPath);
        }
        finally
        {
            lockedFile?.Dispose();
            if (!string.IsNullOrEmpty(backupPath))
            {
                TryDeleteDirectory(Path.GetDirectoryName(backupPath)!);
            }

            TryDeleteDirectory(workRoot);
        }
    }

    [Fact]
    public async Task PortalReplace_WhenAFileIsLockedDuringACrossVolumeBackup_TheLiveArtifactStaysComplete()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        const string moduleKey = "replacelocked";
        var workRoot = CreateWorkRoot();
        try
        {
            // The extended-length prefix gives the store another path root than the temporary
            // folder, which selects the copy-and-delete move used between volumes.
            var (storeRoot, livePath, _) = await ArrangeStoredArtifactAsync(workRoot, moduleKey, storePrefix: @"\\?\");
            IReadOnlyList<PortableModulePackageArtifactImportResult> results;
            using (new FileStream(Path.Join(livePath, "b.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                results = await ReplaceArtifactAsync(
                    CreatePortalService(storeRoot), BuildReplacementArtifact(workRoot, moduleKey), CancellationToken.None);
            }

            Assert.Equal("Failed", Assert.Single(results).Status);
            AssertOldPayload(livePath);
        }
        finally
        {
            TryDeleteDirectory(workRoot);
        }
    }

    [Fact]
    public async Task PortalExport_WhenAnArtifactInUseHasNoPayload_FailsAndNamesTheArtifact()
    {
        const string moduleKey = "exportmissing";
        var (appInstanceId, _, _) = await ArrangeWebPointerAsync(moduleKey);
        var workRoot = CreateWorkRoot();
        try
        {
            var service = CreatePortalService(Directory.CreateDirectory(Path.Join(workRoot, "store")).FullName);
            await ImportWithOptionsAsync(service, BuildWebDefinitionPackage(workRoot, moduleKey), IntegrityOptions);

            var error = await Assert.ThrowsAsync<InvalidOperationException>(
                () => service.ExportUniversalPackageAsync(BuildExportRequest(moduleKey, includeAll: false), CancellationToken.None));

            Assert.Contains($"{moduleKey}/web 1.0.0", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            await _fixture.ExecuteAsync($"DELETE omp.AppInstances WHERE AppInstanceId = '{appInstanceId}';");
            TryDeleteDirectory(workRoot);
        }
    }

    [Fact]
    public async Task PortalExport_WhenAHistoricalArtifactHasNoPayload_ReportsAndLogsTheOmission()
    {
        const string moduleKey = "exporthistorical";
        var (appInstanceId, _, _) = await ArrangeWebPointerAsync(moduleKey);
        var workRoot = CreateWorkRoot();
        string? exportedPath = null;
        try
        {
            var storeRoot = Directory.CreateDirectory(Path.Join(workRoot, "store")).FullName;
            var livePath = Directory.CreateDirectory(Path.Join(storeRoot, moduleKey, "web", "1.0.0")).FullName;
            await File.WriteAllTextAsync(Path.Join(livePath, "site.txt"), "site");
            var logger = new EntrySyncTestLogger<PortableModulePackageService>();
            var service = CreatePortalService(storeRoot, logger);
            await ImportWithOptionsAsync(service, BuildWebDefinitionPackage(workRoot, moduleKey), IntegrityOptions);

            var export = await service.ExportUniversalPackageAsync(BuildExportRequest(moduleKey, includeAll: true), CancellationToken.None);
            exportedPath = export.PackagePath;

            Assert.Contains($"{moduleKey}/web 1.1.0", Assert.Single(export.OmittedArtifacts), StringComparison.Ordinal);
            Assert.Contains(logger.Messages, static entry => entry.Level == LogLevel.Warning
                && entry.Text.Contains("1.1.0", StringComparison.Ordinal));
        }
        finally
        {
            if (exportedPath is not null)
            {
                File.Delete(exportedPath);
            }

            await _fixture.ExecuteAsync($"DELETE omp.AppInstances WHERE AppInstanceId = '{appInstanceId}';");
            TryDeleteDirectory(workRoot);
        }
    }

    /// <summary>A web app instance on artifact 1.0.0 while 1.1.0 is registered too.</summary>
    private async Task<(Guid AppInstanceId, int CurrentId, int NewerId)> ArrangeWebPointerAsync(string moduleKey)
    {
        var appInstanceId = Guid.NewGuid();
        var instanceId = Guid.NewGuid();
        var moduleInstanceId = Guid.NewGuid();
        var moduleId = await _fixture.InsertModuleAsync(moduleKey, "omp_" + moduleKey);
        var appId = await _fixture.InsertAppAsync(moduleId, "web");
        var currentId = await _fixture.InsertArtifactAsync(
            appId, "1.0.0", "web-app", "web", $"{moduleKey}/web/1.0.0", new string('c', 64));
        var newerId = await _fixture.InsertArtifactAsync(
            appId, "1.1.0", "web-app", "web", $"{moduleKey}/web/1.1.0", new string('d', 64));
        await _fixture.ExecuteAsync(
            $"UPDATE omp.Apps SET AppType = N'WebApp' WHERE AppId = {appId};",
            $"INSERT omp.Instances (InstanceId, InstanceKey, DisplayName) VALUES ('{instanceId}', N'{moduleKey}', N'Import integrity test');",
            $"INSERT omp.ModuleInstances (ModuleInstanceId, InstanceId, ModuleId, ModuleInstanceKey, DisplayName) VALUES ('{moduleInstanceId}', '{instanceId}', {moduleId}, N'{moduleKey}', N'Import integrity test');",
            $"INSERT omp.AppInstances (AppInstanceId, ModuleInstanceId, AppId, AppInstanceKey, DisplayName, SortOrder, ArtifactId) VALUES ('{appInstanceId}', '{moduleInstanceId}', {appId}, N'{moduleKey}', N'Import integrity test', 25, {currentId});");
        return (appInstanceId, currentId, newerId);
    }

    private static string BuildWebDefinitionPackage(string workRoot, string moduleKey)
    {
        var packagePath = Path.Join(workRoot, $"omp-universal__{moduleKey}.zip");
        using var archive = ZipFile.Open(packagePath, ZipArchiveMode.Create);
        WriteTextEntry(archive, UniversalModulePackageReaderManifestName,
            """{"formatVersion":1,"packageKey":"import-integrity","packageVersion":"1.0.0"}""");
        WriteTextEntry(archive, $"module-definitions/{moduleKey}.module-definition.json",
            BuildMinimalDefinitionJson(moduleKey, "web", "WebApp", "web-app", "web"));
        return packagePath;
    }

    /// <summary>Imports an artifact so that its files and its registered hash agree.</summary>
    private async Task<(string StoreRoot, string LivePath, int ArtifactId)> ArrangeStoredArtifactAsync(
        string workRoot,
        string moduleKey,
        string storePrefix = "")
    {
        var storeRoot = storePrefix + Path.GetFullPath(Directory.CreateDirectory(Path.Join(workRoot, "store")).FullName);
        var packagePath = Path.Join(workRoot, $"omp-universal__{moduleKey}.zip");
        using (var archive = ZipFile.Open(packagePath, ZipArchiveMode.Create))
        {
            WriteTextEntry(archive, UniversalModulePackageReaderManifestName,
                """{"formatVersion":1,"packageKey":"import-integrity","packageVersion":"1.0.0"}""");
            WriteTextEntry(archive, $"module-definitions/{moduleKey}.module-definition.json",
                BuildMinimalDefinitionJson(moduleKey, AppKey, "Worker", PackageType, TargetName));
            archive.CreateEntryFromFile(
                BuildArtifactZip(workRoot, "arranged.zip", moduleKey, "old"),
                $"artifacts/{ArtifactZipName(moduleKey)}");
        }

        var result = await ImportWithOptionsAsync(CreatePortalService(storeRoot), packagePath, IntegrityOptions);
        Assert.Equal("Imported", Assert.Single(result.Items, static item => item.Kind == "artifact-package").Status);
        var artifactId = await ReadPackageArtifactIdAsync(moduleKey);
        var relativePath = (string)(await EntrySyncScalarAsync(
            $"SELECT RelativePath FROM omp.Artifacts WHERE ArtifactId = {artifactId};"))!;
        var livePath = Path.Join(storeRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
        AssertOldPayload(livePath);
        return (storeRoot, livePath, artifactId);
    }

    private static string BuildReplacementArtifact(string workRoot, string moduleKey)
        => BuildArtifactZip(workRoot, ArtifactZipName(moduleKey), moduleKey, "new");

    private static string BuildArtifactZip(string workRoot, string fileName, string moduleKey, string prefix)
    {
        var path = Path.Join(workRoot, fileName);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);

        // The tests share one database, and the import skips content that is already
        // registered for another app.
        WriteTextEntry(archive, "module.txt", moduleKey);
        foreach (var name in new[] { "a", "b", "c" })
        {
            WriteTextEntry(archive, name + ".txt", $"{prefix} {name}");
        }

        return path;
    }

    private static string ArtifactZipName(string moduleKey)
        => $"{moduleKey}__{AppKey}__{PackageType}__{TargetName}__{PackageArtifactVersion}.zip";

    private async Task<int> ReadPackageArtifactIdAsync(string moduleKey)
        => Convert.ToInt32(await EntrySyncScalarAsync(
            $"SELECT ArtifactId FROM omp.Artifacts WHERE AppId = {await GetAppIdAsync(moduleKey)} AND Version = N'{PackageArtifactVersion}';"));

    private static string? ReadLive(string livePath, string fileName)
    {
        var path = Path.Join(livePath, fileName);
        return File.Exists(path) ? File.ReadAllText(path) : null;
    }

    private static void AssertOldPayload(string path)
    {
        foreach (var name in new[] { "a", "b", "c" })
        {
            Assert.Equal($"old {name}", ReadLive(path, name + ".txt"));
        }
    }

    private static async Task<UniversalPackageImportResult> ImportWithOptionsAsync(
        PortableModulePackageService service,
        string packagePath,
        PortableModulePackageImportOptions options)
    {
        await using var stream = File.OpenRead(packagePath);
        return await service.ImportUniversalPackageUploadAsync(
            new FormFile(stream, 0, stream.Length, "packageFile", Path.GetFileName(packagePath)),
            options,
            replaceExistingConfigObjects: false,
            CancellationToken.None);
    }

    private static async Task<IReadOnlyList<PortableModulePackageArtifactImportResult>> ReplaceArtifactAsync(
        PortableModulePackageService service,
        string artifactPath,
        CancellationToken ct)
    {
        await using var stream = File.OpenRead(artifactPath);
        return await service.ImportArtifactUploadsAsync(
            [new FormFile(stream, 0, stream.Length, "artifactFiles", Path.GetFileName(artifactPath))],
            IntegrityOptions with { ReplaceExistingArtifacts = true },
            ct);
    }

    private static UniversalPackageExportRequest BuildExportRequest(string moduleKey, bool includeAll)
        => new(
            PackageKey: "import-integrity",
            PackageVersion: "1.0.0",
            DisplayName: "Import integrity test",
            Description: null,
            TargetHostProfile: null,
            ModuleKeys: [moduleKey],
            IncludeArtifactsForSelectedModules: true,
            IncludeAllArtifactVersions: includeAll,
            ArtifactIds: [],
            HostConfigurationDocumentIds: [],
            ConfigOverlayDocumentIds: [],
            WidgetIds: [],
            IncludeWidgetRuntimeData: false);

    /// <summary>
    /// A service whose repository runs <paramref name="onConnection"/> each time it creates a
    /// connection, so a test can act between the file move and the metadata save.
    /// </summary>
    private PortableModulePackageService CreateHookedPortalService(
        string storeRoot,
        Action onConnection,
        ILogger<PortableModulePackageService>? logger = null)
    {
        var factory = new SqlConnectionFactory(new ConfigurationRoot(
            [new HookedConnectionStringProvider(_fixture.ConnectionString, onConnection)]));
        return new PortableModulePackageService(
            new OmpAdminRepository(factory),
            Microsoft.Extensions.Options.Options.Create(new ArtifactUploadOptions { ArtifactStoreRoot = storeRoot }),
            new PortalDashboardWidgetPackageService(factory),
            new PortalWidgetRuntimeDataPackageService(factory),
            logger ?? new EntrySyncTestLogger<PortableModulePackageService>());
    }

    private sealed class HookedConnectionStringProvider(string connectionString, Action onRead) : ConfigurationProvider
    {
        public override bool TryGet(string key, out string? value)
        {
            if (!key.Equals("ConnectionStrings:OmpDb", StringComparison.OrdinalIgnoreCase))
            {
                value = null;
                return false;
            }

            onRead();
            value = connectionString;
            return true;
        }
    }
}
