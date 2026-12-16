namespace OpenModulePlatform.HostAgent.Runtime.Services;

/// <summary>
/// Recycles or starts an IIS application pool through the same appcmd path the
/// Portal health monitor has always used. An interface keeps the runtime
/// integrity tests free of a real IIS.
/// </summary>
public interface IWebAppAppPoolRecycler
{
    string Recycle(string appPoolName);
}

public sealed class IisWebAppAppPoolRecycler : IWebAppAppPoolRecycler
{
    public static IisWebAppAppPoolRecycler Instance { get; } = new();

    public string Recycle(string appPoolName)
    {
        if (string.IsNullOrWhiteSpace(appPoolName))
        {
            throw new InvalidOperationException("IIS application pool name is required.");
        }

        var state = IisAppCmd.GetAppPoolState(appPoolName);
        if (string.Equals(state, "Started", StringComparison.OrdinalIgnoreCase))
        {
            IisAppCmd.Run("recycle", "apppool", $"/apppool.name:{appPoolName}");
            return $"Recycled IIS application pool '{appPoolName}'.";
        }

        IisAppCmd.Run("start", "apppool", $"/apppool.name:{appPoolName}");
        return $"Started IIS application pool '{appPoolName}' because its state was '{state ?? "unknown"}'.";
    }
}
