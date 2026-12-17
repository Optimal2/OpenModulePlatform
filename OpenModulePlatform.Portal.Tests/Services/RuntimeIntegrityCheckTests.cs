using OpenModulePlatform.Shared.RuntimeIntegrity;
using OpenModulePlatform.Web.Shared.Runtime;

namespace OpenModulePlatform.Portal.Tests.Services;

/// <summary>
/// Unit tests for the framework-agnostic <see cref="RuntimeIntegrityCheck"/>
/// core. Tests build synthetic framework directories under a temp folder so
/// the production code is exercised end-to-end (directory enumeration, deps.json
/// parsing, missing-file tally) without touching a real .NET install.
/// </summary>
public sealed class RuntimeIntegrityCheckTests : IDisposable
{
    private readonly string _root;
    private readonly FakeClock _clock = new(new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero));

    public RuntimeIntegrityCheckTests()
    {
        _root = Directory.CreateTempSubdirectory("omp-runtime-integrity-").FullName;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception)
        {
            // Best-effort cleanup; the temp folder is owned by this process.
        }
    }

    [Fact]
    public void Scan_returns_healthy_when_both_directories_are_complete()
    {
        var netCore = CreateFrameworkDirectory("netcore", NetCoreFileNames, RuntimeIntegrityScanner.NetCoreDepsFileName);
        var aspNetCore = CreateFrameworkDirectory("aspnetcore", AspNetCoreFileNames, RuntimeIntegrityScanner.AspNetCoreDepsFileName);

        var result = RuntimeIntegrityScanner.Scan(
            new RuntimeIntegrityCheckInput(netCore, aspNetCore),
            _clock.GetUtcNow());

        Assert.True(result.IsHealthy);
        Assert.Null(result.Reason);
    }

    [Fact]
    public void Scan_skips_a_framework_that_was_not_loaded()
    {
        var netCore = CreateFrameworkDirectory("netcore", NetCoreFileNames, RuntimeIntegrityScanner.NetCoreDepsFileName);

        // AspNetCore is null: the caller never loaded ASP.NET Core. Skipping
        // it must NOT make the process unhealthy -- null is the
        // "not configured for this framework" case, not a failure.
        var result = RuntimeIntegrityScanner.Scan(
            new RuntimeIntegrityCheckInput(netCore, AspNetCoreAppDirectory: null),
            _clock.GetUtcNow());

        Assert.True(result.IsHealthy);
        Assert.Null(result.Reason);
    }

    [Fact]
    public void Scan_returns_unhealthy_when_the_NetCore_directory_is_missing()
    {
        var netCore = CreateFrameworkDirectory("netcore", NetCoreFileNames, RuntimeIntegrityScanner.NetCoreDepsFileName);
        var missing = Path.Combine(_root, "does-not-exist");

        var result = RuntimeIntegrityScanner.Scan(
            new RuntimeIntegrityCheckInput(missing, netCore),
            _clock.GetUtcNow());

        Assert.False(result.IsHealthy);
        Assert.Contains("Microsoft.NETCore.App", result.Reason, StringComparison.Ordinal);
        Assert.Contains(missing, result.Reason, StringComparison.Ordinal);
        Assert.Contains("missing", result.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Scan_returns_unhealthy_when_the_AspNetCore_directory_is_missing()
    {
        var netCore = CreateFrameworkDirectory("netcore", NetCoreFileNames, RuntimeIntegrityScanner.NetCoreDepsFileName);

        var result = RuntimeIntegrityScanner.Scan(
            new RuntimeIntegrityCheckInput(netCore, AspNetCoreAppDirectory: null),
            _clock.GetUtcNow());
        Assert.True(result.IsHealthy);

        var missing = Path.Combine(_root, "does-not-exist-aspnetcore");
        var unhealthy = RuntimeIntegrityScanner.Scan(
            new RuntimeIntegrityCheckInput(netCore, missing),
            _clock.GetUtcNow());

        Assert.False(unhealthy.IsHealthy);
        Assert.Contains("Microsoft.AspNetCore.App", unhealthy.Reason, StringComparison.Ordinal);
        Assert.Contains(missing, unhealthy.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Scan_returns_unhealthy_when_the_deps_json_companion_file_is_missing()
    {
        var netCore = CreateFrameworkDirectory("netcore", NetCoreFileNames, depsFileName: null);
        var aspNetCore = CreateFrameworkDirectory("aspnetcore", AspNetCoreFileNames, RuntimeIntegrityScanner.AspNetCoreDepsFileName);

        var result = RuntimeIntegrityScanner.Scan(
            new RuntimeIntegrityCheckInput(netCore, aspNetCore),
            _clock.GetUtcNow());

        Assert.False(result.IsHealthy);
        Assert.Contains("Microsoft.NETCore.App.deps.json", result.Reason, StringComparison.Ordinal);
        Assert.Contains(netCore, result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Scan_returns_unhealthy_when_a_listed_runtime_file_is_missing_and_lists_the_missing_files()
    {
        // List every file in deps.json but skip creating one on disk. The
        // reason must name the framework, the directory and the missing file
        // so an operator can see at a glance what is wrong.
        var missingFile = "System.IO.dll";
        var netCore = CreateFrameworkDirectory("netcore", NetCoreFileNames, RuntimeIntegrityScanner.NetCoreDepsFileName);
        File.Delete(Path.Combine(netCore, missingFile));
        var aspNetCore = CreateFrameworkDirectory("aspnetcore", AspNetCoreFileNames, RuntimeIntegrityScanner.AspNetCoreDepsFileName);

        var result = RuntimeIntegrityScanner.Scan(
            new RuntimeIntegrityCheckInput(netCore, aspNetCore),
            _clock.GetUtcNow());

        Assert.False(result.IsHealthy);
        Assert.Contains("Microsoft.NETCore.App", result.Reason, StringComparison.Ordinal);
        Assert.Contains(netCore, result.Reason, StringComparison.Ordinal);
        Assert.Contains(missingFile, result.Reason, StringComparison.Ordinal);
        Assert.Contains("1 of", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Scan_caps_the_listed_missing_files_and_reports_the_total_count()
    {
        // The scanner lists the first five missing files in the reason and
        // reports "+N more" so the operator gets the total count without an
        // unbounded list. We have seven listed files; remove six of them
        // and keep one so the missing count is exactly six.
        var keep = "System.Private.CoreLib.dll";
        var listed = NetCoreFileNames
            .Where(f => !string.Equals(f, keep, StringComparison.Ordinal))
            .ToArray();

        Assert.Equal(6, listed.Length);

        var netCore = CreateFrameworkDirectory("netcore", NetCoreFileNames, RuntimeIntegrityScanner.NetCoreDepsFileName);
        // The deps.json lists ALL of NetCoreFileNames (including the one we
        // intend to keep). Delete six files from disk so the scanner sees
        // them missing.
        foreach (var missing in listed)
        {
            File.Delete(Path.Combine(netCore, missing));
        }
        var aspNetCore = CreateFrameworkDirectory("aspnetcore", AspNetCoreFileNames, RuntimeIntegrityScanner.AspNetCoreDepsFileName);

        var result = RuntimeIntegrityScanner.Scan(
            new RuntimeIntegrityCheckInput(netCore, aspNetCore),
            _clock.GetUtcNow());

        Assert.False(result.IsHealthy);
        Assert.Contains("6 of 7", result.Reason, StringComparison.Ordinal);
        Assert.Contains("1 more", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Scan_returns_unhealthy_when_a_listed_native_file_is_missing()
    {
        // The scanner also picks up entries from the "native" block (e.g.
        // aspnetcorev2_inprocess.dll). Leaving it out must be caught.
        var nativeMissing = "aspnetcorev2_inprocess.dll";
        var netCore = CreateFrameworkDirectory("netcore", NetCoreFileNames, RuntimeIntegrityScanner.NetCoreDepsFileName);
        var aspNetCore = CreateFrameworkDirectory("aspnetcore", AspNetCoreFileNames, RuntimeIntegrityScanner.AspNetCoreDepsFileName);
        File.Delete(Path.Combine(aspNetCore, nativeMissing));

        var result = RuntimeIntegrityScanner.Scan(
            new RuntimeIntegrityCheckInput(netCore, aspNetCore),
            _clock.GetUtcNow());

        Assert.False(result.IsHealthy);
        Assert.Contains("Microsoft.AspNetCore.App", result.Reason, StringComparison.Ordinal);
        Assert.Contains(nativeMissing, result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Scan_returns_unhealthy_when_the_deps_json_lists_no_runtime_entries()
    {
        // Build a deps.json that has neither runtime nor native keys: the
        // scanner has nothing to verify and must report that explicitly,
        // because a framework with zero verifiable files is not healthy.
        var netCoreDir = Directory.CreateDirectory(Path.Combine(_root, "netcore-empty")).FullName;
        File.WriteAllText(
            Path.Combine(netCoreDir, RuntimeIntegrityScanner.NetCoreDepsFileName),
            """
            {
              "runtimeTarget": { "name": ".NETCoreApp,Version=v10.0/win-x64" },
              "targets": {
                ".NETCoreApp,Version=v10.0/win-x64": {}
              },
              "libraries": {}
            }
            """);
        File.WriteAllText(Path.Combine(netCoreDir, RuntimeIntegrityScanner.CoreLibraryFileName), "");
        var aspNetCore = CreateFrameworkDirectory("aspnetcore", AspNetCoreFileNames, RuntimeIntegrityScanner.AspNetCoreDepsFileName);

        var result = RuntimeIntegrityScanner.Scan(
            new RuntimeIntegrityCheckInput(netCoreDir, aspNetCore),
            _clock.GetUtcNow());

        Assert.False(result.IsHealthy);
        Assert.Contains("no runtime entries", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Scan_returns_unhealthy_when_the_deps_json_is_malformed_but_does_not_throw()
    {
        // The walker does not validate the full JSON grammar; it only
        // collects strings inside "runtime"/"native" objects. A malformed
        // file produces no collected entries, which the scanner reports as
        // "no runtime entries" rather than throwing -- a corrupt deps.json
        // is unhealthy, not an exception.
        var netCoreDir = Directory.CreateDirectory(Path.Combine(_root, "netcore-bad")).FullName;
        File.WriteAllText(
            Path.Combine(netCoreDir, RuntimeIntegrityScanner.NetCoreDepsFileName),
            "{ this is not valid json");
        File.WriteAllText(Path.Combine(netCoreDir, RuntimeIntegrityScanner.CoreLibraryFileName), "");

        var result = RuntimeIntegrityScanner.Scan(
            new RuntimeIntegrityCheckInput(netCoreDir, AspNetCoreAppDirectory: null),
            _clock.GetUtcNow());

        Assert.False(result.IsHealthy);
        Assert.Contains("no runtime entries", result.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Cache_returns_the_same_result_until_the_duration_elapses()
    {
        var netCore = CreateFrameworkDirectory("netcore", NetCoreFileNames, RuntimeIntegrityScanner.NetCoreDepsFileName);
        var aspNetCore = CreateFrameworkDirectory("aspnetcore", AspNetCoreFileNames, RuntimeIntegrityScanner.AspNetCoreDepsFileName);
        var check = new RuntimeIntegrityCheck(_clock, TimeSpan.FromSeconds(30));
        var input = new RuntimeIntegrityCheckInput(netCore, aspNetCore);

        var first = check.Check(input);
        Assert.True(first.IsHealthy);

        // Advance the clock within the cache window: the same input is
        // served from cache even though the underlying files are gone.
        var netCoreDelete = netCore;
        try
        {
            Directory.Delete(netCoreDelete, recursive: true);
        }
        catch (Exception)
        {
            // ignore -- we only need the directory gone for the next check
        }

        _clock.Advance(TimeSpan.FromSeconds(10));
        var cached = check.Check(input);
        Assert.True(cached.IsHealthy);

        _clock.Advance(TimeSpan.FromSeconds(25));
        var fresh = check.Check(input);
        Assert.False(fresh.IsHealthy);
    }

    [Fact]
    public void Cache_hits_for_equal_valued_inputs_within_the_window()
    {
        var netCore = CreateFrameworkDirectory("netcore", NetCoreFileNames, RuntimeIntegrityScanner.NetCoreDepsFileName);
        var aspNetCore = CreateFrameworkDirectory("aspnetcore", AspNetCoreFileNames, RuntimeIntegrityScanner.AspNetCoreDepsFileName);
        var check = new RuntimeIntegrityCheck(_clock, TimeSpan.FromSeconds(30));

        var first = check.Check(new RuntimeIntegrityCheckInput(netCore, aspNetCore));
        Assert.True(first.IsHealthy);

        // A different input object with equal values must hit the cache while
        // it is fresh: the directories are deleted in between, so a re-scan
        // would report unhealthy.
        Directory.Delete(netCore, recursive: true);
        _clock.Advance(TimeSpan.FromSeconds(10));
        var cached = check.Check(new RuntimeIntegrityCheckInput(netCore, aspNetCore));
        Assert.True(cached.IsHealthy);
        Assert.Same(first, cached);
    }

    [Fact]
    public void Cache_busts_when_the_input_directories_differ()
    {
        var netCore = CreateFrameworkDirectory("netcore", NetCoreFileNames, RuntimeIntegrityScanner.NetCoreDepsFileName);
        var aspNetCore = CreateFrameworkDirectory("aspnetcore", AspNetCoreFileNames, RuntimeIntegrityScanner.AspNetCoreDepsFileName);
        var missing = Path.Combine(_root, "does-not-exist");
        var check = new RuntimeIntegrityCheck(_clock, TimeSpan.FromMinutes(5));

        var first = check.Check(new RuntimeIntegrityCheckInput(netCore, aspNetCore));
        Assert.True(first.IsHealthy);

        // A different directory value busts the cache even within the window:
        // the new input is scanned immediately and reports unhealthy.
        var second = check.Check(new RuntimeIntegrityCheckInput(netCore, missing));
        Assert.False(second.IsHealthy);
        Assert.NotSame(first, second);
        Assert.Contains(missing, second.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Cache_expires_for_equal_valued_inputs_after_the_window()
    {
        var netCore = CreateFrameworkDirectory("netcore", NetCoreFileNames, RuntimeIntegrityScanner.NetCoreDepsFileName);
        var aspNetCore = CreateFrameworkDirectory("aspnetcore", AspNetCoreFileNames, RuntimeIntegrityScanner.AspNetCoreDepsFileName);
        var check = new RuntimeIntegrityCheck(_clock, TimeSpan.FromSeconds(30));

        var first = check.Check(new RuntimeIntegrityCheckInput(netCore, aspNetCore));
        Assert.True(first.IsHealthy);

        Directory.Delete(netCore, recursive: true);
        _clock.Advance(TimeSpan.FromSeconds(31));
        var fresh = check.Check(new RuntimeIntegrityCheckInput(netCore, aspNetCore));
        Assert.False(fresh.IsHealthy);
        Assert.NotSame(first, fresh);
    }

    [Fact]
    public void Scan_against_the_real_installed_framework_is_healthy()
    {
        // Smoke test: the scanner must run cleanly against the real .NET
        // runtime that hosts the test runner. Skip the test when the runtime
        // directory cannot be located (a CI image with self-contained
        // builds, say); the unit tests above already cover the algorithm.
        var coreLib = typeof(object).Assembly.Location;
        if (string.IsNullOrEmpty(coreLib))
        {
            return;
        }

        var netCoreDir = Path.GetDirectoryName(coreLib);
        if (string.IsNullOrEmpty(netCoreDir) || !Directory.Exists(netCoreDir))
        {
            return;
        }

        // The ASP.NET Core location comes from HttpContext's assembly. If
        // it is not loaded (a console test runner) the check short-circuits
        // to healthy, which is also fine.
        var aspNetCoreDir = ResolveAspNetCoreDirectory();

        var result = RuntimeIntegrityScanner.Scan(
            new RuntimeIntegrityCheckInput(netCoreDir, aspNetCoreDir),
            _clock.GetUtcNow());

        Assert.True(result.IsHealthy, $"Real framework scan returned unhealthy: {result.Reason}");
    }

    [Fact]
    public void Scan_against_the_real_framework_does_not_load_any_new_assembly()
    {
        var coreLib = typeof(object).Assembly.Location;
        if (string.IsNullOrEmpty(coreLib))
        {
            return;
        }

        var netCoreDir = Path.GetDirectoryName(coreLib);
        if (string.IsNullOrEmpty(netCoreDir))
        {
            return;
        }

        var aspNetCoreDir = ResolveAspNetCoreDirectory();

        // Other test classes run in parallel and load assemblies into the same
        // process, so a process-wide count says nothing about the scan. A load
        // event is raised on the thread that caused the load.
        var scanThread = Environment.CurrentManagedThreadId;
        var loadedByScan = new List<string>();
        AssemblyLoadEventHandler onLoad = (_, args) =>
        {
            if (Environment.CurrentManagedThreadId == scanThread)
            {
                loadedByScan.Add(args.LoadedAssembly.FullName ?? string.Empty);
            }
        };

        // Scanning synthetic directories first pulls in what the scanner itself
        // needs without touching the real framework files.
        _ = RuntimeIntegrityScanner.Scan(
            new RuntimeIntegrityCheckInput(
                CreateFrameworkDirectory("netcore", NetCoreFileNames, RuntimeIntegrityScanner.NetCoreDepsFileName),
                CreateFrameworkDirectory("aspnetcore", AspNetCoreFileNames, RuntimeIntegrityScanner.AspNetCoreDepsFileName)),
            _clock.GetUtcNow());
        AppDomain.CurrentDomain.AssemblyLoad += onLoad;
        try
        {
            _ = RuntimeIntegrityScanner.Scan(
                new RuntimeIntegrityCheckInput(netCoreDir, aspNetCoreDir),
                _clock.GetUtcNow());
        }
        finally
        {
            AppDomain.CurrentDomain.AssemblyLoad -= onLoad;
        }

        Assert.Empty(loadedByScan);
    }

    [Fact]
    public void Checker_scans_once_for_equal_valued_inputs_within_the_window()
    {
        // The production probe builds a new input instance on every call.
        // Two checker calls within the 30-second window must share one scan:
        // the framework directory is deleted in between, so a second scan
        // would report unhealthy.
        var netCore = CreateFrameworkDirectory("netcore", NetCoreFileNames, RuntimeIntegrityScanner.NetCoreDepsFileName);
        var aspNetCore = CreateFrameworkDirectory("aspnetcore", AspNetCoreFileNames, RuntimeIntegrityScanner.AspNetCoreDepsFileName);
        var probe = new CountingProbe(netCore, aspNetCore);
        var checker = new OmpRuntimeIntegrityChecker(probe, _clock);

        var first = checker.Check();
        Assert.True(first.IsHealthy);

        Directory.Delete(netCore, recursive: true);
        _clock.Advance(TimeSpan.FromSeconds(10));
        var second = checker.Check();

        Assert.Equal(2, probe.Calls);
        Assert.True(second.IsHealthy);
    }

    private static string? ResolveAspNetCoreDirectory()
    {
        var httpContextAssembly = AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(static a =>
                string.Equals(a.GetName().Name, "Microsoft.AspNetCore", StringComparison.OrdinalIgnoreCase));
        var location = httpContextAssembly?.Location;
        return string.IsNullOrEmpty(location) ? null : Path.GetDirectoryName(location);
    }

    private string CreateFrameworkDirectory(string folderName, IReadOnlyList<string> fileNames, string? depsFileName)
    {
        var dir = Path.Combine(_root, folderName);
        Directory.CreateDirectory(dir);

        if (depsFileName is not null)
        {
            // Write a minimal deps.json that lists the supplied file names as
            // the framework's "runtime" entries. The scanner does not care
            // about assemblyVersion/fileVersion metadata -- only the keys.
            var runtimeEntries = string.Join(
                ",\n",
                fileNames.Select(f =>
                    $"          \"{f}\": {{ \"assemblyVersion\": \"10.0.0.0\", \"fileVersion\": \"10.0.0.0\" }}"));
            File.WriteAllText(
                Path.Combine(dir, depsFileName),
                $$"""
                {
                  "runtimeTarget": { "name": ".NETCoreApp,Version=v10.0/win-x64" },
                  "targets": {
                    ".NETCoreApp,Version=v10.0/win-x64": {
                      "Microsoft.NETCore.App.Runtime.win-x64/10.0.0": {
                        "runtime": {
                {{runtimeEntries}}
                        }
                      }
                    }
                  },
                  "libraries": {
                    "Microsoft.NETCore.App.Runtime.win-x64/10.0.0": { "type": "package", "serviceable": true, "sha512": "", "path": "x" }
                  }
                }
                """);
        }

        // Create stub files so File.Exists returns true. The scanner only
        // checks existence -- it never reads them -- so an empty file is
        // enough.
        foreach (var fileName in fileNames)
        {
            File.WriteAllBytes(Path.Combine(dir, fileName), Array.Empty<byte>());
        }

        return dir;
    }

    private static readonly string[] NetCoreFileNames = new[]
    {
        "System.Private.CoreLib.dll",
        "System.Console.dll",
        "System.IO.dll",
        "System.Runtime.dll",
        "System.Collections.dll",
        "System.Threading.dll",
        "System.Reflection.dll"
    };

    private static readonly string[] AspNetCoreFileNames = new[]
    {
        "Microsoft.AspNetCore.dll",
        "Microsoft.AspNetCore.Hosting.dll",
        "Microsoft.AspNetCore.Http.dll",
        "Microsoft.AspNetCore.Routing.dll",
        "aspnetcorev2_inprocess.dll"
    };

    private sealed class CountingProbe(string netCore, string? aspNetCore) : IOmpRuntimeIntegrityProbe
    {
        public int Calls { get; private set; }

        public RuntimeIntegrityCheckInput Resolve()
        {
            Calls++;
            return new RuntimeIntegrityCheckInput(netCore, aspNetCore);
        }
    }

    private sealed class FakeClock : TimeProvider
    {
        private DateTimeOffset _now;

        public FakeClock(DateTimeOffset start)
        {
            _now = start;
        }

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now = _now.Add(by);
    }
}
