using Microsoft.Extensions.Logging;
using OpenModulePlatform.HostAgent.Runtime.Models;

namespace OpenModulePlatform.HostAgent.Runtime.Services;

internal sealed class WebAppSqlAccessWarningLogGate
{
    private readonly Dictionary<Guid, (string Stored, string Message, Type? ErrorType, string? ErrorMessage)> _active = [];

    public void Retain(IEnumerable<Guid> currentAppInstanceIds)
    {
        lock (_active)
        {
            if (_active.Count == 0)
                return;

            var current = currentAppInstanceIds.ToHashSet();
            foreach (var id in _active.Keys)
            {
                // Leaving the desired set says nothing about SQL access recovery.
                if (!current.Contains(id))
                    _active.Remove(id);
            }
        }
    }

    public string? Observe(ILogger logger, WebAppDeploymentDescriptor app, WebAppSqlAccessWarning? warning, Exception? error = null)
    {
        var stored = warning?.ToStoredString();
        lock (_active)
        {
            if (warning is null)
            {
                if (_active.Remove(app.AppInstanceId))
                {
                    logger.LogInformation("Web app SQL database access diagnostic cleared. AppInstanceId={AppInstanceId}, ArtifactId={ArtifactId}",
                        app.AppInstanceId, app.ArtifactId);
                }
                return null;
            }

            var current = (stored!, warning.Message, error?.GetType(), error?.Message);
            if (!_active.TryGetValue(app.AppInstanceId, out var previous) || previous != current)
            {
                _active[app.AppInstanceId] = current;
                var level = warning.Code == WebAppSqlAccessWarning.UnmeasuredCode ? LogLevel.Information : LogLevel.Warning;
                logger.Log(level, error, "Web app SQL database access diagnostic. AppInstanceId={AppInstanceId}, ArtifactId={ArtifactId}, Code={Code}, Warning={Warning}",
                    app.AppInstanceId, app.ArtifactId, warning.Code, warning.Message);
            }
        }
        return stored;
    }
}
