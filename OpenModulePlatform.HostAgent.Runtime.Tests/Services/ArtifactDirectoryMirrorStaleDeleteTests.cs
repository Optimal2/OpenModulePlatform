using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

/// <summary>
/// The stale-entry pass may only delete a target file the source has verifiably dropped. A
/// source that cannot be read proves nothing about its content.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ArtifactDirectoryMirrorStaleDeleteTests : IDisposable
{
    private const FileSystemRights DeniedRights = FileSystemRights.ListDirectory | FileSystemRights.ReadAttributes;

    private readonly string _root = ArtifactImportTestScratch.Create("omp-mirror-stale");
    private readonly string _source;
    private readonly string _target;

    public ArtifactDirectoryMirrorStaleDeleteTests()
    {
        _source = Path.Join(_root, "source");
        _target = Path.Join(_root, "target");
        Directory.CreateDirectory(Path.Join(_source, "reports"));
        File.WriteAllText(Path.Join(_source, "index.html"), "index");
        File.WriteAllText(Path.Join(_source, "reports", "report.html"), "report");
        Mirror();
    }

    public void Dispose() => ArtifactImportTestScratch.Delete(_root);

    [SkippableFact]
    public void Unreadable_source_folder_fails_the_mirror_and_keeps_every_target_file()
    {
        var reports = new DirectoryInfo(Path.Join(_source, "reports"));
        var report = new FileInfo(Path.Join(_source, "reports", "report.html"));
        // A second file really was removed from the source: nothing is deleted while any part
        // of the comparison is unknown.
        File.Delete(Path.Join(_source, "index.html"));
        Deny(reports, report);
        try
        {
            Skip.If(
                File.Exists(report.FullName),
                "The deny rule does not apply to this account; the unreadable source was not exercised.");

            Assert.Throws<UnauthorizedAccessException>(Mirror);
        }
        finally
        {
            Allow(reports, report);
        }

        Assert.Equal("report", File.ReadAllText(Path.Join(_target, "reports", "report.html")));
        Assert.Equal("index", File.ReadAllText(Path.Join(_target, "index.html")));
    }

    [Fact]
    public void Entries_removed_from_a_readable_source_are_deleted()
    {
        Directory.Delete(Path.Join(_source, "reports"), recursive: true);

        Mirror();

        Assert.False(Directory.Exists(Path.Join(_target, "reports")));
        Assert.True(File.Exists(Path.Join(_target, "index.html")));
    }

    [Fact]
    public void Target_file_is_deleted_when_the_source_file_was_renamed()
    {
        File.Move(Path.Join(_source, "index.html"), Path.Join(_source, "start.html"));

        Mirror();

        Assert.False(File.Exists(Path.Join(_target, "index.html")));
        Assert.True(File.Exists(Path.Join(_target, "start.html")));
    }

    private void Mirror()
        => ArtifactDirectoryMirror.MirrorDirectory(_source, _target, [], CancellationToken.None);

    // Attributes stay readable while either the file or its folder grants access, so both are
    // denied explicitly instead of through inheritance.
    private static void Deny(DirectoryInfo directory, FileInfo file)
    {
        var fileAcl = file.GetAccessControl();
        fileAcl.AddAccessRule(DenyRule());
        file.SetAccessControl(fileAcl);
        var directoryAcl = directory.GetAccessControl();
        directoryAcl.AddAccessRule(DenyRule());
        directory.SetAccessControl(directoryAcl);
    }

    private static void Allow(DirectoryInfo directory, FileInfo file)
    {
        var directoryAcl = directory.GetAccessControl();
        directoryAcl.RemoveAccessRule(DenyRule());
        directory.SetAccessControl(directoryAcl);
        var fileAcl = file.GetAccessControl();
        fileAcl.RemoveAccessRule(DenyRule());
        file.SetAccessControl(fileAcl);
    }

    private static FileSystemAccessRule DenyRule()
        => new(WindowsIdentity.GetCurrent().User!, DeniedRights, AccessControlType.Deny);
}
