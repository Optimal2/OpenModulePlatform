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
using SharedSqlConnectionFactory = OpenModulePlatform.Web.Shared.Services.SqlConnectionFactory;

namespace OpenModulePlatform.Portal.Tests.Pages;

/// <summary>
/// The admin forms that write desired state must not undo a newer artifact choice, split a
/// module instance in two or leave the artifact store out of step with the registered hash.
/// </summary>
public sealed class AdminDesiredStateEditTests(AdminDesiredStateEditTestFixture fixture)
    : IClassFixture<AdminDesiredStateEditTestFixture>
{
    private static readonly string OldHash = new('a', 64);

    [Fact]
    public async Task AppEditRejectsAFormOpenedBeforeTheDesiredArtifactMoved()
    {
        var data = await CreateDesiredAppAsync("stale");
        var loaded = await LoadAppEditAsync(data.RowId);
        await SetDesiredArtifactAsync(data.RowId, data.NewArtifactId);

        var post = CreateAppEdit();
        post.Input = loaded.Input;
        post.Input.DisplayName = "Renamed";
        var result = await post.OnPost(CancellationToken.None);

        Assert.IsType<PageResult>(result);
        Assert.Single(post.ModelState[nameof(InstanceTemplateAppEditModel.InputModel.DesiredArtifactId)]!.Errors);
        Assert.Equal(data.NewArtifactId, await ReadDesiredArtifactAsync(data.RowId));
    }

    [Fact]
    public async Task AppEditSavesWhenTheDesiredArtifactIsUnchanged()
    {
        var data = await CreateDesiredAppAsync("fresh");
        var loaded = await LoadAppEditAsync(data.RowId);

        var post = CreateAppEdit();
        post.Input = loaded.Input;
        post.Input.DesiredArtifactId = data.NewArtifactId;
        var result = await post.OnPost(CancellationToken.None);

        Assert.IsType<RedirectToPageResult>(result);
        Assert.Equal(data.NewArtifactId, await ReadDesiredArtifactAsync(data.RowId));
    }

    [Fact]
    public async Task ModuleEditRejectsANewKeyForAnExistingRow()
    {
        var data = await CreateDesiredAppAsync("rename");
        var model = await LoadModuleEditAsync(data.ModuleRowId);
        var storedKey = model.Input.ModuleInstanceKey;
        model.Input.ModuleInstanceKey = storedKey + "-new";

        var result = await model.OnPost(CancellationToken.None);

        Assert.IsType<PageResult>(result);
        Assert.Single(model.ModelState[nameof(InstanceTemplateModuleEditModel.InputModel.ModuleInstanceKey)]!.Errors);
        Assert.Equal(storedKey, await ReadModuleRowAsync(data.ModuleRowId, "ModuleInstanceKey"));
    }

    [Fact]
    public async Task ModuleEditSavesOtherFieldsWithTheSameKey()
    {
        var data = await CreateDesiredAppAsync("samekey");
        var model = await LoadModuleEditAsync(data.ModuleRowId);
        model.Input.DisplayName = "New display name";

        var result = await model.OnPost(CancellationToken.None);

        Assert.IsType<RedirectToPageResult>(result);
        Assert.Equal("New display name", await ReadModuleRowAsync(data.ModuleRowId, "DisplayName"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReplacementKeepsTheNewPayloadOnceItsHashIsRegistered(bool configurationSaveFails)
    {
        var suffix = configurationSaveFails ? "configfail" : "configok";
        var data = await CreateDesiredAppAsync("upload-" + suffix);
        var relativePath = $"site-{suffix}/web/1.0.0";
        await ExecuteAsync(
            """
            UPDATE omp.Artifacts SET RelativePath = @path WHERE ArtifactId = @artifactId;
            INSERT INTO omp.ModuleDefinitionDocuments
                (ModuleKey, DefinitionVersion, DefinitionJson, DefinitionSha256, IsApplied, AppliedUtc)
            VALUES (@moduleKey, N'1.0.0', N'{}', N'test', 1, SYSUTCDATETIME());
            INSERT INTO omp.ModuleDefinitionArtifactCompatibility
                (ModuleDefinitionDocumentId, AppKey, PackageType, TargetName)
            VALUES (CAST(SCOPE_IDENTITY() AS int), @appKey, N'web-app', N'site');
            """,
            new SqlParameter("@path", relativePath),
            new SqlParameter("@artifactId", data.OldArtifactId),
            new SqlParameter("@moduleKey", data.ModuleKey),
            new SqlParameter("@appKey", data.AppKey));

        const string triggerName = "omp.TR_test_ArtifactConfigurationFiles_Reject";
        var root = Path.Join(Path.GetTempPath(), "omp-artifact-upload-" + Guid.NewGuid().ToString("N"));
        try
        {
            var storeRoot = Path.Join(root, "store");
            var storedPayload = Path.Join(storeRoot, relativePath, "app.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(storedPayload)!);
            await File.WriteAllTextAsync(storedPayload, "old payload");

            var payload = Path.Join(root, "payload");
            Directory.CreateDirectory(payload);
            await File.WriteAllTextAsync(Path.Join(payload, "app.txt"), "new payload");
            var packagePath = Path.Join(root, "package.zip");
            new ArtifactPackageWriter().CreateFromPayloadDirectory(
                payload,
                packagePath,
                [new ArtifactPackageConfigurationFile("appsettings.Site.json", "{}")]);

            if (configurationSaveFails)
            {
                await ExecuteAsync(
                    $"CREATE TRIGGER {triggerName} ON omp.ArtifactConfigurationFiles AFTER INSERT, UPDATE AS "
                    + "BEGIN THROW 51999, N'Rejected by the test.', 1; END;");
            }

            await using var stream = File.OpenRead(packagePath);
            var model = PageHandlerHarness.Prepare(new ArtifactUploadModel(
                PageHandlerHarness.AnonymousOptions(),
                null!,
                CreateRepository(),
                Microsoft.Extensions.Options.Options.Create(new ArtifactUploadOptions { ArtifactStoreRoot = storeRoot })));
            model.Input = new ArtifactUploadModel.InputModel
            {
                AppId = data.AppId,
                Version = "1.0.0",
                PackageType = "web-app",
                TargetName = "site",
                RelativePath = relativePath,
                ZipFile = new FormFile(stream, 0, stream.Length, "ZipFile", "package.zip"),
                ReplaceExistingArtifact = true,
                UseArtifactImmediately = false
            };

            var result = await model.OnPost(CancellationToken.None);

            Assert.IsType<RedirectToPageResult>(result);
            var registeredHash = await ScalarAsync<string>(
                "SELECT Sha256 FROM omp.Artifacts WHERE ArtifactId = @id;",
                new SqlParameter("@id", data.OldArtifactId));
            Assert.NotEqual(OldHash, registeredHash);
            Assert.Equal("new payload", await File.ReadAllTextAsync(storedPayload));
            Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Join(storeRoot, ".portal-upload-staging")));
        }
        finally
        {
            await ExecuteAsync($"DROP TRIGGER IF EXISTS {triggerName};");
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private OmpAdminRepository CreateRepository()
        => new(new SharedSqlConnectionFactory(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:OmpDb"] = fixture.ConnectionString
            })
            .Build()));

    private InstanceTemplateAppEditModel CreateAppEdit()
        => PageHandlerHarness.Prepare(new InstanceTemplateAppEditModel(
            PageHandlerHarness.AnonymousOptions(), null!, CreateRepository()));

    private async Task<InstanceTemplateAppEditModel> LoadAppEditAsync(int rowId)
    {
        var model = CreateAppEdit();
        Assert.IsType<PageResult>(await model.OnGet(rowId, null, CancellationToken.None));
        return model;
    }

    private async Task<InstanceTemplateModuleEditModel> LoadModuleEditAsync(int rowId)
    {
        var model = PageHandlerHarness.Prepare(new InstanceTemplateModuleEditModel(
            PageHandlerHarness.AnonymousOptions(), null!, CreateRepository()));
        Assert.IsType<PageResult>(await model.OnGet(rowId, null, CancellationToken.None));
        return model;
    }

    private async Task<DesiredApp> CreateDesiredAppAsync(string name)
    {
        var moduleKey = "edit-module-" + name;
        var appKey = "edit-app-" + name;
        var templateId = await fixture.InsertTemplateAsync("edit-template-" + name);
        var moduleId = await fixture.InsertModuleAsync(moduleKey);
        var appId = await fixture.InsertAppAsync(moduleId, appKey);
        await ExecuteAsync(
            "UPDATE omp.Apps SET AppType = N'WebApp' WHERE AppId = @id;",
            new SqlParameter("@id", appId));
        var moduleRowId = await fixture.InsertTemplateModuleInstanceAsync(templateId, moduleId, moduleKey);
        var rowId = await fixture.InsertTemplateAppInstanceAsync(moduleRowId, appId, appKey);
        var oldArtifactId = await InsertArtifactAsync(appId, "1.0.0", OldHash);
        var newArtifactId = await InsertArtifactAsync(appId, "2.0.0", new string('b', 64));
        await SetDesiredArtifactAsync(rowId, oldArtifactId);
        return new DesiredApp(moduleKey, appKey, appId, moduleRowId, rowId, oldArtifactId, newArtifactId);
    }

    private Task<int> InsertArtifactAsync(int appId, string version, string sha256)
        => ScalarAsync<int>(
            """
            INSERT INTO omp.Artifacts (AppId, Version, PackageType, TargetName, RelativePath, Sha256)
            VALUES (@appId, @version, N'web-app', N'site', N'site/web/' + @version, @sha256);
            SELECT CAST(SCOPE_IDENTITY() AS int);
            """,
            new SqlParameter("@appId", appId),
            new SqlParameter("@version", version),
            new SqlParameter("@sha256", sha256));

    private Task SetDesiredArtifactAsync(int rowId, int artifactId)
        => ExecuteAsync(
            "UPDATE omp.InstanceTemplateAppInstances SET DesiredArtifactId = @artifactId WHERE InstanceTemplateAppInstanceId = @id;",
            new SqlParameter("@artifactId", artifactId),
            new SqlParameter("@id", rowId));

    private Task<int> ReadDesiredArtifactAsync(int rowId)
        => ScalarAsync<int>(
            "SELECT DesiredArtifactId FROM omp.InstanceTemplateAppInstances WHERE InstanceTemplateAppInstanceId = @id;",
            new SqlParameter("@id", rowId));

    private Task<string> ReadModuleRowAsync(int rowId, string column)
        => ScalarAsync<string>(
            $"SELECT {column} FROM omp.InstanceTemplateModuleInstances WHERE InstanceTemplateModuleInstanceId = @id;",
            new SqlParameter("@id", rowId));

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

    private sealed record DesiredApp(
        string ModuleKey,
        string AppKey,
        int AppId,
        int ModuleRowId,
        int RowId,
        int OldArtifactId,
        int NewArtifactId);
}

public sealed class AdminDesiredStateEditTestFixture : TemplateMaterializationTestFixture
{
    public AdminDesiredStateEditTestFixture()
        : base("AdminDesiredStateEdit")
    {
    }
}
