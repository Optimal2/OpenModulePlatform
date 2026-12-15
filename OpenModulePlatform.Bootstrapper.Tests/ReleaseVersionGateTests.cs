namespace OpenModulePlatform.Bootstrapper.Tests;

/// <summary>
/// Offline tests for the release identity decision. No signing service or
/// database is needed: registration lookups and archive measurements are inputs.
/// </summary>
public sealed class ReleaseVersionGateTests
{
    private const string Version = "1.2.3";
    private const string RegisteredHash = "bfe3d888b86668a9f366f75ab925bd75022c0e954db0e79175cdcd93154d0814";
    private const string OtherHash = "0ea481797484110551cbbac602846b5c8a79e5fe8806ee4cfa875b4f90c9382f";

    [Fact]
    public void NoRegisteredVersionAllowsAComponentToBeRebuiltAndSigned()
    {
        var verdict = ReleaseVersionGate.Evaluate(
            releaseSigning: true,
            [Rebuild("omp-portal-web", registeredVersion: null, registeredHash: null)],
            databaseChecked: true,
            databaseFailure: null);

        Assert.True(verdict.MayProceed);
    }

    [Theory]
    [InlineData(RegisteredHash)]
    [InlineData(null)]
    public void ARegisteredVersionBlocksBeforeSigningAndNamesTheCanonicalBump(string? registeredHash)
    {
        var verdict = ReleaseVersionGate.Evaluate(
            releaseSigning: true,
            [Rebuild("omp-portal-web", Version, registeredHash)],
            databaseChecked: true,
            databaseFailure: null);

        Assert.False(verdict.MayProceed);
        Assert.Contains("before signing", verdict.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("omp-portal-web", verdict.Message, StringComparison.Ordinal);
        Assert.Contains(Version, verdict.Message, StringComparison.Ordinal);
        Assert.Contains(
            registeredHash is null ? "legacy/no hash" : registeredHash,
            verdict.Message,
            StringComparison.Ordinal);
        Assert.Contains(
            @".\scripts\omp\bump-version.ps1 -ComponentKey omp-portal-web",
            verdict.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void EveryBlockedComponentIsListedWithOneAllComponentsBump()
    {
        var verdict = ReleaseVersionGate.Evaluate(
            releaseSigning: true,
            [
                Rebuild("omp-portal-web", Version, RegisteredHash),
                Rebuild("omp-auth-web", Version, null),
            ],
            databaseChecked: true,
            databaseFailure: null);

        Assert.False(verdict.MayProceed);
        Assert.Contains("omp-portal-web", verdict.Message, StringComparison.Ordinal);
        Assert.Contains("omp-auth-web", verdict.Message, StringComparison.Ordinal);
        Assert.Contains(@".\scripts\omp\bump-version.ps1 -AllComponents", verdict.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AReusedFullySignedArchiveWithTheRegisteredPayloadHashPasses()
    {
        var verdict = ReleaseVersionGate.Evaluate(
            releaseSigning: true,
            [Reused("omp-portal-web", Version, RegisteredHash, RegisteredHash.ToUpperInvariant())],
            databaseChecked: true,
            databaseFailure: null);

        Assert.True(verdict.MayProceed);
    }

    [Fact]
    public void AReusedSignedArchiveWithDifferentRegisteredContentIsBlocked()
    {
        var verdict = ReleaseVersionGate.Evaluate(
            releaseSigning: true,
            [Reused("omp-portal-web", Version, RegisteredHash, OtherHash)],
            databaseChecked: true,
            databaseFailure: null);

        Assert.False(verdict.MayProceed);
        Assert.Contains(RegisteredHash, verdict.Message, StringComparison.Ordinal);
        Assert.Contains(OtherHash, verdict.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnreadableDatabaseFailsClosedBeforeAnySignature()
    {
        var verdict = ReleaseVersionGate.Evaluate(
            releaseSigning: true,
            [Rebuild("omp-portal-web", registeredVersion: null, registeredHash: null)],
            databaseChecked: false,
            databaseFailure: "connection unavailable");

        Assert.False(verdict.MayProceed);
        Assert.Contains("could not be read", verdict.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("cannot prove", verdict.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("connection unavailable", verdict.Message, StringComparison.Ordinal);
        Assert.Contains("No component was signed", verdict.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ReleaseSigningOffDoesNotInvokeTheIdentityCheck()
    {
        var verdict = ReleaseVersionGate.Evaluate(
            releaseSigning: false,
            [Rebuild("omp-portal-web", Version, RegisteredHash)],
            databaseChecked: false,
            databaseFailure: "must not matter when signing is off");

        Assert.True(verdict.MayProceed);
        Assert.Contains("not invoked", verdict.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static ReleaseVersionComponent Rebuild(
        string componentKey,
        string? registeredVersion,
        string? registeredHash)
        => new(
            componentKey,
            Version,
            WillBeSigned: true,
            registeredVersion,
            registeredHash,
            Identity: $"omp_portal {Version} (web-app, omp-portal)");

    private static ReleaseVersionComponent Reused(
        string componentKey,
        string? registeredVersion,
        string? registeredHash,
        string? packageHash)
        => new(
            componentKey,
            Version,
            WillBeSigned: false,
            registeredVersion,
            registeredHash,
            packageHash,
            Identity: $"omp_portal {Version} (web-app, omp-portal)");
}
