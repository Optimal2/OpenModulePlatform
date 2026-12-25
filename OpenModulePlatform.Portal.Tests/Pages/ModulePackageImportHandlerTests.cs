using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using OpenModulePlatform.Portal.Options;
using OpenModulePlatform.Portal.Pages.Admin;
using OpenModulePlatform.Portal.Services;
using OpenModulePlatform.Portal.Tests.Services;
using OpenModulePlatform.TestSupport;
using OpenModulePlatform.Web.Shared.ActivityLog;
using OpenModulePlatform.Web.Shared.Services;

namespace OpenModulePlatform.Portal.Tests.Pages;

public sealed class ModulePackageImportHandlerFixture : PortalScriptsTestDatabase
{
    public ModulePackageImportHandlerFixture()
        : base("PackageImportHandler")
    {
    }
}

/// <summary>The import and export handlers of the module package page.</summary>
public sealed class ModulePackageImportHandlerTests : IClassFixture<ModulePackageImportHandlerFixture>, IDisposable
{
    private readonly ModulePackageImportHandlerFixture _database;
    private readonly string _workRoot = Path.Join(Path.GetTempPath(), "omp-portal-import-handler-" + Guid.NewGuid().ToString("N"));
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());

    public ModulePackageImportHandlerTests(ModulePackageImportHandlerFixture database)
    {
        _database = database;
        Directory.CreateDirectory(_workRoot);
    }

    public void Dispose()
    {
        _cache.Dispose();
        Directory.Delete(_workRoot, recursive: true);
    }

    [WindowsFact]
    public Task SeveralUnusableFiles_AreAllReported()
        => PageHandlerHarness.InEnglishAsync(async () =>
        {
            var model = CreateModel(UnusedFactory());
            model.UniversalUploadInput.PackageFiles =
            [
                new StubFormFile("first.txt"),
                new StubFormFile("second.txt")
            ];

            var result = await model.OnPostImportUniversal(CancellationToken.None);

            Assert.IsType<RedirectToPageResult>(result);
            Assert.Contains("first.txt", model.StatusMessage, StringComparison.Ordinal);
            Assert.Contains("second.txt", model.StatusMessage, StringComparison.Ordinal);
        });

    [WindowsFact]
    public Task ACancelledRequest_DoesNotStopTheImport()
        => PageHandlerHarness.InEnglishAsync(async () =>
        {
            using var request = new CancellationTokenSource();
            var model = CreateModel(UnusedFactory());
            model.UniversalUploadInput.PackageFiles =
            [
                new StubFormFile("first.zip", request.Cancel),
                new StubFormFile("second.zip")
            ];

            var result = await model.OnPostImportUniversal(request.Token);

            Assert.True(request.IsCancellationRequested);
            Assert.IsType<RedirectToPageResult>(result);
            Assert.Contains("first.zip", model.StatusMessage, StringComparison.Ordinal);
            Assert.Contains("second.zip", model.StatusMessage, StringComparison.Ordinal);
        });

    [WindowsFact]
    public async Task AnApplicationShutdown_StopsTheImport()
    {
        using var lifetime = new StubApplicationLifetime();
        lifetime.StopApplication();
        var model = CreateModel(UnusedFactory(), lifetime);
        model.UniversalUploadInput.PackageFiles = [new StubFormFile("first.zip")];

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => model.OnPostImportUniversal(CancellationToken.None));
    }

    [Fact]
    public void ExportForm_IsPostedAndKeepsTheSelections()
    {
        var markup = OmpRepositoryFiles.ReadRepositoryTextFile(
            "OpenModulePlatform.Portal", "Pages", "Admin", "ModulePackageImport.cshtml");

        Assert.Contains("<form method=\"post\" asp-page-handler=\"ExportUniversal\"", markup, StringComparison.Ordinal);
        Assert.Null(typeof(ModulePackageImportModel).GetMethod("OnGetExportUniversal"));
        foreach (var selection in new[]
                 {
                     "ModuleKeys", "ArtifactIds", "HostConfigurationDocumentIds", "ConfigOverlayDocumentIds", "WidgetIds"
                 })
        {
            Assert.Contains($"checked=\"@Model.UniversalExportInput.{selection}.Contains(", markup, StringComparison.Ordinal);
        }
    }

    [Fact]
    public Task AFailedExport_ShowsTheErrorOnThePageWithTheSelections()
        => PageHandlerHarness.InEnglishAsync(async () =>
        {
            // The export reads the widget columns that this later Portal script adds.
            await _database.RunPortalScriptAsync("5-ensure-dashboard-widgets.sql");
            var model = CreateModel(_database.CreateConnectionFactory());
            model.UniversalExportInput.ModuleKeys = ["missing_module"];

            var result = await model.OnPostExportUniversal(CancellationToken.None);

            Assert.IsType<PageResult>(result);
            Assert.Equal("export-universal", model.ActivePanel);
            var error = Assert.Single(model.ModelState[string.Empty]!.Errors);
            Assert.Contains("missing_module", error.ErrorMessage, StringComparison.Ordinal);
            Assert.Equal("missing_module", Assert.Single(model.UniversalExportInput.ModuleKeys));
        });

    [Fact]
    public Task OmittedArtifacts_AreNamedWithinTheMessageLimit()
        => PageHandlerHarness.InEnglishAsync(() =>
        {
            var model = CreateModel(UnusedFactory());

            var one = model.BuildOmittedArtifactsStatus(["example/web 1.0.0 (web-app, site)"]);
            var many = model.BuildOmittedArtifactsStatus(
                Enumerable.Range(1, 200).Select(static index => $"example/web 1.0.{index} (web-app, site)").ToArray());

            Assert.Contains("example/web 1.0.0 (web-app, site)", one, StringComparison.Ordinal);
            Assert.True(many.Length <= 1800, $"The status text has {many.Length} characters.");
            return Task.CompletedTask;
        });

    [Theory]
    [InlineData("omp_schema_late", "Late", "Applied", "Schema drift healed")]
    [InlineData("omp_schema_never", "Never", "Failed", "Schema repair INCOMPLETE")]
    public async Task RequiredObjects_AreMeasuredAfterEveryScriptHasRun(
        string moduleKey,
        string requiredTable,
        string expectedStatus,
        string expectedText)
    {
        // The required table names the first script as its source, but only the second script,
        // which runs afterwards, creates a table: the one named Late.
        var definition = new JsonObject
        {
            ["moduleKey"] = moduleKey,
            ["definitionVersion"] = "1.0.0",
            ["formatVersion"] = 1,
            ["module"] = new JsonObject
            {
                ["displayName"] = "Example module",
                ["moduleType"] = "WebAppModule",
                ["schemaName"] = moduleKey
            },
            ["sqlScripts"] = new JsonArray(
                Script("setup-first", 10, $"IF SCHEMA_ID(N'{moduleKey}') IS NULL EXEC(N'CREATE SCHEMA [{moduleKey}]');"),
                Script("setup-second", 20, $"IF OBJECT_ID(N'{moduleKey}.Late', N'U') IS NULL CREATE TABLE [{moduleKey}].[Late] ([Id] int NOT NULL PRIMARY KEY);")),
            ["integrity"] = new JsonObject
            {
                ["requiredTables"] = new JsonArray(new JsonObject
                {
                    ["schema"] = moduleKey,
                    ["name"] = requiredTable,
                    ["source"] = "setup-first"
                })
            }
        };
        var packagePath = Path.Join(_workRoot, $"{moduleKey}.zip");
        using (var archive = ZipFile.Open(packagePath, ZipArchiveMode.Create))
        {
            WriteEntry(archive, "omp-universal-package.json",
                """{"formatVersion":1,"packageKey":"schema-measurement","packageVersion":"1.0.0"}""");
            WriteEntry(archive, $"module-definitions/{moduleKey}.module-definition.json", definition.ToJsonString());
        }

        await using var stream = File.OpenRead(packagePath);
        var result = await CreateService(_database.CreateConnectionFactory()).ImportUniversalPackageUploadAsync(
            new FormFile(stream, 0, stream.Length, "packageFile", Path.GetFileName(packagePath)),
            new PortableModulePackageImportOptions(
                ApplyModuleDefinition: true,
                ExecuteSqlRepairs: true,
                AllowTemporaryIncompatibleArtifacts: false,
                ReplaceExistingModuleDefinition: false,
                ReplaceExistingArtifacts: false,
                ReplaceExistingDashboardWidgets: false,
                CopyConfigurationFilesFromPreviousVersion: true,
                UseArtifactsImmediately: true),
            replaceExistingConfigObjects: false,
            CancellationToken.None);

        var item = Assert.Single(result.Items);
        Assert.Equal(expectedStatus, item.Status);
        Assert.Contains(expectedText, item.Message, StringComparison.Ordinal);
        Assert.Contains($"table {moduleKey}.{requiredTable}", item.Message, StringComparison.Ordinal);
    }

    private static JsonObject Script(string key, int order, string sql)
        => new()
        {
            ["key"] = key,
            ["phase"] = "setup",
            ["order"] = order,
            ["execution"] = "idempotent",
            ["inlineSql"] = sql
        };

    private static void WriteEntry(ZipArchive archive, string name, string content)
    {
        using var writer = new StreamWriter(archive.CreateEntry(name).Open(), new UTF8Encoding(false));
        writer.Write(content);
    }

    /// <summary>For handlers that finish before they need the database.</summary>
    private static SqlConnectionFactory UnusedFactory()
        => new(new ConfigurationBuilder().AddInMemoryCollection().Build());

    private PortableModulePackageService CreateService(SqlConnectionFactory factory)
        => new(
            new OmpAdminRepository(factory),
            Microsoft.Extensions.Options.Options.Create(new ArtifactUploadOptions { ArtifactStoreRoot = _workRoot }),
            new PortalDashboardWidgetPackageService(factory),
            new PortalWidgetRuntimeDataPackageService(factory),
            NullLogger<PortableModulePackageService>.Instance);

    private ModulePackageImportModel CreateModel(
        SqlConnectionFactory factory,
        IHostApplicationLifetime? lifetime = null)
        => PageHandlerHarness.Prepare(new ModulePackageImportModel(
            PageHandlerHarness.AnonymousOptions(),
            null!,
            new OmpAdminRepository(factory),
            CreateService(factory),
            new PortalDashboardWidgetPackageService(factory),
            null!,
            new PortalDeploymentLockService(
                new StubHostEnvironment(_workRoot),
                NullLogger<PortalDeploymentLockService>.Instance),
            _cache,
            PageHandlerHarness.PortalLocalizer(),
            new ActivityLogWriter(
                factory,
                new ActivityLogOptions { SchemaName = "omp_portal", ModuleKey = "omp_portal", AppKey = "omp_portal" },
                NullLogger<ActivityLogWriter>.Instance),
            lifetime));

    /// <summary>An upload whose content is not a zip file.</summary>
    private sealed class StubFormFile(string fileName, Action? onOpen = null) : IFormFile
    {
        private readonly byte[] _content = Encoding.UTF8.GetBytes("not a package");

        public string ContentType => "application/octet-stream";

        public string ContentDisposition => string.Empty;

        public IHeaderDictionary Headers { get; } = new HeaderDictionary();

        public long Length => _content.Length;

        public string Name => "packageFile";

        public string FileName => fileName;

        public void CopyTo(Stream target) => target.Write(_content);

        public Task CopyToAsync(Stream target, CancellationToken cancellationToken = default)
            => target.WriteAsync(_content, cancellationToken).AsTask();

        public Stream OpenReadStream()
        {
            onOpen?.Invoke();
            return new MemoryStream(_content, writable: false);
        }
    }

    private sealed class StubApplicationLifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource _stopping = new();

        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => _stopping.Token;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication() => _stopping.Cancel();

        public void Dispose() => _stopping.Dispose();
    }

    private sealed class StubHostEnvironment(string contentRootPath) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";

        public string ApplicationName { get; set; } = "OpenModulePlatform.Portal.Tests";

        public string ContentRootPath { get; set; } = contentRootPath;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
