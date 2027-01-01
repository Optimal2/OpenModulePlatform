using System.Security.Cryptography;
using System.Text.Json.Nodes;
using OpenModulePlatform.Artifacts;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

/// <summary>
/// A3: the widget runtime-data save reports exactly which calls changed rows, so
/// the import marks a write only when it changed something. A reused binary with
/// an unchanged enabled state is a read, not a write.
/// </summary>
public sealed class WidgetRuntimeDataWriteMarkTests : IDisposable
{
    private readonly OmpHostArtifactRepositoryTestDatabase _database = new();
    private readonly OmpHostArtifactRepository _repository;

    public WidgetRuntimeDataWriteMarkTests()
    {
        _database.CreateDashboardWidgetTables();
        _database.CreateWidgetRuntimeDataTables();
        _database.InsertDashboardWidget("example:valid", "Valid", "portal", "1.0.0", null, null);
        _repository = new OmpHostArtifactRepository(_database.CreateFactory());
    }

    public void Dispose() => _database.Dispose();

    [Fact]
    public async Task BinaryInsert_ThenIdenticalReuse_ThenFlip_ReportsEachChange()
    {
        var first = await _repository.SaveImportedWidgetRuntimeDataAsync(BinaryPackage(isEnabled: true), CancellationToken.None);
        Assert.Equal((0, 1, 0, 0), first);

        var reuse = await _repository.SaveImportedWidgetRuntimeDataAsync(BinaryPackage(isEnabled: true), CancellationToken.None);
        Assert.Equal((0, 0, 1, 0), reuse);

        var flip = await _repository.SaveImportedWidgetRuntimeDataAsync(BinaryPackage(isEnabled: false), CancellationToken.None);
        Assert.Equal((0, 0, 1, 1), flip);

        var steady = await _repository.SaveImportedWidgetRuntimeDataAsync(BinaryPackage(isEnabled: false), CancellationToken.None);
        Assert.Equal((0, 0, 1, 0), steady);
    }

    [Fact]
    public async Task DataDocument_UpsertCountsEveryDocument()
    {
        var first = await _repository.SaveImportedWidgetRuntimeDataAsync(DocumentPackage(), CancellationToken.None);
        Assert.Equal((1, 0, 0, 0), first);

        var second = await _repository.SaveImportedWidgetRuntimeDataAsync(DocumentPackage(), CancellationToken.None);
        Assert.Equal((1, 0, 0, 0), second);
    }

    private static PortableWidgetRuntimeDataPackage BinaryPackage(bool isEnabled)
    {
        var data = new byte[] { 1, 2, 3, 4 };
        return new PortableWidgetRuntimeDataPackage(
            1,
            "example.widgetsdata.zip",
            [],
            [new PortableWidgetRuntimeBinaryData(
                0,
                "owner",
                "payload.bin",
                "application/octet-stream",
                data.Length,
                SHA256.HashData(data),
                isEnabled,
                data)]);
    }

    private static PortableWidgetRuntimeDataPackage DocumentPackage()
        => new(
            1,
            "example.widgetsdata.zip",
            [new PortableWidgetRuntimeDataDocument("example:valid", "state", JsonNode.Parse("{}")!)],
            []);
}
