using System.Collections.Concurrent;
using OpenModulePlatform.EventPublisher;
using OpenModulePlatform.Web.Shared.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using System.Data;
using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.Json;

namespace OpenModulePlatform.Web.Shared.Services;

/// <summary>
/// Central service for OMP user-to-user conversations.
/// </summary>
public sealed class MessageService
{
    // omp.users.account_status uses 1 for active accounts in the shared auth schema.
    private const int ActiveAccountStatus = 1;
    private const int MaxAttachmentCount = 5;
    private const long DefaultMaxAttachmentBytes = 5 * 1024 * 1024;
    private const long MinConfiguredAttachmentBytes = 1024;
    private const long MaxConfiguredAttachmentBytes = 100 * 1024 * 1024;
    private const int MaxFileNameLength = 260;
    private const int MaxContentLength = 4000;
    private const int MaxPreviewLength = 160;
    private const int MaxMessageBatchSize = 100;
    private const string AttachmentHandlerName = "Attachment";
    private const string PreviewTruncationSuffix = "...";
    public const string ConfigurationCategory = "messages";
    public const string EnabledSetting = "enabled";
    public const string AttachmentMaxBytesSetting = "attachmentMaxBytes";
    public const string MarkAllReadPath = "/messages/mark-all-read";

    private static readonly HashSet<string> AllowedAttachmentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "application/pdf",
        "application/zip",
        // Browsers on Windows take the type from the registry, which has this name for zip.
        "application/x-zip-compressed",
        "text/plain"
    };

    private readonly SqlConnectionFactory _db;
    private readonly OmpConfigurationService _configuration;
    private readonly IPushEventPublisher _pushEventPublisher;
    private readonly ILogger<MessageService> _log;

    public MessageService(
        SqlConnectionFactory db,
        OmpConfigurationService configuration,
        IPushEventPublisher pushEventPublisher,
        ILogger<MessageService> log)
    {
        _db = db;
        _configuration = configuration;
        _pushEventPublisher = pushEventPublisher;
        _log = log;
    }

    // Keep a message-service facade so message endpoints do not need to depend
    // directly on notification service identity helpers.
    public static int? TryGetOmpUserId(ClaimsPrincipal user)
        => NotificationService.TryGetOmpUserId(user);

    public async Task<bool> IsInstalledAsync(CancellationToken ct)
    {
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        return await MessagesTablesExistAsync(conn, ct);
    }

    public async Task<bool> IsEnabledAsync(CancellationToken ct)
    {
        var value = await _configuration.GetGlobalStringAsync(
            ConfigurationCategory,
            EnabledSetting,
            ct);

        return ParseEnabled(value);
    }

    // Messages are opt-out: missing or invalid configuration keeps the feature
    // enabled for existing installations until an administrator disables it.
    public static bool ParseEnabled(string? value)
        => !bool.TryParse(value, out var enabled) || enabled;

    public async Task<int> GetUnreadMessageCountAsync(int userId, CancellationToken ct)
    {
        if (userId <= 0 || !await IsEnabledAsync(ct))
        {
            return 0;
        }

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        if (!await MessagesTablesExistAsync(conn, ct))
        {
            return 0;
        }

        const string sql = @"
SELECT COUNT_BIG(1)
FROM omp.conversation_participants cp
INNER JOIN omp.messages m ON m.conversation_id = cp.conversation_id
WHERE cp.user_id = @user_id
  AND cp.left_at IS NULL
  AND m.deleted_at IS NULL
  AND m.sender_user_id <> @user_id
  AND m.message_id > ISNULL(cp.last_read_message_id, 0);";

        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@user_id", SqlDbType.Int).Value = userId;
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    public async Task<MessageToastSummary> GetToastSummaryForUserAsync(
        int userId,
        long? afterMessageId,
        int limit,
        CancellationToken ct)
    {
        if (userId <= 0 || !await IsEnabledAsync(ct))
        {
            return new MessageToastSummary(0, 0, 0, []);
        }

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        if (!await MessagesTablesExistAsync(conn, ct))
        {
            return new MessageToastSummary(0, 0, 0, []);
        }

        var unreadCount = await GetUnreadMessageCountAsync(conn, userId, ct);
        var latestMessageId = await GetLatestUnreadMessageIdAsync(conn, userId, ct);

        if (!afterMessageId.HasValue)
        {
            return new MessageToastSummary(unreadCount, latestMessageId, 0, []);
        }

        var baselineMessageId = Math.Max(0L, afterMessageId.Value);
        if (latestMessageId <= baselineMessageId)
        {
            return new MessageToastSummary(unreadCount, latestMessageId, 0, []);
        }

        var pageSize = Math.Clamp(limit, 1, 20);
        var newMessageCount = await GetNewUnreadMessageCountAsync(conn, userId, baselineMessageId, ct);
        const string sql = @"
SELECT TOP (@limit)
       m.message_id,
       m.conversation_id,
       c.conversation_type,
       c.title,
       sender.display_name,
       m.content,
       other_user.display_name,
       participants.participant_names
FROM omp.conversation_participants cp
INNER JOIN omp.messages m ON m.conversation_id = cp.conversation_id
INNER JOIN omp.conversations c ON c.conversation_id = cp.conversation_id
INNER JOIN omp.users sender ON sender.user_id = m.sender_user_id
OUTER APPLY
(
    SELECT TOP (1)
           u.display_name
    FROM omp.conversation_participants cp2
    INNER JOIN omp.users u ON u.user_id = cp2.user_id
    WHERE cp2.conversation_id = c.conversation_id
      AND cp2.user_id <> @user_id
      AND cp2.left_at IS NULL
    ORDER BY u.display_name,
             u.user_id
) other_user
OUTER APPLY
(
    SELECT STRING_AGG(CONVERT(nvarchar(max), u.display_name), N', ') AS participant_names
    FROM omp.conversation_participants cp3
    INNER JOIN omp.users u ON u.user_id = cp3.user_id
    WHERE cp3.conversation_id = c.conversation_id
      AND cp3.left_at IS NULL
) participants
WHERE cp.user_id = @user_id
  AND cp.left_at IS NULL
  AND m.deleted_at IS NULL
  AND m.sender_user_id <> @user_id
  AND m.message_id > ISNULL(cp.last_read_message_id, 0)
  AND m.message_id > @after_message_id
ORDER BY m.message_id DESC;";

        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@limit", SqlDbType.Int).Value = pageSize;
        cmd.Parameters.Add("@user_id", SqlDbType.Int).Value = userId;
        cmd.Parameters.Add("@after_message_id", SqlDbType.BigInt).Value = baselineMessageId;

        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        var rows = new List<MessageToastItem>();
        while (await rdr.ReadAsync(ct))
        {
            var conversationType = rdr.GetString(2);
            var title = rdr.IsDBNull(3) ? null : rdr.GetString(3);
            var senderDisplayName = rdr.GetString(4);
            var content = rdr.IsDBNull(5) ? null : rdr.GetString(5);
            var otherDisplayName = rdr.IsDBNull(6) ? null : rdr.GetString(6);
            var participantNames = rdr.IsDBNull(7) ? null : rdr.GetString(7);

            rows.Add(new MessageToastItem(
                rdr.GetInt64(0),
                rdr.GetInt64(1),
                BuildConversationTitle(conversationType, title, otherDisplayName, participantNames),
                BuildLastMessagePreview(senderDisplayName, content) ?? senderDisplayName));
        }

        return new MessageToastSummary(unreadCount, latestMessageId, newMessageCount, rows);
    }

    public async Task<IReadOnlyList<MessageConversationSummary>> GetConversationsForUserAsync(
        int userId,
        CancellationToken ct,
        int? limit = null)
    {
        if (userId <= 0 || !await IsEnabledAsync(ct))
        {
            return [];
        }

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        if (!await MessagesTablesExistAsync(conn, ct))
        {
            return [];
        }

        const string sql = @"
SELECT TOP (@limit)
       c.conversation_id,
       c.conversation_type,
       c.title,
       c.last_message_at,
       last_message.content,
       last_sender.display_name,
       other_user.user_id,
       other_user.display_name,
       other_user.profile_image_storage_key,
       participants.participant_names,
       unread.unread_count
FROM omp.conversation_participants cp
INNER JOIN omp.conversations c ON c.conversation_id = cp.conversation_id
OUTER APPLY
(
    SELECT TOP (1)
           m.content,
           m.sender_user_id
    FROM omp.messages m
    WHERE m.conversation_id = c.conversation_id
      AND m.deleted_at IS NULL
    ORDER BY m.message_id DESC
) last_message
LEFT JOIN omp.users last_sender ON last_sender.user_id = last_message.sender_user_id
OUTER APPLY
(
    SELECT TOP (1)
           u.user_id,
           u.display_name,
           u.profile_image_storage_key
    FROM omp.conversation_participants cp2
    INNER JOIN omp.users u ON u.user_id = cp2.user_id
    WHERE cp2.conversation_id = c.conversation_id
      AND cp2.user_id <> @user_id
      AND cp2.left_at IS NULL
    ORDER BY u.display_name,
             u.user_id
) other_user
OUTER APPLY
(
    SELECT STRING_AGG(CONVERT(nvarchar(max), u.display_name), N', ') AS participant_names
    FROM omp.conversation_participants cp3
    INNER JOIN omp.users u ON u.user_id = cp3.user_id
    WHERE cp3.conversation_id = c.conversation_id
      AND cp3.left_at IS NULL
) participants
OUTER APPLY
(
    SELECT COUNT_BIG(1) AS unread_count
    FROM omp.messages m
    WHERE m.conversation_id = c.conversation_id
      AND m.deleted_at IS NULL
      AND m.sender_user_id <> @user_id
      AND m.message_id > ISNULL(cp.last_read_message_id, 0)
) unread
WHERE cp.user_id = @user_id
  AND cp.left_at IS NULL
ORDER BY COALESCE(c.last_message_at, c.updated_at, c.created_at) DESC,
         c.conversation_id DESC;";

        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@limit", SqlDbType.Int).Value = limit.HasValue
            ? Math.Clamp(limit.Value, 1, 100)
            : int.MaxValue;
        cmd.Parameters.Add("@user_id", SqlDbType.Int).Value = userId;

        var rows = new List<MessageConversationSummary>();
        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            var conversationType = rdr.GetString(1);
            var title = rdr.IsDBNull(2) ? null : rdr.GetString(2);
            var otherUserId = rdr.IsDBNull(6) ? (int?)null : rdr.GetInt32(6);
            var otherDisplayName = rdr.IsDBNull(7) ? null : rdr.GetString(7);
            var otherProfileImageStorageKey = rdr.IsDBNull(8) ? null : rdr.GetString(8);
            var participantNames = rdr.IsDBNull(9) ? null : rdr.GetString(9);
            var displayTitle = BuildConversationTitle(conversationType, title, otherDisplayName, participantNames);
            var senderDisplayName = rdr.IsDBNull(5) ? null : rdr.GetString(5);
            var content = rdr.IsDBNull(4) ? null : rdr.GetString(4);

            rows.Add(new MessageConversationSummary(
                rdr.GetInt64(0),
                conversationType,
                title,
                otherUserId,
                otherDisplayName,
                otherProfileImageStorageKey,
                displayTitle,
                BuildLastMessagePreview(senderDisplayName, content),
                rdr.IsDBNull(3) ? null : ReadUtc(rdr, 3),
                Convert.ToInt32(rdr.GetInt64(10), CultureInfo.InvariantCulture)));
        }

        return rows;
    }

    public async Task<MessageConversationDetail?> GetConversationAsync(
        int userId,
        long conversationId,
        CancellationToken ct)
    {
        if (userId <= 0 || conversationId <= 0 || !await IsEnabledAsync(ct))
        {
            return null;
        }

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        if (!await MessagesTablesExistAsync(conn, ct)
            || !await UserCanAccessConversationAsync(conn, tx: null, userId, conversationId, ct))
        {
            return null;
        }

        const string sql = @"
SELECT c.conversation_id,
       c.conversation_type,
       c.title,
       other_user.user_id,
       other_user.display_name,
       other_user.profile_image_storage_key,
       participants.participant_names,
       c.created_by_user_id
FROM omp.conversations c
OUTER APPLY
(
    SELECT TOP (1)
           u.user_id,
           u.display_name,
           u.profile_image_storage_key
    FROM omp.conversation_participants cp2
    INNER JOIN omp.users u ON u.user_id = cp2.user_id
    WHERE cp2.conversation_id = c.conversation_id
      AND cp2.user_id <> @user_id
      AND cp2.left_at IS NULL
    ORDER BY u.display_name,
             u.user_id
) other_user
OUTER APPLY
(
    SELECT STRING_AGG(CONVERT(nvarchar(max), u.display_name), N', ') AS participant_names
    FROM omp.conversation_participants cp3
    INNER JOIN omp.users u ON u.user_id = cp3.user_id
    WHERE cp3.conversation_id = c.conversation_id
      AND cp3.left_at IS NULL
) participants
WHERE c.conversation_id = @conversation_id;";

        MessageConversationDetail detail;
        await using (var cmd = new SqlCommand(sql, conn))
        {
            cmd.Parameters.Add("@user_id", SqlDbType.Int).Value = userId;
            cmd.Parameters.Add("@conversation_id", SqlDbType.BigInt).Value = conversationId;
            await using var rdr = await cmd.ExecuteReaderAsync(ct);
            if (!await rdr.ReadAsync(ct))
            {
                return null;
            }

            var conversationType = rdr.GetString(1);
            var title = rdr.IsDBNull(2) ? null : rdr.GetString(2);
            var otherUserId = rdr.IsDBNull(3) ? (int?)null : rdr.GetInt32(3);
            var otherDisplayName = rdr.IsDBNull(4) ? null : rdr.GetString(4);
            var otherProfileImageStorageKey = rdr.IsDBNull(5) ? null : rdr.GetString(5);
            var participantNames = rdr.IsDBNull(6) ? null : rdr.GetString(6);

            detail = new MessageConversationDetail(
                rdr.GetInt64(0),
                conversationType,
                title,
                otherUserId,
                otherDisplayName,
                otherProfileImageStorageKey,
                BuildConversationTitle(conversationType, title, otherDisplayName, participantNames),
                participantNames,
                rdr.GetInt32(7));
        }

        return detail with { Participants = await GetParticipantsAsync(conn, conversationId, detail.CreatedByUserId, ct) };
    }

    private static async Task<IReadOnlyList<MessageParticipant>> GetParticipantsAsync(
        SqlConnection conn,
        long conversationId,
        int createdByUserId,
        CancellationToken ct)
    {
        const string sql = @"
SELECT cp.user_id,
       u.display_name,
       cp.joined_at
FROM omp.conversation_participants cp
INNER JOIN omp.users u ON u.user_id = cp.user_id
WHERE cp.conversation_id = @conversation_id
  AND cp.left_at IS NULL
ORDER BY cp.joined_at, cp.user_id;";

        var rows = new List<MessageParticipant>();
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@conversation_id", SqlDbType.BigInt).Value = conversationId;
        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            var participantUserId = rdr.GetInt32(0);
            rows.Add(new MessageParticipant(participantUserId, rdr.GetString(1), ReadUtc(rdr, 2), participantUserId == createdByUserId));
        }

        return rows;
    }

    /// <summary>
    /// Rewrites the text of the caller's own text message. Only the sender may
    /// edit, only text messages (never system lines), and the new text may not be
    /// empty: a message that should say nothing is a deletion, which is a
    /// different action. Attachments are left as they are. Every participant gets
    /// a push so open threads pick up the new text.
    /// </summary>
    /// <returns>The conversation the message belongs to.</returns>
    public async Task<long> EditMessageAsync(int userId, long messageId, string? content, CancellationToken ct)
    {
        if (userId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(userId));
        }

        if (messageId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(messageId));
        }

        await RequireEnabledAsync(ct);
        var cleanedContent = CleanMessageContent(content);
        if (string.IsNullOrWhiteSpace(cleanedContent))
        {
            throw new ArgumentException("An edited message must still contain text.", nameof(content));
        }

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        if (!await MessagesTablesExistAsync(conn, ct))
        {
            throw new InvalidOperationException("OMP messages tables are not installed.");
        }

        // The update itself carries every rule: the sender, a text message, not
        // deleted, and the sender still in the conversation. Zero rows means the
        // caller may not edit this message, whatever the reason.
        const string sql = @"
