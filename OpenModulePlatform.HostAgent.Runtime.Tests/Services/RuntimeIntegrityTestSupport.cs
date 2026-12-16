using Microsoft.Extensions.Logging;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

internal static class RuntimeIntegrityTestSupport
{
    public static string CreateFrameworkDirectory(
        string root,
        string frameworkName,
        string version,
        IReadOnlyList<string>? fileNames = null)
    {
        var dir = Path.Combine(root, "shared", frameworkName, version);
        Directory.CreateDirectory(dir);

        var files = fileNames ?? (frameworkName == "Microsoft.AspNetCore.App"
            ? ["Microsoft.AspNetCore.dll"]
            : ["System.Private.CoreLib.dll", "System.Runtime.dll"]);
        var depsFileName = frameworkName == "Microsoft.AspNetCore.App"
            ? "Microsoft.AspNetCore.App.deps.json"
            : "Microsoft.NETCore.App.deps.json";
        var runtimeEntries = string.Join(
            ",\n",
            files.Select(file => $"\"{file}\": {{ \"assemblyVersion\": \"10.0.0.0\" }}"));
        File.WriteAllText(
            Path.Combine(dir, depsFileName),
            $$"""
            {
              "targets": {
                ".NETCoreApp,Version=v10.0": {
                  "Microsoft.NETCore.App.Runtime/10.0.0": {
                    "runtime": {
                      {{runtimeEntries}}
                    }
                  }
                }
              }
            }
            """);

        foreach (var file in files)
        {
            File.WriteAllText(Path.Combine(dir, file), string.Empty);
        }

        return dir;
    }
}

internal sealed class ListLogger<T> : ILogger<T>
{
    private readonly object _lock = new();

    public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        lock (_lock)
        {
            Entries.Add((logLevel, formatter(state, exception), exception));
        }
    }
}
