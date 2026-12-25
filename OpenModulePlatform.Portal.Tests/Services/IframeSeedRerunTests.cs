using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using OpenModulePlatform.TestSupport;

namespace OpenModulePlatform.Portal.Tests.Services;

/// <summary>
/// The iFrame module's initialize script runs again on a live installation when a module
/// definition is imported or repaired. The test runs the shipped script repeatedly and checks
/// that a rerun adds what is missing without undoing what an administrator has changed.
/// </summary>
public sealed class IframeSeedRerunTests(IframeSeedRerunTestFixture fixture)
    : IClassFixture<IframeSeedRerunTestFixture>
{
    [Fact]
    public async Task Initialize_RunAgain_KeepsAdministratorConfigurationAndPlacement()
    {
        await fixture.SeedInstanceAsync();
        await fixture.RunScriptAsync("1-setup-iframe-webapp.sql");
        await fixture.RunScriptAsync("2-initialize-iframe-webapp.sql");

        Assert.Equal(
            "default:1:10,default:2:20,default:3:30,examples:2:10,examples:3:20,portal:1:10",
            await fixture.ReadMembershipsAsync());

        await fixture.ExecuteAsync(
            @"
UPDATE omp_iframe.urls SET [enabled] = 0, [allowed_roles] = N'Operators' WHERE [id] = 1;
UPDATE omp_iframe.urls SET [enabled] = 0 WHERE [id] = 2;
DELETE FROM omp_iframe.url_set_urls WHERE [url_id] = 3;
DELETE FROM omp_iframe.urls WHERE [id] = 3;

INSERT INTO omp_iframe.urls([url], [displayname]) VALUES(N'/operator-target', N'Operator target');
INSERT INTO omp_iframe.url_set_urls([url_set_id], [url_id], [sort_order])
SELECT [id], CAST(SCOPE_IDENTITY() AS int), 5 FROM omp_iframe.url_sets WHERE [set_key] = N'default';
UPDATE omp_iframe.url_sets SET [enabled] = 0 WHERE [set_key] = N'examples';

UPDATE omp.Modules SET IsEnabled = 0 WHERE ModuleKey = N'iframe_webapp';
UPDATE omp.Apps SET IsEnabled = 0 WHERE AppKey = N'iframe_webapp_webapp';
UPDATE omp.ModuleInstances SET IsEnabled = 0 WHERE ModuleInstanceKey = N'iframe_webapp';
UPDATE omp.AppInstances
SET IsEnabled = 0,
    IsAllowed = 0,
    DesiredState = 0,
    HostId = (SELECT HostId FROM omp.Hosts WHERE HostKey = N'operator-host')
WHERE AppInstanceKey = N'iframe_webapp_webapp';
UPDATE omp.InstanceTemplateAppInstances
SET InstanceTemplateHostId = (SELECT InstanceTemplateHostId FROM omp.InstanceTemplateHosts WHERE HostKey = N'operator-host')
WHERE AppInstanceKey = N'iframe_webapp_webapp';");
        var chosenByAdministrator = await fixture.ReadStateAsync();

        await fixture.RunScriptAsync("2-initialize-iframe-webapp.sql");

        Assert.Equal(chosenByAdministrator, await fixture.ReadStateAsync());

        // A set that is missing is created with its default targets, but a target that an
        // administrator has removed is not brought back.
        await fixture.ExecuteAsync(
            @"
DELETE member
FROM omp_iframe.url_set_urls member
INNER JOIN omp_iframe.url_sets url_set ON url_set.[id] = member.[url_set_id]
WHERE url_set.[set_key] = N'default';
DELETE FROM omp_iframe.url_sets WHERE [set_key] = N'default';");

        await fixture.RunScriptAsync("2-initialize-iframe-webapp.sql");

        Assert.Equal(
            "default:1:10,default:2:20,examples:2:10,portal:1:10",
            await fixture.ReadMembershipsAsync());
    }
}

public sealed class IframeSeedRerunTestFixture() : CoreSchemaTestDatabase("IframeSeedRerun")
{
    public Task SeedInstanceAsync() => ExecuteAsync(
        @"
INSERT INTO omp.InstanceTemplates(TemplateKey, DisplayName) VALUES(N'iframe-rerun', N'Iframe rerun');
DECLARE @templateId int = CAST(SCOPE_IDENTITY() AS int);
INSERT INTO omp.HostTemplates(TemplateKey, DisplayName) VALUES(N'iframe-rerun-role', N'Iframe rerun role');
DECLARE @hostTemplateId int = CAST(SCOPE_IDENTITY() AS int);
INSERT INTO omp.InstanceTemplateHosts(InstanceTemplateId, HostTemplateId, HostKey)
VALUES(@templateId, @hostTemplateId, N'operator-host');
DECLARE @instanceId uniqueidentifier = NEWID();
INSERT INTO omp.Instances(InstanceId, InstanceKey, DisplayName, InstanceTemplateId)
VALUES(@instanceId, N'default', N'Default', @templateId);
INSERT INTO omp.Hosts(HostId, InstanceId, HostKey) VALUES(NEWID(), @instanceId, N'operator-host');");

    public Task<string> ReadMembershipsAsync() => ScalarAsync<string>(
        @"
SELECT STRING_AGG(CONCAT(url_set.[set_key], N':', member.[url_id], N':', member.[sort_order]), N',')
       WITHIN GROUP (ORDER BY url_set.[set_key], member.[sort_order])
FROM omp_iframe.url_set_urls member
INNER JOIN omp_iframe.url_sets url_set ON url_set.[id] = member.[url_set_id];");

    public Task<string> ReadStateAsync() => ScalarAsync<string>(
        @"
SELECT CONCAT(
    (SELECT [id], [url], [displayname], [allowed_roles], [enabled] FROM omp_iframe.urls ORDER BY [id] FOR JSON PATH), NCHAR(10),
    (SELECT [set_key], [displayname], [enabled] FROM omp_iframe.url_sets ORDER BY [set_key] FOR JSON PATH), NCHAR(10),
    (SELECT [url_set_id], [url_id], [sort_order] FROM omp_iframe.url_set_urls ORDER BY [url_set_id], [url_id] FOR JSON PATH), NCHAR(10),
    (SELECT IsEnabled FROM omp.Modules WHERE ModuleKey = N'iframe_webapp' FOR JSON PATH), NCHAR(10),
    (SELECT IsEnabled FROM omp.Apps WHERE AppKey = N'iframe_webapp_webapp' FOR JSON PATH), NCHAR(10),
    (SELECT IsEnabled FROM omp.ModuleInstances WHERE ModuleInstanceKey = N'iframe_webapp' FOR JSON PATH), NCHAR(10),
    (SELECT HostId, IsEnabled, IsAllowed, DesiredState FROM omp.AppInstances WHERE AppInstanceKey = N'iframe_webapp_webapp' FOR JSON PATH), NCHAR(10),
    (SELECT InstanceTemplateHostId, DesiredState FROM omp.InstanceTemplateAppInstances WHERE AppInstanceKey = N'iframe_webapp_webapp' FOR JSON PATH));");

    public async Task RunScriptAsync(string fileName)
    {
        // The shipped scripts name the default database; run them against the test database.
        var script = Regex.Replace(
            OmpRepositoryFiles.ReadRepositoryTextFile("OpenModulePlatform.Web.iFrameWebAppModule", "Sql", fileName),
            @"^\s*USE\s+\[OpenModulePlatform\]\s*;\s*\r?\n\s*GO\s*(?:--.*)?\s*(?:\r?\n)?",
            string.Empty,
            RegexOptions.IgnoreCase | RegexOptions.Multiline);
        Assert.DoesNotMatch(new Regex(@"^\s*USE\s", RegexOptions.IgnoreCase | RegexOptions.Multiline), script);

        // One connection for the whole file: the scripts set session options that later batches need.
        await using var conn = new SqlConnection(ConnectionString);
        await conn.OpenAsync();
        foreach (var batch in Regex.Split(script, @"^\s*GO\s*$", RegexOptions.Multiline)
                     .Where(static batch => !string.IsNullOrWhiteSpace(batch)))
        {
            await using var cmd = new SqlCommand(batch, conn);
            await cmd.ExecuteNonQueryAsync();
        }
    }
}
