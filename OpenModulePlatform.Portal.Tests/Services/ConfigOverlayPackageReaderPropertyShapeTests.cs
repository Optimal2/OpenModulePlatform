using System.Text.Json;
using OpenModulePlatform.Artifacts;

namespace OpenModulePlatform.Portal.Tests.Services;

public sealed class ConfigOverlayPackageReaderPropertyShapeTests
{
    [Fact]
    public void ReadInlineConfigOverlay_WithPascalCaseProperties_ReadsFilesAndStoresCanonicalNames()
    {
        var overlay = ConfigOverlayPackageReader.ReadInlineConfigOverlay("""
        {
          "OverlayKey": "test-overlay",
          "OverlayVersion": "1.0.0",
          "HostKey": "test-host",
          "ConfigurationFiles": [
            { "RelativePath": "appsettings.json", "Content": "{ \"a\": 1 }" }
          ],
          "SqlScripts": [ { "InlineSql": "SELECT 1;" } ]
        }
        """);

        var file = Assert.Single(overlay.ConfigurationFiles);
        Assert.Equal("appsettings.json", file.RelativePath);
        Assert.Equal("{ \"a\": 1 }", file.FileContent);
        Assert.Equal(1, overlay.SqlScriptCount);

        using var stored = JsonDocument.Parse(overlay.OverlayJson);
        var storedFile = Assert.Single(stored.RootElement.GetProperty("configurationFiles").EnumerateArray().ToList());
        Assert.Equal(
            new[] { "relativePath", "fileContent" },
            storedFile.EnumerateObject().Select(static property => property.Name));
        Assert.False(stored.RootElement.TryGetProperty("ConfigurationFiles", out _));
        Assert.True(stored.RootElement.TryGetProperty("sqlScripts", out _));
    }

    [Theory]
    [InlineData("configurationFiles", """{ "relativePath": "a.json", "fileContent": "{}" }""")]
    [InlineData("ConfigurationFiles", """{ "relativePath": "a.json", "fileContent": "{}" }""")]
    [InlineData("configurationFiles", "\"a.json\"")]
    [InlineData("sqlScripts", """{ "inlineSql": "SELECT 1;" }""")]
    public void ReadInlineConfigOverlay_WhenListPropertyIsNotAnArray_Throws(string propertyName, string value)
    {
        var ex = Assert.Throws<InvalidOperationException>(
            () => ConfigOverlayPackageReader.ReadInlineConfigOverlay(BuildOverlay($"\"{propertyName}\": {value}")));

        Assert.Contains(propertyName, ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("array", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadInlineConfigOverlay_WhenListPropertyOccursInTwoCasings_Throws()
        => Assert.Throws<InvalidOperationException>(
            () => ConfigOverlayPackageReader.ReadInlineConfigOverlay(
                BuildOverlay("\"configurationFiles\": [], \"ConfigurationFiles\": []")));

    [Fact]
    public void ReadInlineConfigOverlay_WhenListPropertyIsNull_ReadsNoFiles()
        => Assert.Empty(ConfigOverlayPackageReader.ReadInlineConfigOverlay(
            BuildOverlay("\"configurationFiles\": null")).ConfigurationFiles);

    [Fact]
    public void ReadInlineConfigOverlay_WithCanonicalDocument_KeepsPropertyOrder()
    {
        var overlay = ConfigOverlayPackageReader.ReadInlineConfigOverlay(BuildOverlay(
            "\"configurationFiles\": [ { \"fileContent\": \"{}\", \"mergeMode\": \"merge\", \"relativePath\": \"a.json\" } ]"));

        using var stored = JsonDocument.Parse(overlay.OverlayJson);
        var storedFile = stored.RootElement.GetProperty("configurationFiles")[0];
        Assert.Equal(
            new[] { "fileContent", "mergeMode", "relativePath" },
            storedFile.EnumerateObject().Select(static property => property.Name));
    }

    private static string BuildOverlay(string properties)
        => "{ \"overlayKey\": \"test-overlay\", \"overlayVersion\": \"1.0.0\", \"hostKey\": \"test-host\", "
            + properties
            + " }";
}
