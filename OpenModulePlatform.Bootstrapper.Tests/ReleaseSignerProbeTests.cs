namespace OpenModulePlatform.Bootstrapper.Tests;

/// <summary>
/// Offline tests for the probe-subject parser: the release pins its expected
/// signer from exactly one EXPECTED_SIGNER_SUBJECT marker line. On a cold
/// tool cache the probe prints download progress first, so the whole stdout
/// must never become the pin; a missing or duplicated marker fails closed.
/// </summary>
public sealed class ReleaseSignerProbeTests
{
    private const string Marker = "EXPECTED_SIGNER_SUBJECT=CN=Test Signer, O=Example";

    [Fact]
    public void MarkerLineAlone_ReturnsSubject()
    {
        var subject = ReleaseComponentSigning.ParseProbeSignerSubjectOutput(Marker + "\n");

        Assert.Equal("CN=Test Signer, O=Example", subject);
    }

    [Fact]
    public void LeadingDownloadLines_AreIgnored()
    {
        var output = string.Join(
            "\n",
            "Downloading Microsoft.Trusted.Signing.Client 1.0.60 from nuget.org...",
            "Downloading Microsoft.Windows.SDK.BuildTools 10.0.26100.4948 from nuget.org...",
            Marker);

        var subject = ReleaseComponentSigning.ParseProbeSignerSubjectOutput(output);

        Assert.Equal("CN=Test Signer, O=Example", subject);
    }

    [Fact]
    public void MissingMarker_Throws()
    {
        var output = "Downloading Microsoft.Trusted.Signing.Client 1.0.60 from nuget.org...\n"
            + "CN=Someone Else";

        var exception = Assert.Throws<InvalidOperationException>(
            () => ReleaseComponentSigning.ParseProbeSignerSubjectOutput(output));

        Assert.Contains("exactly one", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DuplicatedMarker_Throws()
    {
        var output = Marker + "\n" + Marker + "\n";

        var exception = Assert.Throws<InvalidOperationException>(
            () => ReleaseComponentSigning.ParseProbeSignerSubjectOutput(output));

        Assert.Contains("exactly one", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EmptyMarkerValue_Throws()
    {
        var exception = Assert.Throws<InvalidOperationException>(
            () => ReleaseComponentSigning.ParseProbeSignerSubjectOutput("EXPECTED_SIGNER_SUBJECT=   \n"));

        Assert.Contains("exactly one", exception.Message, StringComparison.Ordinal);
    }
}
