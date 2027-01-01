using System.IO.Compression;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using OpenModulePlatform.Artifacts;
using OpenModulePlatform.HostAgent.Runtime.Models;
using OpenModulePlatform.HostAgent.Runtime.Services;
using OpenModulePlatform.ModuleDefinitions;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

/// <summary>
/// Preflight (WP1), import receipt (WP2) and backup notice (WP3) for the
/// universal-package folder import.
/// </summary>
public sealed class ArtifactImportPreflightReceiptTests : IDisposable
{
    private readonly string _root = ArtifactImportTestScratch.Create("omp-import-preflight");
    private readonly PreflightFakeRepository _repository = new();
    private readonly RecordingLogger _logger = new();
    private readonly HostAgentSettings _settings;
    private readonly ArtifactZipImportService _service;

    public ArtifactImportPreflightReceiptTests()
    {
        _settings = new HostAgentSettings
        {
            HostKey = "preflight-host",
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

    [Theory]
    [InlineData("sometimes")]
    [InlineData("0")]
    [InlineData("")]
    [InlineData("   ")]
    public void UnknownPreflightMode_IsRefusedByValidate(string mode)
    {
        _settings.ArtifactZipImport.PreflightMode = mode;

        var exception = Assert.Throws<InvalidOperationException>(
            () => _settings.ArtifactZipImport.Validate());

        Assert.Contains("HostAgent:ArtifactZipImport:PreflightMode", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Off", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Warn", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Block", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Off")]
    [InlineData("Warn")]
    [InlineData("Block")]
    [InlineData("warn")]
    [InlineData(" BLOCK ")]
    public void KnownPreflightMode_PassesValidate(string mode)
    {
        _settings.ArtifactZipImport.PreflightMode = mode;

        _settings.ArtifactZipImport.Validate();
    }

    [Fact]
    public async Task Block_WithOneConflictingArtifactAmongSeveral_LeavesEverythingUnchanged()
    {
        _settings.ArtifactZipImport.PreflightMode = "Block";
        _repository.ResolveApp = (moduleKey, appKey) => new ArtifactZipImportAppDescriptor(7, moduleKey, appKey);
        _repository.Slot = (appId, version, packageType, target)
            => new ArtifactCompatibilitySlot("sample", "1.0.0", "sample_app", packageType, target, null, null, null);
        // The installed definition is older than nothing here; the conflict is the artifact identity below.
        _repository.AppliedDefinitionVersion = "1.0.0";
        _repository.DefinitionShas[("sample", "1.0.0")] = "installed-definition-sha";

        WritePackage(
            definitionVersion: "1.0.0",
            artifacts:
            [
                ("sample__sample_app__web-app__site__1.0.0.zip", "good-content"),
                ("sample__sample_app__web-app__other__1.0.0.zip", "conflicting-content"),
            ]);
        // Same identity, other content: the import would report a version conflict for it.
        _repository.Identities.Add(new PreflightFakeArtifact(
            ArtifactId: 41, AppId: 7, Version: "1.0.0", PackageType: "web-app", TargetName: "other",
            RelativePath: "other/web-app/1.0.0", Sha256: "completely-different-sha"));

        await Scan();

        Assert.False(File.Exists(Path.Join(_settings.ArtifactZipImport.ImportPath, "package.zip")));
        Assert.Empty(ProcessedFiles());
        var failedZip = Assert.Single(FailedFiles(), file => file.EndsWith(".zip", StringComparison.Ordinal));
        var error = File.ReadAllText(failedZip + ".error.txt");
        Assert.Contains("changed under the same version", error, StringComparison.Ordinal);
        // Nothing was written: no new artifact rows, no pointer moves, no store content, no receipt.
        // (The staging root below the store may exist; artifact content must not.)
        Assert.Empty(_repository.Registrations);
        Assert.Empty(_repository.PointerMoves);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(failedZip)!, "*.receipt.json"));
        Assert.False(Directory.Exists(Path.Join(_settings.CentralArtifactRoot, "site")));
        Assert.False(Directory.Exists(Path.Join(_settings.CentralArtifactRoot, "other")));
    }

    [Fact]
    public async Task Block_LetsGoodPackageThrough_IncludingNewModuleWhoseAppDoesNotExistYet()
    {
        _settings.ArtifactZipImport.PreflightMode = "Block";
        // The app does not exist until the package definition creates it.
        _repository.ResolveApp = (moduleKey, appKey) =>
            _repository.CreatedApps.Contains((moduleKey, appKey))
                ? new ArtifactZipImportAppDescriptor(7, moduleKey, appKey)
                : null;
        _repository.Slot = (appId, version, packageType, target)
            => new ArtifactCompatibilitySlot("brandnew", "1.0.0", "brandnew_app", packageType, target, null, null, null);

        WritePackage(
            moduleKey: "brandnew",
            appKey: "brandnew_app",
            definitionVersion: "1.0.0",
            artifacts: [("brandnew__brandnew_app__web-app__site__1.0.0.zip", "fresh-content")]);

        await Scan();

        Assert.Single(ProcessedFiles(), file => file.EndsWith(".zip", StringComparison.Ordinal));
        Assert.Empty(FailedFiles());
        Assert.Single(_repository.Registrations);
    }

