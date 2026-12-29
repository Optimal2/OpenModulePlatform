using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using OpenModulePlatform.Artifacts;
using OpenModulePlatform.Portal.Options;
using OpenModulePlatform.Portal.Pages.Admin;
using OpenModulePlatform.Portal.Services;
using OpenModulePlatform.Portal.Tests.Services;
using OpenModulePlatform.TestSupport;
using SharedSqlConnectionFactory = OpenModulePlatform.Web.Shared.Services.SqlConnectionFactory;

namespace OpenModulePlatform.Portal.Tests.Pages;

/// <summary>
/// The artifact upload must refuse a file that names another package than the form, and must
/// keep the stored payload and the registered hash together when a replacement fails.
/// </summary>
public sealed class ArtifactUploadServerChecksTests(ArtifactUploadServerChecksTestFixture fixture)
    : IClassFixture<ArtifactUploadServerChecksTestFixture>
{
    private const string RejectTrigger = "omp.TR_test_Artifacts_Reject";

    private static readonly string OldHash = new('a', 64);

    [Theory]
    [InlineData("other-module__{app}__web-app__site__1.0.0.zip")]
    [InlineData("{module}__other-app__web-app__site__1.0.0.zip")]
    [InlineData("{module}__{app}__service-app__site__1.0.0.zip")]
    [InlineData("{module}__{app}__web-app__other-site__1.0.0.zip")]
    [InlineData("{module}__{app}__web-app__site__2.0.0.zip")]
    public async Task FileNameThatNamesAnotherPackageIsRefused(string fileName)
    {
        using var upload = await CreateUploadAsync(fileName);

        var result = await upload.Model.OnPost(CancellationToken.None);

        Assert.IsType<PageResult>(result);
        Assert.Single(upload.Model.ModelState[nameof(ArtifactUploadModel.InputModel.ZipFile)]!.Errors);
        Assert.Equal("old payload", await File.ReadAllTextAsync(upload.StoredFile));
        Assert.Equal(OldHash, await ReadHashAsync(upload.ArtifactId));
    }

    [Theory]
    [InlineData("package.zip")]
    [InlineData("{module}__{app}__web-app__site__1.0.0.zip")]
    [InlineData("{module}__{app}__web-app__site__2.0.0 (1).zip")]
    public async Task FileNameWithoutMetadataOrWithMatchingMetadataIsAccepted(string fileName)
    {
        using var upload = await CreateUploadAsync(fileName);

        var result = await upload.Model.OnPost(CancellationToken.None);

        Assert.IsType<RedirectToPageResult>(result);
        Assert.Equal("new payload", await File.ReadAllTextAsync(upload.StoredFile));
        Assert.NotEqual(OldHash, await ReadHashAsync(upload.ArtifactId));
    }

    [Fact]
    public async Task BlankFieldsAreFilledFromTheFileName()
    {
        using var upload = await CreateUploadAsync("{module}__{app}__web-app__site__1.0.0.zip");
        ClearField(nameof(ArtifactUploadModel.InputModel.AppId));
        ClearField(nameof(ArtifactUploadModel.InputModel.TargetName));
        ClearField(nameof(ArtifactUploadModel.InputModel.Version));
        upload.Model.Input.AppId = 0;
        upload.Model.Input.TargetName = null;
        upload.Model.Input.Version = string.Empty;

        var result = await upload.Model.OnPost(CancellationToken.None);

        Assert.IsType<RedirectToPageResult>(result);
        Assert.Equal("new payload", await File.ReadAllTextAsync(upload.StoredFile));

        // Model binding leaves this entry for a required field that was posted blank.
        void ClearField(string name)
            => upload.Model.ModelState.AddModelError("Input." + name, "The field is required.");
    }

    [Fact]
    public async Task AFileNameValueThatIsTooLongIsRefused()
    {
        var version = "1.0.0-" + new string('a', 60);
        using var upload = await CreateUploadAsync("{module}__{app}__web-app__site__" + version + ".zip");
        upload.Model.Input.Version = string.Empty;

        var result = await upload.Model.OnPost(CancellationToken.None);

        Assert.IsType<PageResult>(result);
        Assert.Single(upload.Model.ModelState["Input.Version"]!.Errors);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RequestCancelledDuringTheSaveKeepsPayloadAndHashTogether(bool saveFails)
    {
        using var upload = await CreateUploadAsync("package.zip");
        try
        {
            if (saveFails)
            {
                await CreateRejectTriggerAsync();
            }

            await using var blocker = new SqlConnection(fixture.ConnectionString);
            await blocker.OpenAsync();
            await using var hold = (SqlTransaction)await blocker.BeginTransactionAsync();
            await LockArtifactAsync(blocker, hold, upload.ArtifactId);
            using var request = new CancellationTokenSource();
            var post = upload.Model.OnPost(request.Token);
            await WaitForSaveAsync(upload, post);

            await request.CancelAsync();
            await hold.RollbackAsync();
            var result = await post;

            if (saveFails)
            {
                Assert.IsType<PageResult>(result);
                Assert.Equal("old payload", await File.ReadAllTextAsync(upload.StoredFile));
                Assert.Equal(OldHash, await ReadHashAsync(upload.ArtifactId));
            }
            else
            {
                Assert.IsType<RedirectToPageResult>(result);
                Assert.Equal("new payload", await File.ReadAllTextAsync(upload.StoredFile));
                Assert.NotEqual(OldHash, await ReadHashAsync(upload.ArtifactId));
            }

            Assert.Empty(Directory.EnumerateFileSystemEntries(upload.StagingRoot));
        }
        finally
        {
            await DropRejectTriggerAsync();
        }
    }

    [Fact]
    public async Task FailedRestoreNamesTheRetainedBackup()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // An open file only blocks a delete on Windows.
        }

        using var upload = await CreateUploadAsync("package.zip");
        try
        {
            await CreateRejectTriggerAsync();
            await using var blocker = new SqlConnection(fixture.ConnectionString);
            await blocker.OpenAsync();
            await using var hold = (SqlTransaction)await blocker.BeginTransactionAsync();
            await LockArtifactAsync(blocker, hold, upload.ArtifactId);
            var post = upload.Model.OnPost(CancellationToken.None);
            await WaitForSaveAsync(upload, post);

            await using (new FileStream(upload.StoredFile, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                await hold.RollbackAsync();
                Assert.IsType<PageResult>(await post);
            }

            var backup = Assert.Single(Directory.GetDirectories(upload.StagingRoot, "artifact-backup-*"));
            Assert.Equal("old payload", await File.ReadAllTextAsync(Path.Join(backup, "app.txt")));
            Assert.Contains(
                upload.Model.ModelState[string.Empty]!.Errors,
                error => error.ErrorMessage.Contains(Path.GetFileName(backup), StringComparison.Ordinal));
        }
        finally
        {
            await DropRejectTriggerAsync();
        }
    }

    [Theory]
    [InlineData("1.0.0")]
    [InlineData("2.0.0")]
    public async Task ConfigurationFileKeptWithoutABaselineIsNamedInTheStatus(string uploadedVersion)
    {
        const string configurationPath = "appsettings.Site.json";
        using var upload = await CreateUploadAsync(
            "package.zip",
            new ArtifactPackageConfigurationFile(configurationPath, "{}"));
        await ExecuteAsync(
            """
            INSERT INTO omp.ArtifactConfigurationFiles (ArtifactId, RelativePath, FileContent, PackageFileContent, IsEnabled)
            VALUES (@id, @path, N'{ "Theme": "site" }', NULL, 1);
            """,
            new SqlParameter("@id", upload.ArtifactId),
            new SqlParameter("@path", configurationPath));
        upload.Model.Input.Version = uploadedVersion;
        upload.Model.Input.RelativePath += "-next";

        var result = await upload.Model.OnPost(CancellationToken.None);

        Assert.IsType<RedirectToPageResult>(result);
        Assert.Contains(configurationPath, upload.Model.StatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void AppEditFormPostsTheDesiredArtifactItWasOpenedWith()
    {
        var page = OmpRepositoryFiles.ReadRepositoryTextFile(
            "OpenModulePlatform.Portal", "Pages", "Admin", "InstanceTemplateAppEdit.cshtml");
        var editForm = page[..page.IndexOf("</form>", StringComparison.Ordinal)];

        Assert.Contains(
            "<input type=\"hidden\" asp-for=\"Input.LoadedDesiredArtifactId\" />",
            editForm,
            StringComparison.Ordinal);
    }

    private async Task<Upload> CreateUploadAsync(
        string fileNamePattern,
        params ArtifactPackageConfigurationFile[] configurationFiles)
    {
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var moduleKey = "upload-module-" + suffix;
        var appKey = "upload-app-" + suffix;
        var relativePath = $"site-{suffix}/web/1.0.0";
        var moduleId = await fixture.InsertModuleAsync(moduleKey);
        var appId = await fixture.InsertAppAsync(moduleId, appKey);
        var artifactId = await ScalarAsync<int>(
            """
            UPDATE omp.Apps SET AppType = N'WebApp' WHERE AppId = @appId;
            INSERT INTO omp.ModuleDefinitionDocuments
                (ModuleKey, DefinitionVersion, DefinitionJson, DefinitionSha256, IsApplied, AppliedUtc)
            VALUES (@moduleKey, N'1.0.0', N'{}', N'test', 1, SYSUTCDATETIME());
            INSERT INTO omp.ModuleDefinitionArtifactCompatibility
                (ModuleDefinitionDocumentId, AppKey, PackageType, TargetName)
            VALUES (CAST(SCOPE_IDENTITY() AS int), @appKey, N'web-app', N'site');
            INSERT INTO omp.Artifacts (AppId, Version, PackageType, TargetName, RelativePath, Sha256)
            VALUES (@appId, N'1.0.0', N'web-app', N'site', @path, @sha256);
            SELECT CAST(SCOPE_IDENTITY() AS int);
            """,
            new SqlParameter("@appId", appId),
            new SqlParameter("@moduleKey", moduleKey),
            new SqlParameter("@appKey", appKey),
            new SqlParameter("@path", relativePath),
            new SqlParameter("@sha256", OldHash));

        var root = Path.Join(Path.GetTempPath(), "omp-artifact-upload-" + suffix);
        var storeRoot = Path.Join(root, "store");
        var storedFile = Path.Join(storeRoot, relativePath, "app.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(storedFile)!);
        await File.WriteAllTextAsync(storedFile, "old payload");

        var payload = Path.Join(root, "payload");
        Directory.CreateDirectory(payload);
        await File.WriteAllTextAsync(Path.Join(payload, "app.txt"), "new payload");
        // The tests share a database, and a new version may not repeat the content of another app.
        await File.WriteAllTextAsync(Path.Join(payload, "id.txt"), suffix);
        var packagePath = Path.Join(root, "package.zip");
        new ArtifactPackageWriter().CreateFromPayloadDirectory(payload, packagePath, configurationFiles);

        var fileName = fileNamePattern
            .Replace("{module}", moduleKey, StringComparison.Ordinal)
            .Replace("{app}", appKey, StringComparison.Ordinal);
        var package = File.OpenRead(packagePath);
        var model = PageHandlerHarness.Prepare(new ArtifactUploadModel(
            PageHandlerHarness.AnonymousOptions(),
            null!,
            CreateRepository(),
            Microsoft.Extensions.Options.Options.Create(new ArtifactUploadOptions { ArtifactStoreRoot = storeRoot })));
        model.Input = new ArtifactUploadModel.InputModel
        {
            AppId = appId,
            Version = "1.0.0",
            PackageType = "web-app",
            TargetName = "site",
            RelativePath = relativePath,
            ZipFile = new FormFile(package, 0, package.Length, "ZipFile", fileName),
            ReplaceExistingArtifact = true,
            UseArtifactImmediately = false
        };

        return new Upload(root, package, model, artifactId, storedFile, Path.Join(storeRoot, ".portal-upload-staging"));
    }

    private OmpAdminRepository CreateRepository()
        => new(new SharedSqlConnectionFactory(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:OmpDb"] = fixture.ConnectionString
            })
            .Build()));

    // An update lock lets the page read the artifact row but holds back its save.
    private static async Task LockArtifactAsync(SqlConnection conn, SqlTransaction tx, int artifactId)
    {
        await using var cmd = new SqlCommand(
            "SELECT ArtifactId FROM omp.Artifacts WITH (UPDLOCK) WHERE ArtifactId = @id;",
            conn,
            tx);
        cmd.Parameters.Add(new SqlParameter("@id", artifactId));
        await cmd.ExecuteScalarAsync();
    }

    // The save follows directly after the new payload has replaced the one in the backup.
    private static async Task WaitForSaveAsync(Upload upload, Task post)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!Directory.Exists(upload.StagingRoot)
            || Directory.GetDirectories(upload.StagingRoot, "artifact-backup-*").Length == 0
            || !File.Exists(upload.StoredFile))
        {
            Assert.False(post.IsCompleted, "The upload ended before the artifact was saved.");
            await Task.Delay(20, timeout.Token);
        }
    }

    private Task CreateRejectTriggerAsync()
        => ExecuteAsync(
            $"CREATE TRIGGER {RejectTrigger} ON omp.Artifacts AFTER UPDATE AS "
            + "BEGIN THROW 51998, N'Rejected by the test.', 1; END;");

    private Task DropRejectTriggerAsync()
        => ExecuteAsync($"DROP TRIGGER IF EXISTS {RejectTrigger};");

    private Task<string> ReadHashAsync(int artifactId)
        => ScalarAsync<string>(
            "SELECT Sha256 FROM omp.Artifacts WHERE ArtifactId = @id;",
            new SqlParameter("@id", artifactId));

    private async Task ExecuteAsync(string sql, params SqlParameter[] parameters)
    {
        await using var conn = new SqlConnection(fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddRange(parameters);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<T> ScalarAsync<T>(string sql, params SqlParameter[] parameters)
    {
        await using var conn = new SqlConnection(fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddRange(parameters);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }

    private sealed record Upload(
        string Root,
        FileStream Package,
        ArtifactUploadModel Model,
        int ArtifactId,
        string StoredFile,
        string StagingRoot) : IDisposable
    {
        public void Dispose()
        {
            Package.Dispose();
            Directory.Delete(Root, recursive: true);
        }
    }
}

public sealed class ArtifactUploadServerChecksTestFixture : TemplateMaterializationTestFixture
{
    public ArtifactUploadServerChecksTestFixture()
        : base("ArtifactUploadServerChecks")
    {
    }
}
