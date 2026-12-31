using System.IO.Compression;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using OpenModulePlatform.Artifacts;
using OpenModulePlatform.HostAgent.Runtime.Models;
using OpenModulePlatform.HostAgent.Runtime.Services;
using OpenModulePlatform.ModuleDefinitions;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

/// <summary>
/// Which archive a universal package ends up in: the archived file must be the one that was
/// imported, and a definition whose required objects are still missing is not a clean import.
/// </summary>
public sealed class UniversalPackageImportOutcomeTests : IDisposable
{
    private const string MissingTable = "table sample.Orders";

    private readonly string _root = ArtifactImportTestScratch.Create("omp-import-outcome");
    private readonly FakeImportRepository _repository = new();
    private readonly RecordingLogger _logger = new();
    private readonly HostAgentSettings _settings;
    private readonly ArtifactZipImportService _service;

    public UniversalPackageImportOutcomeTests()
    {
        _settings = new HostAgentSettings
        {
            HostKey = "outcome-host",
            CentralArtifactRoot = Path.Join(_root, "store"),
            ArtifactZipImport = new HostAgentArtifactZipImportSettings
            {
                IsEnabled = true,
                ImportPath = Path.Join(_root, "import"),
                MinFileAgeSeconds = 0,
                StableSizeSeconds = 0
            }
        };
        Directory.CreateDirectory(_settings.ArtifactZipImport.ImportPath);
        _service = new ArtifactZipImportService(
            new FakeOptionsMonitor<HostAgentSettings> { CurrentValue = _settings },
            _repository,
            _logger);
    }

    public void Dispose() => ArtifactImportTestScratch.Delete(_root);

    [Fact]
    public async Task Package_replaced_during_a_successful_import_stays_for_the_next_cycle()
    {
        var path = WritePackage("first");
        var first = File.ReadAllBytes(path);
        byte[] second = [];
        _repository.OnSaveDefinition = () =>
        {
            WritePackage("second, corrected");
            second = File.ReadAllBytes(path);
        };

        await Scan();

        Assert.Equal(second, File.ReadAllBytes(path));
        Assert.Equal(first, File.ReadAllBytes(Assert.Single(ProcessedFiles())));
        Assert.Empty(FailedFiles());

        _repository.OnSaveDefinition = null;
        await Scan();

        Assert.False(File.Exists(path));
        Assert.Equal(2, _repository.SaveCalls);
        Assert.Contains(ProcessedFiles(), file => File.ReadAllBytes(file).SequenceEqual(second));
    }

