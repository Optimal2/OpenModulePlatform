using System.Diagnostics;
using System.Text.Json;
using Xunit.Abstractions;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

/// <summary>
/// The restore script against a throwaway test database: plan changes nothing,
/// apply restores, a pointer that has moved again is left alone, and unknown
/// tables or missing old artifacts refuse the whole run.
/// </summary>
public sealed class RestoreArtifactPointersScriptTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _root = ArtifactImportTestScratch.Create("omp-restore-script");
    private readonly OmpHostArtifactRepositoryTestDatabase _database;
    private readonly Guid _appInstanceId;
    private readonly int _templateRowId;
    private readonly Guid _hostId;
    private readonly string _receiptPath;

    public RestoreArtifactPointersScriptTests(ITestOutputHelper output)
    {
        _output = output;
        _database = new OmpHostArtifactRepositoryTestDatabase();
        try
        {
            _database.CreateConfigurationFileResolutionTables();
            _database.InsertArtifactWithApp(80, "web-app", "0.9.0", "sample", "sample_app");
            _database.InsertArtifactForExistingApp(90, "web-app", "1.0.0");
            _database.InsertArtifactForExistingApp(91, "web-app", "1.0.1");

            _appInstanceId = _database.InsertAppInstanceForApp(1, artifactId: 90);
            _templateRowId = _database.InsertTemplateAppInstance(appId: 1, artifactId: 90);
            _hostId = _database.InsertHost("restore-host");
            _database.UpsertHostAgentDesiredState(_hostId, artifactId: 90);

            _receiptPath = Path.Join(_root, "package.receipt.json");
            File.WriteAllText(_receiptPath, JsonSerializer.Serialize(new
            {
                formatVersion = 1,
                importedUtc = DateTimeOffset.UtcNow,
                packageFile = "package.zip",
                packageKey = "test-package",
                packageVersion = "9.9.9",
                backup = new { status = "ok", latestFinish = (DateTime?)null, ageHours = (double?)null },
                items = new[] { new { kind = "artifact-package", path = "artifacts/a.zip", status = "Imported" } },
                pointerMoves = new object[]
                {
                    new { table = "omp.AppInstances", rowId = _appInstanceId.ToString("D"), oldArtifactId = (int?)80, oldVersion = "0.9.0", newArtifactId = (int?)90, newVersion = "1.0.0" },
                    new { table = "omp.InstanceTemplateAppInstances", rowId = _templateRowId.ToString(), oldArtifactId = (int?)null, oldVersion = (string?)null, newArtifactId = (int?)90, newVersion = "1.0.0" },
                    new { table = "omp.HostAgentDesiredStates", rowId = _hostId.ToString("D"), oldArtifactId = (int?)80, oldVersion = "0.9.0", newArtifactId = (int?)90, newVersion = "1.0.0" }
                }
            }));
        }
        catch
        {
            _database.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        _database.Dispose();
        ArtifactImportTestScratch.Delete(_root);
    }

    [Fact]
    public void Plan_ChangesNothing()
    {
        var output = RunScript(apply: false);

        Assert.Contains("Plan only", output, StringComparison.Ordinal);
        Assert.Equal(90, _database.GetAppInstanceArtifactId(_appInstanceId));
        Assert.Equal(90, _database.GetTemplateAppDesiredArtifactId(_templateRowId));
        Assert.Equal(90, _database.GetHostAgentDesiredArtifactId(_hostId));
    }

    [Fact]
    public void Apply_RestoresPointers_ToFirstOldValue()
    {
        var output = RunScript(apply: true);

        Assert.Contains("Applied 3 pointer restore(s).", output, StringComparison.Ordinal);
        Assert.Equal(80, _database.GetAppInstanceArtifactId(_appInstanceId));
        Assert.Null(_database.GetTemplateAppDesiredArtifactId(_templateRowId));
        Assert.Equal(80, _database.GetHostAgentDesiredArtifactId(_hostId));
    }

    [Fact]
    public void Apply_LeavesPointerThatHasMovedAgain()
    {
        _database.SetAppInstanceArtifactId(_appInstanceId, 91);

        var output = RunScript(apply: true);

        Assert.Contains("moved again", output, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(91, _database.GetAppInstanceArtifactId(_appInstanceId));
        Assert.Null(_database.GetTemplateAppDesiredArtifactId(_templateRowId));
        Assert.Equal(80, _database.GetHostAgentDesiredArtifactId(_hostId));
    }

    [Fact]
    public void UnknownTable_RefusesWholeRun_BeforeAnythingChanges()
    {
        var receipt = Path.Join(_root, "unknown-table.receipt.json");
        File.WriteAllText(receipt, JsonSerializer.Serialize(new
        {
            formatVersion = 1,
            pointerMoves = new[]
            {
                new { table = "omp.NoSuchTable", rowId = "1", oldArtifactId = (int?)80, oldVersion = "0.9.0", newArtifactId = (int?)90, newVersion = "1.0.0" }
            }
        }));

        var exit = TryRunScript(receipt, apply: true, out var output);
        _output.WriteLine(output);

        Assert.NotEqual(0, exit);
        Assert.Contains("unknown table", output, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(90, _database.GetAppInstanceArtifactId(_appInstanceId));
    }

    [Fact]
    public void MissingOldArtifact_RefusesWholeRun_BeforeAnythingChanges()
    {
        var receipt = Path.Join(_root, "missing-old.receipt.json");
        File.WriteAllText(receipt, JsonSerializer.Serialize(new
        {
            formatVersion = 1,
            pointerMoves = new[]
            {
                new { table = "omp.AppInstances", rowId = _appInstanceId.ToString("D"), oldArtifactId = (int?)4242, oldVersion = "9.9.9", newArtifactId = (int?)90, newVersion = "1.0.0" }
            }
        }));

        var exit = TryRunScript(receipt, apply: true, out var output);
        _output.WriteLine(output);

        Assert.NotEqual(0, exit);
        Assert.Contains("no longer exist", output, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(90, _database.GetAppInstanceArtifactId(_appInstanceId));
    }

    [Fact]
    public void UnknownFormatVersion_IsRefused()
    {
        var receipt = Path.Join(_root, "future.receipt.json");
        File.WriteAllText(receipt, JsonSerializer.Serialize(new { formatVersion = 999, pointerMoves = new object[0] }));

        var exit = TryRunScript(receipt, apply: false, out var output);

        Assert.NotEqual(0, exit);
        Assert.Contains("format version", output, StringComparison.OrdinalIgnoreCase);
    }

    private string RunScript(bool apply)
    {
        var exit = TryRunScript(_receiptPath, apply, out var output);
        Assert.Equal(0, exit);
        return output;
    }

    private int TryRunScript(string receipt, bool apply, out string output)
    {
        var script = FindScript();
        var arguments = "-NoProfile -NonInteractive -File \"" + script + "\""
            + " -ReceiptPath \"" + receipt + "\""
            + " -ServerInstance \"" + _database.ServerName + "\""
            + " -Database \"" + _database.DatabaseName + "\""
            + (apply ? " -Apply" : string.Empty);
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "pwsh",
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };
        process.Start();
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        Assert.True(process.WaitForExit(120000), "Restore script timed out.");
        output = stdout + stderr;
        return process.ExitCode;
    }

    private static string FindScript()
    {
        // The test binary lives under the repository checkout: walk up to the
        // repository root (marked by omp-components.json) and then into scripts.
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Join(directory.FullName, "omp-components.json")))
            {
                var candidate = Path.Join(directory.FullName, "scripts", "deployment", "Restore-OmpArtifactPointers.ps1");
                if (File.Exists(candidate))
                {
                    return candidate;
                }

                break;
            }

            directory = directory.Parent;
        }

        throw new FileNotFoundException("Could not locate scripts/deployment/Restore-OmpArtifactPointers.ps1 from the test binary.");
    }
}
