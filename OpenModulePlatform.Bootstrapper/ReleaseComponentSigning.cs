using System.Text;
using static OpenModulePlatform.Installation.InstallationEngine;

namespace OpenModulePlatform.Bootstrapper;

internal sealed class ReleaseComponentSigning
{
    internal const string SkippedNotice = "Component binaries are not signed because release signing was not requested.";

    private readonly string _scriptPath;

    internal string ExpectedSignerSubject { get; }

    internal ReleaseComponentSigning(string sourceRoot)
    {
        _scriptPath = Path.Join(sourceRoot, "scripts", "deployment", "sign-artifacts.ps1");
        if (!File.Exists(_scriptPath))
        {
            throw new FileNotFoundException("Release signing requires sign-artifacts.ps1 in the OpenModulePlatform source repository.", _scriptPath);
        }

        Run("ValidateConfiguration");
        ExpectedSignerSubject = ProbeExpectedSignerSubject();
    }

    internal void Sign(string publishRoot, Action<string> report)
    {
        var output = Run("Sign", publishRoot);
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            report(line);
        }
    }

    internal bool TryVerifyArchive(string archivePath, Action<string> report)
    {
        var output = Run("VerifyArchive", archivePath, allowInvalidSignature: true);
        if (output.Length == 0)
        {
            return true;
        }

        report(output);
        return false;
    }

    internal void VerifyArchive(string archivePath) => Run("VerifyArchive", archivePath);

    internal const string ProbeSignerSubjectMarker = "EXPECTED_SIGNER_SUBJECT=";

    internal static string ParseProbeSignerSubjectOutput(string output)
    {
        // The probe prints its subject on a single marker line; download
        // progress and build output around it must not become part of the pin.
        // Fail closed when the marker is absent, empty, or duplicated.
        var subjects = output
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.StartsWith(ProbeSignerSubjectMarker, StringComparison.Ordinal))
            .Select(line => line[ProbeSignerSubjectMarker.Length..].Trim())
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .ToList();

        if (subjects.Count != 1)
        {
            throw new InvalidOperationException(
                $"Release signing ProbeSignerSubject must print exactly one '{ProbeSignerSubjectMarker}<subject>' line (found {subjects.Count}).");
        }

        return subjects[0];
    }

    private string ProbeExpectedSignerSubject() => ParseProbeSignerSubjectOutput(Run("ProbeSignerSubject"));

    private string Run(string mode, string? path = null, bool allowInvalidSignature = false)
    {
        // The explicit system executable uses the normal PowerShell execution
        // policy and works even when the installer is launched outside a shell.
        var powershell = Path.Join(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        string[] arguments = ["-NoProfile", "-NonInteractive", "-File", _scriptPath, "-Mode", mode];
        if (path is not null)
        {
            arguments = [.. arguments, "-Path", path];
        }

        if (!string.IsNullOrWhiteSpace(ExpectedSignerSubject) && mode is "Sign" or "VerifyArchive")
        {
            arguments = [.. arguments, "-ExpectedSignerSubject", ExpectedSignerSubject];
        }

        var result = RunProcess(powershell, arguments, throwOnFailure: false);
        if (result.ExitCode == 0)
        {
            return mode is "Sign" or "ProbeSignerSubject" ? result.StdOut : string.Empty;
        }

        var detail = new StringBuilder($"Release signing {mode} failed (exit {result.ExitCode}).");
        if (!string.IsNullOrWhiteSpace(result.StdOut))
        {
            detail.AppendLine().Append(result.StdOut.Trim());
        }
        if (!string.IsNullOrWhiteSpace(result.StdErr))
        {
            detail.AppendLine().Append(result.StdErr.Trim());
        }
        if (allowInvalidSignature && result.ExitCode == 2)
        {
            return detail.ToString();
        }

        throw new InvalidOperationException(detail.ToString());
    }
}