    [Fact]
    public async Task Warn_GivesSameOutcomeAsOff_ForTheSamePackage()
    {
        var warnRoot = Path.Join(_root, "warn");
        var offRoot = Path.Join(_root, "off");
        var warnOutcome = await ImportWithModeAsync("Warn", warnRoot);
        var offOutcome = await ImportWithModeAsync("Off", offRoot);

        Assert.Equal(offOutcome.ArchiveFolder, warnOutcome.ArchiveFolder);
        Assert.Equal(offOutcome.Registrations, warnOutcome.Registrations);
        Assert.Equal(offOutcome.Moves, warnOutcome.Moves);
        Assert.Contains(_logger.Messages, message => message.Contains("preflight", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Receipt_ListsMovedPointers_ForProcessedPackage()
    {
        _settings.ArtifactZipImport.PreflightMode = "Off";
        SeedResolvingAppAndSlot();
        _repository.QueuePointerMove("omp.InstanceTemplateAppInstances", "12", null, null, 90, "1.0.0");
        _repository.QueuePointerMove("omp.AppInstances", Guid.NewGuid().ToString(), 80, "0.9.0", 90, "1.0.0");

        WritePackage(
            definitionVersion: "1.0.0",
            artifacts: [("sample__sample_app__web-app__site__1.0.0.zip", "receipt-content")]);

        await Scan();

        var archived = Assert.Single(ProcessedFiles(), file => file.EndsWith(".zip", StringComparison.Ordinal));
        var receipt = JsonDocument.Parse(File.ReadAllText(archived + ".receipt.json"));
        Assert.Equal(1, receipt.RootElement.GetProperty("formatVersion").GetInt32());
        var expectedNewArtifactId = Assert.Single(_repository.RegisteredArtifactIds);
        var moves = receipt.RootElement.GetProperty("pointerMoves").EnumerateArray().ToArray();
        Assert.Equal(2, moves.Length);
        Assert.Equal("omp.InstanceTemplateAppInstances", moves[0].GetProperty("table").GetString());
        Assert.Equal("12", moves[0].GetProperty("rowId").GetString());
        Assert.Equal(JsonValueKind.Null, moves[0].GetProperty("oldArtifactId").ValueKind);
        Assert.Equal(expectedNewArtifactId, moves[0].GetProperty("newArtifactId").GetInt32());
        Assert.Equal("1.0.0", moves[0].GetProperty("newVersion").GetString());
        Assert.Equal(80, moves[1].GetProperty("oldArtifactId").GetInt32());
        Assert.Equal("0.9.0", moves[1].GetProperty("oldVersion").GetString());
        var items = receipt.RootElement.GetProperty("items").EnumerateArray().ToArray();
        Assert.All(items, item => Assert.False(item.TryGetProperty("message", out _)));
        Assert.Equal(Path.GetFileName(archived), receipt.RootElement.GetProperty("packageFile").GetString());
        Assert.EndsWith("package.zip", receipt.RootElement.GetProperty("packageFile").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Receipt_ListsMoves_ForFailedPackage_AndWhenALaterStepThrows()
    {
        _settings.ArtifactZipImport.PreflightMode = "Off";
        SeedResolvingAppAndSlot();
        _repository.QueuePointerMove("omp.AppInstances", Guid.NewGuid().ToString(), null, null, 90, "1.0.0");
        // The second artifact throws during registration, after the first one moved a pointer.
        _repository.FailRegistrationWhenTargetIs("other");

        WritePackage(
            definitionVersion: "1.0.0",
            artifacts:
            [
                ("sample__sample_app__web-app__site__1.0.0.zip", "first-content"),
                ("sample__sample_app__web-app__other__1.0.0.zip", "second-content"),
            ]);

        await Scan();

        var archived = Assert.Single(FailedFiles(), file => file.EndsWith(".zip", StringComparison.Ordinal));
        var receipt = JsonDocument.Parse(File.ReadAllText(archived + ".receipt.json"));
        var expectedNewArtifactId = Assert.Single(_repository.RegisteredArtifactIds);
        var moves = receipt.RootElement.GetProperty("pointerMoves").EnumerateArray().ToArray();
        Assert.Single(moves);
        Assert.Equal("omp.AppInstances", moves[0].GetProperty("table").GetString());
        Assert.Equal(expectedNewArtifactId, moves[0].GetProperty("newArtifactId").GetInt32());
    }

    [Fact]
    public async Task UnexpectedThrow_AfterWrites_StillWritesReceipt_ToFailedArchive()
    {
        _settings.ArtifactZipImport.PreflightMode = "Off";
        SeedResolvingAppAndSlot();
        _repository.QueuePointerMove("omp.AppInstances", Guid.NewGuid().ToString(), null, null, 90, "1.0.0");
        // The second module's definition save throws an unexpected exception
        // after the first module imported fully (definition item recorded,
        // artifact registered, pointer moved).
        _repository.ThrowUnexpectedOnModuleDefinition("zzz_second");

        WriteTwoModulePackage();

        await Scan();

        var archived = Assert.Single(FailedFiles(), file => file.EndsWith(".zip", StringComparison.Ordinal));
        var receipt = JsonDocument.Parse(File.ReadAllText(archived + ".receipt.json"));
        var moves = receipt.RootElement.GetProperty("pointerMoves").EnumerateArray().ToArray();
        var move = Assert.Single(moves);
        Assert.Equal("omp.AppInstances", move.GetProperty("table").GetString());
        var items = receipt.RootElement.GetProperty("items").EnumerateArray().ToArray();
        Assert.True(items.Length >= 2, $"Expected the items known so far, got {items.Length}.");
        Assert.Equal("module-definition", items[0].GetProperty("kind").GetString());
        Assert.Equal("Applied", items[0].GetProperty("status").GetString());
    }

    [Fact]
    public async Task DefinitionSaved_ThenSqlFails_StillWritesReceipt()
    {
        _settings.ArtifactZipImport.PreflightMode = "Off";
        SeedResolvingAppAndSlot();
        _repository.PendingDefinitionScripts.Add("repair-a");
        _repository.ThrowOnSqlRepair = true;

        WritePackage(definitionVersion: "1.0.0", artifacts: []);

        await Scan();

        var archived = Assert.Single(FailedFiles(), file => file.EndsWith(".zip", StringComparison.Ordinal));
        var receipt = JsonDocument.Parse(File.ReadAllText(archived + ".receipt.json"));
        var items = receipt.RootElement.GetProperty("items").EnumerateArray().ToArray();
        var definition = Assert.Single(items);
        Assert.Equal("module-definition", definition.GetProperty("kind").GetString());
        Assert.Equal("Failed", definition.GetProperty("status").GetString());
    }

    [Fact]
    public async Task FailedWithoutAnyWrite_WritesNoReceipt()
    {
        _settings.ArtifactZipImport.PreflightMode = "Off";
        SeedResolvingAppAndSlot();
        // Same version, other JSON: the definition save throws before any write.
        _repository.DefinitionShas[("sample", "1.0.0")] = "completely-other-sha";

        WritePackage(
            definitionVersion: "1.0.0",
            artifacts: [("not-a-valid-name.zip", "unparseable")]);

        await Scan();

        Assert.Single(FailedFiles(), file => file.EndsWith(".zip", StringComparison.Ordinal));
        Assert.Empty(Directory.GetFiles(_settings.ArtifactZipImport.ResolveFailedPath(), "*.receipt.json"));
    }

    [Fact]
    public async Task RegistrationFails_AfterStoreMove_StillWritesReceipt_ToFailedArchive()
    {
        // R1: the artifact files reached the store before the registration threw, so
        // the failed package must still leave a receipt even with no pointer moves.
        _settings.ArtifactZipImport.PreflightMode = "Off";
        SeedResolvingAppAndSlot();
        _repository.FailRegistrationWhenTargetIs("site");

        WriteArtifactOnlyPackage(("sample__sample_app__web-app__site__1.0.0.zip", "orphaned-content"));

        await Scan();

        var archived = Assert.Single(FailedFiles(), file => file.EndsWith(".zip", StringComparison.Ordinal));
        var receipt = JsonDocument.Parse(File.ReadAllText(archived + ".receipt.json"));
        var item = Assert.Single(receipt.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal("artifact-package", item.GetProperty("kind").GetString());
        Assert.Equal("Failed", item.GetProperty("status").GetString());
        Assert.Empty(receipt.RootElement.GetProperty("pointerMoves").EnumerateArray());
        Assert.True(
            Directory.Exists(Path.Join(_settings.CentralArtifactRoot, "site", "web", "1.0.0")),
            "The store move committed before the registration failed.");
    }

    [Fact]
    public async Task IdenticalDefinition_PreApplyRepairFails_StillWritesReceipt_ToFailedArchive()
    {
        // R1: the platform-core pre-apply repairs committed some batches and then
        // failed while the definition document itself was identical.
        _settings.ArtifactZipImport.PreflightMode = "Off";
        SeedResolvingAppAndSlot();

        WritePackage(moduleKey: "omp_core", definitionVersion: "1.0.0", artifacts: []);
        await Scan();
        Assert.Single(ProcessedFiles(), file => file.EndsWith(".zip", StringComparison.Ordinal));
        ClearArchives();

        _repository.ThrowOnSqlRepair = true;
        WritePackage(moduleKey: "omp_core", definitionVersion: "1.0.0", artifacts: []);
        await Scan();

        var archived = Assert.Single(FailedFiles(), file => file.EndsWith(".zip", StringComparison.Ordinal));
        var receipt = JsonDocument.Parse(File.ReadAllText(archived + ".receipt.json"));
        var item = Assert.Single(receipt.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal("module-definition", item.GetProperty("kind").GetString());
        Assert.Equal("Failed", item.GetProperty("status").GetString());
    }

    [Fact]
    public async Task RestoredMissingStoreContent_StillWritesReceipt()
    {
        // R2: re-importing an identical artifact whose store content was lost puts the
        // files back (item status Updated) and must count as a write.
        _settings.ArtifactZipImport.PreflightMode = "Off";
        SeedResolvingAppAndSlot();

        WriteArtifactOnlyPackage(("sample__sample_app__web-app__site__1.0.0.zip", "restorable-content"));
        await Scan();
        Assert.Single(ProcessedFiles(), file => file.EndsWith(".zip", StringComparison.Ordinal));
        ClearArchives();

        Directory.Delete(_settings.CentralArtifactRoot, recursive: true);

        WriteArtifactOnlyPackage(("sample__sample_app__web-app__site__1.0.0.zip", "restorable-content"));
        await Scan();

        var archived = Assert.Single(ProcessedFiles(), file => file.EndsWith(".zip", StringComparison.Ordinal));
        var receipt = JsonDocument.Parse(File.ReadAllText(archived + ".receipt.json"));
        var item = Assert.Single(receipt.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal("artifact-package", item.GetProperty("kind").GetString());
        Assert.Equal("Updated", item.GetProperty("status").GetString());
        Assert.True(
            Directory.GetFiles(_settings.CentralArtifactRoot, "*", SearchOption.AllDirectories).Length > 0,
            "The missing store content was restored.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfigurationCarriedWithoutPointerMove_StillWritesReceipt(bool pointerMoveFails)
    {
        // The configuration carry commits before the pointers move. When no pointer
        // moves afterwards, or the move fails, the carried rows are still a write.
        _settings.ArtifactZipImport.PreflightMode = "Off";
        SeedResolvingAppAndSlot();

        WriteArtifactOnlyPackage(("sample__sample_app__web-app__site__1.0.0.zip", "carried-content"));
        await Scan();
        Assert.Single(ProcessedFiles(), file => file.EndsWith(".zip", StringComparison.Ordinal));
        ClearArchives();

        _repository.ConfigurationRowsCarried = 1;
        _repository.ThrowOnPointerMove = pointerMoveFails;
        WriteArtifactOnlyPackage(("sample__sample_app__web-app__site__1.0.0.zip", "carried-content"));
        await Scan();

        var archived = Assert.Single(
            pointerMoveFails ? FailedFiles() : ProcessedFiles(),
            file => file.EndsWith(".zip", StringComparison.Ordinal));
        Assert.True(File.Exists(archived + ".receipt.json"), "Carried configuration rows are a write and must leave a receipt.");
    }

    [Fact]
    public async Task DesiredStateOnlyChange_StillWritesReceipt()
    {
        // R3: a HostAgent desired-state change of prefix, install root or IsEnabled
        // alone writes without moving a pointer and must still leave a receipt.
        _settings.ArtifactZipImport.PreflightMode = "Off";
        SeedResolvingAppAndSlot();

        WriteArtifactOnlyPackage(("sample__sample_app__host-agent__host__1.0.0.zip", "hostagent-content"));
        await Scan();
        Assert.Single(ProcessedFiles(), file => file.EndsWith(".zip", StringComparison.Ordinal));
        ClearArchives();

        _repository.HostAgentDesiredRows = 1;
        WriteArtifactOnlyPackage(("sample__sample_app__host-agent__host__1.0.0.zip", "hostagent-content"));
        await Scan();

        var archived = Assert.Single(ProcessedFiles(), file => file.EndsWith(".zip", StringComparison.Ordinal));
        var receipt = JsonDocument.Parse(File.ReadAllText(archived + ".receipt.json"));
        Assert.Empty(receipt.RootElement.GetProperty("pointerMoves").EnumerateArray());
        var item = Assert.Single(receipt.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal("artifact-package", item.GetProperty("kind").GetString());
        Assert.Equal("Skipped", item.GetProperty("status").GetString());
    }

    [Fact]
    public async Task UnreadableBackup_LogsNotMeasuredOnce_WithReasonType_AndDoesNotBlock()
    {
        // F7: an unreadable backup history is recorded as "not measured" and logged
        // once per import with the reason type, without failing the import.
        _settings.ArtifactZipImport.PreflightMode = "Off";
        SeedResolvingAppAndSlot();
        _repository.Backup = new DatabaseBackupStatus(
            WasReadable: false, LatestFinish: null, AgeHours: null, ReasonType: "SqlException");

        WritePackage(
            definitionVersion: "1.0.0",
            artifacts: [("sample__sample_app__web-app__site__1.0.0.zip", "backup-content")]);

        await Scan();

        var archived = Assert.Single(ProcessedFiles(), file => file.EndsWith(".zip", StringComparison.Ordinal));
        var receipt = JsonDocument.Parse(File.ReadAllText(archived + ".receipt.json"));
        Assert.Equal("not measured", receipt.RootElement.GetProperty("backup").GetProperty("status").GetString());
        var notice = Assert.Single(
            _logger.Messages,
            message => message.Contains("not measured", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("SqlException", notice, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Block_AdoptedExistingStoreContent_SkipsIdenticalContentDuplicateCheck()
    {
        // A5: when the artifact folder already holds identical content, the import
        // adopts it and skips the identical-content-under-another-component check,
        // so the preflight must do the same instead of blocking the package.
        _settings.ArtifactZipImport.PreflightMode = "Block";
        SeedResolvingAppAndSlot();
        SeedStoreWithIdenticalContent("adopted-content");
        _repository.ShaDuplicate = sha => new ArtifactZipImportDuplicateInfo(
            9, 8, "other_app", "0.5.0", "web-app", "site", "other/path", sha);

        WritePackage(
            definitionVersion: "1.0.0",
            artifacts: [("sample__sample_app__web-app__site__1.0.0.zip", "adopted-content")]);

        await Scan();

        Assert.Single(ProcessedFiles(), file => file.EndsWith(".zip", StringComparison.Ordinal));
        Assert.Empty(FailedFiles());
    }

    [Fact]
    public async Task BlockedPackage_WritesNoReceipt()
    {
        _settings.ArtifactZipImport.PreflightMode = "Block";
        SeedResolvingAppAndSlot();
        _repository.Identities.Add(new PreflightFakeArtifact(
            ArtifactId: 42, AppId: 7, Version: "1.0.0", PackageType: "web-app", TargetName: "site",
            RelativePath: "site/web-app/1.0.0", Sha256: "other-sha"));

        WritePackage(
            definitionVersion: "1.0.0",
            artifacts: [("sample__sample_app__web-app__site__1.0.0.zip", "blocked-content")]);

        await Scan();

        var failedDir = _settings.ArtifactZipImport.ResolveFailedPath();
        Assert.Empty(Directory.GetFiles(failedDir, "*.receipt.json"));
    }

    [Fact]
    public void UnwritableReceipt_DoesNotChangeTheOutcome()
    {
        Assert.False(ArtifactZipImportService.TryWriteImportReceipt(
            Path.Join(_root, "does-not-exist", "package.zip.receipt.json"),
            """{ "formatVersion": 1 }""",
            _logger));
        Assert.False(ArtifactZipImportService.TryWriteImportReceipt(
            Path.Join(_root, "package.zip.receipt.json") + '\0' + "bad",
            """{ "formatVersion": 1 }""",
            _logger));
    }

    [Fact]
    public void Sweep_RemovesReceiptWithItsPackage_AndKeepsReceiptOfProtectedPackage()
    {
        var newestTime = new DateTime(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);
        var oldTime = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var entries = new List<RetentionSweepEntry>
        {
            new(Path.Join("archive", "old.zip"), 10, oldTime),
            // The receipt is written after the package, so its own timestamp is newer
            // than the age cutoff: the planner alone would leave it behind alone.
            new(Path.Join("archive", "old.zip.receipt.json"), 5, newestTime.AddMinutes(-1)),
            new(Path.Join("archive", "old.zip.error.txt"), 5, oldTime.AddMinutes(2)),
            new(Path.Join("archive", "new.zip"), 10, newestTime),
            new(Path.Join("archive", "new.zip.receipt.json"), 5, newestTime.AddMinutes(1)),
        };
        var plan = ArtifactZipImportService.PlanImportArchiveSweep(
            entries, new DateTime(2026, 12, 15, 0, 0, 0, DateTimeKind.Utc), 0);
        var extra = ArtifactZipImportService.ExtendSweepWithOrphanedReceipts(plan, entries);

        // The old receipt is pruned with its package even though the age cutoff
        // alone would treat each entry independently.
        Assert.Contains(plan.AgedOut, entry => entry.Path.EndsWith("old.zip", StringComparison.Ordinal));
        Assert.DoesNotContain(plan.AgedOut, entry => entry.Path.EndsWith("new.zip", StringComparison.Ordinal));
        Assert.Contains(extra, entry => entry.Path.EndsWith("old.zip.receipt.json", StringComparison.Ordinal));
        Assert.DoesNotContain(
            plan.AgedOut.Concat(plan.OverSizeCap).Concat(extra),
            entry => entry.Path.EndsWith("new.zip.receipt.json", StringComparison.Ordinal));
    }

    [Fact]
    public void ArchiveDestination_AvoidsNameWhoseReceiptExists()
    {
        var destination = ImportFileArchiveDestination.CreateUniquePath(
            _settings.ArtifactZipImport.ResolveProcessedPath(),
            Path.Join(_settings.ArtifactZipImport.ImportPath, "package.zip"),
            new DateTime(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc));
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.WriteAllText(destination + ".receipt.json", "{}");

        var again = ImportFileArchiveDestination.CreateUniquePath(
            _settings.ArtifactZipImport.ResolveProcessedPath(),
            Path.Join(_settings.ArtifactZipImport.ImportPath, "package.zip"),
            new DateTime(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc));

        Assert.NotEqual(destination, again);
    }

    [Theory]
    [InlineData(25.0, "stale", true)]
    [InlineData(null, "missing", true)]
    public async Task OldOrMissingBackup_LogsWarning_AndIsRecordedInReceipt(
        double? ageHours, string expectedStatus, bool expectWarning)
    {
        _settings.ArtifactZipImport.PreflightMode = "Off";
        SeedResolvingAppAndSlot();
        _repository.Backup = new DatabaseBackupStatus(
            WasReadable: true,
            LatestFinish: ageHours.HasValue ? DateTime.UtcNow.AddHours(-ageHours.Value) : null,
            AgeHours: ageHours);

        WritePackage(
            definitionVersion: "1.0.0",
            artifacts: [("sample__sample_app__web-app__site__1.0.0.zip", "backup-content")]);

        await Scan();

        var archived = Assert.Single(ProcessedFiles(), file => file.EndsWith(".zip", StringComparison.Ordinal));
        var receipt = JsonDocument.Parse(File.ReadAllText(archived + ".receipt.json"));
        Assert.Equal(expectedStatus, receipt.RootElement.GetProperty("backup").GetProperty("status").GetString());
        Assert.Equal(
            expectWarning,
            _logger.Messages.Any(message => message.Contains("backup", StringComparison.OrdinalIgnoreCase)
                && message.Contains("24", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task UnreadableBackup_IsRecordedAsNotMeasured_AndDoesNotBlock()
    {
        _settings.ArtifactZipImport.PreflightMode = "Off";
        SeedResolvingAppAndSlot();
        _repository.Backup = new DatabaseBackupStatus(WasReadable: false, LatestFinish: null, AgeHours: null);

        WritePackage(
            definitionVersion: "1.0.0",
            artifacts: [("sample__sample_app__web-app__site__1.0.0.zip", "backup-content")]);

        await Scan();

        var archived = Assert.Single(ProcessedFiles(), file => file.EndsWith(".zip", StringComparison.Ordinal));
        var receipt = JsonDocument.Parse(File.ReadAllText(archived + ".receipt.json"));
        Assert.Equal("not measured", receipt.RootElement.GetProperty("backup").GetProperty("status").GetString());
    }

    [Fact]
    public async Task CancelledImport_LeavesPackageInPlace_AndLogsMovesAlreadyMade()
    {
        _settings.ArtifactZipImport.PreflightMode = "Off";
        SeedResolvingAppAndSlot();
        _repository.QueuePointerMove("omp.AppInstances", Guid.NewGuid().ToString(), null, null, 90, "1.0.0");
        // Discovery sorts "other" before "site": the first artifact moves a pointer,
        // the second one cancels the import.
        _repository.CancelOnRegistrationTarget("site");

        WritePackage(
            definitionVersion: "1.0.0",
            artifacts:
            [
                ("sample__sample_app__web-app__site__1.0.0.zip", "first-content"),
                ("sample__sample_app__web-app__other__1.0.0.zip", "second-content"),
            ]);

        var packagePath = Path.Join(_settings.ArtifactZipImport.ImportPath, "package.zip");
        await Assert.ThrowsAsync<OperationCanceledException>(() => Scan());

        Assert.True(File.Exists(packagePath));
        Assert.Contains(
            _logger.Messages,
            message => message.Contains("omp.AppInstances", StringComparison.Ordinal)
                && message.Contains("cancel", StringComparison.OrdinalIgnoreCase));
    }

    private Task<bool> Scan() => _service.ImportFilesAsync(_settings, CancellationToken.None);

    private void WriteTwoModulePackage()
    {
        var path = Path.Join(_settings.ArtifactZipImport.ImportPath, "package.zip");
        using (var stream = File.Create(path))
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            WriteEntry(archive, "omp-universal-package.json",
                """{ "formatVersion": 1, "packageKey": "test-package", "packageVersion": "9.9.9" }""");
            WriteEntry(archive, "module-definitions/aaa_first.module-definition.json",
                """{ "formatVersion": 1, "moduleKey": "aaa_first", "definitionVersion": "1.0.0", "compatibleArtifacts": [ { "appKey": "aaa_app", "packageType": "web-app", "targetName": "site" } ] }""");
            WriteEntry(archive, "module-definitions/zzz_second.module-definition.json",
                """{ "formatVersion": 1, "moduleKey": "zzz_second", "definitionVersion": "1.0.0", "compatibleArtifacts": [ { "appKey": "zzz_app", "packageType": "web-app", "targetName": "site" } ] }""");
            WriteEntry(archive, "artifacts/aaa_first__aaa_app__web-app__site__1.0.0.zip", BuildArtifactZip("first-content"));
        }

        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(-100));
    }

    private string[] ProcessedFiles() => Directory.GetFiles(_settings.ArtifactZipImport.ResolveProcessedPath());

    private string[] FailedFiles() => Directory.GetFiles(_settings.ArtifactZipImport.ResolveFailedPath());

    private void SeedResolvingAppAndSlot()
    {
        _repository.ResolveApp = (moduleKey, appKey) => new ArtifactZipImportAppDescriptor(7, moduleKey, appKey);
        _repository.Slot = (appId, version, packageType, target)
            => new ArtifactCompatibilitySlot("sample", "1.0.0", "sample_app", packageType, target, null, null, null);
        // No installed definition: the package definition is fresh, so the import stores
        // and applies it instead of reporting a same-version conflict.
        _repository.AppliedDefinitionVersion = null;
    }

    private void SeedStoreWithIdenticalContent(string content)
    {
        // The default relative path for target "site", web-app 1.0.0 is site/web/1.0.0.
        var finalPath = Path.Join(_settings.CentralArtifactRoot, "site", "web", "1.0.0");
        var zipPath = Path.Join(_root, $"seed-{Guid.NewGuid():N}.zip");
        File.WriteAllBytes(zipPath, BuildArtifactZip(content));
        var stagingPath = Path.Join(_root, $"seed-staging-{Guid.NewGuid():N}");
        try
        {
            var extracted = new ArtifactPackageExtractor().Extract(zipPath, stagingPath);
            Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
            if (Directory.Exists(finalPath))
            {
                Directory.Delete(finalPath, recursive: true);
            }

            Directory.Move(extracted.ArtifactContentPath, finalPath);
        }
        finally
        {
            try
            {
                File.Delete(zipPath);
            }
            catch (IOException)
            {
            }

            try
            {
                if (Directory.Exists(stagingPath))
                {
                    Directory.Delete(stagingPath, recursive: true);
                }
            }
            catch (IOException)
            {
            }
        }
    }

    private async Task<(string ArchiveFolder, int Registrations, int Moves)> ImportWithModeAsync(string mode, string root)
    {
        var importPath = Path.Join(root, "import");
        var storePath = Path.Join(root, "store");
        Directory.CreateDirectory(importPath);
        var settings = new HostAgentSettings
        {
            HostKey = "preflight-host",
            CentralArtifactRoot = storePath,
            ArtifactZipImport = new HostAgentArtifactZipImportSettings
            {
                IsEnabled = true,
                ImportPath = importPath,
                MinFileAgeSeconds = 0,
                StableSizeSeconds = 0,
                PreflightMode = mode
            }
        };
        var repository = new PreflightFakeRepository
        {
            ResolveApp = (moduleKey, appKey) => new ArtifactZipImportAppDescriptor(7, moduleKey, appKey),
            Slot = (appId, version, packageType, target) =>
                new ArtifactCompatibilitySlot("sample", "1.0.0", "sample_app", packageType, target, null, null, null),
            AppliedDefinitionVersion = null
        };
        var service = new ArtifactZipImportService(
            new FakeOptionsMonitor<HostAgentSettings> { CurrentValue = settings },
            repository,
            _logger);
        WritePackageTo(
            importPath,
            definitionVersion: "1.0.0",
            artifacts: [("sample__sample_app__web-app__site__1.0.0.zip", "same-content")]);

        await service.ImportFilesAsync(settings, CancellationToken.None);

        var processed = Directory.GetFiles(settings.ArtifactZipImport.ResolveProcessedPath());
        var failed = Directory.GetFiles(settings.ArtifactZipImport.ResolveFailedPath());
        return (
            processed.Length > 0 ? "processed" : failed.Length > 0 ? "failed" : "pending",
            repository.Registrations.Count,
            repository.PointerMoves.Count);
    }

    private void WritePackage(
        string moduleKey = "sample",
        string appKey = "sample_app",
        string definitionVersion = "1.0.0",
        (string FileName, string Content)[]? artifacts = null)
        => WritePackageTo(_settings.ArtifactZipImport.ImportPath, moduleKey, appKey, definitionVersion, artifacts);

    private void WriteArtifactOnlyPackage(params (string FileName, string Content)[] artifacts)
    {
        var path = Path.Join(_settings.ArtifactZipImport.ImportPath, "package.zip");
        using (var stream = File.Create(path))
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            WriteEntry(archive, "omp-universal-package.json",
                """{ "formatVersion": 1, "packageKey": "test-package", "packageVersion": "9.9.9" }""");
            foreach (var (fileName, content) in artifacts)
            {
                WriteEntry(archive, $"artifacts/{fileName}", BuildArtifactZip(content));
            }
        }

        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(-100));
    }

    private void ClearArchives()
    {
        foreach (var directory in new[]
            {
                _settings.ArtifactZipImport.ResolveProcessedPath(),
                _settings.ArtifactZipImport.ResolveFailedPath()
            })
        {
            if (Directory.Exists(directory))
            {
                foreach (var file in Directory.GetFiles(directory))
                {
                    File.Delete(file);
                }
            }
        }
    }

    private static void WritePackageTo(
        string importPath,
        string moduleKey = "sample",
        string appKey = "sample_app",
        string definitionVersion = "1.0.0",
        (string FileName, string Content)[]? artifacts = null)
    {
        var path = Path.Join(importPath, "package.zip");
        using (var stream = File.Create(path))
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            WriteEntry(archive, "omp-universal-package.json",
                """{ "formatVersion": 1, "packageKey": "test-package", "packageVersion": "9.9.9" }""");
            WriteEntry(
                archive,
                $"module-definitions/{moduleKey}.module-definition.json",
                $$"""{ "formatVersion": 1, "moduleKey": "{{moduleKey}}", "definitionVersion": "{{definitionVersion}}", "compatibleArtifacts": [ { "appKey": "{{appKey}}", "packageType": "web-app", "targetName": "site" }, { "appKey": "{{appKey}}", "packageType": "web-app", "targetName": "other" } ] }""");
            foreach (var (fileName, content) in artifacts ?? [])
            {
                WriteEntry(archive, $"artifacts/{fileName}", BuildArtifactZip(content));
            }
        }

        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(-100));
    }

    private static byte[] BuildArtifactZip(string content)
    {
        var payloadRoot = Path.Join(Path.GetTempPath(), "omp-preflight-payload", Guid.NewGuid().ToString("N"));
        var packagePath = Path.Join(Path.GetTempPath(), "omp-preflight-payload", Guid.NewGuid().ToString("N") + ".zip");
        Directory.CreateDirectory(payloadRoot);
        try
        {
            File.WriteAllText(Path.Join(payloadRoot, "content.txt"), content);
            new ArtifactPackageWriter().CreateFromPayloadDirectory(payloadRoot, packagePath, []);
            return File.ReadAllBytes(packagePath);
        }
        finally
        {
            ArtifactImportTestScratch.Delete(payloadRoot);
            try
            {
                if (File.Exists(packagePath))
                {
                    File.Delete(packagePath);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static void WriteEntry(ZipArchive archive, string name, string text)
    {
        using var writer = new StreamWriter(archive.CreateEntry(name).Open());
        writer.Write(text);
    }

    private static void WriteEntry(ZipArchive archive, string name, byte[] bytes)
    {
        using var target = archive.CreateEntry(name).Open();
        target.Write(bytes, 0, bytes.Length);
    }

    private sealed class RecordingLogger : ILogger<ArtifactZipImportService>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }

    private sealed record PreflightFakeArtifact(
        int ArtifactId,
        int AppId,
        string Version,
        string PackageType,
        string TargetName,
        string RelativePath,
        string Sha256);

    private sealed class PreflightFakeRepository : IArtifactZipImportRepository
    {
        public Func<string, string, ArtifactZipImportAppDescriptor?> ResolveApp { get; set; } =
            static (_, _) => null;

        public Func<int, string, string, string, ArtifactCompatibilitySlot> Slot { get; set; } =
            static (appId, version, packageType, target) => throw new NotSupportedException();

        public string? AppliedDefinitionVersion { get; set; }

        public Dictionary<(string ModuleKey, string Version), string> DefinitionShas { get; } = new();

        public List<PreflightFakeArtifact> Identities { get; } = [];

        public List<string> Registrations { get; } = [];

        public List<int> RegisteredArtifactIds { get; } = [];

        public List<ArtifactPointerMove> PointerMoves { get; } = [];

        public DatabaseBackupStatus Backup { get; set; } =
            new(WasReadable: true, LatestFinish: DateTime.UtcNow.AddHours(-1), AgeHours: 1);

        public HashSet<(string ModuleKey, string AppKey)> CreatedApps { get; } = [];

        private readonly Queue<ArtifactPointerMove> _queuedMoves = new();

        private string? _failRegistrationTarget;
        private string? _cancelRegistrationTarget;
        private string? _unexpectedModuleDefinitionKey;

        public void QueuePointerMove(string table, string rowId, int? oldId, string? oldVersion, int newId, string newVersion)
            => _queuedMoves.Enqueue(new ArtifactPointerMove(table, rowId, oldId, oldVersion, newId, newVersion));

        public void FailRegistrationWhenTargetIs(string target) => _failRegistrationTarget = target;

        public void CancelOnRegistrationTarget(string target) => _cancelRegistrationTarget = target;

        public void ThrowUnexpectedOnModuleDefinition(string moduleKey) => _unexpectedModuleDefinitionKey = moduleKey;

        public List<string> PendingDefinitionScripts { get; } = [];

        public bool ThrowOnSqlRepair { get; set; }

        public Task<ArtifactZipImportAppDescriptor?> ResolveArtifactZipImportAppAsync(string moduleKey, string appKey, CancellationToken ct)
            => Task.FromResult(ResolveApp(moduleKey, appKey));

        public Task<ArtifactCompatibilitySlot> RequireCompatibleArtifactSlotAsync(int appId, string version, string packageType, string targetName, CancellationToken ct)
            => Task.FromResult(Slot(appId, version, packageType, targetName));

        public Task<ArtifactZipImportDuplicateInfo?> FindImportedArtifactByIdentityAsync(int appId, string version, string packageType, string targetName, CancellationToken ct)
            => Task.FromResult(Identities
                .Where(a => a.AppId == appId && a.Version == version && a.PackageType == packageType && a.TargetName == targetName)
                .Select(static a => new ArtifactZipImportDuplicateInfo(a.ArtifactId, a.AppId, "app", a.Version, a.PackageType, a.TargetName, a.RelativePath, a.Sha256))
                .FirstOrDefault());

        public Func<string, ArtifactZipImportDuplicateInfo?> ShaDuplicate { get; set; } = _ => null;

        public Task<ArtifactZipImportDuplicateInfo?> FindImportedArtifactBySha256Async(string sha256, int appId, string packageType, CancellationToken ct)
            => Task.FromResult(ShaDuplicate(sha256));

        public Task UpdateImportedArtifactMetadataAsync(int artifactId, string relativePath, string sha256, CancellationToken ct)
            => Task.CompletedTask;

        public Task<ImportedArtifactRegistration?> RegisterImportedArtifactWithConfigurationAsync(
            int appId, string version, string packageType, string targetName, string relativePath,
            string sha256, IReadOnlyList<ArtifactPackageConfigurationFile> configurationFiles,
            bool copyFromContinuitySource, CancellationToken ct)
        {
            if (_cancelRegistrationTarget is not null && string.Equals(targetName, _cancelRegistrationTarget, StringComparison.OrdinalIgnoreCase))
            {
                throw new OperationCanceledException();
            }

            if (_failRegistrationTarget is not null && string.Equals(targetName, _failRegistrationTarget, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Simulated registration failure after earlier writes.");
            }


            Registrations.Add($"{appId}/{version}/{packageType}/{targetName}");
            var artifactId = 90 + Registrations.Count;
            RegisteredArtifactIds.Add(artifactId);
            Identities.Add(new PreflightFakeArtifact(artifactId, appId, version, packageType, targetName, relativePath, sha256));
            return Task.FromResult<ImportedArtifactRegistration?>(new ImportedArtifactRegistration(
                artifactId, configurationFiles.Count, ArtifactConfigurationCarryForwardResult.Empty, null));
        }

        public async Task<(int TemplateAppRowsUpdated, int AppInstanceRowsUpdated, int WorkerInstanceRowsUpdated, int ConfigurationRowsCarried, string? ConfigurationCarryMessage)> ApplyImportedArtifactToMatchingApplicationsAsync(int artifactId, CancellationToken ct)
        {
            var batch = await ApplyWithMovesAsync(artifactId, ct, committedMoves: null);
            return (batch.TemplateAppRowsUpdated, batch.AppInstanceRowsUpdated, batch.WorkerInstanceRowsUpdated, batch.ConfigurationRowsCarried, batch.ConfigurationCarryMessage);
        }

        public Task<ArtifactPointerMoveBatch> ApplyImportedArtifactToMatchingApplicationsWithMovesAsync(int artifactId, CancellationToken ct)
            => ApplyWithMovesAsync(artifactId, ct, committedMoves: null);

        public Task<ArtifactPointerMoveBatch> ApplyImportedArtifactToMatchingApplicationsWithMovesAsync(int artifactId, CancellationToken ct, ICollection<ArtifactPointerMove>? committedMoves)
            => ApplyWithMovesAsync(artifactId, ct, committedMoves);

        public int ConfigurationRowsCarried { get; set; }

        public bool ThrowOnPointerMove { get; set; }

        private Task<ArtifactPointerMoveBatch> ApplyWithMovesAsync(int artifactId, CancellationToken ct, ICollection<ArtifactPointerMove>? committedMoves)
        {
            if (ThrowOnPointerMove)
            {
                throw new InvalidOperationException("Simulated pointer move failure after the configuration carry.");
            }

            var moves = new List<ArtifactPointerMove>();
            var drained = 0;
            while (_queuedMoves.Count > 0)
            {
                var move = _queuedMoves.Dequeue() with { NewArtifactId = artifactId };
                drained++;
                (committedMoves ?? moves).Add(move);
                PointerMoves.Add(move);
            }

            return Task.FromResult(committedMoves is null
                ? new ArtifactPointerMoveBatch(0, drained, 0, ConfigurationRowsCarried, null, moves)
                : new ArtifactPointerMoveBatch(0, drained, 0, ConfigurationRowsCarried, null, []));
        }

        public Task<int> ApplyImportedHostAgentArtifactToCurrentHostAsync(int artifactId, string hostKey, string? serviceNamePrefix, string? installRoot, CancellationToken ct)
            => Task.FromResult(HostAgentDesiredRows);

        /// <summary>
        /// Desired-state rows the host-agent apply reports without recording a pointer
        /// move: the prefix/install-root/IsEnabled-only change, which the import must
        /// still count as a write.
        /// </summary>
        public int HostAgentDesiredRows { get; set; }

        public Task<ArtifactPointerMoveBatch> ApplyImportedHostAgentArtifactToCurrentHostWithMovesAsync(int artifactId, string hostKey, string? serviceNamePrefix, string? installRoot, CancellationToken ct)
            => Task.FromResult(new ArtifactPointerMoveBatch(HostAgentDesiredRows, 0, 0, 0, null, []));

        public async Task<ArtifactPointerMoveBatch> ApplyImportedHostAgentArtifactToCurrentHostWithMovesAsync(int artifactId, string hostKey, string? serviceNamePrefix, string? installRoot, CancellationToken ct, ICollection<ArtifactPointerMove>? committedMoves)
        {
            var batch = await ApplyImportedHostAgentArtifactToCurrentHostWithMovesAsync(artifactId, hostKey, serviceNamePrefix, installRoot, ct);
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

        public Task<(int TemplateAppRowsUpdated, int AppInstanceRowsUpdated, int WorkerInstanceRowsUpdated, int ConfigurationRowsCarried, string? ConfigurationCarryMessage)> ApplyLatestModuleArtifactsAsync(string moduleKey, CancellationToken ct)
            => Task.FromResult((0, 0, 0, 0, (string?)null));

        public Task<ArtifactPointerMoveBatch> ApplyLatestModuleArtifactsWithMovesAsync(string moduleKey, CancellationToken ct)
            => Task.FromResult(new ArtifactPointerMoveBatch(0, 0, 0, 0, null, []));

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

        public Task<ModuleDefinitionSaveResult> SaveImportedModuleDefinitionAsync(ModuleDefinitionImportDocument input, bool replaceExisting, CancellationToken ct)
        {
            if (_unexpectedModuleDefinitionKey is not null
                && string.Equals(input.ModuleKey, _unexpectedModuleDefinitionKey, StringComparison.OrdinalIgnoreCase))
            {
                // Not an expected import failure: escapes ImportUniversalModulePackageZipAsync
                // to the outer catch blocks in ImportOneAsync, like a real bug would.
                throw new ArgumentException("Simulated unexpected failure after earlier writes.");
            }

            var hadExisting = DefinitionShas.TryGetValue((input.ModuleKey, input.DefinitionVersion), out var existing);
            if (hadExisting
                && !string.Equals(existing, input.DefinitionSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "A module definition with the same module key and version already exists, but the imported JSON is different. Use a new definition version for unattended HostAgent folder imports.");
            }

            // The real repository reports an identical re-save as WasIdentical, which is
            // what lets a repair failure after an identical save surface as a write.
            var wasIdentical = hadExisting
                && string.Equals(existing, input.DefinitionSha256, StringComparison.OrdinalIgnoreCase);
            DefinitionShas[(input.ModuleKey, input.DefinitionVersion)] = input.DefinitionSha256;
            foreach (var compatible in input.CompatibleArtifacts)
            {
                CreatedApps.Add((input.ModuleKey, compatible.AppKey));
            }

            return Task.FromResult(new ModuleDefinitionSaveResult(1, Created: !hadExisting, Replaced: false, WasIdentical: wasIdentical));
        }

        public Task<string?> GetAppliedModuleDefinitionVersionAsync(string moduleKey, CancellationToken ct)
            => Task.FromResult(AppliedDefinitionVersion);

        public Task<string?> FindModuleDefinitionDocumentShaAsync(string moduleKey, string definitionVersion, CancellationToken ct)
            => Task.FromResult(DefinitionShas.TryGetValue((moduleKey, definitionVersion), out var sha) ? sha : null);

        public Task<string?> FindHostConfigurationDocumentShaAsync(string hostKey, string configurationVersion, CancellationToken ct)
            => Task.FromResult<string?>(null);

        public Task<string?> FindConfigOverlayDocumentShaAsync(string overlayKey, string hostKey, string overlayVersion, CancellationToken ct)
            => Task.FromResult<string?>(null);

        public Task<DatabaseBackupStatus> GetLatestFullDatabaseBackupStatusAsync(CancellationToken ct)
            => Task.FromResult(Backup);

        public Task<WorkerHostVersionState> GetSelectedAndProvisionedWorkerHostVersionsAsync(string hostKey, string componentKey, CancellationToken cancellationToken)
            => Task.FromResult(new WorkerHostVersionState(null, null));

        public Task<ArtifactContentHashGap> GetArtifactContentHashGapAsync(CancellationToken ct)
            => Task.FromResult(new ArtifactContentHashGap(0, 0, 0, []));

        public Task<int> ExecuteImportedModuleDefinitionSqlRepairsAsync(int moduleDefinitionDocumentId, CancellationToken ct)
        {
            if (ThrowOnSqlRepair)
            {
                throw new InvalidOperationException("Simulated definition SQL failure after the definition was saved.");
            }

            return Task.FromResult(0);
        }

        public Task<int> ExecuteImportedModuleDefinitionSqlRepairsAsync(int moduleDefinitionDocumentId, IReadOnlySet<string>? scriptKeysToRepair, CancellationToken ct, SqlConnection conn)
        {
            if (ThrowOnSqlRepair)
            {
                throw new InvalidOperationException("Simulated definition SQL failure after the definition was saved.");
            }

            return Task.FromResult(0);
        }

        public Task<bool> ApplyImportedModuleDefinitionAsync(int moduleDefinitionDocumentId, CancellationToken ct)
            => Task.FromResult(true);

        public Task<ModuleDefinitionSqlRepairScope> BeginModuleDefinitionSqlRepairAsync(CancellationToken ct)
            => Task.FromResult(new ModuleDefinitionSqlRepairScope(new SqlConnection()));

        public Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> GetMissingRequiredObjectsByScriptKeyAsync(string definitionJson, CancellationToken ct)
            => Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<string>>>(new Dictionary<string, IReadOnlyList<string>>());

        public Task<IReadOnlyList<string>> GetPendingDefinitionScriptsAsync(int documentId, SqlConnection conn, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<string>>(PendingDefinitionScripts.ToArray());

        public Task<int> InsertMissingPortalAppEntriesAsync(CancellationToken ct, Action<int>? onAttempt = null)
            => Task.FromResult(0);

        public Task<(int ReplacedCount, ArtifactConfigurationCarryForwardResult CarryForward)> ReplaceArtifactConfigurationFilesResumingCarryForwardAsync(
            int artifactId, IReadOnlyList<ArtifactPackageConfigurationFile> configurationFiles, CancellationToken ct)
            => Task.FromResult((0, ArtifactConfigurationCarryForwardResult.Empty));

        public Task<ArtifactConfigurationContinuityCopyResult?> CopyConfigurationFilesFromContinuitySourceIfEmptyAsync(int artifactId, CancellationToken ct)
            => Task.FromResult<ArtifactConfigurationContinuityCopyResult?>(null);

        public Task<(int DocumentId, bool Created, bool Replaced, bool WasIdentical)> SaveImportedHostConfigurationAsync(PortableHostConfigurationDocument input, bool replaceExisting, CancellationToken ct)
            => Task.FromResult((1, true, false, false));

        public Task<(int DocumentId, bool Created, bool Replaced, bool WasIdentical)> SaveImportedConfigOverlayAsync(PortableConfigOverlayDocument input, bool replaceExisting, CancellationToken ct)
            => Task.FromResult((1, true, false, false));

        public Task<(int CreatedCount, int UpdatedCount, int SkippedCount, int PermissionRowCount)> SaveImportedDashboardWidgetsAsync(PortableDashboardWidgetPackage input, CancellationToken ct)
            => Task.FromResult((0, 0, 0, 0));

        public Task<int> RecordDashboardWidgetImportFindingsAsync(IReadOnlyCollection<string> importedWidgetKeys, IReadOnlyCollection<PortableDashboardWidgetSkip> skippedWidgets, string sourceName, CancellationToken ct)
            => Task.FromResult(0);

        public Task<(int DataDocumentCount, int InsertedBinaryDataCount, int ReusedBinaryDataCount, int EnabledStateUpdatedCount)> SaveImportedWidgetRuntimeDataAsync(PortableWidgetRuntimeDataPackage input, CancellationToken ct)
            => Task.FromResult((0, 0, 0, 0));
    }
}
