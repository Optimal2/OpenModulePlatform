namespace OpenModulePlatform.HostAgent.Runtime.Services;

public static class ServiceStartModePolicy
{
    public static string Resolve(string requestedStartMode, string? accountName, bool useDelayedAutoStartForCustomAccounts)
        => useDelayedAutoStartForCustomAccounts
            && requestedStartMode.Equals("auto", StringComparison.OrdinalIgnoreCase)
            && !IsBuiltInAccount(accountName)
            ? "delayed-auto"
            : requestedStartMode;

    internal static bool IsBuiltInAccount(string? accountName)
    {
        if (string.IsNullOrWhiteSpace(accountName))
        {
            return true;
        }

        var account = accountName.Trim();
        const string virtualAccountPrefix = "NT SERVICE\\";
        if (account.Length > virtualAccountPrefix.Length
            && account.StartsWith(virtualAccountPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return account.ToUpperInvariant() is
            "LOCALSYSTEM" or ".\\LOCALSYSTEM" or "NT AUTHORITY\\SYSTEM"
            or "LOCALSERVICE" or ".\\LOCALSERVICE" or "LOCAL SERVICE"
            or "NT AUTHORITY\\LOCALSERVICE" or "NT AUTHORITY\\LOCAL SERVICE"
            or "NETWORKSERVICE" or ".\\NETWORKSERVICE" or "NETWORK SERVICE"
            or "NT AUTHORITY\\NETWORKSERVICE" or "NT AUTHORITY\\NETWORK SERVICE";
    }
}