UPDATE m
SET m.content = @content,
    m.edited_at = SYSUTCDATETIME()
OUTPUT INSERTED.conversation_id
FROM omp.messages m
INNER JOIN omp.conversation_participants cp
        ON cp.conversation_id = m.conversation_id
       AND cp.user_id = @user_id
       AND cp.left_at IS NULL
WHERE m.message_id = @message_id
  AND m.sender_user_id = @user_id
  AND m.message_type = N'text'
  AND m.deleted_at IS NULL;";

        long conversationId;
        await using (var cmd = new SqlCommand(sql, conn))
        {
            cmd.Parameters.Add("@content", SqlDbType.NVarChar, -1).Value = cleanedContent;
            cmd.Parameters.Add("@user_id", SqlDbType.Int).Value = userId;
            cmd.Parameters.Add("@message_id", SqlDbType.BigInt).Value = messageId;
            var result = await cmd.ExecuteScalarAsync(ct);
            if (result is null || result is DBNull)
            {
                throw new UnauthorizedAccessException("Only the sender can edit a text message.");
            }

            conversationId = Convert.ToInt64(result, CultureInfo.InvariantCulture);
        }

        var participantUserIds = await GetConversationParticipantUserIdsAsync(conn, tx: null, conversationId, excludedUserId: 0, ct);
        foreach (var participantUserId in participantUserIds)
        {
            await PublishPushEventBestEffortAsync(
                CreateMessageEditedPushEvent(participantUserId, conversationId, messageId),
                ct);
        }

        return conversationId;
    }

    /// <summary>
    /// The sender takes a message back. The row stays, marked deleted with its
    /// text wiped, so the thread can show "deleted" where it was; the
    /// attachments are removed outright, since they are what takes space and
    /// nobody may open them again. Only the sender may delete, only a text
    /// message (system lines belong to the group), only once, and only while
    /// still in the conversation; zero rows updated means no, whatever the
    /// reason. Everyone in the conversation gets a push so their thread
    /// swaps the message for the placeholder.
    /// </summary>
    public async Task<long> DeleteMessageAsync(int userId, long messageId, CancellationToken ct)
    {
        if (userId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(userId));
        }

        if (messageId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(messageId));
        }

        await RequireEnabledAsync(ct);

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        if (!await MessagesTablesExistAsync(conn, ct))
        {
            throw new InvalidOperationException("OMP messages tables are not installed.");
        }

        const string sql = @"
UPDATE m
SET m.content = NULL,
    m.deleted_at = SYSUTCDATETIME()
OUTPUT INSERTED.conversation_id
FROM omp.messages m
INNER JOIN omp.conversation_participants cp
        ON cp.conversation_id = m.conversation_id
       AND cp.user_id = @user_id
       AND cp.left_at IS NULL
WHERE m.message_id = @message_id
  AND m.sender_user_id = @user_id
  AND m.message_type = N'text'
  AND m.deleted_at IS NULL;

