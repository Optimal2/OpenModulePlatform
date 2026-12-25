using System.Globalization;
using OpenModulePlatform.TestSupport;
using OpenModulePlatform.Web.Shared.Extensions;

namespace OpenModulePlatform.Portal.Tests.Web;

/// <summary>
/// The tray JSON carries SQL UTC values that SqlClient returns with Unspecified kind. The
/// value is also the paging cursor, so an offset shift makes the next page skip rows.
/// </summary>
public sealed class TopBarStoredUtcTests
{
    [Theory]
    [InlineData("2026-01-15T10:00:00.1230000")]
    [InlineData("2026-07-15T10:00:00.1230000")]
    public void FormatStoredUtc_KeepsSqlClockTimeInEveryServerTimeZone(string stored)
    {
        var value = DateTime.ParseExact(stored, "O", CultureInfo.InvariantCulture, DateTimeStyles.None);
        Assert.Equal(DateTimeKind.Unspecified, value.Kind);

        Assert.Equal(stored + "Z", OmpWebHostingExtensions.FormatStoredUtc(value));
    }

    // On a server that runs in UTC the wrong conversion gives the right value, so the
    // endpoints are also checked for it in source.
    [Fact]
    public void TrayEndpoints_DoNotConvertStoredTimesFromServerLocalTime()
    {
        var source = OmpRepositoryFiles.ReadRepositoryTextFile(
            "OpenModulePlatform.Web.Shared", "Extensions", "OmpWebHostingExtensions.cs");

        Assert.DoesNotContain("CreatedAt.ToUniversalTime()", source, StringComparison.Ordinal);
        Assert.DoesNotContain("LastMessageAt.Value.ToUniversalTime()", source, StringComparison.Ordinal);
    }
}
