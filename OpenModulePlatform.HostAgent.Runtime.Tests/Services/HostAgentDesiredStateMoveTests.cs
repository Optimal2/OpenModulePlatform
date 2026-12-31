using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

/// <summary>
/// F1: ApplyImportedHostAgentArtifactToCurrentHostWithMovesAsync against a real
/// test database. The method used to run a second command on the same
/// connection while the MERGE reader was still open ("There is already an
/// open DataReader"), failing every HostAgent upgrade where the host already
/// had a desired artifact. A MERGE that only changes prefix, install root or
/// IsEnabled must not record a pointer move (old id equals new id) while the
/// returned row count stays as before.
/// </summary>
public sealed class HostAgentDesiredStateMoveTests : IDisposable
{
    private readonly OmpHostArtifactRepositoryTestDatabase _database = new();
    private readonly OmpHostArtifactRepository _repository;

    public HostAgentDesiredStateMoveTests()
    {
        _repository = new OmpHostArtifactRepository(_database.CreateFactory());
        _database.CreateConfigurationFileResolutionTables();
        _database.EnsureHostAgentDesiredStateImportColumns();
        _database.InsertArtifactWithApp(80, "host-agent", "0.9.0", "sample", "sample_app");
        _database.InsertArtifactForExistingApp(90, "host-agent", "1.0.0");
    }

    public void Dispose() => _database.Dispose();

    [Fact]
    public async Task ExistingDesiredRow_MovesToNewArtifact()
    {
        var hostId = _database.InsertHost("f1-existing");
        _database.UpsertHostAgentDesiredState(hostId, 80);

        var batch = await _repository.ApplyImportedHostAgentArtifactToCurrentHostWithMovesAsync(
            90, "f1-existing", null, null, CancellationToken.None);

        Assert.Equal(1, batch.TemplateAppRowsUpdated);
        var move = Assert.Single(batch.Moves);
        Assert.Equal("omp.HostAgentDesiredStates", move.Table);
        Assert.Equal(80, move.OldArtifactId);
        Assert.Equal("0.9.0", move.OldVersion);
        Assert.Equal(90, move.NewArtifactId);
        Assert.Equal("1.0.0", move.NewVersion);
        Assert.Equal(90, _database.GetHostAgentDesiredArtifactId(hostId));
    }

    [Fact]
    public async Task MissingDesiredRow_InsertsAndReportsNullOld()
    {
        _database.InsertHost("f1-missing");

        var batch = await _repository.ApplyImportedHostAgentArtifactToCurrentHostWithMovesAsync(
            90, "f1-missing", null, null, CancellationToken.None);

        Assert.Equal(1, batch.TemplateAppRowsUpdated);
        var move = Assert.Single(batch.Moves);
        Assert.Null(move.OldArtifactId);
        Assert.Null(move.OldVersion);
        Assert.Equal(90, move.NewArtifactId);
        Assert.Equal("1.0.0", move.NewVersion);
    }

    [Fact]
    public async Task SameArtifact_ReportsNoMove()
    {
        var hostId = _database.InsertHost("f1-same");
        _database.UpsertHostAgentDesiredState(hostId, 90);

        var batch = await _repository.ApplyImportedHostAgentArtifactToCurrentHostWithMovesAsync(
            90, "f1-same", null, null, CancellationToken.None);

        Assert.Equal(0, batch.TemplateAppRowsUpdated);
        Assert.Empty(batch.Moves);
        Assert.Equal(90, _database.GetHostAgentDesiredArtifactId(hostId));
    }

    [Fact]
    public async Task PrefixOnlyChange_CountsRowButRecordsNoPointerMove()
    {
        var hostId = _database.InsertHost("f1-prefix");
        _database.UpsertHostAgentDesiredState(hostId, 90);
        _database.SetHostAgentDesiredStateServiceNamePrefix(hostId, "old-prefix");

        var batch = await _repository.ApplyImportedHostAgentArtifactToCurrentHostWithMovesAsync(
            90, "f1-prefix", "new-prefix", null, CancellationToken.None);

        Assert.Equal(1, batch.TemplateAppRowsUpdated);
        Assert.Empty(batch.Moves);
        Assert.Equal("new-prefix", _database.GetHostAgentDesiredStateServiceNamePrefix(hostId));
    }

    [Fact]
    public async Task DisabledRow_ReEnabledWithoutPointerMove()
    {
        var hostId = _database.InsertHost("f1-disabled");
        _database.UpsertHostAgentDesiredState(hostId, 90);
        _database.SetHostAgentDesiredStateEnabled(hostId, false);

        var batch = await _repository.ApplyImportedHostAgentArtifactToCurrentHostWithMovesAsync(
            90, "f1-disabled", null, null, CancellationToken.None);

        Assert.Equal(1, batch.TemplateAppRowsUpdated);
        Assert.Empty(batch.Moves);
        Assert.Equal(90, _database.GetHostAgentDesiredArtifactId(hostId));
    }
}
