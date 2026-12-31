using Microsoft.Data.SqlClient;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

/// <summary>
/// F4: pointer moves are recorded into the caller's collection as soon as their
/// UPDATE commits, so a later row (or a later artifact) throwing cannot lose
/// the moves already made. Old versions are read in the preceding SELECT and
/// the new version is the imported artifact's, so no second query can lose a
/// recorded move either. Uses a real test database; a CHECK constraint fails
/// the later UPDATE.
/// </summary>
public sealed class ArtifactPointerMoveSinkTests : IDisposable
{
    private readonly OmpHostArtifactRepositoryTestDatabase _database = new();
    private readonly OmpHostArtifactRepository _repository;

    public ArtifactPointerMoveSinkTests()
    {
        _repository = new OmpHostArtifactRepository(_database.CreateFactory());
        _database.CreateConfigurationFileResolutionTables();
    }

    public void Dispose() => _database.Dispose();

    [Fact]
    public async Task LaterRowFailure_KeepsEarlierMove_InCallerCollection()
    {
        _database.InsertArtifactWithApp(80, "web-app", "0.9.0", "sample", "sample_app");
        _database.InsertArtifactForExistingApp(90, "web-app", "1.0.0");
        var templateRowId = _database.InsertTemplateAppInstance(appId: 1, artifactId: 80);
        var appInstanceId = _database.InsertAppInstanceForApp(appId: 1, artifactId: 80);
        // Templates apply before app instances: the template move commits, then
        // this constraint fails the app-instance UPDATE.
        _database.BlockAppInstanceMovesToArtifact(90);

        var sink = new List<ArtifactPointerMove>();
        var exception = await Assert.ThrowsAsync<SqlException>(
            () => _repository.ApplyImportedArtifactToMatchingApplicationsWithMovesAsync(90, CancellationToken.None, sink));

        Assert.Equal(547, exception.Number);
        var move = Assert.Single(sink);
        Assert.Equal("omp.InstanceTemplateAppInstances", move.Table);
        Assert.Equal(templateRowId.ToString(System.Globalization.CultureInfo.InvariantCulture), move.RowId);
        Assert.Equal(80, move.OldArtifactId);
        Assert.Equal("0.9.0", move.OldVersion);
        Assert.Equal(90, move.NewArtifactId);
        Assert.Equal("1.0.0", move.NewVersion);
        // The committed move stayed committed; the failed row did not move.
        Assert.Equal(90, _database.GetTemplateAppDesiredArtifactId(templateRowId));
        Assert.Equal(80, _database.GetAppInstanceArtifactId(appInstanceId));
    }

    [Fact]
    public async Task LaterArtifactFailure_KeepsEarlierArtifactMoves_InCallerCollection()
    {
        _database.EnsureArtifactSha256Column();
        _database.InsertModule(1, "sample");
        _database.InsertApp(1, 1, "sample_app");
        _database.InsertArtifactForApp(80, 1, "web-app", "0.9.0");
        _database.InsertArtifactForApp(90, 1, "web-app", "1.0.0");
        _database.InsertApp(2, 1, "sample_other");
        _database.InsertArtifactForApp(81, 2, "web-app", "0.9.0");
        _database.InsertArtifactForApp(91, 2, "web-app", "1.0.0");
        _database.SetArtifactSha256(80, "sha-80");
        _database.SetArtifactSha256(90, "sha-90");
        _database.SetArtifactSha256(81, "sha-81");
        _database.SetArtifactSha256(91, "sha-91");
        _database.InsertTemplateAppInstance(appId: 1, artifactId: 80);
        _database.InsertAppInstanceForApp(appId: 1, artifactId: 80);
        var templateB = _database.InsertTemplateAppInstance(appId: 2, artifactId: 81);
        var instanceB = _database.InsertAppInstanceForApp(appId: 2, artifactId: 81);
        // Only moves to artifact 91 fail; moves to 90 commit either before or
        // after, depending on per-app processing order.
        _database.BlockAppInstanceMovesToArtifact(91);

        var sink = new List<ArtifactPointerMove>();
        var exception = await Assert.ThrowsAsync<SqlException>(
            () => _repository.ApplyLatestModuleArtifactsWithMovesAsync("sample", CancellationToken.None, sink));
        Assert.Equal(547, exception.Number);

        // App B's template move always commits before its app-instance UPDATE
        // throws, whichever artifact is processed first.
        Assert.Contains(sink, move =>
            move.Table == "omp.InstanceTemplateAppInstances"
            && move.RowId == templateB.ToString(System.Globalization.CultureInfo.InvariantCulture)
            && move.OldArtifactId == 81
            && move.OldVersion == "0.9.0"
            && move.NewArtifactId == 91
            && move.NewVersion == "1.0.0");
        Assert.Equal(91, _database.GetTemplateAppDesiredArtifactId(templateB));
        Assert.Equal(81, _database.GetAppInstanceArtifactId(instanceB));
        // App A either fully applied (processed first: its template and app
        // moves plus B's template move) or never ran (processed second, after
        // the throw: only B's template move). Never zero, never partial.
        Assert.True(sink.Count is 1 or 3, $"Expected 1 or 3 moves, got {sink.Count}.");
    }

    [Fact]
    public async Task SuccessfulApply_ResolvesBothVersions_WithoutSecondQuery()
    {
        _database.InsertArtifactWithApp(80, "web-app", "0.9.0", "sample", "sample_app");
        _database.InsertArtifactForExistingApp(90, "web-app", "1.0.0");
        _database.InsertTemplateAppInstance(appId: 1, artifactId: 80);

        var batch = await _repository.ApplyImportedArtifactToMatchingApplicationsWithMovesAsync(
            90, CancellationToken.None);

        Assert.Equal(1, batch.TemplateAppRowsUpdated);
        var move = Assert.Single(batch.Moves);
        Assert.Equal(80, move.OldArtifactId);
        Assert.Equal("0.9.0", move.OldVersion);
        Assert.Equal(90, move.NewArtifactId);
        Assert.Equal("1.0.0", move.NewVersion);
    }

    [Fact]
    public async Task MovesStillRecorded_WhenPointerTablesHaveEnabledTriggers()
    {
        // Production enables AFTER INSERT/UPDATE validation triggers on all
        // pointer tables, where a bare OUTPUT is rejected. The moves use
        // OUTPUT INTO, so they still commit and record under triggers.
        _database.InsertArtifactWithApp(80, "web-app", "0.9.0", "sample", "sample_app");
        _database.InsertArtifactForExistingApp(90, "web-app", "1.0.0");
        var templateRowId = _database.InsertTemplateAppInstance(appId: 1, artifactId: 80);
        var appInstanceId = _database.InsertAppInstanceForApp(appId: 1, artifactId: 80);
        _database.CreateBenignAfterUpdateTrigger("omp.InstanceTemplateAppInstances");
        _database.CreateBenignAfterUpdateTrigger("omp.AppInstances");

        var sink = new List<ArtifactPointerMove>();
        var batch = await _repository.ApplyImportedArtifactToMatchingApplicationsWithMovesAsync(
            90, CancellationToken.None, sink);

        Assert.Equal(1, batch.TemplateAppRowsUpdated);
        Assert.Equal(1, batch.AppInstanceRowsUpdated);
        Assert.Equal(2, sink.Count);
        Assert.Equal(90, _database.GetTemplateAppDesiredArtifactId(templateRowId));
        Assert.Equal(90, _database.GetAppInstanceArtifactId(appInstanceId));
    }
}
