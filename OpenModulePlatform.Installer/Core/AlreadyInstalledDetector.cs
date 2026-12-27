using OpenModulePlatform.Installation;

namespace OpenModulePlatform.Installer.Core;

/// <summary>
/// Decides whether this computer already has an OMP installation for the matched
/// profile. The first-install tool refuses to continue in that case: it never
/// upgrades, repairs or uninstalls.
/// </summary>
public static class AlreadyInstalledDetector
{
    /// <summary>
    /// Pure decision over pre-gathered facts: the HostAgent Windows service
    /// existing, or a HostAgent runtime already present under the profile's
    /// install root, means an installation exists.
    /// </summary>
    public static bool IsAlreadyInstalled(bool hostAgentServiceExists, bool installRootContainsHostAgent)
        => hostAgentServiceExists || installRootContainsHostAgent;

    /// <summary>
    /// Gathers the facts for the matched profile: does a HostAgent service of any
    /// version exist, and does the install path or a versioned HostAgent folder
    /// under the services root already contain a HostAgent.
    /// </summary>
    public static bool IsAlreadyInstalled(BootstrapConfig config)
        => OperatingSystem.IsWindows()
            && IsAlreadyInstalled(config, InstallationEngine.EnumerateWindowsServiceNames);

    internal static bool IsAlreadyInstalled(BootstrapConfig config, Func<IEnumerable<string>> enumerateServiceNames)
    {
        var hostAgent = config.HostAgent;
        var serviceName = hostAgent.ServiceName?.Trim() ?? string.Empty;
        var installPath = hostAgent.InstallPath?.Trim() ?? string.Empty;
        IReadOnlySet<string> serviceNamePrefixes = new HashSet<string>();
        var candidatePaths = new List<string> { installPath };
        if (hostAgent.Enabled && !string.IsNullOrWhiteSpace(serviceName) && !string.IsNullOrWhiteSpace(installPath))
        {
            var identity = InstallationEngine.ResolveBootstrapHostAgentServiceIdentity(config);
            serviceNamePrefixes = InstallationEngine.GetKnownHostAgentServiceNamePrefixes(
                identity.ServiceNamePrefix,
                hostAgent.LegacyHostAgentServiceNamePrefixes);
            candidatePaths.Add(identity.InstallPath);
            candidatePaths.AddRange(EnumerateVersionedInstallPaths(hostAgent.ServicesRoot, installPath));
        }

        var installRootContainsHostAgent = candidatePaths.Any(static path =>
            !string.IsNullOrWhiteSpace(path)
            && File.Exists(Path.Join(path, InstallationEngine.HostAgentWindowsServiceExecutableName)));
        var serviceExists = !string.IsNullOrWhiteSpace(serviceName)
            && enumerateServiceNames().Any(name =>
                name.Equals(serviceName, StringComparison.OrdinalIgnoreCase)
                || InstallationEngine.IsKnownHostAgentServiceName(name, serviceNamePrefixes));

        return IsAlreadyInstalled(serviceExists, installRootContainsHostAgent);
    }

    private static IEnumerable<string> EnumerateVersionedInstallPaths(string? servicesRoot, string installPath)
    {
        var root = string.IsNullOrWhiteSpace(servicesRoot)
            ? Path.GetDirectoryName(Path.GetFullPath(installPath))
            : Path.GetFullPath(servicesRoot.Trim());
        return Directory.Exists(root)
            ? Directory.EnumerateDirectories(root, "HostAgent-*")
            : [];
    }
}
