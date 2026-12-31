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
            _database.EnsureHostAgentDesiredStateImportColumns();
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

    [Theory]
    [MemberData(nameof(AvailableShells))]
    public void Plan_ChangesNothing(string shell)
    {
        var output = RunScript(shell, apply: false);

        Assert.Contains("Plan only", output, StringComparison.Ordinal);
        Assert.Equal(90, _database.GetAppInstanceArtifactId(_appInstanceId));
        Assert.Equal(90, _database.GetTemplateAppDesiredArtifactId(_templateRowId));
        Assert.Equal(90, _database.GetHostAgentDesiredArtifactId(_hostId));
    }

    [Theory]
    [MemberData(nameof(AvailableShells))]
    public void Apply_RestoresPointers_ToFirstOldValue(string shell)
    {
        var output = RunScript(shell, apply: true);

        Assert.Contains("Applied 3 pointer restore(s).", output, StringComparison.Ordinal);
        Assert.Equal(80, _database.GetAppInstanceArtifactId(_appInstanceId));
        Assert.Null(_database.GetTemplateAppDesiredArtifactId(_templateRowId));
        Assert.Equal(80, _database.GetHostAgentDesiredArtifactId(_hostId));
    }

    [Theory]
    [MemberData(nameof(AvailableShells))]
    public void Apply_LeavesPointerThatHasMovedAgain(string shell)
    {
        _database.SetAppInstanceArtifactId(_appInstanceId, 91);

        var output = RunScript(shell, apply: true);

        Assert.Contains("moved again", output, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(91, _database.GetAppInstanceArtifactId(_appInstanceId));
        Assert.Null(_database.GetTemplateAppDesiredArtifactId(_templateRowId));
        Assert.Equal(80, _database.GetHostAgentDesiredArtifactId(_hostId));
    }

    [Theory]
    [MemberData(nameof(AvailableShells))]
    public void Apply_RestoresFirstOldValue_WhenCurrentEqualsLastNew(string shell)
    {
        // F9: one row moved A -> B -> C. The pointer holds the last new value C,
        // so it restores to the first old value A.
        _database.SetAppInstanceArtifactId(_appInstanceId, 91);
        var receipt = WriteChainedReceipt(
            ("omp.AppInstances", _appInstanceId.ToString("D"), 80, "0.9.0", 90, "1.0.0"),
            ("omp.AppInstances", _appInstanceId.ToString("D"), 90, "1.0.0", 91, "1.0.1"));

        var output = RunScript(shell, receipt, apply: true);

        Assert.Contains("Applied 1 pointer restore(s).", output, StringComparison.Ordinal);
        Assert.Equal(80, _database.GetAppInstanceArtifactId(_appInstanceId));
    }

    [Theory]
    [MemberData(nameof(AvailableShells))]
    public void Apply_LeavesRow_WhenCurrentIsNotLastNew(string shell)
    {
        // F9: one row moved A -> B -> C, but the pointer holds the middle value B.
        // It has moved again, so nothing is restored.
        var receipt = WriteChainedReceipt(
            ("omp.AppInstances", _appInstanceId.ToString("D"), 80, "0.9.0", 90, "1.0.0"),
            ("omp.AppInstances", _appInstanceId.ToString("D"), 90, "1.0.0", 91, "1.0.1"));

        var output = RunScript(shell, receipt, apply: true);

        Assert.Contains("Applied 0 pointer restore(s).", output, StringComparison.Ordinal);
        Assert.Contains("moved again", output, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(90, _database.GetAppInstanceArtifactId(_appInstanceId));
    }

    [Theory]
    [MemberData(nameof(AvailableShells))]
    public void Apply_SetsUpdatedUtc_OnRestoredRows(string shell)
    {
        // F10: the restore stamps UpdatedUtc on every table that carries it.
        var workerId = _database.InsertWorkerInstance(_appInstanceId, artifactId: 90);
        Assert.Null(_database.GetUpdatedUtc("omp.AppInstances", "AppInstanceId", _appInstanceId));
        Assert.Null(_database.GetUpdatedUtc("omp.InstanceTemplateAppInstances", "InstanceTemplateAppInstanceId", _templateRowId));
        Assert.Null(_database.GetUpdatedUtc("omp.HostAgentDesiredStates", "HostId", _hostId));
        Assert.Null(_database.GetUpdatedUtc("omp.WorkerInstances", "WorkerInstanceId", workerId));
        var receipt = WriteChainedReceipt(
            ("omp.AppInstances", _appInstanceId.ToString("D"), 80, "0.9.0", 90, "1.0.0"),
            ("omp.InstanceTemplateAppInstances", _templateRowId.ToString(), null, null, 90, "1.0.0"),
            ("omp.HostAgentDesiredStates", _hostId.ToString("D"), 80, "0.9.0", 90, "1.0.0"),
            ("omp.WorkerInstances", workerId.ToString("D"), 80, "0.9.0", 90, "1.0.0"));

        var output = RunScript(shell, receipt, apply: true);

        Assert.Contains("Applied 4 pointer restore(s).", output, StringComparison.Ordinal);
        Assert.NotNull(_database.GetUpdatedUtc("omp.AppInstances", "AppInstanceId", _appInstanceId));
        Assert.NotNull(_database.GetUpdatedUtc("omp.InstanceTemplateAppInstances", "InstanceTemplateAppInstanceId", _templateRowId));
        Assert.NotNull(_database.GetUpdatedUtc("omp.HostAgentDesiredStates", "HostId", _hostId));
        Assert.NotNull(_database.GetUpdatedUtc("omp.WorkerInstances", "WorkerInstanceId", workerId));
    }

    [Theory]
    [MemberData(nameof(AvailableShells))]
    public void Apply_PrintsWholePlan_BeforeFirstChange(string shell)
    {
        // F11: the whole plan prints before the first change, with -Apply too.
        var output = RunScript(shell, apply: true);

        var planIndex = output.IndexOf("Would restore", StringComparison.Ordinal);
        var appliedIndex = output.IndexOf("Applied 3 pointer restore(s).", StringComparison.Ordinal);
        Assert.True(planIndex >= 0, "Expected the plan before the changes.");
        Assert.True(appliedIndex > planIndex, "Expected the whole plan before the first change.");
    }

    [Theory]
    [MemberData(nameof(AvailableShells))]
    public void Apply_SaysWhenOldArtifactIsDisabled_AndStillRestores(string shell)
    {
        // F11: a disabled old artifact is named but the pointer is still restored.
        _database.SetArtifactEnabled(80, false);

        var output = RunScript(shell, apply: true);

        Assert.Contains("disabled", output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Applied 3 pointer restore(s).", output, StringComparison.Ordinal);
        Assert.Equal(80, _database.GetAppInstanceArtifactId(_appInstanceId));
    }

    [Theory]
    [MemberData(nameof(AvailableShells))]
    public void UnknownTable_RefusesWholeRun_BeforeAnythingChanges(string shell)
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

        var exit = TryRunScript(shell, receipt, apply: true, out var output);
        _output.WriteLine(output);

        Assert.NotEqual(0, exit);
        Assert.Contains("unknown table", output, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(90, _database.GetAppInstanceArtifactId(_appInstanceId));
    }

    [Theory]
    [MemberData(nameof(AvailableShells))]
    public void MissingOldArtifact_RefusesWholeRun_BeforeAnythingChanges(string shell)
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

        var exit = TryRunScript(shell, receipt, apply: true, out var output);
        _output.WriteLine(output);

        Assert.NotEqual(0, exit);
        Assert.Contains("no longer exist", output, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(90, _database.GetAppInstanceArtifactId(_appInstanceId));
    }

    [Theory]
    [MemberData(nameof(AvailableShells))]
    public void UnknownFormatVersion_IsRefused(string shell)
    {
        var receipt = Path.Join(_root, "future.receipt.json");
        File.WriteAllText(receipt, JsonSerializer.Serialize(new { formatVersion = 999, pointerMoves = new object[0] }));

        var exit = TryRunScript(shell, receipt, apply: false, out var output);

        Assert.NotEqual(0, exit);
        Assert.Contains("format version", output, StringComparison.OrdinalIgnoreCase);
    }

    public static IEnumerable<object[]> AvailableShells()
    {
        // F12: the script must work in Windows PowerShell 5.1 as well as pwsh;
        // the suite exercises both shells when both exist.
        yield return new object[] { "pwsh" };
        if (PowerShell51Available())
        {
            yield return new object[] { "powershell" };
        }
    }

    private static bool PowerShell51Available()
    {
        var system32 = Environment.SystemDirectory;
        if (!string.IsNullOrWhiteSpace(system32)
            && File.Exists(Path.Join(system32, "WindowsPowerShell", "v1.0", "powershell.exe")))
        {
            return true;
        }

        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator))
        {
            try
            {
                if (File.Exists(Path.Join(dir.Trim('"'), "powershell.exe")))
                {
                    return true;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
            {
            }
        }

        return false;
    }

    private string WriteChainedReceipt(params (string Table, string RowId, int? OldId, string? OldVersion, int? NewId, string? NewVersion)[] moves)
    {
        var receipt = Path.Join(_root, Guid.NewGuid().ToString("N") + ".receipt.json");
        File.WriteAllText(receipt, JsonSerializer.Serialize(new
        {
            formatVersion = 1,
            pointerMoves = moves.Select(static move => new
            {
                table = move.Table,
                rowId = move.RowId,
                oldArtifactId = move.OldId,
                oldVersion = move.OldVersion,
                newArtifactId = move.NewId,
                newVersion = move.NewVersion
            }).ToArray()
        }));
        return receipt;
    }

    private string RunScript(string shell, bool apply) => RunScript(shell, _receiptPath, apply);

    private string RunScript(string shell, string receipt, bool apply)
    {
        var exit = TryRunScript(shell, receipt, apply, out var output);
        Assert.Equal(0, exit);
        return output;
    }

    private int TryRunScript(string shell, string receipt, bool apply, out string output)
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
                FileName = shell,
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