DELETE FROM omp.message_attachments
WHERE message_id = @message_id
  AND EXISTS (SELECT 1 FROM omp.messages m WHERE m.message_id = @message_id AND m.deleted_at IS NOT NULL);";

        long conversationId;
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        await using (var cmd = new SqlCommand(sql, conn, tx))
        {
            cmd.Parameters.Add("@user_id", SqlDbType.Int).Value = userId;
            cmd.Parameters.Add("@message_id", SqlDbType.BigInt).Value = messageId;
            var result = await cmd.ExecuteScalarAsync(ct);
            if (result is null || result is DBNull)
            {
                throw new UnauthorizedAccessException("Only the sender can delete a text message.");
            }

            conversationId = Convert.ToInt64(result, CultureInfo.InvariantCulture);
        }

        await tx.CommitAsync(ct);

        var participantUserIds = await GetConversationParticipantUserIdsAsync(conn, tx: null, conversationId, excludedUserId: 0, ct);
        foreach (var participantUserId in participantUserIds)
        {
            await PublishPushEventBestEffortAsync(
                CreateMessageDeletedPushEvent(participantUserId, conversationId, messageId),
                ct);
        }

        return conversationId;
    }

    /// <summary>
    /// Takes a participant out of a group conversation. A participant may take
    /// themselves out (leave); only the group's creator, its admin, may take
    /// someone else out. When the creator leaves, the participant with an
    /// active account who joined earliest after them becomes the new admin. A
    /// group whose remaining members are all disabled keeps no admin: nobody
    /// could have used the seat, and a member reactivated later can still read
    /// and write, only not change the group. Each change is told to the group
    /// as a system line, and everyone involved gets a push. When the last member
    /// leaves, the conversation is deleted with its messages and attachments:
    /// nobody could ever see it again, and the attachments are what take space.
    /// </summary>
    public async Task<MessageParticipantRemoval> RemoveParticipantAsync(
        int actorUserId,
        long conversationId,
        int targetUserId,
        CancellationToken ct)
    {
        if (actorUserId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(actorUserId));
        }

        if (targetUserId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(targetUserId));
        }

        if (conversationId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(conversationId));
        }

        await RequireEnabledAsync(ct);
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        if (!await MessagesTablesExistAsync(conn, ct))
        {
            throw new InvalidOperationException("OMP messages tables are not installed.");
        }

        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        MessageParticipantRemoval removal;
        IReadOnlyList<int> remainingUserIds;
        try
        {
            if (!await UserCanAccessConversationAsync(conn, tx, actorUserId, conversationId, ct))
            {
                throw new UnauthorizedAccessException("Only conversation participants can change the group.");
            }

            // UPDLOCK on the conversation row serialises every membership change
            // for this conversation from the start of the transaction, so two
            // concurrent leaves cannot hand the admin seat to someone who has just
            // left: the second one waits, then sees the first one's left_at.
            const string conversationSql = @"
SELECT c.conversation_type, c.created_by_user_id
FROM omp.conversations c WITH (UPDLOCK, HOLDLOCK)
WHERE c.conversation_id = @conversation_id;";
            string conversationType;
            int createdByUserId;
            await using (var cmd = new SqlCommand(conversationSql, conn, tx))
            {
                cmd.Parameters.Add("@conversation_id", SqlDbType.BigInt).Value = conversationId;
                await using var rdr = await cmd.ExecuteReaderAsync(ct);
                if (!await rdr.ReadAsync(ct))
                {
                    throw new InvalidOperationException("The conversation was not found.");
                }

                conversationType = rdr.GetString(0);
                createdByUserId = rdr.GetInt32(1);
            }

            if (!string.Equals(conversationType, "group", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Only group conversations have participants to remove.");
            }

            var isLeaving = actorUserId == targetUserId;
            if (!isLeaving && actorUserId != createdByUserId)
            {
                throw new UnauthorizedAccessException("Only the group's creator can remove other participants.");
            }

            // Stamp left_at; zero rows means the target was not an active participant.
            const string leaveSql = @"
UPDATE cp
SET cp.left_at = SYSUTCDATETIME()
OUTPUT INSERTED.user_id, u.display_name
FROM omp.conversation_participants cp
INNER JOIN omp.users u ON u.user_id = cp.user_id
WHERE cp.conversation_id = @conversation_id
  AND cp.user_id = @user_id
  AND cp.left_at IS NULL;";
            string targetDisplayName;
            await using (var cmd = new SqlCommand(leaveSql, conn, tx))
            {
                cmd.Parameters.Add("@conversation_id", SqlDbType.BigInt).Value = conversationId;
                cmd.Parameters.Add("@user_id", SqlDbType.Int).Value = targetUserId;
                await using var rdr = await cmd.ExecuteReaderAsync(ct);
                if (!await rdr.ReadAsync(ct))
                {
                    throw new InvalidOperationException("The participant is not part of this conversation.");
                }

                targetDisplayName = rdr.GetString(1);
            }

            remainingUserIds = await GetConversationParticipantUserIdsAsync(conn, tx, conversationId, excludedUserId: 0, ct);
            if (remainingUserIds.Count == 0)
            {
                // Nobody is left to read it: the conversation goes, and the
                // cascades take its messages, attachments and participant rows.
                const string deleteSql = @"
DELETE FROM omp.conversations
WHERE conversation_id = @conversation_id;";
                await using (var cmd = new SqlCommand(deleteSql, conn, tx))
                {
                    cmd.Parameters.Add("@conversation_id", SqlDbType.BigInt).Value = conversationId;
                    await cmd.ExecuteNonQueryAsync(ct);
                }

                removal = new MessageParticipantRemoval(conversationId, targetUserId, targetDisplayName, isLeaving, null, null, ConversationDeleted: true);
                await tx.CommitAsync(ct);
                await PublishPushEventBestEffortAsync(
                    CreateMembershipChangedPushEvent(targetUserId, conversationId, await GetUnreadMessageCountAsync(conn, targetUserId, ct)),
                    ct);
                return removal;
            }

            // The system line reads "<actor> left the group" / "<actor> removed X
            // from the group": the sender is the actor and the text the predicate,
            // so previews that prefix the sender name read naturally too.
            await InsertSystemMessageAsync(conn, tx, conversationId, actorUserId,
                isLeaving ? "left the group" : $"removed {targetDisplayName} from the group", ct);

            int? newAdminUserId = null;
            string? newAdminDisplayName = null;
            if (targetUserId == createdByUserId)
            {
                // The seat goes to the earliest joiner whose account is active: a
                // disabled account could neither use it nor give it back.
                const string successorSql = @"
SELECT TOP (1) cp.user_id, u.display_name
FROM omp.conversation_participants cp
INNER JOIN omp.users u ON u.user_id = cp.user_id
WHERE cp.conversation_id = @conversation_id
  AND cp.left_at IS NULL
  AND u.account_status = @active_status
ORDER BY cp.joined_at, cp.user_id;";
                await using (var cmd = new SqlCommand(successorSql, conn, tx))
                {
                    cmd.Parameters.Add("@conversation_id", SqlDbType.BigInt).Value = conversationId;
                    cmd.Parameters.Add("@active_status", SqlDbType.Int).Value = ActiveAccountStatus;
                    await using var rdr = await cmd.ExecuteReaderAsync(ct);
                    if (await rdr.ReadAsync(ct))
                    {
                        newAdminUserId = rdr.GetInt32(0);
                        newAdminDisplayName = rdr.GetString(1);
                    }
                }

                if (newAdminUserId is int successorId)
                {
                    const string transferSql = @"
UPDATE omp.conversations
SET created_by_user_id = @user_id
WHERE conversation_id = @conversation_id;";
                    await using (var cmd = new SqlCommand(transferSql, conn, tx))
                    {
                        cmd.Parameters.Add("@conversation_id", SqlDbType.BigInt).Value = conversationId;
                        cmd.Parameters.Add("@user_id", SqlDbType.Int).Value = successorId;
                        await cmd.ExecuteNonQueryAsync(ct);
                    }

                    await InsertSystemMessageAsync(conn, tx, conversationId, successorId, "is now the group admin", ct);
                }
            }

            removal = new MessageParticipantRemoval(conversationId, targetUserId, targetDisplayName, isLeaving, newAdminUserId, newAdminDisplayName);
            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }

        // Everyone still in the group refreshes; the one who left gets a push too,
        // so an open thread page learns it is no longer theirs and the top bar
        // recounts.
        var pushUserIds = remainingUserIds.Append(targetUserId).Distinct().ToArray();
        var unreadCounts = await GetUnreadMessageCountsAsync(conn, pushUserIds, ct);
        foreach (var participantUserId in pushUserIds)
        {
            await PublishPushEventBestEffortAsync(
                CreateMembershipChangedPushEvent(participantUserId, conversationId, unreadCounts[participantUserId]),
                ct);
        }

        return removal;
    }

    /// <summary>
    /// Gives the group a new name, or takes its name away: an empty name means
    /// the group is shown by its members' names again. Only the group's creator
    /// may. The group is told with a system line, and everyone gets a push;
    /// saving the name it already has changes nothing and tells nobody, since
    /// system lines cannot be taken back.
    /// </summary>
    /// <returns>The name as stored and whether it changed.</returns>
    public async Task<MessageGroupRename> RenameGroupAsync(int actorUserId, long conversationId, string? title, CancellationToken ct)
    {
        if (actorUserId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(actorUserId));
        }

        if (conversationId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(conversationId));
        }

        await RequireEnabledAsync(ct);
        var cleanedTitle = CleanOptional(title, 200);

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        if (!await MessagesTablesExistAsync(conn, ct))
        {
            throw new InvalidOperationException("OMP messages tables are not installed.");
        }

        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            var currentTitle = await LockGroupForCreatorAsync(conn, tx, actorUserId, conversationId, "Only the group's creator can rename the group.", ct);
            if (string.Equals(currentTitle, cleanedTitle, StringComparison.Ordinal))
            {
                await tx.CommitAsync(ct);
                return new MessageGroupRename(cleanedTitle, Changed: false);
            }

            const string renameSql = @"
UPDATE omp.conversations
SET title = @title,
    updated_at = SYSUTCDATETIME()
WHERE conversation_id = @conversation_id;";
            await using (var cmd = new SqlCommand(renameSql, conn, tx))
            {
                cmd.Parameters.Add("@conversation_id", SqlDbType.BigInt).Value = conversationId;
                cmd.Parameters.Add("@title", SqlDbType.NVarChar, 200).Value = ToDbValue(cleanedTitle);
                await cmd.ExecuteNonQueryAsync(ct);
            }

            await InsertSystemMessageAsync(conn, tx, conversationId, actorUserId,
                cleanedTitle is null ? "removed the group's name" : $"renamed the group to \"{cleanedTitle}\"", ct);
            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }

        await PushMembershipChangedToAllAsync(conn, conversationId, ct);
        return new MessageGroupRename(cleanedTitle, Changed: true);
    }

    /// <summary>
    /// Brings more OMP users into the group. Only the group's creator may. A
    /// user who is already in the group is skipped; one who left earlier has
    /// their row reopened rather than a second one, and starts at the current
    /// end of the thread so the old messages do not come back as unread. The
    /// thread itself is not cut at the join: a member, new or returning, can
    /// scroll back through everything said before, as in any group chat. Each
    /// newcomer is announced with a system line, and everyone, newcomers
    /// included, gets a push.
    /// </summary>
    /// <returns>The users who actually joined, in the order given.</returns>
    public async Task<IReadOnlyList<MessageParticipant>> AddParticipantsAsync(
        int actorUserId,
        long conversationId,
        IEnumerable<int> userIds,
        CancellationToken ct)
    {
        if (actorUserId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(actorUserId));
        }

        if (conversationId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(conversationId));
        }

        var wanted = userIds.Where(userId => userId > 0).Distinct().ToArray();
        if (wanted.Length == 0)
        {
            throw new ArgumentException("Select users.", nameof(userIds));
        }

        await RequireEnabledAsync(ct);

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        if (!await MessagesTablesExistAsync(conn, ct))
        {
            throw new InvalidOperationException("OMP messages tables are not installed.");
        }

        var added = new List<MessageParticipant>();
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            await LockGroupForCreatorAsync(conn, tx, actorUserId, conversationId, "Only the group's creator can add participants.", ct);

            const string joinSql = @"
