using System.Diagnostics;
using OpenModulePlatform.Worker.Abstractions.Contracts;
using OpenModulePlatform.Worker.Abstractions.Models;

namespace OpenModulePlatform.WorkerProcessHost.Tests;

/// <summary>
/// WorkerManager reports exit code 0 as Stopped and everything else as Failed, so a
/// module that ends on its own timeout must not end the host process with exit code 0.
/// Starts a REAL host process from a copy of this test's output folder, with this test
/// assembly as the worker plugin.
/// </summary>
public sealed class WorkerProcessCancellationExitCodeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "omp-wph-cancel-" + Guid.NewGuid().ToString("N"));

    private string AppDirectory => Path.Combine(_root, "app");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort temporary-directory cleanup must not mask the test result.
        }
    }

    [WindowsFact]
    public async Task AModuleThatIsCancelledWithoutAShutdownRequestEndsWithExitCodeOneAndTheReasonOnStderr()
    {
        CopyHostTo(AppDirectory);
        var info = new ProcessStartInfo(Path.Join(AppDirectory, "OpenModulePlatform.WorkerProcessHost.exe"))
        {
            WorkingDirectory = AppDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        };
        info.ArgumentList.Add($"--WorkerProcess:AppInstanceId={Guid.NewGuid()}");
        info.ArgumentList.Add($"--WorkerProcess:WorkerTypeKey={SelfCancellingWorkerFactory.TypeKey}");
        info.ArgumentList.Add(
            $"--WorkerProcess:PluginAssemblyPath={Path.Join(AppDirectory, Path.GetFileName(typeof(SelfCancellingWorkerFactory).Assembly.Location))}");

        string standardError;
        int exitCode;
        using (var process = Process.Start(info)!)
        {
            var standardErrorTask = process.StandardError.ReadToEndAsync();
            var exited = process.WaitForExit(60_000);
            if (!exited)
            {
                process.Kill(entireProcessTree: true);
            }

            Assert.True(exited, "the host did not stop");
            standardError = await standardErrorTask;
            exitCode = process.ExitCode;
        }

        Assert.Equal(1, exitCode);
        Assert.Contains("Worker process failed to start or execute", standardError);
        Assert.Contains(nameof(TaskCanceledException), standardError);
    }

    private static void CopyHostTo(string target)
    {
        var source = AppContext.BaseDirectory;
        Directory.CreateDirectory(target);
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Join(target, Path.GetRelativePath(source, directory)));
        }

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            if (relative.StartsWith("Logs", StringComparison.OrdinalIgnoreCase)) continue;
            File.Copy(file, Path.Join(target, relative), overwrite: true);
        }
    }
}

/// <summary>
/// A worker plugin whose module lets the cancellation of its own timeout escape, the
/// way an HTTP client timeout does, while the host has not been asked to stop.
/// </summary>
public sealed class SelfCancellingWorkerFactory : IWorkerModuleFactory
{
    public const string TypeKey = "self-cancelling-worker";

    public string WorkerTypeKey => TypeKey;

    public IWorkerModule Create(IServiceProvider services) => new SelfCancellingWorker();

    private sealed class SelfCancellingWorker : IWorkerModule
    {
        public async Task RunAsync(WorkerExecutionContext context, CancellationToken cancellationToken)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
            await Task.Delay(Timeout.InfiniteTimeSpan, timeout.Token);
        }
    }
}
