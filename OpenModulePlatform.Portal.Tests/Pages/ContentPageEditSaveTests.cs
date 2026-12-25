using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using OpenModulePlatform.Portal.Tests.Services;
using OpenModulePlatform.TestSupport;
using OpenModulePlatform.Web.ContentWebAppModule.Models;
using OpenModulePlatform.Web.ContentWebAppModule.Options;
using OpenModulePlatform.Web.ContentWebAppModule.Security;
using OpenModulePlatform.Web.ContentWebAppModule.Services;
using OpenModulePlatform.Web.Shared.ActivityLog;
using OpenModulePlatform.Web.Shared.Security;
using ContentEditModel = OpenModulePlatform.Web.ContentWebAppModule.Pages.Admin.EditModel;
using SharedOmpConfigurationService = OpenModulePlatform.Web.Shared.Services.OmpConfigurationService;
using SharedRbacService = OpenModulePlatform.Web.Shared.Services.RbacService;
using SharedSqlConnectionFactory = OpenModulePlatform.Web.Shared.Services.SqlConnectionFactory;

namespace OpenModulePlatform.Portal.Tests.Pages;

/// <summary>
/// Saving a content page: a page changed by someone else is not overwritten, and an editor
/// can only add server reports that the editor may read.
/// </summary>
public sealed class ContentPageEditSaveTests : IClassFixture<ContentPageEditSaveTestFixture>, IDisposable
{
    private static readonly DateTime StoredTimestamp = new DateTime(2026, 1, 2, 3, 4, 5).AddMilliseconds(678);

    private readonly ContentPageEditSaveTestFixture _fixture;
    private readonly string _contentRoot = Directory.CreateTempSubdirectory("omp-content-edit-save-").FullName;

    public ContentPageEditSaveTests(ContentPageEditSaveTestFixture fixture)
    {
        _fixture = fixture;
    }

    public void Dispose() => Directory.Delete(_contentRoot, recursive: true);

    [Fact]
    public Task Save_WithStaleTimestamp_IsRefusedAndKeepsTheTypedValues()
        => PageHandlerHarness.InEnglishAsync(async () =>
        {
            var contentId = await _fixture.InsertPageAsync("stale", "Stored text", StoredTimestamp);
            var openedAt = StoredTimestamp.AddMinutes(-1);
            var model = CreateModel(ContentPageEditSaveTestFixture.ManagerAccount);
            model.Input = CreateInput(contentId, "stale", "Typed text", openedAt);

            var result = await model.OnPostSave(CancellationToken.None);

            Assert.IsType<PageResult>(result);
            Assert.Equal(new ContentPageConcurrencyException().Message, Assert.Single(ErrorsFor(model, string.Empty)));
            Assert.Empty(ErrorsFor(model, "Input.Slug"));
            Assert.Equal("Typed text", model.Input.Body);
            Assert.Equal(openedAt, model.Input.UpdatedAtUtc);
            Assert.Equal("Stored text", await _fixture.GetBodyAsync(contentId));
        });

    [Fact]
    public Task Save_WithoutTimestamp_IsRefused()
        => PageHandlerHarness.InEnglishAsync(async () =>
        {
            var contentId = await _fixture.InsertPageAsync("no-timestamp", "Stored text", StoredTimestamp);
            var model = CreateModel(ContentPageEditSaveTestFixture.ManagerAccount);
            model.Input = CreateInput(contentId, "no-timestamp", "Typed text", updatedAtUtc: null);

            var result = await model.OnPostSave(CancellationToken.None);

            Assert.IsType<PageResult>(result);
            Assert.Equal(new ContentPageConcurrencyException().Message, Assert.Single(ErrorsFor(model, string.Empty)));
            Assert.Equal("Stored text", await _fixture.GetBodyAsync(contentId));
        });

