// File: OpenModulePlatform.Portal.Tests/Services/MessageAndNotificationDataTests.cs
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpenModulePlatform.EventPublisher;
using OpenModulePlatform.TestSupport;
using OpenModulePlatform.Web.Shared.Notifications;
using OpenModulePlatform.Web.Shared.Services;

namespace OpenModulePlatform.Portal.Tests.Services;

/// <summary>
/// What the message and notification services hand to their callers, read back from a
/// real SQL Server: timestamps marked as UTC, and the attachment types a sender may use.
/// </summary>
public sealed class MessageAndNotificationDataTests : IClassFixture<MessageAndNotificationDataTestFixture>
{
    private readonly MessageAndNotificationDataTestFixture _fixture;

    public MessageAndNotificationDataTests(MessageAndNotificationDataTestFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task Notification_timestamp_is_utc_and_works_as_the_paging_cursor()
    {
        var service = _fixture.CreateNotificationService();
        var userId = await _fixture.InsertUserAsync("Anna");
        var olderId = await service.CreateForUserAsync(userId, new NotificationCreateRequest("Older", "First"), CancellationToken.None);
        var newerId = await service.CreateForUserAsync(userId, new NotificationCreateRequest("Newer", "Second"), CancellationToken.None);
        await _fixture.MoveNotificationBackAsync(olderId, minutes: 30);

        var newest = Assert.Single(await service.GetRecentForUserAsync(userId, 1, CancellationToken.None));

        Assert.Equal(newerId, newest.NotificationId);
        // The kind is asserted as well as the paging, which only goes wrong on a server
        // whose time zone is ahead of UTC.
        Assert.Equal(DateTimeKind.Utc, newest.CreatedAt.Kind);

        var next = await service.GetRecentForUserAsync(
            userId, 10, newest.CreatedAt.ToUniversalTime(), newest.NotificationId, CancellationToken.None);
        Assert.Equal(olderId, Assert.Single(next).NotificationId);
    }

    [Fact]
    public async Task Message_timestamps_are_utc()
    {
        var service = _fixture.CreateMessageService();
        var anna = await _fixture.InsertUserAsync("Anna");
        var bertil = await _fixture.InsertUserAsync("Bertil");
        var conversationId = await service.CreateGroupConversationAsync(anna, [bertil], "Time test", CancellationToken.None);
        var messageId = await service.SendMessageAsync(anna, conversationId, "first", [], CancellationToken.None);
        await service.EditMessageAsync(anna, messageId, "second", CancellationToken.None);

        var summary = Assert.Single(await service.GetConversationsForUserAsync(anna, CancellationToken.None, limit: 10));
        var row = Assert.Single(await service.GetMessagesAsync(anna, conversationId, 10, null, CancellationToken.None));
        var detail = await service.GetConversationAsync(anna, conversationId, CancellationToken.None);

        Assert.Equal(DateTimeKind.Utc, summary.LastMessageAt!.Value.Kind);
        Assert.Equal(DateTimeKind.Utc, row.CreatedAt.Kind);
        Assert.Equal(DateTimeKind.Utc, row.EditedAt!.Value.Kind);
        Assert.NotNull(detail);
        Assert.All(detail!.Participants, participant => Assert.Equal(DateTimeKind.Utc, participant.JoinedAt.Kind));
    }

    [Theory]
    [InlineData("application/zip")]
    [InlineData("application/x-zip-compressed")]
    public async Task Zip_attachment_is_accepted_under_both_type_names(string contentType)
    {
        var service = _fixture.CreateMessageService();
        var anna = await _fixture.InsertUserAsync("Anna");
        var bertil = await _fixture.InsertUserAsync("Bertil");
        var conversationId = await service.CreateGroupConversationAsync(anna, [bertil], "Zip test", CancellationToken.None);
        using var content = new MemoryStream(new byte[] { 0x50, 0x4B, 0x05, 0x06 });

        await service.SendMessageAsync(anna, conversationId, "files", [CreateFile(content, "report.zip", contentType)], CancellationToken.None);

        var row = Assert.Single(await service.GetMessagesAsync(bertil, conversationId, 10, null, CancellationToken.None));
        Assert.Single(row.Attachments);
    }

    [Fact]
    public async Task Attachment_type_outside_the_list_is_still_refused()
    {
        var service = _fixture.CreateMessageService();
        var anna = await _fixture.InsertUserAsync("Anna");
        var bertil = await _fixture.InsertUserAsync("Bertil");
        var conversationId = await service.CreateGroupConversationAsync(anna, [bertil], "Type test", CancellationToken.None);
        using var content = new MemoryStream(new byte[] { 0x4D, 0x5A });

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SendMessageAsync(
            anna, conversationId, "program", [CreateFile(content, "tool.exe", "application/x-msdownload")], CancellationToken.None));
    }

