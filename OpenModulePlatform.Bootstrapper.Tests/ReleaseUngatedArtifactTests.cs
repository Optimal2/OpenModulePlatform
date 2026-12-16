namespace OpenModulePlatform.Bootstrapper.Tests;

/// <summary>
/// Offline tests for the F6 refusal: a signed release must not ship artifact
/// packages that no configured source component backs, because the release
/// version gate never evaluates them. Only the latest version per slot is
/// judged, mirroring the universal package build's latest-only selection:
/// older library versions are never written.
/// </summary>
public sealed class ReleaseUngatedArtifactTests
{
    private const string Planned =
        "omp-portal__omp-portal__web-app__portal__0.3.423.zip";

    private const string Other =
        "other-module__other-app__service__other-target__1.0.0.zip";

    [Fact]
    public void NoLibraryFiles_ReturnsEmpty()
    {
        var ungated = Program.FindReleaseUngatedArtifactPackages([Planned], []);

        Assert.Empty(ungated);
    }

    [Fact]
    public void PlannedPackages_AreNotUngated()
    {
        var ungated = Program.FindReleaseUngatedArtifactPackages(
            [Planned],
            [$"C:\\library\\{Planned}"]);

        Assert.Empty(ungated);
    }

    [Fact]
    public void UnplannedArtifactPackage_IsUngated()
    {
        var ungated = Program.FindReleaseUngatedArtifactPackages(
            [Planned],
            [$"C:\\library\\{Planned}", $"C:\\payload\\{Other}"]);

        Assert.Equal([Other], ungated);
    }

    [Fact]
    public void NonArtifactZips_AreIgnored()
    {
        var ungated = Program.FindReleaseUngatedArtifactPackages(
            [Planned],
            [
                "C:\\library\\readme.zip",
                "C:\\library\\OpenModulePlatform.Bootstrapper.zip",
                "C:\\library\\notes.txt",
            ]);

        Assert.Empty(ungated);
    }

    [Fact]
    public void OlderVersionsOfPlannedComponent_AreIgnored()
    {
        var oldPlanned = "omp-portal__omp-portal__web-app__portal__0.3.422";

        var ungated = Program.FindReleaseUngatedArtifactPackages(
            [Planned],
            [$"C:\\library\\{Planned}", $"C:\\library\\{oldPlanned}"]);

        Assert.Empty(ungated);
    }

    [Fact]
    public void ForeignItemThatIsLatestInItsSlot_IsUngated()
    {
        var oldForeign = "other-module__other-app__service__other-target__0.9.0.zip";

        var ungated = Program.FindReleaseUngatedArtifactPackages(
            [Planned],
            [$"C:\\library\\{oldForeign}", $"C:\\payload\\{Other}"]);

        Assert.Equal([Other], ungated);
    }

    [Fact]
    public void Match_IsCaseInsensitive_AndSorted()
    {
        var second = "a-module__a-app__service__t__2.0.0.zip";
        var ungated = Program.FindReleaseUngatedArtifactPackages(
            [Planned.ToUpperInvariant()],
            [$"C:\\library\\{Other}", $"C:\\library\\{second}", $"C:\\library\\{Planned}"]);

        Assert.Equal([second, Other], ungated);
    }
}