DECLARE @now datetime2(3) = SYSUTCDATETIME();
DECLARE @latest bigint = (SELECT MAX(message_id) FROM omp.messages WHERE conversation_id = @conversation_id);
IF EXISTS (SELECT 1 FROM omp.conversation_participants WHERE conversation_id = @conversation_id AND user_id = @user_id AND left_at IS NULL)
    SELECT CAST(0 AS bit), u.display_name, @now FROM omp.users u WHERE u.user_id = @user_id;
ELSE
BEGIN
    IF EXISTS (SELECT 1 FROM omp.conversation_participants WHERE conversation_id = @conversation_id AND user_id = @user_id)
        UPDATE omp.conversation_participants
        SET left_at = NULL,
            joined_at = @now,
            last_read_message_id = @latest
        WHERE conversation_id = @conversation_id
          AND user_id = @user_id;
    ELSE
        INSERT INTO omp.conversation_participants(conversation_id, user_id, joined_at, last_read_message_id)
        VALUES(@conversation_id, @user_id, @now, @latest);
    SELECT CAST(1 AS bit), u.display_name, @now FROM omp.users u WHERE u.user_id = @user_id;
END";
            foreach (var userId in wanted)
            {
                await RequireActiveUserAsync(conn, tx, userId, ct);

                bool joined;
                string displayName;
                DateTime joinedAt;
                await using (var cmd = new SqlCommand(joinSql, conn, tx))
                {
                    cmd.Parameters.Add("@conversation_id", SqlDbType.BigInt).Value = conversationId;
                    cmd.Parameters.Add("@user_id", SqlDbType.Int).Value = userId;
                    await using var rdr = await cmd.ExecuteReaderAsync(ct);
                    if (!await rdr.ReadAsync(ct))
                    {
                        throw new InvalidOperationException("OMP user does not exist or is not active.");
                    }

                    joined = rdr.GetBoolean(0);
                    displayName = rdr.GetString(1);
                    joinedAt = ReadUtc(rdr, 2);
                }

                if (!joined)
                {
                    continue;
                }

                await InsertSystemMessageAsync(conn, tx, conversationId, actorUserId, $"added {displayName} to the group", ct);
                added.Add(new MessageParticipant(userId, displayName, joinedAt, IsAdmin: false));
            }

            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }

        if (added.Count > 0)
        {
            await PushMembershipChangedToAllAsync(conn, conversationId, ct);
        }

        return added;
    }

    /// <summary>
    /// The creator hands the admin seat to another member and becomes an
    /// ordinary member. Only the group's creator may, and only to someone who
    /// is in the group. The group hears "X is now the group admin", and
    /// everyone gets a push.
    /// </summary>
    /// <returns>The new admin's display name.</returns>
    public async Task<string> TransferGroupAdminAsync(int actorUserId, long conversationId, int newAdminUserId, CancellationToken ct)
    {
        if (actorUserId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(actorUserId));
        }

        if (conversationId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(conversationId));
        }

        if (newAdminUserId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(newAdminUserId));
        }

        if (newAdminUserId == actorUserId)
        {
            throw new InvalidOperationException("You are already the group admin.");
        }

        await RequireEnabledAsync(ct);

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        if (!await MessagesTablesExistAsync(conn, ct))
        {
            throw new InvalidOperationException("OMP messages tables are not installed.");
        }

        string displayName;
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            await LockGroupForCreatorAsync(conn, tx, actorUserId, conversationId, "Only the group's creator can hand over the admin role.", ct);
            // A disabled account could neither use the seat nor give it back, and
            // the group would be stuck without anyone able to change it.
            await RequireActiveUserAsync(conn, tx, newAdminUserId, ct);

            const string memberSql = @"
SELECT u.display_name
FROM omp.conversation_participants cp
INNER JOIN omp.users u ON u.user_id = cp.user_id
WHERE cp.conversation_id = @conversation_id
  AND cp.user_id = @user_id
  AND cp.left_at IS NULL;";
            await using (var cmd = new SqlCommand(memberSql, conn, tx))
            {
                cmd.Parameters.Add("@conversation_id", SqlDbType.BigInt).Value = conversationId;
                cmd.Parameters.Add("@user_id", SqlDbType.Int).Value = newAdminUserId;
                var result = await cmd.ExecuteScalarAsync(ct);
                if (result is null || result is DBNull)
                {
                    throw new InvalidOperationException("The new admin must be a participant of the group.");
                }

                displayName = (string)result;
            }

            const string transferSql = @"
UPDATE omp.conversations
SET created_by_user_id = @user_id,
    updated_at = SYSUTCDATETIME()