    [Fact]
    public Task Save_EditorAddsUnreadableReport_IsRefused()
        => PageHandlerHarness.InEnglishAsync(async () =>
        {
            var contentId = await _fixture.InsertPageAsync("adds-unreadable", "Stored text", StoredTimestamp);
            var model = CreateModel(ContentPageEditSaveTestFixture.EditorAccount);
            model.Input = CreateInput(contentId, "adds-unreadable", "[DB_JSON=\"payroll\"] [DB_JSON=\"stock\"]", StoredTimestamp);

            var result = await model.OnPostSave(CancellationToken.None);

            Assert.IsType<PageResult>(result);
            Assert.Equal(
                "You cannot use the report payroll because you do not have access to it.",
                Assert.Single(ErrorsFor(model, "Input.Body")));
            Assert.Equal("Stored text", await _fixture.GetBodyAsync(contentId));
        });

    [Fact]
    public async Task Save_EditorAddsReadableReport_IsSaved()
    {
        const string body = "[DB_JSON=\"stock\"]";
        var contentId = await _fixture.InsertPageAsync("adds-readable", "Stored text", StoredTimestamp);
        var model = CreateModel(ContentPageEditSaveTestFixture.EditorAccount);
        model.Input = CreateInput(contentId, "adds-readable", body, StoredTimestamp);

        var result = await model.OnPostSave(CancellationToken.None);

        Assert.IsType<RedirectToPageResult>(result);
        Assert.Equal(body, await _fixture.GetBodyAsync(contentId));
    }

    [Fact]
    public async Task Save_EditorKeepsUnreadableReportAlreadyOnThePage_IsSaved()
    {
        const string body = "New text [DB_JSON=\"PAYROLL\"]";
        var contentId = await _fixture.InsertPageAsync("keeps-unreadable", "Stored text [DB_JSON=\"payroll\"]", StoredTimestamp);
        var model = CreateModel(ContentPageEditSaveTestFixture.EditorAccount);
        model.Input = CreateInput(contentId, "keeps-unreadable", body, StoredTimestamp);

        var result = await model.OnPostSave(CancellationToken.None);

        Assert.IsType<RedirectToPageResult>(result);
        Assert.Equal(body, await _fixture.GetBodyAsync(contentId));
    }

    [Fact]
    public async Task Save_ManagerAddsAnyReport_IsSaved()
    {
        const string body = "[DB_JSON=\"payroll\"]";
        var contentId = await _fixture.InsertPageAsync("manager-adds", "Stored text", StoredTimestamp);
        var model = CreateModel(ContentPageEditSaveTestFixture.ManagerAccount);
        model.Input = CreateInput(contentId, "manager-adds", body, StoredTimestamp);

        var result = await model.OnPostSave(CancellationToken.None);

        Assert.IsType<RedirectToPageResult>(result);
        Assert.Equal(body, await _fixture.GetBodyAsync(contentId));
    }

    [Theory]
    [InlineData(ContentPageEditSaveTestFixture.EditorAccount, new[] { "stock" })]
    [InlineData(ContentPageEditSaveTestFixture.ManagerAccount, new[] { "payroll", "stock" })]
    public async Task Get_ListsOnlyReportsTheUserMayUse(string account, string[] expectedKeys)
    {
        var directory = Directory.CreateDirectory(Path.Join(_contentRoot, "ContentReports")).FullName;
        await File.WriteAllTextAsync(Path.Join(directory, "payroll.json"), "{}");
        await File.WriteAllTextAsync(Path.Join(directory, "stock.json"), "{}");
        var contentId = await _fixture.InsertPageAsync($"list-{expectedKeys.Length}", "Stored text", StoredTimestamp);
        var model = CreateModel(account);

        var result = await model.OnGet(contentId, saved: null, CancellationToken.None);

        Assert.IsType<PageResult>(result);
        Assert.Equal(expectedKeys, model.AvailableServerReportKeys);
    }

    private static ContentEditModel.EditInput CreateInput(Guid contentId, string slug, string body, DateTime? updatedAtUtc)
        => new()
        {
            ContentId = contentId,
            Slug = slug,
            Title = slug,
            ContentType = ContentTypes.Markdown,
            Body = body,
            UpdatedAtUtc = updatedAtUtc
        };

