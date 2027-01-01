using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

/// <summary>
/// F8: the real backup-history query against real SQL. A fresh test database has
/// no backup history ("missing"); a connection that cannot be opened, or an
/// unreadable msdb, is reported as not readable without throwing. Only the
/// throwaway test database is ever backed up here.
/// </summary>
public sealed class DatabaseBackupStatusTests : IDisposable
{
    private readonly OmpHostArtifactRepositoryTestDatabase _database = new();
    private readonly OmpHostArtifactRepository _repository;

    public DatabaseBackupStatusTests()
    {
        _repository = new OmpHostArtifactRepository(_database.CreateFactory());
    }

    public void Dispose() => _database.Dispose();

    [Fact]
    public async Task FreshDatabase_ReportsMissing()
    {
        var status = await _repository.GetLatestFullDatabaseBackupStatusAsync(CancellationToken.None);

        Assert.True(status.WasReadable);
        Assert.Null(status.LatestFinish);
        Assert.Null(status.AgeHours);
    }

    [Fact]
    public async Task BackupOfThrowawayDatabase_ReportsOk()
    {
        // NUL discards the bytes but still records the history row in msdb.
        await using (var conn = new SqlConnection(_database.ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = new SqlCommand(
                $"BACKUP DATABASE [{_database.DatabaseName}] TO DISK = 'NUL';",
                conn)
            {
                CommandTimeout = 300
            };
            await cmd.ExecuteNonQueryAsync();
        }

        var status = await _repository.GetLatestFullDatabaseBackupStatusAsync(CancellationToken.None);

        Assert.True(status.WasReadable);
        Assert.NotNull(status.LatestFinish);
        Assert.True(
            (DateTime.Now - status.LatestFinish.Value).TotalMinutes < 60,
            $"LatestFinish was not recent: {status.LatestFinish:o}.");
        Assert.NotNull(status.AgeHours);
        Assert.True(status.AgeHours < 60, $"AgeHours was not fresh: {status.AgeHours}.");
    }

    [Fact]
    public async Task UnopenableConnection_ReportsNotReadable()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:OmpDb"] =
                    "Server=127.0.0.1,1;Integrated Security=true;TrustServerCertificate=true;Connect Timeout=3"
            })
            .Build();
        var repository = new OmpHostArtifactRepository(new SqlConnectionFactory(configuration));

        var status = await repository.GetLatestFullDatabaseBackupStatusAsync(CancellationToken.None);

        Assert.False(status.WasReadable);
        Assert.Equal(nameof(SqlException), status.ReasonType);
        Assert.Null(status.LatestFinish);
        Assert.Null(status.AgeHours);
    }

    [SkippableFact]
    public async Task UnreadableMsdb_ReportsNotReadable()
    {
        var login = "omp_bkptest_" + Guid.NewGuid().ToString("N");
        var password = "Aa1!" + Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var baseConnectionString = OmpHostArtifactRepositoryTestDatabase.GetBaseConnectionString();
        var msdbConnectionString = new SqlConnectionStringBuilder(baseConnectionString)
        {
            InitialCatalog = "msdb"
        }.ConnectionString;

        try
        {
            await using (var master = new SqlConnection(baseConnectionString))
            {
                await master.OpenAsync();
                await using var createLogin = new SqlCommand(
                    $"CREATE LOGIN [{login}] WITH PASSWORD = '{password}', CHECK_POLICY = OFF;",
                    master);
                await createLogin.ExecuteNonQueryAsync();
            }

            await using (var db = new SqlConnection(_database.ConnectionString))
            {
                await db.OpenAsync();
                await using var createUser = new SqlCommand(
                    $"CREATE USER [{login}] FOR LOGIN [{login}];",
                    db);
                await createUser.ExecuteNonQueryAsync();
            }

            await using (var msdb = new SqlConnection(msdbConnectionString))
            {
                await msdb.OpenAsync();
                await using var deny = new SqlCommand(
                    $"CREATE USER [{login}] FOR LOGIN [{login}];" +
                    $" DENY SELECT ON dbo.backupset TO [{login}];",
                    msdb);
                await deny.ExecuteNonQueryAsync();
            }

            var restrictedConnectionString = new SqlConnectionStringBuilder(_database.ConnectionString)
            {
                IntegratedSecurity = false,
                UserID = login,
                Password = password,
                // A pooled connection stays logged in and makes DROP LOGIN below fail.
                Pooling = false
            }.ConnectionString;

            // Prove the reason: the login works, and only the backup history is denied.
            await using (var probe = new SqlConnection(restrictedConnectionString))
            {
                try
                {
                    await probe.OpenAsync();
                }
                catch (SqlException ex) when (ex.Number is 18456 or 18452)
                {
                    // On a Windows-only server the login itself fails, and the test would
                    // pass without ever reaching the denied msdb table.
                    Skip.If(true, "The test SQL Server does not accept SQL Server authentication.");
                }

                await using var select = new SqlCommand("SELECT COUNT(*) FROM msdb.dbo.backupset;", probe);
                var denied = await Assert.ThrowsAsync<SqlException>(() => select.ExecuteScalarAsync());
                Assert.Equal(229, denied.Number);
            }

            var restrictedConfiguration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:OmpDb"] = restrictedConnectionString
                })
                .Build();
            var restricted = new OmpHostArtifactRepository(
                new SqlConnectionFactory(restrictedConfiguration));

            var status = await restricted.GetLatestFullDatabaseBackupStatusAsync(CancellationToken.None);

            Assert.False(status.WasReadable);
            Assert.Null(status.LatestFinish);
            Assert.Null(status.AgeHours);
        }
        finally
        {
            await using (var msdb = new SqlConnection(msdbConnectionString))
            {
                await msdb.OpenAsync();
                await using var dropUser = new SqlCommand(
                    $"IF EXISTS (SELECT 1 FROM sys.database_principals WHERE name = '{login}') DROP USER [{login}];",
                    msdb);
                await dropUser.ExecuteNonQueryAsync();
            }

            await using (var db = new SqlConnection(_database.ConnectionString))
            {
                await db.OpenAsync();
                await using var dropUser = new SqlCommand(
                    $"IF EXISTS (SELECT 1 FROM sys.database_principals WHERE name = '{login}') DROP USER [{login}];",
                    db);
                await dropUser.ExecuteNonQueryAsync();
            }

            await using (var master = new SqlConnection(baseConnectionString))
            {
                await master.OpenAsync();
                await using var dropLogin = new SqlCommand(
                    $"IF EXISTS (SELECT 1 FROM sys.server_principals WHERE name = '{login}') DROP LOGIN [{login}];",
                    master);
                await dropLogin.ExecuteNonQueryAsync();
            }
        }
    }
}
