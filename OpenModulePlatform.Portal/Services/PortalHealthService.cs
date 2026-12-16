using Microsoft.Data.SqlClient;
using OpenModulePlatform.Web.Shared.Runtime;
using OpenModulePlatform.Web.Shared.Services;

namespace OpenModulePlatform.Portal.Services;

/// <summary>
/// The Portal's own <c>/health/live</c> and <c>/health/ready</c> backend.
/// Liveness is unchanged: the process can answer a request. Readiness
/// combines the database + schema probe with the shared runtime-integrity
/// check so that a Portal started against an incomplete .NET shared
/// framework directory (the gap after an ASP.NET Core Hosting Bundle
/// update) reports unhealthy instead of healthy.
/// </summary>
public sealed class PortalHealthService
{
    private readonly SqlConnectionFactory _db;
    private readonly OmpRuntimeIntegrityChecker _integrity;
    private readonly ILogger<PortalHealthService> _logger;

    public PortalHealthService(
        SqlConnectionFactory db,
        OmpRuntimeIntegrityChecker integrity,
        ILogger<PortalHealthService> logger)
    {
        _db = db;
        _integrity = integrity;
        _logger = logger;
    }

    public PortalLivenessResult CheckLive()
        => new(
            IsHealthy: true,
            MachineName: Environment.MachineName,
            CheckedUtc: DateTime.UtcNow);

    public async Task<PortalReadinessResult> CheckReadyAsync(CancellationToken ct)
    {
        var checkedUtc = DateTime.UtcNow;

        // Run the integrity probe first so the readiness answer never depends
        // on the database being reachable -- a process that has lost its
        // shared framework directory cannot serve real traffic regardless of
        // database state.
        var integrity = _integrity.Check();
        if (!integrity.IsHealthy)
        {
            return new PortalReadinessResult(
                IsHealthy: false,
                MachineName: Environment.MachineName,
                DatabaseOk: false,
                CheckedUtc: checkedUtc,
                Error: integrity.Reason);
        }

        try
        {
            await using var conn = _db.Create();
            await conn.OpenAsync(ct);
            await using var cmd = new SqlCommand("SELECT 1;", conn);
            cmd.CommandTimeout = 5;
            var value = await cmd.ExecuteScalarAsync(ct);
            var databaseOk = Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture) == 1;
            var profileImageSchemaOk = false;
            if (databaseOk)
            {
                const string requiredSchemaSql = @"
SELECT CASE
    WHEN OBJECT_ID(N'omp.users', N'U') IS NOT NULL
     AND COL_LENGTH(N'omp.users', N'profile_image_file_name') IS NOT NULL
     AND COL_LENGTH(N'omp.users', N'profile_image_storage_key') IS NOT NULL
     AND OBJECT_ID(N'omp_portal.widget_binary_data', N'U') IS NOT NULL
     AND COL_LENGTH(N'omp_portal.widget_binary_data', N'owner_ref') IS NOT NULL
     AND COL_LENGTH(N'omp_portal.widget_binary_data', N'content_hash') IS NOT NULL
     AND COL_LENGTH(N'omp_portal.widget_binary_data', N'data_value') IS NOT NULL
    THEN 1 ELSE 0 END;";

                await using var schemaCmd = new SqlCommand(requiredSchemaSql, conn);
                schemaCmd.CommandTimeout = 5;
                var schemaValue = await schemaCmd.ExecuteScalarAsync(ct);
                profileImageSchemaOk = Convert.ToInt32(schemaValue, System.Globalization.CultureInfo.InvariantCulture) == 1;
            }

            var isHealthy = databaseOk && profileImageSchemaOk;

            return new PortalReadinessResult(
                IsHealthy: isHealthy,
                MachineName: Environment.MachineName,
                DatabaseOk: databaseOk,
                CheckedUtc: checkedUtc,
                Error: isHealthy
                    ? null
                    : databaseOk
                        ? "Required profile image storage schema is missing. Run SQL repair for the omp_core and omp_portal modules."
                        : "Database probe returned an unexpected value.");
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException or TimeoutException)
        {
            _logger.LogWarning(ex, "Portal readiness probe failed.");
            return new PortalReadinessResult(
                IsHealthy: false,
                MachineName: Environment.MachineName,
                DatabaseOk: false,
                CheckedUtc: checkedUtc,
                Error: ex.Message);
        }
    }
}

public sealed record PortalLivenessResult(
    bool IsHealthy,
    string MachineName,
    DateTime CheckedUtc);

public sealed record PortalReadinessResult(
    bool IsHealthy,
    string MachineName,
    bool DatabaseOk,
    DateTime CheckedUtc,
    string? Error);