    private static FormFile CreateFile(MemoryStream content, string fileName, string contentType)
        => new(content, 0, content.Length, "Attachments", fileName)
        {
            Headers = new HeaderDictionary(),
            ContentType = contentType
        };
}

public sealed class MessageAndNotificationDataTestFixture : IAsyncLifetime
{
    public static readonly string DatabaseName = OmpTestDatabaseNames.ForPortalTests("MessageNotificationData");

    private string ConnectionString { get; } = TestSqlConnection.ForDatabase(DatabaseName);

    public NotificationService CreateNotificationService()
        => new(CreateConnectionFactory(), new NoOpStatePublisher());

    public MessageService CreateMessageService()
    {
        var db = CreateConnectionFactory();
        return new MessageService(
            db,
            new OmpConfigurationService(db, new MemoryCache(new MemoryCacheOptions()), NullLogger<OmpConfigurationService>.Instance),
            new NoOpPushEventPublisher(),
            NullLogger<MessageService>.Instance);
    }

    public async Task InitializeAsync()
    {
        var master = new SqlConnectionStringBuilder(ConnectionString) { InitialCatalog = "master" };
        await OmpTestDatabaseProvisioner.CreateDatabaseAsync(
            master.ConnectionString,
            $"IF DB_ID(N'{DatabaseName}') IS NULL CREATE DATABASE [{DatabaseName}];");
        await CoreSetupScript.ApplyAsync(ConnectionString);
    }

    public async Task<int> InsertUserAsync(string displayName)
    {
        await using var conn = new SqlConnection(ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("INSERT INTO omp.users (display_name) VALUES (@name); SELECT CAST(SCOPE_IDENTITY() AS int);", conn);
        cmd.Parameters.AddWithValue("@name", displayName);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }

    public async Task MoveNotificationBackAsync(long notificationId, int minutes)
    {
        await using var conn = new SqlConnection(ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("UPDATE omp.notifications SET created_at = DATEADD(minute, -@minutes, created_at) WHERE notification_id = @id;", conn);
        cmd.Parameters.AddWithValue("@minutes", minutes);
        cmd.Parameters.AddWithValue("@id", notificationId);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task DisposeAsync()
    {
        var master = new SqlConnectionStringBuilder(ConnectionString) { InitialCatalog = "master" };
        await using var conn = new SqlConnection(master.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(
            $"ALTER DATABASE [{DatabaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{DatabaseName}];", conn);
        try
        {
            await cmd.ExecuteNonQueryAsync();
        }
        catch (SqlException ex)
        {
            OmpTestCleanupLog.RecordFailure(
                nameof(MessageAndNotificationDataTests),
                $"Could not drop test database '{DatabaseName}': {ex.Message}");
        }
    }

    private SqlConnectionFactory CreateConnectionFactory()
        => new(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:OmpDb"] = ConnectionString })
            .Build());

    private sealed class NoOpPushEventPublisher : IPushEventPublisher
    {
        public Task<long> PublishAsync(PushEvent pushEvent, CancellationToken ct) => Task.FromResult(0L);
    }

    private sealed class NoOpStatePublisher : ITopBarNotificationStatePublisher
    {
        public Task NotifyChangedAsync(int userId, CancellationToken ct) => Task.CompletedTask;

        public Task NotifyChangedAsync(int userId, int? unreadCount, CancellationToken ct) => Task.CompletedTask;
    }
}
