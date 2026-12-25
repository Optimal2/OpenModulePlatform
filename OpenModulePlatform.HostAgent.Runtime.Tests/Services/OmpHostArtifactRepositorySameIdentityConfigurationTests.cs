using Microsoft.Data.SqlClient;
using OpenModulePlatform.Artifacts;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

/// <summary>
/// Covers re-importing an artifact version whose configuration rows already
/// exist: a row without a package baseline is kept, and an operator edit that a
/// changed package file replaces is reported.
/// </summary>
public sealed class OmpHostArtifactRepositorySameIdentityConfigurationTests : IDisposable
{
    private const int ArtifactId = 100;
    private const string ConfigPath = "appsettings.json";
    private const string PackagedContent = "{ \"mode\": \"default\" }";
    private const string ChangedPackagedContent = "{ \"mode\": \"default\", \"v2\": true }";
    private const string OperatorEditedContent = "{ \"mode\": \"custom\" }";

    private readonly OmpHostArtifactRepositoryTestDatabase _database;
    private readonly OmpHostArtifactRepository _repository;

    public OmpHostArtifactRepositorySameIdentityConfigurationTests()
    {
        _database = new OmpHostArtifactRepositoryTestDatabase();
        try
        {
            _database.CreateConfigurationFileResolutionTables();
            _database.InsertArtifactWithApp(ArtifactId, "web-app", "2.4.59", "test-module", "test-app");
            _repository = new OmpHostArtifactRepository(_database.CreateFactory());
        }
        catch
        {
            // xUnit never calls Dispose() when the constructor throws.
            _database.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        _database.Dispose();
    }

    [Fact]
    public async Task ReplaceConfigurationFiles_WhenRowHasNoBaseline_KeepsContentAndDisabledState()
    {
        _database.InsertArtifactConfigurationFile(
            ArtifactId, ConfigPath, OperatorEditedContent, packageFileContent: null, isEnabled: false);

        await _repository.ReplaceArtifactConfigurationFilesAsync(
            ArtifactId,
            [new ArtifactPackageConfigurationFile(ConfigPath, PackagedContent)],
            CancellationToken.None);

        var row = Assert.Single(_database.GetArtifactConfigurationFiles(ArtifactId));
        Assert.Equal(OperatorEditedContent, row.FileContent);
        Assert.False(row.IsEnabled);
        Assert.Equal(PackagedContent, row.PackageFileContent);
    }

    [Theory]
    [InlineData(OperatorEditedContent, null, true, PackagedContent, "PreservedWithoutBaseline")]
    [InlineData(PackagedContent, null, false, PackagedContent, "PreservedWithoutBaseline")]
    [InlineData(PackagedContent, null, true, PackagedContent, null)]
    [InlineData(OperatorEditedContent, PackagedContent, true, PackagedContent, null)]
    [InlineData(OperatorEditedContent, PackagedContent, true, ChangedPackagedContent, "Conflict")]
    [InlineData(PackagedContent, PackagedContent, false, ChangedPackagedContent, "Conflict")]
    [InlineData(PackagedContent, PackagedContent, true, ChangedPackagedContent, null)]
    [InlineData(ChangedPackagedContent, PackagedContent, true, ChangedPackagedContent, null)]
    public async Task UpsertPackageConfigurationFile_WhenRowExists_ReportsOutcome(
        string content,
        string? baseline,
        bool isEnabled,
        string incomingContent,
        string? expectedOutcome)
    {
        _database.InsertArtifactConfigurationFile(ArtifactId, ConfigPath, content, baseline, isEnabled);

        Assert.Equal(expectedOutcome, await UpsertAsync(incomingContent));
    }

    [Fact]
    public async Task UpsertPackageConfigurationFile_WhenRowIsNew_ReportsNothing()
    {
        Assert.Null(await UpsertAsync(PackagedContent));

        var row = Assert.Single(_database.GetArtifactConfigurationFiles(ArtifactId));
        Assert.Equal(PackagedContent, row.FileContent);
        Assert.Equal(PackagedContent, row.PackageFileContent);
        Assert.True(row.IsEnabled);
    }

    [Theory]
    [InlineData(
        null,
        PackagedContent,
        ArtifactConfigurationCarryForwardOutcome.PreservedWithoutBaseline,
        "Kept 1 configuration file(s) that have no package baseline: appsettings.json. Compare them with the package file; the package text is now their baseline.")]
    [InlineData(
        PackagedContent,
        ChangedPackagedContent,
        ArtifactConfigurationCarryForwardOutcome.Conflict,
        "Warning: the package changed configuration file(s) that had operator edits, and the package text was used: appsettings.json. Review them for lost edits.")]
    public async Task Reimport_WhenAnOperatorOwnedRowIsAffected_ReportsItWithoutASourceVersion(
        string? baseline,
        string incomingContent,
        ArtifactConfigurationCarryForwardOutcome expectedOutcome,
        string expectedMessage)
    {
        _database.InsertArtifactConfigurationFile(ArtifactId, ConfigPath, OperatorEditedContent, baseline);

        var (_, carryForward) = await _repository.ReplaceArtifactConfigurationFilesResumingCarryForwardAsync(
            ArtifactId,
            [new ArtifactPackageConfigurationFile(ConfigPath, incomingContent)],
            CancellationToken.None);

        Assert.Null(carryForward.SourceVersion);
        var item = Assert.Single(carryForward.Items);
        Assert.Equal(ConfigPath, item.RelativePath);
        Assert.Equal(expectedOutcome, item.Outcome);
        Assert.Equal(expectedMessage, carryForward.BuildImportMessage());
    }

    [Theory]
    [InlineData(OperatorEditedContent, true)]
    [InlineData(PackagedContent, false)]
    public async Task Reimport_WhenThePackageOmitsAFileTheOperatorChanged_KeepsAndReportsIt(string content, bool isEnabled)
    {
        _database.InsertArtifactConfigurationFile(ArtifactId, ConfigPath, content, PackagedContent, isEnabled);

        var (_, carryForward) = await _repository.ReplaceArtifactConfigurationFilesResumingCarryForwardAsync(
            ArtifactId,
            [],
            CancellationToken.None);

        var row = Assert.Single(_database.GetArtifactConfigurationFiles(ArtifactId));
        Assert.Equal(content, row.FileContent);
        Assert.Equal(isEnabled, row.IsEnabled);
        Assert.Equal(
            "Kept 1 operator-edited or disabled configuration file(s) that the package no longer contains: appsettings.json. Delete them if they are no longer needed.",
            carryForward.BuildImportMessage());
    }

    [Fact]
    public async Task Reimport_WhenThePackageOmitsAnUntouchedFile_RemovesIt()
    {
        _database.InsertArtifactConfigurationFile(ArtifactId, ConfigPath, PackagedContent, PackagedContent);

        var (_, carryForward) = await _repository.ReplaceArtifactConfigurationFilesResumingCarryForwardAsync(
            ArtifactId,
            [],
            CancellationToken.None);

        Assert.Empty(_database.GetArtifactConfigurationFiles(ArtifactId));
        Assert.Same(ArtifactConfigurationCarryForwardResult.Empty, carryForward);
    }

    [Fact]
    public async Task Reimport_WhenThePackageFileIsUnchanged_ReportsNothing()
    {
        _database.InsertArtifactConfigurationFile(ArtifactId, ConfigPath, OperatorEditedContent, PackagedContent);

        var (_, carryForward) = await _repository.ReplaceArtifactConfigurationFilesResumingCarryForwardAsync(
            ArtifactId,
            [new ArtifactPackageConfigurationFile(ConfigPath, PackagedContent)],
            CancellationToken.None);

        Assert.Same(ArtifactConfigurationCarryForwardResult.Empty, carryForward);
        Assert.Equal(OperatorEditedContent, Assert.Single(_database.GetArtifactConfigurationFiles(ArtifactId)).FileContent);
    }

    private async Task<string?> UpsertAsync(string content)
    {
        await using var connection = new SqlConnection(_database.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(
            ArtifactConfigurationFileImportSql.UpsertPackageConfigurationFile,
            connection);
        command.Parameters.AddWithValue("@ArtifactId", ArtifactId);
        command.Parameters.AddWithValue("@RelativePath", ConfigPath);
        command.Parameters.AddWithValue("@FileContent", content);
        return (string?)await command.ExecuteScalarAsync();
    }
}
