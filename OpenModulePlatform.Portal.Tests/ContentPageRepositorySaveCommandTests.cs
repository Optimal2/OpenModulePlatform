using System.Data;
using Microsoft.Data.SqlClient;
using OpenModulePlatform.Web.ContentWebAppModule.Models;
using OpenModulePlatform.Web.ContentWebAppModule.Services;

namespace OpenModulePlatform.Portal.Tests;

/// <summary>
/// Pins the update that saves an existing content page: it must not overwrite a
/// newer save, and it must not write back the enabled state the form was opened with.
/// </summary>
public sealed class ContentPageRepositorySaveCommandTests
{
    [Fact]
    public void Update_ComparesTheLoadedTimestampAtFullPrecision()
    {
        // Not representable in datetime, which AddWithValue would have sent.
        var loaded = new DateTime(2026, 1, 2, 3, 4, 5, 678, DateTimeKind.Unspecified);

        using var connection = new SqlConnection();
        using var command = CreateCommand(connection, loaded);

        Assert.Contains("updated_at = @ExpectedUpdatedAtUtc", command.CommandText, StringComparison.Ordinal);
        var parameter = command.Parameters["@ExpectedUpdatedAtUtc"];
        Assert.Equal(SqlDbType.DateTime2, parameter.SqlDbType);
        Assert.Equal(loaded, parameter.Value);
    }

    [Fact]
    public void Update_WithoutTimestampSendsNull()
    {
        using var connection = new SqlConnection();
        using var command = CreateCommand(connection, expectedUpdatedAtUtc: null);

        Assert.Contains("@ExpectedUpdatedAtUtc IS NULL", command.CommandText, StringComparison.Ordinal);
        Assert.Equal(DBNull.Value, command.Parameters["@ExpectedUpdatedAtUtc"].Value);
    }

    [Fact]
    public void Update_LeavesTheEnabledStateAlone()
    {
        using var connection = new SqlConnection();
        using var command = CreateCommand(connection, expectedUpdatedAtUtc: null);

        Assert.DoesNotContain("is_enabled", command.CommandText, StringComparison.OrdinalIgnoreCase);
    }

    private static SqlCommand CreateCommand(SqlConnection connection, DateTime? expectedUpdatedAtUtc)
        => ContentPageRepository.CreateUpdateCommand(
            connection,
            tx: null,
            appInstanceId: Guid.NewGuid(),
            contentId: Guid.NewGuid(),
            slug: "help",
            input: new ContentPageSaveRequest { Slug = "help", Title = "Help", Body = "Text", IsEnabled = true },
            contentType: ContentTypes.Markdown,
            storageContentType: ContentTypes.Markdown,
            actor: "tester",
            expectedUpdatedAtUtc);
}
