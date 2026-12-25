// File: OpenModulePlatform.Worker.ExampleWorkerAppModule/Services/ExampleWorkerAppModuleJobRepository.cs
using OpenModulePlatform.Worker.ExampleWorkerAppModule.Models;
using Microsoft.Data.SqlClient;

namespace OpenModulePlatform.Worker.ExampleWorkerAppModule.Services;

public sealed class ExampleWorkerAppModuleJobRepository
{
    // A claim is not renewed while a job runs, so the lease must exceed the longest processing time.
    private const int ClaimLeaseSeconds = 300;
    private const int MaxAttempts = 5;

    private readonly SqlConnectionFactory _db;

    public ExampleWorkerAppModuleJobRepository(SqlConnectionFactory db)
    {
        _db = db;
    }

    /// <summary>
    /// Claims the oldest queued job, or a job whose claim expired because its worker stopped
    /// before it stored a result. Expired jobs that have used all attempts are marked failed.
    /// </summary>
    public async Task<ExampleWorkerAppModuleJobWorkItem?> TryClaimNextAsync(Guid appInstanceId, CancellationToken ct)
    {
        const string sql = @"
DECLARE @claimExpiredUtc datetime2(3) = DATEADD(SECOND, -@claimLeaseSeconds, SYSUTCDATETIME());

UPDATE j
SET Status = 3,
    CompletedUtc = SYSUTCDATETIME(),
    LastError = N'The worker stopped before the job finished, and no attempts remain.',
    UpdatedUtc = SYSUTCDATETIME()
OUTPUT INSERTED.JobId,
       ISNULL(INSERTED.ClaimedByAppInstanceId, @appInstanceId),
       INSERTED.ClaimedUtc,
       INSERTED.CompletedUtc,
       N'Failed',
       INSERTED.LastError
INTO omp_example_workerapp.JobExecutions(JobId, AppInstanceId, StartedUtc, FinishedUtc, Outcome, ErrorMessage)
FROM omp_example_workerapp.Jobs j WITH (READPAST, UPDLOCK, ROWLOCK)
WHERE j.Status = 1
  AND j.ClaimedUtc < @claimExpiredUtc
  AND j.Attempts >= @maxAttempts;

WITH next_job AS
(
    SELECT TOP (1) j.JobId
    FROM omp_example_workerapp.Jobs j WITH (READPAST, UPDLOCK, ROWLOCK)
    WHERE j.Status = 0
       OR (j.Status = 1 AND j.ClaimedUtc < @claimExpiredUtc AND j.Attempts < @maxAttempts)
    ORDER BY j.RequestedUtc, j.JobId
)
UPDATE j
SET Status = 1,
    Attempts = Attempts + 1,
    ClaimedByAppInstanceId = @appInstanceId,
    ClaimedUtc = SYSUTCDATETIME(),
    UpdatedUtc = SYSUTCDATETIME(),
    LastError = NULL
OUTPUT INSERTED.JobId,
       INSERTED.RequestType,
       INSERTED.PayloadJson,
       INSERTED.RequestedUtc,
       INSERTED.RequestedBy
FROM omp_example_workerapp.Jobs j
INNER JOIN next_job n ON n.JobId = j.JobId;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@appInstanceId", appInstanceId);
        cmd.Parameters.AddWithValue("@claimLeaseSeconds", ClaimLeaseSeconds);
        cmd.Parameters.AddWithValue("@maxAttempts", MaxAttempts);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        if (!await rdr.ReadAsync(ct))
            return null;

        return new ExampleWorkerAppModuleJobWorkItem
        {
            JobId = rdr.GetInt64(0),
            RequestType = rdr.GetString(1),
            PayloadJson = rdr.GetString(2),
            RequestedUtc = rdr.GetDateTime(3),
            RequestedBy = rdr.IsDBNull(4) ? null : rdr.GetString(4)
        };
    }

    public async Task CompleteAsync(long jobId, Guid appInstanceId, DateTime startedUtc, string resultJson, CancellationToken ct)
    {
        const string sql = @"
UPDATE omp_example_workerapp.Jobs
SET Status = 2,
    CompletedUtc = SYSUTCDATETIME(),
    ResultJson = @resultJson,
    LastError = NULL,
    UpdatedUtc = SYSUTCDATETIME()
OUTPUT INSERTED.JobId, @appInstanceId, @startedUtc, INSERTED.CompletedUtc, N'Completed', INSERTED.ResultJson
INTO omp_example_workerapp.JobExecutions(JobId, AppInstanceId, StartedUtc, FinishedUtc, Outcome, ResultJson)
WHERE JobId = @jobId
  AND Status = 1
  AND ClaimedByAppInstanceId = @appInstanceId;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@jobId", jobId);
        cmd.Parameters.AddWithValue("@appInstanceId", appInstanceId);
        cmd.Parameters.AddWithValue("@startedUtc", startedUtc);
        cmd.Parameters.AddWithValue("@resultJson", resultJson);
        ThrowIfClaimLost(await cmd.ExecuteNonQueryAsync(ct), jobId);
    }

    public async Task FailAsync(long jobId, Guid appInstanceId, DateTime startedUtc, string errorMessage, CancellationToken ct)
    {
        const string sql = @"
UPDATE omp_example_workerapp.Jobs
SET Status = 3,
    CompletedUtc = SYSUTCDATETIME(),
    LastError = @errorMessage,
    UpdatedUtc = SYSUTCDATETIME()
OUTPUT INSERTED.JobId, @appInstanceId, @startedUtc, INSERTED.CompletedUtc, N'Failed', INSERTED.LastError
INTO omp_example_workerapp.JobExecutions(JobId, AppInstanceId, StartedUtc, FinishedUtc, Outcome, ErrorMessage)
WHERE JobId = @jobId
  AND Status = 1
  AND ClaimedByAppInstanceId = @appInstanceId;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@jobId", jobId);
        cmd.Parameters.AddWithValue("@appInstanceId", appInstanceId);
        cmd.Parameters.AddWithValue("@startedUtc", startedUtc);
        cmd.Parameters.AddWithValue("@errorMessage", errorMessage);
        ThrowIfClaimLost(await cmd.ExecuteNonQueryAsync(ct), jobId);
    }

    private static void ThrowIfClaimLost(int affectedRows, long jobId)
    {
        if (affectedRows == 0)
        {
            throw new InvalidOperationException(
                $"Example job {jobId} is no longer claimed by this app instance.");
        }
    }
}
