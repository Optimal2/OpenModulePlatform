using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using OpenModulePlatform.Portal.Options;
using OpenModulePlatform.Portal.Pages.Admin;
using OpenModulePlatform.Portal.Services;
using OpenModulePlatform.Portal.Tests.Services;

namespace OpenModulePlatform.Portal.Tests.Pages;

public sealed class ModuleDefinitionReplaceAppliedFixture : PortalScriptsTestDatabase
{
    public ModuleDefinitionReplaceAppliedFixture()
        : base("DefinitionReplaceApplied")
    {
    }
}

/// <summary>
/// The stored row of the applied definition version is what the installation runs on. Neither
/// the upload page nor the package import may replace its content without applying it.
/// </summary>
public sealed class ModuleDefinitionUploadReplaceAppliedTests : IClassFixture<ModuleDefinitionReplaceAppliedFixture>
{
    private const string RefusalMessage =
        "This module definition version is currently applied. Select Apply immediately to replace it, or use a new definition version.";

    private const string IncompatibleMessage =
        "The definition is not compatible with one or more currently selected artifacts. Confirm temporary incompatibility if the matching artifact update is the next step.";

    /// <summary>Two entries for one app make the apply fail after the save.</summary>
    private const string DuplicateApps =
        """, "apps": [{ "appKey": "site", "displayName": "Site" }, { "appKey": "site", "displayName": "Site" }]""";

    private readonly ModuleDefinitionReplaceAppliedFixture _database;

    public ModuleDefinitionUploadReplaceAppliedTests(ModuleDefinitionReplaceAppliedFixture database)
    {
        _database = database;
    }

    [Fact]
    public Task UploadPage_RefusesToReplaceTheAppliedVersionWithoutApplyingIt()
        => PageHandlerHarness.InEnglishAsync(async () =>
        {
            const string moduleKey = "replace_page";
            await ImportAsync(moduleKey, "1.0.0", "First", apply: true, replace: false);
            var before = await ReadStoredJsonAsync(moduleKey, "1.0.0");

            await using var content = DefinitionStream(moduleKey, "1.0.0", "Second");
            var model = PageHandlerHarness.Prepare(new ModuleDefinitionUploadModel(
                PageHandlerHarness.AnonymousOptions(),
                null!,
                new OmpAdminRepository(_database.CreateConnectionFactory())));
            model.Input = new ModuleDefinitionUploadModel.InputModel
            {
                JsonFile = DefinitionFile(content),
                ApplyImmediately = false,
                ReplaceExistingDefinition = true
            };

            var result = await model.OnPost(CancellationToken.None);

            Assert.IsType<PageResult>(result);
            var error = Assert.Single(
                model.ModelState[nameof(ModuleDefinitionUploadModel.InputModel.ApplyImmediately)]!.Errors);
            Assert.Equal(RefusalMessage, error.ErrorMessage);
            Assert.Equal(before, await ReadStoredJsonAsync(moduleKey, "1.0.0"));
        });

    [Fact]
    public async Task PackageImport_RefusesToReplaceTheAppliedVersionWithoutApplyingIt()
    {
        const string moduleKey = "replace_import";
        await ImportAsync(moduleKey, "1.0.0", "First", apply: true, replace: false);
        var before = await ReadStoredJsonAsync(moduleKey, "1.0.0");

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ImportAsync(moduleKey, "1.0.0", "Second", apply: false, replace: true));

