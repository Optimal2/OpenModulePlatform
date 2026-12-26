using System.Text.Json;

namespace OpenModulePlatform.HostAgent.Runtime.Models;

/// <summary>
/// Structured SQL-access warning produced by the HostAgent after a web app
/// deployment. The IIS application pool account the app runs as must hold a
/// SQL Server login and a user in the OMP database; when it does not (or the
/// check cannot be made), the deployment still succeeds and the finding is
/// stored here instead of failing the deployment.
/// <see cref="Message" /> is the human-readable English text used for HostAgent logs, while
/// <see cref="ToStoredString" /> returns the single-line JSON representation persisted in
/// omp.HostAppDeploymentStates.LastWarning. The Portal maps the JSON code + parameters to
/// localized text at render time; unknown codes fall back to the raw stored line.
/// Keep the code values stable: they are a contract with the Portal render layer.
/// </summary>
public sealed record WebAppSqlAccessWarning(
    string Code,
    IReadOnlyList<string> Parameters,
    string Message)
{
    public const string LoginMissingCode = "SqlAccess.LoginMissing";
    public const string UserMissingCode = "SqlAccess.UserMissing";
    public const string RoleMissingCode = "SqlAccess.RoleMissing";
    public const string UnmeasuredCode = "SqlAccess.Unmeasured";

    public string ToStoredString()
        => JsonSerializer.Serialize(new { code = Code, @params = Parameters });
}
