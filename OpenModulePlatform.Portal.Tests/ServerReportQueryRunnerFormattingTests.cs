using System.Globalization;
using OpenModulePlatform.Web.ContentWebAppModule.Services;

namespace OpenModulePlatform.Portal.Tests;

public sealed class ServerReportQueryRunnerFormattingTests
{
    [Fact]
    public void FormatValue_WithInvariantCulture_IsParseableByScriptsForSwedishViewer()
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("sv-SE");
        try
        {
            Assert.Equal("12.5", ServerReportQueryRunner.FormatValue(12.5m, CultureInfo.InvariantCulture));
            Assert.Equal("-0.25", ServerReportQueryRunner.FormatValue(-0.25d, CultureInfo.InvariantCulture));
            Assert.Equal("-3", ServerReportQueryRunner.FormatValue(-3, CultureInfo.InvariantCulture));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void FormatValue_WithViewerCulture_KeepsLocalizedTableText()
        => Assert.Equal("12,5", ServerReportQueryRunner.FormatValue(12.5m, CultureInfo.GetCultureInfo("sv-SE")));
}