WHERE conversation_id = @conversation_id;";
            await using (var cmd = new SqlCommand(transferSql, conn, tx))
            {
                cmd.Parameters.Add("@conversation_id", SqlDbType.BigInt).Value = conversationId;
                cmd.Parameters.Add("@user_id", SqlDbType.Int).Value = newAdminUserId;
                await cmd.ExecuteNonQueryAsync(ct);
            }

            await InsertSystemMessageAsync(conn, tx, conversationId, newAdminUserId, "is now the group admin", ct);
            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }

        await PushMembershipChangedToAllAsync(conn, conversationId, ct);
        return displayName;
    }

    /// <summary>
    /// The checks every creator-only change starts with: the actor is in the
    /// conversation, it exists, it is a group, and the actor created it. The
    /// conversation row is read with UPDLOCK so concurrent changes to the same
    /// group queue up behind each other (see <see cref="RemoveParticipantAsync"/>).
    /// </summary>
    /// <returns>The group's current title, null when it has none.</returns>
    private static async Task<string?> LockGroupForCreatorAsync(
        SqlConnection conn,
        SqlTransaction tx,
        int actorUserId,
        long conversationId,
        string creatorOnlyMessage,
        CancellationToken ct)
    {
        if (!await UserCanAccessConversationAsync(conn, tx, actorUserId, conversationId, ct))
        {
            throw new UnauthorizedAccessException("Only conversation participants can change the group.");
        }

        const string sql = @"
SELECT c.conversation_type, c.created_by_user_id, c.title
FROM omp.conversations c WITH (UPDLOCK, HOLDLOCK)
WHERE c.conversation_id = @conversation_id;";
        await using var cmd = new SqlCommand(sql, conn, tx);
        cmd.Parameters.Add("@conversation_id", SqlDbType.BigInt).Value = conversationId;
        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        if (!await rdr.ReadAsync(ct))
        {
            throw new InvalidOperationException("The conversation was not found.");
        }

        if (!string.Equals(rdr.GetString(0), "group", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Only group conversations can be changed.");
        }

        if (rdr.GetInt32(1) != actorUserId)
        {
            throw new UnauthorizedAccessException(creatorOnlyMessage);
        }

        return rdr.IsDBNull(2) ? null : rdr.GetString(2);
    }

    /// <summary>Everyone in the group refreshes their list and thread, and the top bar recounts.</summary>
    private async Task PushMembershipChangedToAllAsync(SqlConnection conn, long conversationId, CancellationToken ct)
    {
        var participantUserIds = await GetConversationParticipantUserIdsAsync(conn, tx: null, conversationId, excludedUserId: 0, ct);
        var unreadCounts = await GetUnreadMessageCountsAsync(conn, participantUserIds, ct);
        foreach (var participantUserId in participantUserIds)
        {
            await PublishPushEventBestEffortAsync(
                CreateMembershipChangedPushEvent(participantUserId, conversationId, unreadCounts[participantUserId]),
                ct);
        }
    }

    /// <summary>A system line: what happened in the group, told by the participant it is about.</summary>
    private static async Task InsertSystemMessageAsync(
        SqlConnection conn,
        SqlTransaction tx,
        long conversationId,
        int senderUserId,
        string content,
        CancellationToken ct)
    {
        const string messageSql = @"
INSERT INTO omp.messages(conversation_id, sender_user_id, content, message_type)
VALUES(@conversation_id, @sender_user_id, @content, N'system');
UPDATE omp.conversations
SET updated_at = SYSUTCDATETIME(),
    last_message_at = SYSUTCDATETIME()
WHERE conversation_id = @conversation_id;";
        await using var cmd = new SqlCommand(messageSql, conn, tx);
        cmd.Parameters.Add("@conversation_id", SqlDbType.BigInt).Value = conversationId;
        cmd.Parameters.Add("@sender_user_id", SqlDbType.Int).Value = senderUserId;
        cmd.Parameters.Add("@content", SqlDbType.NVarChar, -1).Value = content;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<long> GetOrCreateDirectConversationAsync(
        int userA,
        int userB,
        CancellationToken ct)
    {
        if (userA <= 0 || userB <= 0 || userA == userB)
        {
            throw new ArgumentException("Direct conversations require two distinct OMP users.");
        }

        await RequireEnabledAsync(ct);

        var low = Math.Min(userA, userB);
        var high = Math.Max(userA, userB);

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        if (!await MessagesTablesExistAsync(conn, ct))
        {
            throw new InvalidOperationException("OMP messages tables are not installed.");
        }

        var existing = await GetDirectConversationIdAsync(conn, tx: null, low, high, ct);
        if (existing is long existingId)
        {
            return existingId;
        }

        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            existing = await GetDirectConversationIdAsync(conn, tx, low, high, ct);
            if (existing is long existingIdInTransaction)
            {
                await tx.CommitAsync(ct);
                return existingIdInTransaction;
            }

            await RequireActiveUserAsync(conn, tx, low, ct);
            await RequireActiveUserAsync(conn, tx, high, ct);

            var conversationId = await InsertConversationAsync(conn, tx, "direct", title: null, createdByUserId: userA, ct);
            await InsertParticipantAsync(conn, tx, conversationId, low, ct);
            await InsertParticipantAsync(conn, tx, conversationId, high, ct);

            const string directSql = @"
INSERT INTO omp.direct_conversations(user_low_id, user_high_id, conversation_id)
VALUES(@low, @high, @conversation_id);";
            await using (var cmd = new SqlCommand(directSql, conn, tx))
            {
                cmd.Parameters.Add("@low", SqlDbType.Int).Value = low;
                cmd.Parameters.Add("@high", SqlDbType.Int).Value = high;
                cmd.Parameters.Add("@conversation_id", SqlDbType.BigInt).Value = conversationId;
                await cmd.ExecuteNonQueryAsync(ct);
            }

            await tx.CommitAsync(ct);
            return conversationId;
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627)
        {
            await tx.RollbackAsync(ct);
            if (await GetDirectConversationIdAsync(conn, tx: null, low, high, ct) is long retryId)
            {
                return retryId;
            }

            throw;
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    public async Task<long> CreateGroupConversationAsync(
        int createdByUserId,
        IEnumerable<int> participantUserIds,
        string? title,
        CancellationToken ct)
    {
        if (createdByUserId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(createdByUserId));
        }

        await RequireEnabledAsync(ct);

        var participants = participantUserIds
            .Append(createdByUserId)
            .Where(userId => userId > 0)
            .Distinct()
            .Order()
            .ToArray();

        if (participants.Length < 2)
        {
            throw new ArgumentException("Group conversations require at least two OMP users.", nameof(participantUserIds));
        }

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        if (!await MessagesTablesExistAsync(conn, ct))
        {
            throw new InvalidOperationException("OMP messages tables are not installed.");
        }

        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            foreach (var participantUserId in participants)
            {
                await RequireActiveUserAsync(conn, tx, participantUserId, ct);
            }

            var conversationId = await InsertConversationAsync(
                conn,
                tx,
                "group",
                CleanOptional(title, 200),
                createdByUserId,
                ct);

            foreach (var participantUserId in participants)
            {
                await InsertParticipantAsync(conn, tx, conversationId, participantUserId, ct);
            }

            await tx.CommitAsync(ct);
            return conversationId;
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    public async Task<IReadOnlyList<MessageRow>> GetMessagesAsync(
        int userId,
        long conversationId,
        int limit,
        long? beforeMessageId,
        CancellationToken ct)
    {
        if (userId <= 0 || conversationId <= 0 || limit <= 0 || !await IsEnabledAsync(ct))
        {
            return [];
        }

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        if (!await MessagesTablesExistAsync(conn, ct)
            || !await UserCanAccessConversationAsync(conn, tx: null, userId, conversationId, ct))
        {
            return [];
        }

        const string sql = @"
SELECT TOP (@limit)
       m.message_id,
       m.sender_user_id,
       u.display_name,
       u.profile_image_storage_key,
       m.content,
       m.message_type,
       m.created_at,
       m.edited_at,
       m.deleted_at
FROM omp.messages m
INNER JOIN omp.users u ON u.user_id = m.sender_user_id
WHERE m.conversation_id = @conversation_id
  AND (@before_message_id IS NULL OR m.message_id < @before_message_id)
ORDER BY m.message_id DESC;";

        var rows = new List<MessageRow>();
        await using (var cmd = new SqlCommand(sql, conn))
        {
            cmd.Parameters.Add("@limit", SqlDbType.Int).Value = Math.Clamp(limit, 1, MaxMessageBatchSize);
            cmd.Parameters.Add("@conversation_id", SqlDbType.BigInt).Value = conversationId;
            cmd.Parameters.Add("@before_message_id", SqlDbType.BigInt).Value = beforeMessageId.HasValue
                ? beforeMessageId.Value
                : DBNull.Value;

            await using var rdr = await cmd.ExecuteReaderAsync(ct);
            while (await rdr.ReadAsync(ct))
            {
                rows.Add(new MessageRow(
                    rdr.GetInt64(0),
                    conversationId,
                    rdr.GetInt32(1),
                    rdr.GetString(2),
                    rdr.IsDBNull(3) ? null : rdr.GetString(3),
                    rdr.IsDBNull(4) ? null : rdr.GetString(4),
                    rdr.GetString(5),
                    ReadUtc(rdr, 6),
                    rdr.GetInt32(1) == userId,
                    [],
                    rdr.IsDBNull(7) ? null : ReadUtc(rdr, 7),
                    rdr.IsDBNull(8) ? null : ReadUtc(rdr, 8)));
            }
        }

        rows.Reverse();
        var attachmentsByMessageId = await GetAttachmentsForMessagesAsync(
            conn,
            conversationId,
            rows.Select(row => row.MessageId).ToArray(),
            ct);

        for (var i = 0; i < rows.Count; i++)
        {
            var attachments = attachmentsByMessageId.TryGetValue(rows[i].MessageId, out var messageAttachments)
                ? messageAttachments
                : [];

            rows[i] = rows[i] with
            {
                Attachments = attachments
            };
        }

        return rows;
    }

    public async Task<long> SendMessageAsync(
        int userId,
        long conversationId,
        string? content,
        IReadOnlyList<IFormFile> attachments,
        CancellationToken ct)
    {
        if (userId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(userId));
        }
        if (conversationId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(conversationId));
        }

        await RequireEnabledAsync(ct);

        var cleanedContent = CleanMessageContent(content);
        var normalizedAttachments = attachments
            .Where(file => file.Length > 0)
            .Take(MaxAttachmentCount + 1)
            .ToArray();

        if (string.IsNullOrWhiteSpace(cleanedContent) && normalizedAttachments.Length == 0)
        {
            throw new ArgumentException("A message must contain text or at least one attachment.", nameof(content));
        }

        if (normalizedAttachments.Length > MaxAttachmentCount)
        {
            throw new InvalidOperationException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"A message can include at most {MaxAttachmentCount} attachments."));
        }

        var maxAttachmentBytes = await GetMaxAttachmentBytesAsync(ct);
        foreach (var file in normalizedAttachments)
        {
            ValidateAttachment(file, maxAttachmentBytes);
        }

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        if (!await MessagesTablesExistAsync(conn, ct))
        {
            throw new InvalidOperationException("OMP messages tables are not installed.");
        }

        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        long messageId;
        IReadOnlyList<int> recipientUserIds;
        try
        {
            if (!await UserCanAccessConversationAsync(conn, tx, userId, conversationId, ct))
            {
                throw new UnauthorizedAccessException("Only conversation participants can send messages.");
            }

            recipientUserIds = await GetConversationParticipantUserIdsAsync(conn, tx, conversationId, excludedUserId: 0, ct);

            const string messageSql = @"
INSERT INTO omp.messages(conversation_id, sender_user_id, content, message_type)
OUTPUT INSERTED.message_id
VALUES(@conversation_id, @sender_user_id, @content, N'text');";

            await using (var cmd = new SqlCommand(messageSql, conn, tx))
            {
                cmd.Parameters.Add("@conversation_id", SqlDbType.BigInt).Value = conversationId;
                cmd.Parameters.Add("@sender_user_id", SqlDbType.Int).Value = userId;
                cmd.Parameters.Add("@content", SqlDbType.NVarChar, -1).Value = ToDbValue(cleanedContent);
                messageId = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
            }

            foreach (var file in normalizedAttachments)
            {
                await InsertAttachmentAsync(conn, tx, messageId, userId, file, ct);
            }

            const string updateSql = @"
UPDATE omp.conversations
SET updated_at = SYSUTCDATETIME(),
    last_message_at = SYSUTCDATETIME()
WHERE conversation_id = @conversation_id;";

            await using (var cmd = new SqlCommand(updateSql, conn, tx))
            {
                cmd.Parameters.Add("@conversation_id", SqlDbType.BigInt).Value = conversationId;
                await cmd.ExecuteNonQueryAsync(ct);
            }

            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }

        // One query counts every recipient's unread messages; a query per recipient
        // made the sender's request grow with the size of the group.
        var unreadCounts = await GetUnreadMessageCountsAsync(conn, recipientUserIds, ct);
        foreach (var recipientUserId in recipientUserIds)
        {
            await PublishPushEventBestEffortAsync(
                CreateMessageSentPushEvent(recipientUserId, conversationId, messageId, unreadCounts[recipientUserId]),
                ct);
        }

        return messageId;
    }

    public async Task MarkConversationReadAsync(int userId, long conversationId, CancellationToken ct)
    {
        if (userId <= 0 || conversationId <= 0 || !await IsEnabledAsync(ct))
        {
            return;
        }

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        if (!await MessagesTablesExistAsync(conn, ct))
        {
            return;
        }

        var unreadCount = await GetUnreadMessageCountAsync(conn, userId, conversationId, ct);

        const string sql = @"
UPDATE cp
SET last_read_message_id =
    (
        SELECT MAX(m.message_id)
        FROM omp.messages m
        WHERE m.conversation_id = cp.conversation_id
          AND m.deleted_at IS NULL
    )
FROM omp.conversation_participants cp
WHERE cp.conversation_id = @conversation_id
  AND cp.user_id = @user_id
  AND cp.left_at IS NULL;";

        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@conversation_id", SqlDbType.BigInt).Value = conversationId;
        cmd.Parameters.Add("@user_id", SqlDbType.Int).Value = userId;
        await cmd.ExecuteNonQueryAsync(ct);

        if (unreadCount > 0)
        {
            var totalUnreadCount = await GetUnreadMessageCountAsync(conn, userId, ct);
            await PublishPushEventBestEffortAsync(
                CreateMessageReadPushEvent(userId, conversationId, totalUnreadCount),
                ct);
        }
    }

    public async Task<int> MarkAllConversationsReadAsync(int userId, CancellationToken ct)
    {
        if (userId <= 0 || !await IsEnabledAsync(ct))
        {
            return 0;
        }

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        if (!await MessagesTablesExistAsync(conn, ct))
        {
            return 0;
        }

        // This count is intentionally captured before the update; callers use
        // it as the number of unread messages that were marked read.
        var messagesMarkedRead = await GetUnreadMessageCountAsync(conn, userId, ct);

        const string sql = @"
UPDATE cp
SET last_read_message_id = latest.latest_message_id
FROM omp.conversation_participants cp
OUTER APPLY
(
    SELECT MAX(m.message_id) AS latest_message_id
    FROM omp.messages m
    WHERE m.conversation_id = cp.conversation_id
      AND m.deleted_at IS NULL
) latest
WHERE cp.user_id = @user_id
  AND cp.left_at IS NULL
  AND latest.latest_message_id IS NOT NULL
  AND ISNULL(cp.last_read_message_id, 0) < latest.latest_message_id;";

        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@user_id", SqlDbType.Int).Value = userId;
        await cmd.ExecuteNonQueryAsync(ct);
        if (messagesMarkedRead > 0)
        {
            await PublishPushEventBestEffortAsync(
                CreateAllMessagesReadPushEvent(userId, 0),
                ct);
        }

        return messagesMarkedRead;
    }

    private async Task PublishPushEventBestEffortAsync(PushEvent pushEvent, CancellationToken ct)
    {
        try
        {
            await _pushEventPublisher.PublishAsync(pushEvent, ct);
        }
        catch (SqlException ex)
        {
            LogPushEventPublicationFailure(ex, pushEvent);
        }
        catch (InvalidOperationException ex)
        {
            LogPushEventPublicationFailure(ex, pushEvent);
        }
        catch (ArgumentException ex)
        {
            LogPushEventPublicationFailure(ex, pushEvent);
        }
    }

    private void LogPushEventPublicationFailure(Exception ex, PushEvent pushEvent)
    {
        // Message state changes are committed before this point. Push is best-effort
        // notification fan-out and must not roll back or fail the user action.
        _log.LogWarning(ex, "Failed to publish OMP message push event {Category}.", pushEvent.Category);
    }

    private static async Task<IReadOnlyList<int>> GetConversationParticipantUserIdsAsync(
        SqlConnection conn,
        SqlTransaction? tx,
        long conversationId,
        int excludedUserId,
        CancellationToken ct)
    {
        const string sql = @"
SELECT user_id
FROM omp.conversation_participants
WHERE conversation_id = @conversation_id
  AND left_at IS NULL
  AND user_id <> @excluded_user_id
ORDER BY user_id;";

        await using var cmd = new SqlCommand(sql, conn, tx);
        cmd.Parameters.Add("@conversation_id", SqlDbType.BigInt).Value = conversationId;
        cmd.Parameters.Add("@excluded_user_id", SqlDbType.Int).Value = excludedUserId;

        var userIds = new List<int>();
        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            userIds.Add(rdr.GetInt32(0));
        }

        return userIds;
    }

    private static async Task<int> GetUnreadMessageCountAsync(SqlConnection conn, int userId, CancellationToken ct)
    {
        const string sql = @"
SELECT COUNT_BIG(1)
FROM omp.conversation_participants cp
INNER JOIN omp.messages m ON m.conversation_id = cp.conversation_id
WHERE cp.user_id = @user_id
  AND cp.left_at IS NULL
  AND m.deleted_at IS NULL
  AND m.sender_user_id <> @user_id
  AND m.message_id > ISNULL(cp.last_read_message_id, 0);";

        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@user_id", SqlDbType.Int).Value = userId;
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Total unread count for each of <paramref name="userIds"/> in one round trip,
    /// with the same rule as <see cref="GetUnreadMessageCountAsync(SqlConnection, int, CancellationToken)"/>.
    /// Every requested user is in the result; a user with nothing unread maps to 0.
    /// </summary>
    private static async Task<IReadOnlyDictionary<int, int>> GetUnreadMessageCountsAsync(
        SqlConnection conn,
        IReadOnlyCollection<int> userIds,
        CancellationToken ct)
    {
        var counts = userIds.Distinct().ToDictionary(static userId => userId, static _ => 0);
        if (counts.Count == 0)
        {
            return counts;
        }

        const string sql = @"
SELECT requested.user_id,
       COUNT_BIG(m.message_id) AS unread_count
FROM OPENJSON(@user_ids_json) WITH (user_id int '$') requested
INNER JOIN omp.conversation_participants cp ON cp.user_id = requested.user_id
INNER JOIN omp.messages m ON m.conversation_id = cp.conversation_id
WHERE cp.left_at IS NULL
  AND m.deleted_at IS NULL
  AND m.sender_user_id <> requested.user_id
  AND m.message_id > ISNULL(cp.last_read_message_id, 0)
GROUP BY requested.user_id;";

        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@user_ids_json", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(counts.Keys);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            counts[rdr.GetInt32(0)] = Convert.ToInt32(rdr.GetInt64(1), CultureInfo.InvariantCulture);
        }

        return counts;
    }

    private static async Task<int> GetUnreadMessageCountAsync(
        SqlConnection conn,
        int userId,
        long conversationId,
        CancellationToken ct)
    {
        const string sql = @"
SELECT COUNT_BIG(1)
FROM omp.conversation_participants cp
INNER JOIN omp.messages m ON m.conversation_id = cp.conversation_id
WHERE cp.user_id = @user_id
  AND cp.conversation_id = @conversation_id
  AND cp.left_at IS NULL
  AND m.deleted_at IS NULL
  AND m.sender_user_id <> @user_id
  AND m.message_id > ISNULL(cp.last_read_message_id, 0);";

        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@user_id", SqlDbType.Int).Value = userId;
        cmd.Parameters.Add("@conversation_id", SqlDbType.BigInt).Value = conversationId;
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    private static async Task<long> GetLatestUnreadMessageIdAsync(SqlConnection conn, int userId, CancellationToken ct)
    {
        const string sql = @"
SELECT ISNULL(MAX(m.message_id), 0)
FROM omp.conversation_participants cp
INNER JOIN omp.messages m ON m.conversation_id = cp.conversation_id
WHERE cp.user_id = @user_id
  AND cp.left_at IS NULL
  AND m.deleted_at IS NULL
  AND m.sender_user_id <> @user_id
  AND m.message_id > ISNULL(cp.last_read_message_id, 0);";

        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@user_id", SqlDbType.Int).Value = userId;
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    private static async Task<int> GetNewUnreadMessageCountAsync(
        SqlConnection conn,
        int userId,
        long afterMessageId,
        CancellationToken ct)
    {
        const string sql = @"
SELECT COUNT_BIG(1)
FROM omp.conversation_participants cp
INNER JOIN omp.messages m ON m.conversation_id = cp.conversation_id
WHERE cp.user_id = @user_id
  AND cp.left_at IS NULL
  AND m.deleted_at IS NULL
  AND m.sender_user_id <> @user_id
  AND m.message_id > ISNULL(cp.last_read_message_id, 0)
  AND m.message_id > @after_message_id;";

        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@user_id", SqlDbType.Int).Value = userId;
        cmd.Parameters.Add("@after_message_id", SqlDbType.BigInt).Value = afterMessageId;
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    public async Task<IReadOnlyList<MessageUserOption>> SearchUsersAsync(
        int currentUserId,
        string? query,
        int limit,
        CancellationToken ct)
    {
        if (currentUserId <= 0 || !await IsEnabledAsync(ct))
        {
            return [];
        }

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        const string sql = @"
SELECT TOP (@limit)
       user_id,
       display_name
FROM omp.users
WHERE user_id > 0
  AND account_status = @active_status
  AND user_id <> @current_user_id
  AND
  (
      @query IS NULL
      OR display_name LIKE @like_query
      OR CONVERT(nvarchar(20), user_id) = @query
  )
ORDER BY display_name,
         user_id;";

        var cleanedQuery = CleanOptional(query, 100);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@limit", SqlDbType.Int).Value = Math.Clamp(limit, 1, 100);
        cmd.Parameters.Add("@active_status", SqlDbType.Int).Value = ActiveAccountStatus;
        cmd.Parameters.Add("@current_user_id", SqlDbType.Int).Value = currentUserId;
        cmd.Parameters.Add("@query", SqlDbType.NVarChar, 100).Value = ToDbValue(cleanedQuery);
        cmd.Parameters.Add("@like_query", SqlDbType.NVarChar, 104).Value = string.IsNullOrWhiteSpace(cleanedQuery)
            ? DBNull.Value
            : OmpSqlPattern.ContainsPattern(cleanedQuery);

        var rows = new List<MessageUserOption>();
        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            rows.Add(new MessageUserOption(rdr.GetInt32(0), rdr.GetString(1)));
        }

        return rows;
    }

    internal static PushEvent CreateMessageSentPushEvent(int userId, long conversationId, long messageId, int? unreadMessageCount = null)
        => PushEvent.ForUser(
            userId,
            PushEventCategory.TopBarMessageStateChanged,
            JsonSerializer.Serialize(new
            {
                action = "sent",
                conversationId,
                messageId,
                unreadMessageCount
            }),
            deduplicationKey: string.Create(
                CultureInfo.InvariantCulture,
                $"message:sent:{messageId}:user:{userId}"),
            correlationKey: string.Create(
                CultureInfo.InvariantCulture,
                $"conversation:{conversationId}"));

    internal static PushEvent CreateMessageDeletedPushEvent(int userId, long conversationId, long messageId)
        => PushEvent.ForUser(
            userId,
            PushEventCategory.TopBarMessageStateChanged,
            JsonSerializer.Serialize(new
            {
                action = "deleted",
                conversationId,
                messageId
            }),
            deduplicationKey: string.Create(
                CultureInfo.InvariantCulture,
                $"message:deleted:{messageId}:user:{userId}"));

    internal static PushEvent CreateMessageEditedPushEvent(int userId, long conversationId, long messageId)
        => PushEvent.ForUser(
            userId,
            PushEventCategory.TopBarMessageStateChanged,
            JsonSerializer.Serialize(new
            {
                action = "edited",
                conversationId,
                messageId
            }),
            // One key per occurrence: an edit is a new event each time, and a
            // deterministic key would let the publisher's dedup drop a second edit.
            deduplicationKey: string.Create(
                CultureInfo.InvariantCulture,
                $"message:edited:{messageId}:user:{userId}:{Guid.NewGuid():N}"),
            correlationKey: string.Create(
                CultureInfo.InvariantCulture,
                $"conversation:{conversationId}"));

    internal static PushEvent CreateMembershipChangedPushEvent(int userId, long conversationId, int? unreadMessageCount = null)
        => PushEvent.ForUser(
            userId,
            PushEventCategory.TopBarMessageStateChanged,
            JsonSerializer.Serialize(new
            {
                action = "membership",
                conversationId,
                unreadMessageCount
            }),
            deduplicationKey: string.Create(
                CultureInfo.InvariantCulture,
                $"conversation:membership:{conversationId}:user:{userId}:{Guid.NewGuid():N}"),
            correlationKey: string.Create(
                CultureInfo.InvariantCulture,
                $"conversation:{conversationId}"));

    internal static PushEvent CreateMessageReadPushEvent(int userId, long conversationId, int? unreadMessageCount = null)
        => PushEvent.ForUser(
            userId,
            PushEventCategory.TopBarMessageStateChanged,
            JsonSerializer.Serialize(new
            {
                action = "read",
                conversationId,
                unreadMessageCount
            }),
            correlationKey: string.Create(
                CultureInfo.InvariantCulture,
                $"conversation:{conversationId}"));

    internal static PushEvent CreateAllMessagesReadPushEvent(int userId, int? unreadMessageCount = null)
        => PushEvent.ForUser(
            userId,
            PushEventCategory.TopBarMessageStateChanged,
            JsonSerializer.Serialize(new
            {
                action = "read-all",
                unreadMessageCount
            }));

    public async Task<MessageAttachmentDownload?> GetAttachmentAsync(
        int userId,
        long conversationId,
        long attachmentId,
        CancellationToken ct)
    {
        if (userId <= 0 || conversationId <= 0 || attachmentId <= 0 || !await IsEnabledAsync(ct))
        {
            return null;
        }

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        if (!await MessagesTablesExistAsync(conn, ct)
            || !await UserCanAccessConversationAsync(conn, tx: null, userId, conversationId, ct))
        {
            return null;
        }

        const string sql = @"
SELECT a.file_name,
       a.content_type,
       a.data_value
FROM omp.message_attachments a
INNER JOIN omp.messages m ON m.message_id = a.message_id
WHERE a.attachment_id = @attachment_id
  AND m.conversation_id = @conversation_id
  AND m.deleted_at IS NULL;";

        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@attachment_id", SqlDbType.BigInt).Value = attachmentId;
        cmd.Parameters.Add("@conversation_id", SqlDbType.BigInt).Value = conversationId;

        await using var rdr = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);
        if (!await rdr.ReadAsync(ct))
        {
            return null;
        }

        return new MessageAttachmentDownload(
            rdr.GetString(0),
            rdr.GetString(1),
            await rdr.GetFieldValueAsync<byte[]>(2, ct));
    }

    // The messages schema is an install-time fact, so cache a positive probe result
    // and stop re-running these OBJECT_ID checks on every message call (R5-E8, same
    // pattern as R4-E11). Only "true" is cached: a "false" from an early-boot or
    // not-yet-installed probe keeps retrying instead of disabling messages for the
    // whole process lifetime. The key names the database, because a positive answer says
    // nothing about another database that the same process also connects to.
    private static readonly ConcurrentDictionary<string, bool> DatabasesWithMessages = new(StringComparer.OrdinalIgnoreCase);

    private static async Task<bool> MessagesTablesExistAsync(SqlConnection conn, CancellationToken ct)
    {
        var databaseKey = $"{conn.DataSource}|{conn.Database}";
        if (DatabasesWithMessages.ContainsKey(databaseKey))
        {
            return true;
        }

        const string sql = @"
SELECT CAST(CASE
    WHEN OBJECT_ID(N'omp.conversations', N'U') IS NOT NULL
     AND OBJECT_ID(N'omp.conversation_participants', N'U') IS NOT NULL
     AND OBJECT_ID(N'omp.messages', N'U') IS NOT NULL
     AND OBJECT_ID(N'omp.message_attachments', N'U') IS NOT NULL
     AND OBJECT_ID(N'omp.direct_conversations', N'U') IS NOT NULL
    THEN 1 ELSE 0 END AS bit);";

        await using var cmd = new SqlCommand(sql, conn);
        var exists = Convert.ToBoolean(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        if (exists)
        {
            DatabasesWithMessages.TryAdd(databaseKey, true);
        }

        return exists;
    }

    private static async Task<bool> UserCanAccessConversationAsync(
        SqlConnection conn,
        SqlTransaction? tx,
        int userId,
        long conversationId,
        CancellationToken ct)
    {
        const string sql = @"
SELECT CAST(CASE WHEN EXISTS
(
    SELECT 1
    FROM omp.conversation_participants
    WHERE conversation_id = @conversation_id
      AND user_id = @user_id
      AND left_at IS NULL
) THEN 1 ELSE 0 END AS bit);";

        await using var cmd = new SqlCommand(sql, conn, tx);
        cmd.Parameters.Add("@conversation_id", SqlDbType.BigInt).Value = conversationId;
        cmd.Parameters.Add("@user_id", SqlDbType.Int).Value = userId;
        return Convert.ToBoolean(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    private static async Task<long?> GetDirectConversationIdAsync(
        SqlConnection conn,
        SqlTransaction? tx,
        int low,
        int high,
        CancellationToken ct)
    {
        const string sql = @"
SELECT conversation_id
FROM omp.direct_conversations
WHERE user_low_id = @low
  AND user_high_id = @high;";

        await using var cmd = new SqlCommand(sql, conn, tx);
        cmd.Parameters.Add("@low", SqlDbType.Int).Value = low;
        cmd.Parameters.Add("@high", SqlDbType.Int).Value = high;
        var value = await cmd.ExecuteScalarAsync(ct);
        return value is null || value == DBNull.Value
            ? null
            : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    private static async Task RequireActiveUserAsync(
        SqlConnection conn,
        SqlTransaction tx,
        int userId,
        CancellationToken ct)
    {
        const string sql = @"
SELECT CAST(CASE WHEN EXISTS
(
    SELECT 1
    FROM omp.users
    WHERE user_id = @user_id
      AND account_status = @active_status
) THEN 1 ELSE 0 END AS bit);";

        await using var cmd = new SqlCommand(sql, conn, tx);
        cmd.Parameters.Add("@user_id", SqlDbType.Int).Value = userId;
        cmd.Parameters.Add("@active_status", SqlDbType.Int).Value = ActiveAccountStatus;

        if (!Convert.ToBoolean(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture))
        {
            throw new InvalidOperationException("OMP user does not exist or is not active.");
        }
    }

    private static async Task<long> InsertConversationAsync(
        SqlConnection conn,
        SqlTransaction tx,
        string conversationType,
        string? title,
        int createdByUserId,
        CancellationToken ct)
    {
        const string sql = @"
INSERT INTO omp.conversations(conversation_type, title, created_by_user_id)
OUTPUT INSERTED.conversation_id
VALUES(@conversation_type, @title, @created_by_user_id);";

        await using var cmd = new SqlCommand(sql, conn, tx);
        cmd.Parameters.Add("@conversation_type", SqlDbType.NVarChar, 40).Value = conversationType;
        cmd.Parameters.Add("@title", SqlDbType.NVarChar, 200).Value = ToDbValue(title);
        cmd.Parameters.Add("@created_by_user_id", SqlDbType.Int).Value = createdByUserId;
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    private static async Task InsertParticipantAsync(
        SqlConnection conn,
        SqlTransaction tx,
        long conversationId,
        int userId,
        CancellationToken ct)
    {
        const string sql = @"
INSERT INTO omp.conversation_participants(conversation_id, user_id)
VALUES(@conversation_id, @user_id);";

        await using var cmd = new SqlCommand(sql, conn, tx);
        cmd.Parameters.Add("@conversation_id", SqlDbType.BigInt).Value = conversationId;
        cmd.Parameters.Add("@user_id", SqlDbType.Int).Value = userId;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task InsertAttachmentAsync(
        SqlConnection conn,
        SqlTransaction tx,
        long messageId,
        int userId,
        IFormFile file,
        CancellationToken ct)
    {
        var storageKey = Guid.NewGuid().ToString("N");
        var fileName = CleanFileName(file.FileName);
        var contentType = CleanOptional(file.ContentType, 128) ?? "application/octet-stream";
        var initialCapacity = file.Length is > 0 and <= int.MaxValue
            ? (int)file.Length
            : 0;
        await using var ms = initialCapacity > 0
            ? new MemoryStream(initialCapacity)
            : new MemoryStream();
        await file.CopyToAsync(ms, ct);

        const string sql = @"
INSERT INTO omp.message_attachments
(
    message_id,
    file_name,
    content_type,
    file_size,
    storage_key,
    data_value,
    uploaded_by_user_id
)
VALUES
(
    @message_id,
    @file_name,
    @content_type,
    @file_size,
    @storage_key,
    @data_value,
    @uploaded_by_user_id
);";

        await using var cmd = new SqlCommand(sql, conn, tx);
        cmd.Parameters.Add("@message_id", SqlDbType.BigInt).Value = messageId;
        cmd.Parameters.Add("@file_name", SqlDbType.NVarChar, MaxFileNameLength).Value = fileName;
        cmd.Parameters.Add("@content_type", SqlDbType.NVarChar, 128).Value = contentType;
        cmd.Parameters.Add("@file_size", SqlDbType.BigInt).Value = file.Length;
        cmd.Parameters.Add("@storage_key", SqlDbType.NVarChar, 120).Value = storageKey;
        cmd.Parameters.Add("@data_value", SqlDbType.VarBinary, -1).Value = ms.ToArray();
        cmd.Parameters.Add("@uploaded_by_user_id", SqlDbType.Int).Value = userId;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<IReadOnlyDictionary<long, IReadOnlyList<MessageAttachmentRow>>> GetAttachmentsForMessagesAsync(
        SqlConnection conn,
        long conversationId,
        IReadOnlyList<long> messageIds,
        CancellationToken ct)
    {
        if (messageIds.Count == 0)
        {
            return new Dictionary<long, IReadOnlyList<MessageAttachmentRow>>();
        }
        if (messageIds.Count > MaxMessageBatchSize)
        {
            throw new ArgumentOutOfRangeException(
                nameof(messageIds),
                messageIds.Count,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Message attachment batches are limited to {MaxMessageBatchSize} messages."));
        }

        // The dynamic SQL below only contains generated parameter names for a bounded batch size.
        // All message ids remain SqlParameter values.
        var values = BuildMessageIdValuesClause(messageIds.Count);

        var sql = $@"
WITH RequestedMessages(message_id) AS
(
    SELECT v.message_id
    FROM (VALUES {values}) AS v(message_id)
)
SELECT a.message_id,
       a.attachment_id,
       a.file_name,
       a.content_type,
       a.file_size
FROM omp.message_attachments a
INNER JOIN RequestedMessages requested
    ON requested.message_id = a.message_id
ORDER BY a.message_id, a.attachment_id;";

        await using var cmd = new SqlCommand(sql, conn);
        for (var i = 0; i < messageIds.Count; i++)
        {
            cmd.Parameters.Add(GetMessageIdParameterName(i), SqlDbType.BigInt).Value = messageIds[i];
        }

        var rows = new Dictionary<long, List<MessageAttachmentRow>>();
        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            var messageId = rdr.GetInt64(0);
            var attachmentId = rdr.GetInt64(1);
            var contentType = rdr.GetString(3);
            if (!rows.TryGetValue(messageId, out var attachments))
            {
                attachments = [];
                rows[messageId] = attachments;
            }

            attachments.Add(new MessageAttachmentRow(
                attachmentId,
                rdr.GetString(2),
                contentType,
                rdr.GetInt64(4),
                BuildAttachmentDownloadUrl(conversationId, attachmentId),
                IsImageContentType(contentType)));
        }

        return rows.ToDictionary(
            pair => pair.Key,
            pair => (IReadOnlyList<MessageAttachmentRow>)pair.Value);
    }

    private static string BuildMessageIdValuesClause(int count)
    {
        var builder = new StringBuilder(count * 12);
        for (var i = 0; i < count; i++)
        {
            if (i > 0)
            {
                builder.Append(',');
            }

            builder.Append('(');
            builder.Append(GetMessageIdParameterName(i));
            builder.Append(')');
        }

        return builder.ToString();
    }

    private static string GetMessageIdParameterName(int index)
        => string.Create(CultureInfo.InvariantCulture, $"@message{index}");

    private static string BuildAttachmentDownloadUrl(long conversationId, long attachmentId)
        => string.Concat(
            "/messages/",
            conversationId.ToString(CultureInfo.InvariantCulture),
            "?handler=",
            AttachmentHandlerName,
            "&attachmentId=",
            attachmentId.ToString(CultureInfo.InvariantCulture));

    private async Task<long> GetMaxAttachmentBytesAsync(CancellationToken ct)
    {
        var value = await _configuration.GetGlobalStringAsync(
            ConfigurationCategory,
            AttachmentMaxBytesSetting,
            ct);

        if (!long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var configuredBytes))
        {
            return DefaultMaxAttachmentBytes;
        }

        return Math.Clamp(configuredBytes, MinConfiguredAttachmentBytes, MaxConfiguredAttachmentBytes);
    }

    private async Task RequireEnabledAsync(CancellationToken ct)
    {
        if (!await IsEnabledAsync(ct))
        {
            throw new InvalidOperationException("OMP messages are disabled.");
        }
    }

    private static void ValidateAttachment(IFormFile file, long maxAttachmentBytes)
    {
        if (file.Length <= 0)
        {
            return;
        }

        if (file.Length > maxAttachmentBytes)
        {
            throw new InvalidOperationException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Attachment file is too large. The current limit is {FormatByteSize(maxAttachmentBytes)}."));
        }

        var contentType = CleanOptional(file.ContentType, 128) ?? "application/octet-stream";
        if (!IsImageContentType(contentType) && !AllowedAttachmentTypes.Contains(contentType))
        {
            throw new InvalidOperationException("Attachment content type is not allowed.");
        }
    }

    private static string FormatByteSize(long bytes)
    {
        var megabytes = bytes / 1024d / 1024d;
        var kilobytes = bytes / 1024d;
        return megabytes >= 1
            ? $"{megabytes.ToString("0.#", CultureInfo.InvariantCulture)} MB"
            : $"{Math.Max(1d, kilobytes).ToString("0.#", CultureInfo.InvariantCulture)} KB";
    }

    private static string BuildConversationTitle(
        string conversationType,
        string? title,
        string? otherDisplayName,
        string? participantNames)
    {
        if (!string.IsNullOrWhiteSpace(title))
        {
            return title.Trim();
        }

        if (string.Equals(conversationType, "direct", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(otherDisplayName))
        {
            return otherDisplayName.Trim();
        }

        return string.IsNullOrWhiteSpace(participantNames)
            ? "Conversation"
            : participantNames.Trim();
    }

    private static string? BuildLastMessagePreview(string? senderDisplayName, string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        var cleaned = content.Trim();
        cleaned = TruncateTextElements(cleaned, MaxPreviewLength);

        return string.IsNullOrWhiteSpace(senderDisplayName)
            ? cleaned
            : $"{senderDisplayName}: {cleaned}";
    }

    private static string TruncateTextElements(string value, int maxTextElements)
    {
        if (maxTextElements <= 0 || string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var textElementIndexes = StringInfo.ParseCombiningCharacters(value);
        if (textElementIndexes.Length <= maxTextElements)
        {
            return value;
        }

        var suffixTextElements = StringInfo.ParseCombiningCharacters(PreviewTruncationSuffix).Length;
        var contentTextElements = Math.Max(1, maxTextElements - suffixTextElements);
        var endIndex = textElementIndexes[contentTextElements];
        return value[..endIndex] + PreviewTruncationSuffix;
    }

    private static string CleanFileName(string? value)
    {
        var fileName = Path.GetFileName(value);
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return "attachment";
        }

        fileName = fileName.Trim();
        if (fileName.Length <= MaxFileNameLength)
        {
            return fileName;
        }

        var extension = Path.GetExtension(fileName);
        if (string.IsNullOrEmpty(extension) || extension.Length >= MaxFileNameLength)
        {
            return fileName[..MaxFileNameLength];
        }

        var nameWithoutExtension = Path.GetFileNameWithoutExtension(fileName);
        var maxNameLength = MaxFileNameLength - extension.Length;
        return nameWithoutExtension.Length <= maxNameLength
            ? nameWithoutExtension + extension
            : nameWithoutExtension[..maxNameLength] + extension;
    }

    /// <summary>
    /// Trims message text and refuses text over the limit instead of cutting it: a
    /// sender who is not told would believe the whole message went out.
    /// </summary>
    private static string? CleanMessageContent(string? content)
    {
        var cleaned = content?.Trim();
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return null;
        }

        if (cleaned.Length > MaxContentLength)
        {
            throw new ArgumentException("A message can contain at most 4000 characters.", nameof(content));
        }

        return cleaned;
    }

    private static string? CleanOptional(string? value, int maxLength)
    {
        var cleaned = value?.Trim();
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return null;
        }

        return cleaned.Length <= maxLength ? cleaned : cleaned[..maxLength];
    }

    private static bool IsImageContentType(string? contentType)
        => !string.IsNullOrWhiteSpace(contentType)
           && contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);

    // The columns hold UTC but datetime2 carries no kind, and ToUniversalTime() treats
    // an unspecified value as server-local time.
    private static DateTime ReadUtc(SqlDataReader rdr, int ordinal)
        => DateTime.SpecifyKind(rdr.GetDateTime(ordinal), DateTimeKind.Utc);

    private static object ToDbValue(string? value)
        => string.IsNullOrWhiteSpace(value) ? DBNull.Value : value;
}

public sealed record MessageConversationSummary(
    long ConversationId,
    string ConversationType,
    string? Title,
    int? OtherUserId,
    string? OtherDisplayName,
    string? OtherProfileImageStorageKey,
    string DisplayTitle,
    string? LastMessagePreview,
    DateTime? LastMessageAt,
    int UnreadCount);

public sealed record MessageConversationDetail(
    long ConversationId,
    string ConversationType,
    string? Title,
    int? OtherUserId,
    string? OtherDisplayName,
    string? OtherProfileImageStorageKey,
    string DisplayTitle,
    string? ParticipantNames,
    int CreatedByUserId = 0)
{
    /// <summary>Active participants, earliest joined first. The creator is the group's admin.</summary>
    public IReadOnlyList<MessageParticipant> Participants { get; init; } = [];

    public bool IsGroup => string.Equals(ConversationType, "group", StringComparison.OrdinalIgnoreCase);
}

/// <param name="IsAdmin">True for the conversation's creator, who may remove other participants.</param>
public sealed record MessageParticipant(int UserId, string DisplayName, DateTime JoinedAt, bool IsAdmin);

/// <summary>What <see cref="MessageService.RenameGroupAsync"/> did.</summary>
/// <param name="Title">The name as stored, null when the group has none.</param>
/// <param name="Changed">False when the group already had that name and nothing was written or announced.</param>
public sealed record MessageGroupRename(string? Title, bool Changed);

/// <summary>What <see cref="MessageService.RemoveParticipantAsync"/> did.</summary>
/// <param name="ConversationDeleted">True when the removed participant was the last one and the conversation was deleted with them.</param>
public sealed record MessageParticipantRemoval(
    long ConversationId,
    int RemovedUserId,
    string RemovedDisplayName,
    bool WasLeaving,
    int? NewAdminUserId,
    string? NewAdminDisplayName,
    bool ConversationDeleted = false);

public sealed record MessageRow(
    long MessageId,
    long ConversationId,
    int SenderUserId,
    string SenderDisplayName,
    string? SenderProfileImageStorageKey,
    string? Content,
    string MessageType,
    DateTime CreatedAt,
    bool IsOwnMessage,
    IReadOnlyList<MessageAttachmentRow> Attachments,
    DateTime? EditedAt = null,
    DateTime? DeletedAt = null)
{
    public bool IsSystem => string.Equals(MessageType, "system", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The sender took the message back: its text and attachments are gone
    /// and the thread shows a placeholder in its place, so the others can see
    /// that something was said and withdrawn rather than a hole.
    /// </summary>
    public bool IsDeleted => DeletedAt is not null;

    /// <summary>A text message of the caller's own, with text to change: the only thing that can be edited.</summary>
    public bool CanEdit => IsOwnMessage && !IsSystem && !IsDeleted && !string.IsNullOrWhiteSpace(Content);

    /// <summary>The sender's own message, not a system line and not already deleted.</summary>
    public bool CanDelete => IsOwnMessage && !IsSystem && !IsDeleted;
}

public sealed record MessageAttachmentRow(
    long AttachmentId,
    string FileName,
    string ContentType,
    long FileSize,
    string DownloadUrl,
    bool IsImage);

public sealed record MessageAttachmentDownload(
    string FileName,
    string ContentType,
    byte[] Data);

public sealed record MessageUserOption(
    int UserId,
    string DisplayName);

public sealed record MessageToastSummary(
    int UnreadCount,
    long LatestMessageId,
    int NewMessageCount,
    IReadOnlyList<MessageToastItem> NewMessages);

public sealed record MessageToastItem(
    long MessageId,
    long ConversationId,
    string Title,
    string Content);
