using System.Text.Json;
using Microsoft.Extensions.Localization;

namespace OpenModulePlatform.Portal.Services;

/// <summary>
/// Maps structured HostAgent diagnostic warning lines stored in
/// omp.HostAppDeploymentStates.LastWarning to localized display text.
/// The HostAgent is a background service without user culture, so it stores each
/// structured warning as a single JSON line: {"code":"&lt;code&gt;","params":["..."]}.
/// Lines that are not structured JSON, or carry an unknown code, are rendered as-is so
/// free-text warnings (for example required-config-section warnings) keep working.
/// The code values are a contract with OpenModulePlatform.HostAgent.Runtime
/// (see OmpAuthConfigurationWarning and WebAppSqlAccessWarning); keep them in sync.
/// </summary>
public static class HostDeploymentWarningLocalizer
{
    public static string? Localize(string? storedWarning, IStringLocalizer localizer)
    {
        if (string.IsNullOrWhiteSpace(storedWarning))
        {
            return storedWarning;
        }

        var lines = storedWarning.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            lines[i] = LocalizeLine(lines[i], localizer);
        }

        return string.Join(Environment.NewLine, lines);
    }

    public static (string Warnings, List<(string? Cause, string Line)> Information) SplitDiagnostics(string? storedWarning)
    {
        List<string> warnings = [];
        List<(string?, string)> information = [];
        foreach (var line in (storedWarning ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var text = line.TrimEnd('\r');
            var (code, parameters) = Parse(text);
            if (code == "SqlAccess.Unmeasured" && parameters.Count is 1 or 2)
            {
                information.Add((parameters.ElementAtOrDefault(1), text));
            }
            else
            {
                warnings.Add(text);
            }
        }

        return (string.Join(Environment.NewLine, warnings), information);
    }

    private static (string? Code, IReadOnlyList<string> Parameters) Parse(string line)
    {
        if (!line.StartsWith('{'))
        {
            return (null, []);
        }

        string? code;
        IReadOnlyList<string> parameters;
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("code", out var codeElement)
                || codeElement.ValueKind != JsonValueKind.String)
            {
                return (null, []);
            }

            code = codeElement.GetString();
            parameters = root.TryGetProperty("params", out var paramsElement)
                && paramsElement.ValueKind == JsonValueKind.Array
                    ? paramsElement
                        .EnumerateArray()
                        .Where(element => element.ValueKind == JsonValueKind.String)
                        .Select(element => element.GetString()!)
                        .ToArray()
                    : [];
        }
        catch (JsonException)
        {
            return (null, []);
        }

        return (code, parameters);
    }

    private static string LocalizeLine(string line, IStringLocalizer localizer)
    {
        var (code, parameters) = Parse(line);
        return code switch
        {
            "OmpAuth.CookieName.UnexpectedValue" when parameters.Count == 2
                => localizer[
                    "OmpAuth:CookieName is '{0}' but the expected OMP default is '{1}'. " +
                    "Shared auth cookies may break if this value differs across OMP web apps.",
                    parameters[0], parameters[1]].Value,

            "OmpAuth.ApplicationName.UnexpectedValue" when parameters.Count == 2
                => localizer[
                    "OmpAuth:ApplicationName is '{0}' but the expected OMP default is '{1}'. " +
                    "Shared auth cookies may break if this value differs across OMP web apps.",
                    parameters[0], parameters[1]].Value,

            "OmpAuth.DataProtectionKeyPath.Mismatch" when parameters.Count == 2
                => localizer[
                    "OmpAuth:DataProtectionKeyPath is '{0}' but the HostAgent expects '{1}'. " +
                    "Data protection keys must be shared across OMP web apps for auth-cookie compatibility.",
                    parameters[0], parameters[1]].Value,

            "OmpAuth.DataProtectionKeyPath.NotUncPath" when parameters.Count == 1
                => localizer[
                    "OmpAuth:DataProtectionKeyPath '{0}' is not a UNC path. " +
                    "A local key path will break auth-cookie sharing in load-balanced scenarios.",
                    parameters[0]].Value,

            "SqlAccess.LoginMissing" when parameters.Count == 2
                => localizer[
                    "The IIS application pool account '{0}' has no SQL Server login, so the web app cannot authenticate with the OMP database. " +
                    "Ask a database administrator to run: {1}",
                    parameters[0], parameters[1]].Value,

            "SqlAccess.UserMissing" when parameters.Count == 2
                => localizer[
                    "The IIS application pool account '{0}' has a SQL Server login but no user in the OMP database, so the web app cannot read its state. " +
                    "Ask a database administrator to run: {1}",
                    parameters[0], parameters[1]].Value,

            "SqlAccess.RoleMissing" when parameters.Count == 2
                => localizer[
                    "The IIS application pool account '{0}' is missing database role membership (db_datareader/db_datawriter), so the web app cannot read and write its state. " +
                    "Ask a database administrator to run: {1}",
                    parameters[0], parameters[1]].Value,

            "SqlAccess.Unmeasured" when parameters.Count is 1 or 2
                => parameters.ElementAtOrDefault(1) switch
                {
                    "ServerPrincipalsNotReadable" => localizer[
                        "Database access for '{0}' is unmeasured. The HostAgent cannot read SQL Server logins.", parameters[0]].Value,
                    "DatabasePrincipalsNotReadable" => localizer[
                        "Database access for '{0}' is unmeasured. The HostAgent cannot read database users.", parameters[0]].Value,
                    "IdentityNotResolved" => localizer[
                        "Database access for '{0}' is unmeasured. The HostAgent could not determine the SQL login for the application pool.", parameters[0]].Value,
                    "ProbeFailed" => localizer[
                        "Database access for '{0}' is unmeasured. The SQL access check failed.", parameters[0]].Value,
                    _ => localizer[
                        "Database access for the IIS application pool account '{0}' could not be verified: the HostAgent connection cannot read SQL Server principals. " +
                        "Treated as unmeasured, not as ok.",
                        parameters[0]].Value
                },

            _ => line
        };
    }
}