    private static string[] ErrorsFor(ContentEditModel model, string key)
        => model.ModelState.TryGetValue(key, out var entry)
            ? entry.Errors.Select(error => error.ErrorMessage).ToArray()
            : [];

    private ContentEditModel CreateModel(string account)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:OmpDb"] = _fixture.ConnectionString
            })
            .Build();
        var db = new SharedSqlConnectionFactory(configuration);
        var rbac = new SharedRbacService(
            db,
            new HttpContextAccessor(),
            new SharedOmpConfigurationService(
                db,
                new MemoryCache(new MemoryCacheOptions()),
                NullLogger<SharedOmpConfigurationService>.Instance),
            NullLogger<SharedRbacService>.Instance);
        var contentOptions = Microsoft.Extensions.Options.Options.Create(
            new ContentWebAppModuleOptions { AppInstanceId = _fixture.AppInstanceId });
        var environment = new TestEnvironment(_contentRoot);
        var htmlFileLoader = new HtmlContentFileLoader(environment, contentOptions);

        var model = PageHandlerHarness.Prepare(new ContentEditModel(
            PageHandlerHarness.AnonymousOptions(),
            contentOptions,
            rbac,
            new ContentPageRepository(db),
            htmlFileLoader,
            new ServerReportDefinitionLoader(
                environment,
                contentOptions,
                NullLogger<ServerReportDefinitionLoader>.Instance),
            // Finding the report keys runs no report and shows no text.
            new ContentRenderer(htmlFileLoader, serverReportRenderer: null!, localizer: null!),
            new ActivityLogWriter(
                db,
                new ActivityLogOptions
                {
                    SchemaName = "omp_content",
                    ModuleKey = "content_test",
                    AppKey = "content-test-web"
                },
                NullLogger<ActivityLogWriter>.Instance)));
        model.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, account),
                new Claim(OmpAuthDefaults.PrincipalClaimType, $"ADUser|{account}")
            ],
            "test"));
        return model;
    }

    private sealed class TestEnvironment(string contentRootPath) : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "Tests";

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();

        public string ContentRootPath { get; set; } = contentRootPath;

        public string EnvironmentName { get; set; } = "Tests";

        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();

        public string WebRootPath { get; set; } = contentRootPath;
    }
}

/// <summary>
/// The core database with the content module's own tables, one editor role that may write the
/// test pages, one role that manages all content, and two server report pages: "stock", which
/// the editor role can read, and "payroll", which it cannot.
/// </summary>
public sealed class ContentPageEditSaveTestFixture : TemplateMaterializationTestFixture, IAsyncLifetime
{
    public const string EditorAccount = @"CONTOSO\content-editor";
    public const string ManagerAccount = @"CONTOSO\content-manager";

    private int _editorRoleId;

    public ContentPageEditSaveTestFixture()
        : base("ContentPageEditSave")
    {
    }

    public Guid AppInstanceId { get; private set; }

    public new async Task InitializeAsync()
    {
        await base.InitializeAsync();
        await ApplyContentSetupScriptAsync();

        var instanceId = await InsertInstanceAsync("content-test", instanceTemplateId: null);
        var moduleId = await InsertModuleAsync("content_test");
        var appId = await InsertAppAsync(moduleId, "content_test_web");
        var moduleInstanceId = await InsertHandCreatedModuleInstanceAsync(instanceId, moduleId, "content_test");
        AppInstanceId = await InsertHandCreatedAppInstanceAsync(moduleInstanceId, appId, "content_test_web");

        _editorRoleId = await InsertRoleAsync("Content test editors", EditorAccount);
        var managerRoleId = await InsertRoleAsync("Content test managers", ManagerAccount);
        await GrantManageAsync(managerRoleId);

        await InsertReportPageAsync("stock", editorCanRead: true);
        await InsertReportPageAsync("payroll", editorCanRead: false);
    }

