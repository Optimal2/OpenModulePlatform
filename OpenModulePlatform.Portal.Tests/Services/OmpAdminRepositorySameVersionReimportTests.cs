using OpenModulePlatform.Artifacts;
using OpenModulePlatform.Portal.Services;

namespace OpenModulePlatform.Portal.Tests.Services;

/// <summary>
/// Importing an artifact version that is already registered reports the configuration files where
/// the operator's row was kept without a package baseline or was overwritten by a changed file.
/// </summary>
public sealed class OmpAdminRepositorySameVersionReimportTests
    : IClassFixture<SameVersionReimportTestFixture>
{
    private const string RelativePath = "appsettings.Site.json";
    private const string Packaged = "{ \"Theme\": \"default\" }";
    private const string Edited = "{ \"Theme\": \"operator\" }";
    private const string ChangedPackage = "{ \"Theme\": \"changed\" }";

    private readonly SameVersionReimportTestFixture _fixture;
    private readonly OmpAdminRepository _repository;

    public OmpAdminRepositorySameVersionReimportTests(SameVersionReimportTestFixture fixture)
    {
        _fixture = fixture;
        _repository = fixture.CreatePortalRepository();
    }

    [Fact]
    public async Task Row_without_package_baseline_is_kept_and_reported()
    {
        var artifactId = await _fixture.InsertArtifactAsync();
        await _fixture.InsertConfigurationFileAsync(artifactId, RelativePath, Edited, packageContent: null);

        var result = await ReimportAsync(artifactId, Packaged);

        AssertSingleItem(ArtifactConfigurationCarryForwardOutcome.PreservedWithoutBaseline, result);
        Assert.Equal(Edited, await _fixture.GetContentAsync(artifactId, RelativePath));
    }

    [Fact]
    public async Task Changed_package_file_over_an_operator_edit_is_reported_as_conflict()
    {
        var artifactId = await _fixture.InsertArtifactAsync();
        await _fixture.InsertConfigurationFileAsync(artifactId, RelativePath, Edited, Packaged);

        var result = await ReimportAsync(artifactId, ChangedPackage);

        AssertSingleItem(ArtifactConfigurationCarryForwardOutcome.Conflict, result);
        Assert.Equal(ChangedPackage, await _fixture.GetContentAsync(artifactId, RelativePath));
    }

    [Fact]
    public async Task Unchanged_package_file_over_an_operator_edit_is_not_reported()
    {
        var artifactId = await _fixture.InsertArtifactAsync();
        await _fixture.InsertConfigurationFileAsync(artifactId, RelativePath, Edited, Packaged);

        var result = await ReimportAsync(artifactId, Packaged);

        Assert.Empty(result.Items);
        Assert.Null(result.SourceVersion);
        Assert.Equal(Edited, await _fixture.GetContentAsync(artifactId, RelativePath));
    }

    [Fact]
    public async Task Operator_edit_of_a_file_the_package_no_longer_contains_is_kept_and_reported()
    {
        const string untouchedPath = "appsettings.Untouched.json";
        var artifactId = await _fixture.InsertArtifactAsync();
        await _fixture.InsertConfigurationFileAsync(artifactId, RelativePath, Edited, Packaged);
        await _fixture.InsertConfigurationFileAsync(artifactId, untouchedPath, Packaged, Packaged);

        var (_, result) = await _repository.ReplaceArtifactConfigurationFilesResumingCarryForwardAsync(
            artifactId,
            [],
            CancellationToken.None);

        AssertSingleItem(ArtifactConfigurationCarryForwardOutcome.MissingInPackage, result);
        Assert.Equal(Edited, await _fixture.GetContentAsync(artifactId, RelativePath));
    }

    private async Task<ArtifactConfigurationCarryForwardResult> ReimportAsync(int artifactId, string packageContent)
    {
        var (replacedCount, result) = await _repository.ReplaceArtifactConfigurationFilesResumingCarryForwardAsync(
            artifactId,
            [new ArtifactPackageConfigurationFile(RelativePath, packageContent)],
            CancellationToken.None);
        Assert.Equal(1, replacedCount);
        return result;
    }

    private static void AssertSingleItem(
        ArtifactConfigurationCarryForwardOutcome expected,
        ArtifactConfigurationCarryForwardResult result)
    {
        var item = Assert.Single(result.Items);
        Assert.Equal(RelativePath, item.RelativePath);
        Assert.Equal(expected, item.Outcome);
        Assert.Null(result.SourceVersion);
    }
}

public sealed class SameVersionReimportTestFixture : CoreSchemaTestDatabase
{
    public SameVersionReimportTestFixture()
        : base("SameVersionReimport")
    {
    }

    public OmpAdminRepository CreatePortalRepository() => new(CreateConnectionFactory());

    /// <summary>Registers one artifact of a new module and app, so the tests share no rows.</summary>
    public Task<int> InsertArtifactAsync()
        => ScalarAsync<int>(
            @"
INSERT INTO omp.Modules (ModuleKey, DisplayName, ModuleType, SchemaName) VALUES (@key, @key, N'core', N'omp');
INSERT INTO omp.Apps (ModuleId, AppKey, DisplayName, AppType) VALUES (SCOPE_IDENTITY(), N'app', N'app', N'WebApp');
INSERT INTO omp.Artifacts (AppId, Version, PackageType, TargetName, RelativePath, Sha256)
VALUES (SCOPE_IDENTITY(), N'1.0.0', N'web-app', N'target', CONCAT(N'web-app/', @key), REPLICATE(N'a', 64));
SELECT CAST(SCOPE_IDENTITY() AS int);",
            ("@key", "reimport-" + Guid.NewGuid().ToString("N")));

    public Task InsertConfigurationFileAsync(int artifactId, string relativePath, string content, string? packageContent)
        => ExecuteAsync(
            @"
INSERT INTO omp.ArtifactConfigurationFiles (ArtifactId, RelativePath, FileContent, PackageFileContent)
VALUES (@artifactId, @relativePath, @content, @packageContent);",
            ("@artifactId", artifactId),
            ("@relativePath", relativePath),
            ("@content", content),
            ("@packageContent", packageContent));

    public Task<string> GetContentAsync(int artifactId, string relativePath)
        => ScalarAsync<string>(
            "SELECT FileContent FROM omp.ArtifactConfigurationFiles WHERE ArtifactId = @artifactId AND RelativePath = @relativePath;",
            ("@artifactId", artifactId),
            ("@relativePath", relativePath));
}
