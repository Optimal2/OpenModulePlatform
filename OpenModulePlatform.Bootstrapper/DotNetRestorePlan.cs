using System.Xml.Linq;
using static OpenModulePlatform.Installation.InstallationEngine;

namespace OpenModulePlatform.Bootstrapper;

// One instance per refresh. Defer the graph until a component actually needs publishing.
internal sealed class DotNetRestorePlan(
    Func<string, string, IEnumerable<string?>> projectsForRepository,
    Action<string> log)
{
    private readonly Dictionary<(string Root, string Key), HashSet<string>> _covered = new();

    internal string[] PreparePublish(string root, string key, string[] publish, bool signed,
        Action<string, string[]>? runRestore = null)
    {
        var project = publish[1];
        if (!_covered.TryGetValue((root, key), out var covered))
        {
            covered = new(StringComparer.OrdinalIgnoreCase);
            _covered.Add((root, key), covered);
            try
            {
                var files = projectsForRepository(root, key).OfType<string>()
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (files.Contains(project, StringComparer.OrdinalIgnoreCase))
                {
                    using var timing = new PackageTiming($"dotnet-restore {key}");
                    Restore(root, files, publish, signed, runRestore);
                    covered.UnionWith(files);
                    log($"{key}: shared restore succeeded for {files.Length} project(s).");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                or ArgumentException or System.ComponentModel.Win32Exception or TimeoutException)
            {
                log($"{key}: shared restore failed ({ex.Message}). Using implicit restore.");
            }
        }

        if (signed)
            publish = [.. publish, "--disable-build-servers"];
        if (!covered.Contains(project))
        {
            log($"{key}: implicit restore for {Path.GetFileName(project)} (no successful shared restore coverage).");
            return publish;
        }
        log($"{key}: publishing {Path.GetFileName(project)} with --no-restore (shared restore covered project).");
        return [.. publish, "--no-restore"];
    }

    private static void Restore(string root, string[] files, string[] publish, bool signed,
        Action<string, string[]>? runRestore)
    {
        // Use NuGet's graph entry items directly. No solution configuration or output overrides.
        if (files.Any(file => file.IndexOfAny([';', '%', '$', '@', '*', '?']) >= 0))
            throw new InvalidOperationException("Unsupported MSBuild item path.");
        var graph = Path.Join(Path.GetTempPath(), $"omp-restore-{Guid.NewGuid():N}.proj");
        try
        {
            new XElement("Project",
                new XElement("ItemGroup", files.Select(file =>
                    new XElement("RestoreGraphProjectInputItems", new XAttribute("Include", file)))),
                new XElement("Import", new XAttribute("Project", @"$(MSBuildToolsPath)\NuGet.targets")),
                new XElement("Target", new XAttribute("Name", "CheckCoverage"), new XAttribute("AfterTargets", "Restore"),
                    new XElement("Error", new XAttribute("Condition",
                        $"@(FilteredRestoreGraphProjectInputItems->Count()) != {files.Length}"),
                        new XAttribute("Text", "NuGet did not cover all requested projects."))))
                .Save(graph);

            string[] arguments = ["restore", graph, "-p:Configuration=Release", "-p:_IsPublishing=true",
                .. publish.Where(arg => arg.StartsWith("-p:", StringComparison.Ordinal))];
            if (signed)
                arguments = [.. arguments, "--disable-build-servers"];
            if (runRestore is null)
                RunProcess("dotnet", arguments, workingDirectory: root);
            else
                runRestore(root, arguments);
        }
        finally
        {
            File.Delete(graph);
        }
    }
}
