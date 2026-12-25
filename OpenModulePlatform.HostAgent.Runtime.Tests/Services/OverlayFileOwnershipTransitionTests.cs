using System.Security.Cryptography;
using System.Text;
using OpenModulePlatform.HostAgent.Runtime.Models;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

/// <summary>
/// A path recorded as an overlay file can later be supplied by the artifact's own
/// configuration. The record then ends; the file must not be removed or reported.
/// </summary>
public sealed class OverlayFileOwnershipTransitionTests : IDisposable
{
    private const string RelativePath = "odv.site.config.js";
    private const string Content = "window.odv = {};";
    private const string HostKey = "test-host";

    private readonly string _root = ArtifactImportTestScratch.Create("omp-overlay-transition");
    private readonly string _stateRoot;
    private readonly string _target;
    private readonly Guid _appInstanceId = Guid.NewGuid();
    private readonly AppliedOverlayFileReconciler.PayloadPathInventory _payload = new(
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "index.html" },
        IsComplete: true);

    public OverlayFileOwnershipTransitionTests()
    {
        _stateRoot = Path.Join(_root, "state");
        _target = Path.Join(_root, "target");
        Directory.CreateDirectory(_stateRoot);
        Directory.CreateDirectory(_target);
        File.WriteAllText(Path.Join(_target, RelativePath), Content);
        var bytes = Encoding.UTF8.GetBytes(Content);
        Assert.Null(AppliedOverlayFileInventory.TryWrite(
            _stateRoot,
            _target,
            _appInstanceId,
            "test-app",
            HostKey,
            [
                new AppliedOverlayFileEntry
                {
                    RelativePath = RelativePath,
                    ContentLength = bytes.Length,
                    ContentSha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()
                }
            ]));
    }

    public void Dispose() => ArtifactImportTestScratch.Delete(_root);

    [Theory]
    [InlineData(false, RelativePath, Content)]
    [InlineData(true, RelativePath, Content)]
    [InlineData(false, "./ODV.site.config.js", Content)]
    [InlineData(false, RelativePath, "window.odv = { changed: true };")]
    public void Path_now_supplied_by_artifact_configuration_ends_the_overlay_record(
        bool service,
        string suppliedPath,
        string contentOnDisk)
    {
        File.WriteAllText(Path.Join(_target, RelativePath), contentOnDisk);

        var plan = Plan(service, suppliedPath);

        Assert.False(plan.HasRemovals);
        Assert.Empty(plan.RetainedEntries);
        Assert.False(plan.HasRestores);
        Assert.Null(plan.Warning);
        Assert.True(plan.ShouldRefreshInventory);
        Assert.Empty(AppliedOverlayFileReconciler.ResolveInventoryForWrite(_target, [], plan));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Path_no_configuration_supplies_is_still_removed(bool service)
    {
        var plan = Plan(service, "other.config.js");

        Assert.Equal(RelativePath, Assert.Single(plan.RemoveEntries).RelativePath);
    }

    private OverlayRemovalPlan Plan(bool service, string suppliedPath)
    {
        ArtifactConfigurationFileDescriptor[] configurationFiles =
        [
            new() { ArtifactId = 42, RelativePath = suppliedPath, FileContent = Content }
        ];

        return service
            ? AppliedOverlayFileReconciler.Plan(
                _stateRoot,
                _target,
                new ServiceAppDeploymentDescriptor { AppInstanceId = _appInstanceId, HostKey = HostKey },
                [],
                _payload,
                configurationFiles)
            : AppliedOverlayFileReconciler.Plan(
                _stateRoot,
                _target,
                new WebAppDeploymentDescriptor { AppInstanceId = _appInstanceId, HostKey = HostKey },
                [],
                _payload,
                configurationFiles);
    }
}
