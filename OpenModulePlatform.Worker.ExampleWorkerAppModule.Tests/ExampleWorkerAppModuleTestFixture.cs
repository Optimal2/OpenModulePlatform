using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using OpenModulePlatform.Portal.Tests;
using OpenModulePlatform.TestSupport;
using OpenModulePlatform.Worker.ExampleWorkerAppModule.Services;

namespace OpenModulePlatform.Worker.ExampleWorkerAppModule.Tests;

/// <summary>
/// A per-process test database with the module's own setup script and the two core
/// tables the worker reads.
/// </summary>
public sealed class ExampleWorkerAppModuleTestFixture : IAsyncLifetime
{
    private static readonly string DatabaseName = OmpTestDatabaseNames.ForPortalTests("ExampleWorkerApp");

    private readonly string _connectionString = TestSqlConnection.ForDatabase(DatabaseName);

    public SqlConnectionFactory CreateConnectionFactory()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:OmpDb"] = _connectionString })
            .Build();
        return new SqlConnectionFactory(configuration);
    }

    public async Task InitializeAsync()
    {
        var master = new SqlConnectionStringBuilder(_connectionString) { InitialCatalog = "master" };
        await OmpTestDatabaseProvisioner.CreateDatabaseAsync(
            master.ConnectionString,
            $"IF DB_ID(N'{DatabaseName}') IS NULL CREATE DATABASE [{DatabaseName}];");

        await ExecuteAsync("CREATE SCHEMA omp;");
        await ExecuteAsync(@"
CREATE TABLE omp.Apps
(
    AppId int IDENTITY(1,1) NOT NULL PRIMARY KEY,
    AppKey nvarchar(100) NOT NULL
);
CREATE TABLE omp.AppInstances
(
    AppInstanceId uniqueidentifier NOT NULL PRIMARY KEY,
    AppId int NOT NULL,
    IsAllowed bit NOT NULL,
    DesiredState tinyint NOT NULL,
    ConfigId int NULL
);
INSERT INTO omp.Apps(AppKey) VALUES(N'example_workerapp_worker');");

        var setup = OmpRepositoryFiles.ReadRepositoryTextFile(
            "examples", "WorkerAppModule", "Sql", "1-setup-example-workerapp.sql");
        foreach (var batch in Regex.Split(setup, @"^\s*GO\s*$", RegexOptions.Multiline)
                     .Where(static batch => !string.IsNullOrWhiteSpace(batch)))
        {
            await ExecuteAsync(batch);
        }
    }

    public async Task DisposeAsync()
    {
        var master = new SqlConnectionStringBuilder(_connectionString) { InitialCatalog = "master" };
        await using var conn = new SqlConnection(master.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(
            $"ALTER DATABASE [{DatabaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{DatabaseName}];",
            conn);
        try
        {
            await cmd.ExecuteNonQueryAsync();
        }
        catch (SqlException ex)
        {
            OmpTestCleanupLog.RecordFailure(
                nameof(ExampleWorkerAppModuleTestFixture),
                $"Could not drop test database '{DatabaseName}': {ex.Message}");
        }
    }

    public async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync();
        await using var cmd = CreateCommand(conn, sql, parameters);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<T> ScalarAsync<T>(string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync();
        await using var cmd = CreateCommand(conn, sql, parameters);
        return Assert.IsType<T>(await cmd.ExecuteScalarAsync());
    }

    private static SqlCommand CreateCommand(
        SqlConnection conn,
        string sql,
        (string Name, object Value)[] parameters)
    {
        var cmd = new SqlCommand(sql, conn);
        foreach (var (name, value) in parameters)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        return cmd;
    }
}