        Assert.Equal(RefusalMessage, refusal.Message);
        Assert.Equal(before, await ReadStoredJsonAsync(moduleKey, "1.0.0"));
    }

    [Fact]
    public async Task PackageImport_AcceptsIdenticalContentOfTheAppliedVersion()
    {
        const string moduleKey = "replace_identical";
        await ImportAsync(moduleKey, "1.0.0", "First", apply: true, replace: false);

        var result = await ImportAsync(moduleKey, "1.0.0", "First", apply: false, replace: true);

        Assert.Equal("1.0.0", result.DefinitionVersion);
    }

    [Fact]
    public async Task PackageImport_ReplacesAVersionThatIsNotApplied()
    {
        const string moduleKey = "replace_stored";
        await ImportAsync(moduleKey, "1.0.0", "First", apply: true, replace: false);
        await ImportAsync(moduleKey, "1.1.0", "Second", apply: false, replace: false);

        await ImportAsync(moduleKey, "1.1.0", "Third", apply: false, replace: true);

        Assert.Contains("Third", await ReadStoredJsonAsync(moduleKey, "1.1.0"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task Replacement_ThatTheSelectedArtifactDoesNotFit_LeavesTheStoredDefinitionUnchanged(bool viaPage)
        => PageHandlerHarness.InEnglishAsync(async () =>
        {
            var moduleKey = viaPage ? "unfit_page" : "unfit_import";
            await ImportAsync(moduleKey, "1.0.0", "First", apply: true, replace: false);
            await SelectArtifactAsync(moduleKey);
            var before = await ReadStoredJsonAsync(moduleKey, "1.0.0");
            var newerOnly = CompatibleArtifacts("2.0.0", "2.9.9");

            if (viaPage)
            {
                var (result, model) = await UploadAndApplyAsync(moduleKey, "1.0.0", "Second", newerOnly);

                Assert.IsType<PageResult>(result);
                var error = Assert.Single(
                    model.ModelState[nameof(ModuleDefinitionUploadModel.InputModel.AllowTemporaryIncompatibleArtifacts)]!.Errors);
                Assert.Equal(IncompatibleMessage, error.ErrorMessage);
            }
            else
            {
                var refusal = await Assert.ThrowsAsync<InvalidOperationException>(
                    () => ImportAsync(moduleKey, "1.0.0", "Second", apply: true, replace: true, newerOnly));
                Assert.Equal(IncompatibleMessage, refusal.Message);
            }

            Assert.Equal(before, await ReadStoredJsonAsync(moduleKey, "1.0.0"));
            Assert.Equal("First", await ReadModuleDescriptionAsync(moduleKey));
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task Replacement_WhoseApplyFails_LeavesTheStoredDefinitionUnchanged(bool viaPage)
        => PageHandlerHarness.InEnglishAsync(async () =>
        {
            var moduleKey = viaPage ? "failed_page" : "failed_import";
            await ImportAsync(moduleKey, "1.0.0", "First", apply: true, replace: false);
            var before = await ReadStoredJsonAsync(moduleKey, "1.0.0");

            if (viaPage)
            {
                var (result, model) = await UploadAndApplyAsync(moduleKey, "1.0.0", "Second", DuplicateApps);

                Assert.IsType<PageResult>(result);
                Assert.Single(model.ModelState[string.Empty]!.Errors);
            }
            else
            {
                await Assert.ThrowsAsync<SqlException>(
                    () => ImportAsync(moduleKey, "1.0.0", "Second", apply: true, replace: true, DuplicateApps));
            }

            Assert.Equal(before, await ReadStoredJsonAsync(moduleKey, "1.0.0"));
            Assert.Equal("First", await ReadModuleDescriptionAsync(moduleKey));
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task Replacement_ThatFitsTheSelectedArtifact_IsStoredAndApplied(bool viaPage)
        => PageHandlerHarness.InEnglishAsync(async () =>
        {
            var moduleKey = viaPage ? "fit_page" : "fit_import";
            await ImportAsync(moduleKey, "1.0.0", "First", apply: true, replace: false);
            await SelectArtifactAsync(moduleKey);
            var current = CompatibleArtifacts("1.0.0", "1.9.9");

            if (viaPage)
            {
                var (result, _) = await UploadAndApplyAsync(moduleKey, "1.0.0", "Second", current);
                Assert.IsType<RedirectToPageResult>(result);
            }
            else
            {
                var result = await ImportAsync(moduleKey, "1.0.0", "Second", apply: true, replace: true, current);
                Assert.True(result.Applied);
            }

            Assert.Contains("Second", await ReadStoredJsonAsync(moduleKey, "1.0.0"), StringComparison.Ordinal);
            Assert.Equal("Second", await ReadModuleDescriptionAsync(moduleKey));
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task NewVersion_ThatTheSelectedArtifactDoesNotFit_IsStoredForReview(bool viaPage)
        => PageHandlerHarness.InEnglishAsync(async () =>
        {
            var moduleKey = viaPage ? "review_page" : "review_import";
            await ImportAsync(moduleKey, "1.0.0", "First", apply: true, replace: false);
            await SelectArtifactAsync(moduleKey);
            var newerOnly = CompatibleArtifacts("2.0.0", "2.9.9");

            if (viaPage)
            {
                var (result, _) = await UploadAndApplyAsync(moduleKey, "1.1.0", "Second", newerOnly);
                Assert.IsType<RedirectToPageResult>(result);
            }
            else
            {
                var result = await ImportAsync(moduleKey, "1.1.0", "Second", apply: true, replace: true, newerOnly);
                Assert.False(result.Applied);
            }

            Assert.Contains("Second", await ReadStoredJsonAsync(moduleKey, "1.1.0"), StringComparison.Ordinal);
            Assert.Equal("First", await ReadModuleDescriptionAsync(moduleKey));
        });

    private async Task<(IActionResult Result, ModuleDefinitionUploadModel Model)> UploadAndApplyAsync(
        string moduleKey,
        string version,
        string description,
        string extraJson)
    {
        await using var content = DefinitionStream(moduleKey, version, description, extraJson);
        var model = PageHandlerHarness.Prepare(new ModuleDefinitionUploadModel(
            PageHandlerHarness.AnonymousOptions(),
            null!,
            new OmpAdminRepository(_database.CreateConnectionFactory())));
        model.Input = new ModuleDefinitionUploadModel.InputModel
        {
            JsonFile = DefinitionFile(content),
            ApplyImmediately = true,
            ReplaceExistingDefinition = true
        };

        return (await model.OnPost(CancellationToken.None), model);
    }

    /// <summary>Gives the module an app whose desired artifact is version 1.0.0.</summary>
    private Task SelectArtifactAsync(string moduleKey)
        => _database.ExecuteAsync(
            """
            DECLARE @moduleId int = (SELECT ModuleId FROM omp.Modules WHERE ModuleKey = @moduleKey);
            DECLARE @appId int, @artifactId int, @templateId int, @templateModuleId int;

            INSERT INTO omp.Apps (ModuleId, AppKey, DisplayName, AppType)
            VALUES (@moduleId, N'site', N'Site', N'WebApp');
            SET @appId = CAST(SCOPE_IDENTITY() AS int);

            INSERT INTO omp.Artifacts (AppId, Version, PackageType, TargetName, RelativePath, Sha256)
            VALUES (@appId, N'1.0.0', N'web-app', N'site', CONCAT(@moduleKey, N'/1.0.0'), REPLICATE(N'a', 64));
            SET @artifactId = CAST(SCOPE_IDENTITY() AS int);

            INSERT INTO omp.InstanceTemplates (TemplateKey, DisplayName) VALUES (@moduleKey, @moduleKey);
            SET @templateId = CAST(SCOPE_IDENTITY() AS int);

            INSERT INTO omp.InstanceTemplateModuleInstances (InstanceTemplateId, ModuleId, ModuleInstanceKey, DisplayName)
            VALUES (@templateId, @moduleId, N'main', N'main');
            SET @templateModuleId = CAST(SCOPE_IDENTITY() AS int);

            INSERT INTO omp.InstanceTemplateAppInstances
                (InstanceTemplateModuleInstanceId, AppId, AppInstanceKey, DisplayName, DesiredArtifactId)
            VALUES (@templateModuleId, @appId, N'site', N'site', @artifactId);
            """,
            ("@moduleKey", moduleKey));

    private Task<string> ReadModuleDescriptionAsync(string moduleKey)
        => _database.ScalarAsync<string>(
            "SELECT Description FROM omp.Modules WHERE ModuleKey = @moduleKey;",
            ("@moduleKey", moduleKey));

    private static string CompatibleArtifacts(string minVersion, string maxVersion)
        => $$"""
           , "compatibleArtifacts": [{ "appKey": "site", "packageType": "web-app", "targetName": "site", "minVersion": "{{minVersion}}", "maxVersion": "{{maxVersion}}" }]
           """;

    private async Task<PortableModulePackageImportResult> ImportAsync(
        string moduleKey,
        string version,
        string description,
        bool apply,
        bool replace,
        string extraJson = "")
    {
        var factory = _database.CreateConnectionFactory();
        var service = new PortableModulePackageService(
            new OmpAdminRepository(factory),
            Microsoft.Extensions.Options.Options.Create(new ArtifactUploadOptions()),
            new PortalDashboardWidgetPackageService(factory),
            new PortalWidgetRuntimeDataPackageService(factory),
            NullLogger<PortableModulePackageService>.Instance);

        await using var content = DefinitionStream(moduleKey, version, description, extraJson);
        return await service.ImportUploadsAsync(
            bundleFile: null,
            DefinitionFile(content),
            artifactFiles: [],
            new PortableModulePackageImportOptions(
                ApplyModuleDefinition: apply,
                ExecuteSqlRepairs: false,
                AllowTemporaryIncompatibleArtifacts: false,
                ReplaceExistingModuleDefinition: replace,
                ReplaceExistingArtifacts: false,
                ReplaceExistingDashboardWidgets: false,
                CopyConfigurationFilesFromPreviousVersion: true,
                UseArtifactsImmediately: false),
            CancellationToken.None);
    }

    private Task<string> ReadStoredJsonAsync(string moduleKey, string version)
        => _database.ScalarAsync<string>(
            "SELECT DefinitionJson FROM omp.ModuleDefinitionDocuments WHERE ModuleKey = @moduleKey AND DefinitionVersion = @version;",
            ("@moduleKey", moduleKey),
            ("@version", version));

    private static MemoryStream DefinitionStream(
        string moduleKey,
        string version,
        string description,
        string extraJson = "")
        => new(Encoding.UTF8.GetBytes(
            $$"""
            {
              "formatVersion": 1,
              "moduleKey": "{{moduleKey}}",
              "definitionVersion": "{{version}}",
              "module": {
                "displayName": "Example module",
                "moduleType": "WebAppModule",
                "schemaName": "omp_{{moduleKey}}",
                "description": "{{description}}"
              }{{extraJson}}
            }
            """));

    private static FormFile DefinitionFile(MemoryStream content)
        => new(content, 0, content.Length, "definitionFile", "example.module-definition.json");
}
