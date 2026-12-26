using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging.Abstractions;
using OpenModulePlatform.HostAgent.Runtime.Models;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

/// <summary>
/// The plain nesting check compares <see cref="Path.GetFullPath"/> strings, which resolves
/// ".." but not directory junctions or symlinks in ancestor folders. With real folders
/// C:\X\Content and C:\X\Content\pages plus a junction C:\X\Link -> C:\X\Content, the
/// pair SourcePath = C:\X\Link\pages / TargetPath = C:\X\Content looks disjoint while the
/// source is physically inside the target (and the reverse copies the tree into itself).
/// A skipped mirror must leave everything alone and let the mirrors after it still run.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class HostAgentFileMirrorLinkNestingTests : IDisposable
{
    private const string SkipReason =
        "This process cannot create a directory link (junction via mklink /J, then symlink privilege or Developer Mode); the link-nesting check was not exercised.";

    private readonly string _root = Path.Join(
        Path.GetTempPath(),
        "omp-mirror-link-tests-" + Guid.NewGuid().ToString("N"));

    private string? _linkPath;

    public HostAgentFileMirrorLinkNestingTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            // Remove the link itself first so the recursive delete below cannot
            // traverse it on runtimes that follow junctions.
            if (_linkPath is not null && Directory.Exists(_linkPath))
            {
                try
                {
                    Directory.Delete(_linkPath);
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }

            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best effort: a leftover temp tree must never fail the suite.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <param name="targetContainsSource">
    /// True: TargetPath is physically the parent of SourcePath through the link
    /// (stale-delete would wipe the source). False: TargetPath is physically below
    /// SourcePath through the link (the tree would be copied into itself).
    /// </param>
    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MirrorConfiguredFilesAsync_LinkNesting_SkipsOnlyThatMirror(bool targetContainsSource)
    {
        var content = Path.Join(_root, "Content");
        var pages = Path.Join(content, "pages");
        Directory.CreateDirectory(pages);
        var link = Path.Join(_root, "Link");
        Skip.IfNot(TryCreateDirectoryJunction(link, content), SkipReason);
        _linkPath = link;

        var healthySource = Path.Join(_root, "healthy");
        var healthyTarget = Path.Join(_root, "healthy-target");
        Directory.CreateDirectory(healthySource);
        await File.WriteAllTextAsync(Path.Join(healthySource, "mirrored.txt"), "content");

        string source;
        string target;
        if (targetContainsSource)
        {
            // Physically: source Content\pages is a child of target Content.
            source = Path.Join(link, "pages");
            target = content;
        }
        else
        {
            // Physically: target Content\pages is a child of source Content.
            source = content;
            target = Path.Join(link, "pages");
        }

        var sourceFile = Path.Join(source, "page.html");
        // Exists only when the mirror copied instead of skipping: for targetContainsSource
        // the source is copied onto the target root; otherwise the source tree is copied
        // into the physical target directory below it.
        var copiedFile = Path.Join(target, "page.html");
        var staleFile = Path.Join(target, "stale.html");
        await File.WriteAllTextAsync(sourceFile, "page");
        await File.WriteAllTextAsync(staleFile, "stale");

        var settings = new HostAgentSettings
        {
            FileMirrors =
            [
                new HostAgentFileMirrorSettings
                {
                    SourcePath = source,
                    TargetPath = target,
                    DeleteStaleTargetEntries = true
                },
                new HostAgentFileMirrorSettings
                {
                    SourcePath = healthySource,
                    TargetPath = healthyTarget,
                    DeleteStaleTargetEntries = true
                }
            ]
        };
        settings.FileMirrors[0].Validate();
        var service = new HostAgentFileMirrorService(
            new FakeOptionsMonitor<HostAgentSettings> { CurrentValue = settings },
            NullLogger<HostAgentFileMirrorService>.Instance);

        // The copy of a source into a target physically below it through the link
        // descends into directories it just created, so bound the red run: a mirror that
        // does not skip throws or is cancelled, and both are red (not green, not skip).
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            await service.MirrorConfiguredFilesAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            Assert.Fail("The mirror did not skip link-nested paths; the copy was still running after 60 s (tree copied into itself).");
        }

        Assert.True(File.Exists(sourceFile), "The skipped mirror deleted its own source file.");
        Assert.False(File.Exists(copiedFile), "The mirror copied through the link instead of skipping.");
        if (!targetContainsSource)
        {
            // The source tree copied into the physical target below it lands here first;
            // the copy then descends into directories it just created until the path gives
            // out, so the file assertions above still hold on broken code and only this
            // directory assertion turns the reverse direction red.
            Assert.False(
                Directory.Exists(Path.Join(target, "pages")),
                "The mirror copied the source tree into the target physically below it.");
        }
        Assert.True(File.Exists(staleFile), "The skipped mirror deleted a stale target entry.");
        Assert.True(
            File.Exists(Path.Join(healthyTarget, "mirrored.txt")),
            "The skipped mirror took the healthy mirror after it down with it.");
    }

    /// <summary>
    /// Creates a real directory link. A junction (mklink /J) needs no elevation, so it is
    /// tried first; a symlink is the fallback. Returns false when the platform refuses,
    /// so the test reports a skip instead of failing on an environment that cannot
    /// create one.
    /// </summary>
    private static bool TryCreateDirectoryJunction(string linkPath, string targetPath)
    {
        try
        {
            var startInfo = new ProcessStartInfo(
                "cmd.exe",
                $"/c mklink /J \"{linkPath}\" \"{targetPath}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var process = Process.Start(startInfo);
            if (process is not null)
            {
                process.WaitForExit(30_000);
                if (process.ExitCode == 0 && new DirectoryInfo(linkPath).Exists)
                {
                    return true;
                }

                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                }
                catch (Win32Exception)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException
            or UnauthorizedAccessException
            or Win32Exception
            or PlatformNotSupportedException
            or InvalidOperationException)
        {
        }

        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return Directory.Exists(linkPath) || new DirectoryInfo(linkPath).Exists;
        }
        catch (Exception ex) when (ex is IOException
            or UnauthorizedAccessException
            or PlatformNotSupportedException)
        {
            return false;
        }
    }
}