    /// <summary>Inserts a Markdown page that the editor role may write.</summary>
    public async Task<Guid> InsertPageAsync(string slug, string body, DateTime updatedAtUtc)
    {
        var contentId = Guid.NewGuid();
        await ExecuteScalarAsync(
            @"
INSERT INTO omp_content.contents(content_id, app_instance_id, slug, title, content_type, body, updated_at)
VALUES(@contentId, @appInstanceId, @slug, @slug, N'markdown', @body, @updatedAt);

INSERT INTO omp_content.content_role_access(content_id, role_id, can_read, can_write)
VALUES(@contentId, @roleId, 1, 1);",
            new SqlParameter("@contentId", contentId),
            new SqlParameter("@appInstanceId", AppInstanceId),
            new SqlParameter("@slug", slug),
            new SqlParameter("@body", body),
            new SqlParameter("@updatedAt", System.Data.SqlDbType.DateTime2) { Value = updatedAtUtc },
            new SqlParameter("@roleId", _editorRoleId));
        return contentId;
    }

    public async Task<string?> GetBodyAsync(Guid contentId)
        => (string?)await ExecuteScalarAsync(
            "SELECT body FROM omp_content.contents WHERE content_id = @contentId;",
            new SqlParameter("@contentId", contentId));

    private Task InsertReportPageAsync(string reportKey, bool editorCanRead)
        => ExecuteScalarAsync(
            @"
DECLARE @contentId uniqueidentifier = NEWID();

INSERT INTO omp_content.contents(content_id, app_instance_id, slug, title, content_type, body, server_report_key)
VALUES(@contentId, @appInstanceId, @reportKey, @reportKey, N'server_report', N'', @reportKey);

INSERT INTO omp_content.content_role_access(content_id, role_id, can_read, can_write)
SELECT @contentId, @roleId, 1, 0
WHERE @editorCanRead = 1;",
            new SqlParameter("@appInstanceId", AppInstanceId),
            new SqlParameter("@reportKey", reportKey),
            new SqlParameter("@roleId", _editorRoleId),
            new SqlParameter("@editorCanRead", editorCanRead));

    private async Task<int> InsertRoleAsync(string name, string account)
        => Convert.ToInt32(await ExecuteScalarAsync(
            @"
DECLARE @roleId int;

INSERT INTO omp.Roles(Name) VALUES(@name);
SET @roleId = CAST(SCOPE_IDENTITY() AS int);

INSERT INTO omp.RolePrincipals(RoleId, PrincipalType, Principal)
VALUES(@roleId, N'ADUser', @account);

SELECT @roleId;",
            new SqlParameter("@name", name),
            new SqlParameter("@account", account)));

    private Task GrantManageAsync(int roleId)
        => ExecuteScalarAsync(
            @"
IF NOT EXISTS (SELECT 1 FROM omp.Permissions WHERE Name = @permission)
    INSERT INTO omp.Permissions(Name) VALUES(@permission);

INSERT INTO omp.RolePermissions(RoleId, PermissionId)
SELECT @roleId, PermissionId
FROM omp.Permissions
WHERE Name = @permission;",
            new SqlParameter("@permission", ContentWebAppModulePermissions.Manage),
            new SqlParameter("@roleId", roleId));

    private async Task ApplyContentSetupScriptAsync()
    {
        var setupSql = OmpRepositoryFiles.ReadRepositoryTextFile(
            "OpenModulePlatform.Web.ContentWebAppModule", "Sql", "1-setup-content-webapp.sql");

        // The script names the development database; run it against this one instead.
        var portableSql = Regex.Replace(
            setupSql,
            @"^\s*USE\s+\[OpenModulePlatform\]\s*;\s*\r?\n\s*GO\s*(?:\r?\n)?",
            string.Empty,
            RegexOptions.IgnoreCase | RegexOptions.Multiline);
        foreach (var batch in Regex.Split(portableSql, @"^\s*GO\s*$", RegexOptions.Multiline)
            .Where(batch => !string.IsNullOrWhiteSpace(batch)))
        {
            await ExecuteScalarAsync(batch);
        }
    }

    private async Task<object?> ExecuteScalarAsync(string sql, params SqlParameter[] parameters)
    {
        await using var conn = new SqlConnection(ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddRange(parameters);
        return await cmd.ExecuteScalarAsync();
    }
}