    [Fact]
    public async Task Package_replaced_during_a_failed_import_is_not_archived_with_the_old_error()
    {
        var path = WritePackage("first");
        var first = File.ReadAllBytes(path);
        byte[] second = [];
        _repository.OnSaveDefinition = () =>
        {
            WritePackage("second, corrected");
            second = File.ReadAllBytes(path);
            throw new InvalidOperationException("Simulated definition failure.");
        };

        await Scan();

        Assert.Equal(second, File.ReadAllBytes(path));
        Assert.Empty(ProcessedFiles());
        Assert.Equal(first, File.ReadAllBytes(Assert.Single(FailedFiles(), file => file.EndsWith(".zip", StringComparison.Ordinal))));
        Assert.Contains("Simulated definition failure.", ReadFailure(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Object_still_missing_after_the_repair_fails_the_package_and_is_named()
    {
        _repository.Missing = () => MissingTable;
        var path = WritePackage();

        await Scan();

        Assert.False(File.Exists(path));
        Assert.Empty(ProcessedFiles());
        Assert.Contains(MissingTable, ReadFailure(), StringComparison.Ordinal);
        Assert.Contains(_logger.Messages, message => message.Contains("Schema repair INCOMPLETE", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Object_created_by_a_pending_script_counts_as_healed()
    {
        _repository.PendingScripts.Add("seed");
        _repository.Missing = () => _repository.PendingScripts.Contains("seed") ? MissingTable : null;
        WritePackage();

        await Scan();

        Assert.Single(ProcessedFiles());
        Assert.Empty(FailedFiles());
        Assert.Contains(_logger.Messages, message => message.Contains("Schema drift healed", StringComparison.Ordinal));
        Assert.DoesNotContain(_logger.Messages, message => message.Contains("INCOMPLETE", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Probe_that_is_healthy_once_artifact_pointers_are_filled_does_not_fail_the_package()
    {
        _repository.Missing = () => _repository.PointersApplied
            ? null
            : "validation script 'validate' reports repair is needed: no artifact selected";
        WritePackage();

        await Scan();

        Assert.Single(ProcessedFiles());
        Assert.Empty(FailedFiles());
    }

    [Fact]
    public async Task Declaration_this_version_cannot_probe_does_not_fail_the_package()
    {
        _repository.Missing = () => "unverifiable declaration: integrity.requiredViews declares an object kind this platform version cannot probe";
        WritePackage();

        await Scan();

        Assert.Single(ProcessedFiles());
        Assert.Empty(FailedFiles());
    }

    [Fact]
    public async Task Older_package_does_not_fail_on_an_object_the_installed_version_removed()
    {
        _repository.AppliedVersion = "9.0.0";
        _repository.Missing = () => MissingTable;
        WritePackage();

        await Scan();

        Assert.Single(ProcessedFiles());
        Assert.Empty(FailedFiles());
    }

    private Task<bool> Scan() => _service.ImportFilesAsync(_settings, CancellationToken.None);

    // Archived packages only: the import receipt (.receipt.json) lands beside the
    // archive but is not the archived package.
    private string[] ProcessedFiles() => Directory.GetFiles(_settings.ArtifactZipImport.ResolveProcessedPath())
        .Where(static file => file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        .ToArray();

    private string[] FailedFiles() => Directory.GetFiles(_settings.ArtifactZipImport.ResolveFailedPath());

    private string ReadFailure()
        => File.ReadAllText(Assert.Single(FailedFiles(), file => file.EndsWith(".error.txt", StringComparison.Ordinal)));

    private string WritePackage(string comment = "")
    {
        var path = Path.Join(_settings.ArtifactZipImport.ImportPath, "package.zip");
        using (var stream = File.Create(path))
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            archive.Comment = comment;
            WriteEntry(archive, "omp-universal-package.json", """{ "formatVersion": 1, "items": [] }""");
            WriteEntry(
                archive,
                "module-definitions/sample.module-definition.json",
                """{ "formatVersion": 1, "moduleKey": "sample", "definitionVersion": "1.0.0" }""");
        }

        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(-100));
        return path;
    }

    private static void WriteEntry(ZipArchive archive, string name, string text)
    {
        using var writer = new StreamWriter(archive.CreateEntry(name).Open());
        writer.Write(text);
    }

    private sealed class RecordingLogger : ILogger<ArtifactZipImportService>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }

    /// <summary>
    /// One definition with a "setup" script. The repair scope holds a connection that is never
    /// opened; no script stays pending, so nothing issues a command on it.
    /// </summary>
    private sealed class FakeImportRepository : IArtifactZipImportRepository
    {
        public Action? OnSaveDefinition { get; set; }
        public int SaveCalls { get; private set; }
        public string? AppliedVersion { get; set; }
        public Func<string?> Missing { get; set; } = static () => null;
        public HashSet<string> PendingScripts { get; } = new(StringComparer.OrdinalIgnoreCase) { "setup" };
        public bool PointersApplied { get; private set; }

        public Task<ModuleDefinitionSaveResult> SaveImportedModuleDefinitionAsync(ModuleDefinitionImportDocument input, bool replaceExisting, CancellationToken ct)
        {
            SaveCalls++;
            OnSaveDefinition?.Invoke();
            return Task.FromResult(new ModuleDefinitionSaveResult(1, Created: true, Replaced: false, WasIdentical: false));
        }

        public Task<string?> GetAppliedModuleDefinitionVersionAsync(string moduleKey, CancellationToken ct)
            => Task.FromResult(AppliedVersion);

        public Task<bool> ApplyImportedModuleDefinitionAsync(int moduleDefinitionDocumentId, CancellationToken ct)
            => Task.FromResult(true);

        public Task<ModuleDefinitionSqlRepairScope> BeginModuleDefinitionSqlRepairAsync(CancellationToken ct)
            => Task.FromResult(new ModuleDefinitionSqlRepairScope(new SqlConnection()));

        public Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> GetMissingRequiredObjectsByScriptKeyAsync(string definitionJson, CancellationToken ct)
        {
            var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
            if (Missing() is { } missing)
            {
                result["setup"] = [missing];
            }

            return Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<string>>>(result);
        }

        public Task<int> ExecuteImportedModuleDefinitionSqlRepairsAsync(int moduleDefinitionDocumentId, IReadOnlySet<string>? scriptKeysToRepair, CancellationToken ct, SqlConnection conn)
        {
            var keys = (scriptKeysToRepair ?? PendingScripts).ToArray();
            PendingScripts.ExceptWith(keys);
            return Task.FromResult(keys.Length);
        }

        public Task<IReadOnlyList<string>> GetPendingDefinitionScriptsAsync(int documentId, SqlConnection conn, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<string>>(PendingScripts.ToArray());

        public Task<int> InsertMissingPortalAppEntriesAsync(CancellationToken ct, Action<int>? onAttempt = null)
            => Task.FromResult(0);

        public async Task<(int TemplateAppRowsUpdated, int AppInstanceRowsUpdated, int WorkerInstanceRowsUpdated, int ConfigurationRowsCarried, string? ConfigurationCarryMessage)> ApplyLatestModuleArtifactsAsync(string moduleKey, CancellationToken ct)
        {
            var batch = await ApplyLatestModuleArtifactsWithMovesAsync(moduleKey, ct);
            return (batch.TemplateAppRowsUpdated, batch.AppInstanceRowsUpdated, batch.WorkerInstanceRowsUpdated, batch.ConfigurationRowsCarried, batch.ConfigurationCarryMessage);
        }

        public Task<ArtifactPointerMoveBatch> ApplyLatestModuleArtifactsWithMovesAsync(string moduleKey, CancellationToken ct)
        {
            PointersApplied = true;
            return Task.FromResult(new ArtifactPointerMoveBatch(0, 0, 0, 0, null, []));
        }

        public async Task<ArtifactPointerMoveBatch> ApplyLatestModuleArtifactsWithMovesAsync(string moduleKey, CancellationToken ct, ICollection<ArtifactPointerMove>? committedMoves)
        {
            var batch = await ApplyLatestModuleArtifactsWithMovesAsync(moduleKey, ct);
            if (committedMoves is not null)
            {
                foreach (var move in batch.Moves)
                {
                    committedMoves.Add(move);
                }

                return batch with { Moves = [] };
            }

            return batch;
        }

        public Task<ArtifactPointerMoveBatch> ApplyImportedArtifactToMatchingApplicationsWithMovesAsync(int artifactId, CancellationToken ct)
            => throw Unused();

        public Task<ArtifactPointerMoveBatch> ApplyImportedArtifactToMatchingApplicationsWithMovesAsync(int artifactId, CancellationToken ct, ICollection<ArtifactPointerMove>? committedMoves)
            => throw Unused();

        public Task<ArtifactPointerMoveBatch> ApplyImportedHostAgentArtifactToCurrentHostWithMovesAsync(int artifactId, string hostKey, string? serviceNamePrefix, string? installRoot, CancellationToken ct)
            => throw Unused();

        public Task<ArtifactPointerMoveBatch> ApplyImportedHostAgentArtifactToCurrentHostWithMovesAsync(int artifactId, string hostKey, string? serviceNamePrefix, string? installRoot, CancellationToken ct, ICollection<ArtifactPointerMove>? committedMoves)
            => throw Unused();

        public Task<string?> FindModuleDefinitionDocumentShaAsync(string moduleKey, string definitionVersion, CancellationToken ct)
            => Task.FromResult<string?>(null);

        public Task<string?> FindHostConfigurationDocumentShaAsync(string hostKey, string configurationVersion, CancellationToken ct)
            => Task.FromResult<string?>(null);

        public Task<string?> FindConfigOverlayDocumentShaAsync(string overlayKey, string hostKey, string overlayVersion, CancellationToken ct)
            => Task.FromResult<string?>(null);

        public Task<DatabaseBackupStatus> GetLatestFullDatabaseBackupStatusAsync(CancellationToken ct)
            => Task.FromResult(new DatabaseBackupStatus(WasReadable: true, LatestFinish: DateTime.UtcNow.AddHours(-1), AgeHours: 1));

        public Task<int> ExecuteImportedModuleDefinitionSqlRepairsAsync(int moduleDefinitionDocumentId, CancellationToken ct) => throw Unused();

        public Task<ArtifactContentHashGap> GetArtifactContentHashGapAsync(CancellationToken ct) => throw Unused();

        public Task<ArtifactZipImportAppDescriptor?> ResolveArtifactZipImportAppAsync(string moduleKey, string appKey, CancellationToken ct) => throw Unused();

        public Task<ArtifactCompatibilitySlot> RequireCompatibleArtifactSlotAsync(int appId, string version, string packageType, string targetName, CancellationToken ct)
            => throw Unused();

        public Task<ArtifactZipImportDuplicateInfo?> FindImportedArtifactByIdentityAsync(int appId, string version, string packageType, string targetName, CancellationToken ct)
            => throw Unused();

        public Task<ArtifactZipImportDuplicateInfo?> FindImportedArtifactBySha256Async(string sha256, int appId, string packageType, CancellationToken ct)
            => throw Unused();

        public Task<ImportedArtifactRegistration?> RegisterImportedArtifactWithConfigurationAsync(
            int appId,
            string version,
            string packageType,
            string targetName,
            string relativePath,
            string sha256,
            IReadOnlyList<ArtifactPackageConfigurationFile> configurationFiles,
            bool copyFromContinuitySource,
            CancellationToken ct)
            => throw Unused();

        public Task<(int ReplacedCount, ArtifactConfigurationCarryForwardResult CarryForward)> ReplaceArtifactConfigurationFilesResumingCarryForwardAsync(
            int artifactId,
            IReadOnlyList<ArtifactPackageConfigurationFile> configurationFiles,
            CancellationToken ct)
            => throw Unused();

        public Task<ArtifactConfigurationContinuityCopyResult?> CopyConfigurationFilesFromContinuitySourceIfEmptyAsync(int artifactId, CancellationToken ct)
            => throw Unused();

        public Task<(int TemplateAppRowsUpdated, int AppInstanceRowsUpdated, int WorkerInstanceRowsUpdated, int ConfigurationRowsCarried, string? ConfigurationCarryMessage)> ApplyImportedArtifactToMatchingApplicationsAsync(int artifactId, CancellationToken ct)
            => throw Unused();

        public Task UpdateImportedArtifactMetadataAsync(int artifactId, string relativePath, string sha256, CancellationToken ct) => throw Unused();

        public Task<int> ApplyImportedHostAgentArtifactToCurrentHostAsync(int artifactId, string hostKey, string? serviceNamePrefix, string? installRoot, CancellationToken ct)
            => throw Unused();

        public Task<WorkerHostVersionState> GetSelectedAndProvisionedWorkerHostVersionsAsync(string hostKey, string componentKey, CancellationToken cancellationToken)
            => throw Unused();

        public Task<(int DocumentId, bool Created, bool Replaced, bool WasIdentical)> SaveImportedHostConfigurationAsync(PortableHostConfigurationDocument input, bool replaceExisting, CancellationToken ct)
            => throw Unused();

        public Task<(int DocumentId, bool Created, bool Replaced, bool WasIdentical)> SaveImportedConfigOverlayAsync(PortableConfigOverlayDocument input, bool replaceExisting, CancellationToken ct)
            => throw Unused();

        public Task<(int CreatedCount, int UpdatedCount, int SkippedCount, int PermissionRowCount)> SaveImportedDashboardWidgetsAsync(PortableDashboardWidgetPackage input, CancellationToken ct)
            => throw Unused();

        public Task RecordDashboardWidgetImportFindingsAsync(IReadOnlyCollection<string> importedWidgetKeys, IReadOnlyCollection<PortableDashboardWidgetSkip> skippedWidgets, string sourceName, CancellationToken ct)
            => throw Unused();

        public Task<(int DataDocumentCount, int InsertedBinaryDataCount, int ReusedBinaryDataCount)> SaveImportedWidgetRuntimeDataAsync(PortableWidgetRuntimeDataPackage input, CancellationToken ct)
            => throw Unused();

        private static NotSupportedException Unused() => new("Not used by a package that carries one module definition.");
    }
}
