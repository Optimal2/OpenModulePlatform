using System.Collections;
using System.ComponentModel;
using System.DirectoryServices.AccountManagement;
using System.Runtime.Versioning;
using System.Security.Claims;
using Microsoft.Extensions.Logging.Abstractions;
using OpenModulePlatform.Auth.Services;

namespace OpenModulePlatform.Portal.Tests.Security;

[SupportedOSPlatform("windows")]
public sealed class WindowsPasswordAuthenticatorTests
{
    [Theory]
    [InlineData(@"192.0.2.10\operator")]
    [InlineData(@"host.untrusted.example\operator")]
    [InlineData(@"EXAMPLE.untrusted.example\operator")]
    public void Authenticate_WhenDomainIsNotTrusted_FailsAsCredentialErrorWithoutContactingIt(string accountName)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var authenticator = CreateAuthenticator(() => ["EXAMPLE", "corp.example.test"]);

        var result = authenticator.Authenticate(accountName, "test-password");

        Assert.False(result.Succeeded);
        // Contacting the named host would have ended as an infrastructure error.
        Assert.False(result.IsInfrastructureError);
        Assert.True(result.IsDomainNotAllowed);
    }

    [Fact]
    public void Authenticate_WhenDomainIsNotAllowed_ReturnsADistinctErrorBeforePasswordValidation()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var authenticator = CreateAuthenticator(() => ["EXAMPLE", "corp.example.test"]);

        var result = authenticator.Authenticate(@"UNTRUSTED\operator", "test-password");

        Assert.False(result.Succeeded);
        Assert.False(result.IsInfrastructureError);
        Assert.True(result.IsDomainNotAllowed);
        Assert.Equal("The Windows account domain is not allowed on this server.", result.ErrorMessage);
    }

    [Fact]
    public void Authenticate_WhenDomainIsRejectedRepeatedly_ReadsTrustedDomainsOnce()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var readCount = 0;
        var authenticator = CreateAuthenticator(() =>
        {
            readCount++;
            return ["EXAMPLE", "corp.example.test"];
        });

        var first = authenticator.Authenticate(@"UNTRUSTED\operator", "test-password");
        var second = authenticator.Authenticate(@"OTHER\operator", "test-password");

        Assert.True(first.IsDomainNotAllowed);
        Assert.True(second.IsDomainNotAllowed);
        Assert.Equal(1, readCount);
    }

    [Fact]
    public void Authenticate_WhenTrustSnapshotExpires_ReadsTrustedDomainsAgain()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var timeProvider = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var readCount = 0;
        var authenticator = CreateAuthenticator(
            () =>
            {
                readCount++;
                return ["EXAMPLE"];
            },
            timeProvider: timeProvider);

        _ = authenticator.Authenticate(@"UNTRUSTED\operator", "test-password");
        timeProvider.Advance(WindowsPasswordAuthenticator.TrustSnapshotLifetime);
        _ = authenticator.Authenticate(@"UNTRUSTED\operator", "test-password");

        Assert.Equal(2, readCount);
    }

    [Fact]
    public void Authenticate_WhenTrustSnapshotReadFails_RetriesAfterAShortTime()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var timeProvider = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var readCount = 0;
        var authenticator = CreateAuthenticator(
            () =>
            {
                readCount++;
                if (readCount == 1)
                {
                    // A directory outage ends in a timeout, not at once.
                    timeProvider.Advance(TimeSpan.FromMinutes(1));
                    throw new Win32Exception(1355);
                }

                return ["EXAMPLE"];
            },
            timeProvider: timeProvider);

        var first = authenticator.Authenticate(@"UNTRUSTED\operator", "test-password");
        var queued = authenticator.Authenticate(@"UNTRUSTED\operator", "test-password");
        Assert.True(first.IsInfrastructureError);
        Assert.True(queued.IsInfrastructureError);
        Assert.Equal(1, readCount);

        timeProvider.Advance(WindowsPasswordAuthenticator.TrustFailureLifetime);
        var later = authenticator.Authenticate(@"UNTRUSTED\operator", "test-password");
        Assert.True(later.IsDomainNotAllowed);
        Assert.Equal(2, readCount);
    }

    [Theory]
    [InlineData("CHILD")]
    [InlineData("child.trusted.example")]
    public void Authenticate_WhenForestRoutingContainsChildDomain_UsesTheDiscoveredSpelling(string accountDomain)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string? contactedDomain = null;
        var authenticator = CreateAuthenticator(
            () => WindowsDomainTrustReader.ReadTrustedDomainNames(
                () => new WindowsDomainTrustReader.WindowsDomainTrustSnapshot(
                    ["ROOT", "root.example"],
                    ["CHILD", "child.trusted.example"])),
            validateCredentials: (directoryName, _, _, _, _) =>
            {
                contactedDomain = directoryName;
                return SuccessfulResult();
            });

        var result = authenticator.Authenticate($@"{accountDomain}\operator", "test-password");

        Assert.True(result.Succeeded);
        Assert.Equal(accountDomain, contactedDomain);
    }

    [Fact]
    public void Authenticate_WhenDomainIsExplicitlyAllowed_UsesTheConfiguredSpelling()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string? contactedDomain = null;
        var authenticator = CreateAuthenticator(
            () => ["ROOT", "root.example"],
            configuredAllowedDomains: ["Child.Trusted.Example"],
            validateCredentials: (directoryName, _, _, _, _) =>
            {
                contactedDomain = directoryName;
                return SuccessfulResult();
            });

        var result = authenticator.Authenticate(@"CHILD.TRUSTED.EXAMPLE\operator", "test-password");

        Assert.True(result.Succeeded);
        Assert.Equal("Child.Trusted.Example", contactedDomain);
    }

    [Fact]
    public void ReadTrustedDomainNames_CombinesDirectAndForestRoutingNamesWithoutDuplicates()
    {
        var names = WindowsDomainTrustReader.ReadTrustedDomainNames(
            () => new WindowsDomainTrustReader.WindowsDomainTrustSnapshot(
                ["ROOT", "root.example", "child.trusted.example"],
                ["root.example", "trusted.example", "CHILD", "child.trusted.example"]));

        Assert.Equal(
            ["ROOT", "root.example", "child.trusted.example", "trusted.example", "CHILD"],
            names);
    }

    [Fact]
    public void Authenticate_WhenTrustListCannotBeRead_ReturnsInfrastructureError()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        const int noSuchDomain = 1355;
        var authenticator = CreateAuthenticator(() => throw new Win32Exception(noSuchDomain));

        var result = authenticator.Authenticate(@"EXAMPLE\operator", "test-password");

        Assert.False(result.Succeeded);
        Assert.True(result.IsInfrastructureError);
    }

    [Theory]
    [InlineData("example", "EXAMPLE")]
    [InlineData("CORP.example.test", "corp.example.test")]
    [InlineData("dc01.corp.example.test", null)]
    public void FindTrustedDomainName_ReturnsTheTrustListSpellingOrNull(string domain, string? expected)
        => Assert.Equal(
            expected,
            WindowsPasswordAuthenticator.FindTrustedDomainName(domain, ["EXAMPLE", "corp.example.test"]));

    [Fact]
    public void ReadResolvableGroups_WhenOneGroupCannotBeResolved_KeepsTheOthers()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var skipped = new List<PrincipalException>();
        var groups = new FakeGroups(
            () => "first",
            () => throw new NoMatchingPrincipalException("orphaned"),
            () => "last");

        var result = WindowsPasswordAuthenticator.ReadResolvableGroups(groups, skipped.Add);

        Assert.Equal(new[] { "first", "last" }, result);
        Assert.IsType<NoMatchingPrincipalException>(Assert.Single(skipped));
    }

    [Fact]
    public void ReadResolvableGroups_WhenNoGroupCanBeRead_Throws()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var groups = new FakeGroups(() => throw new PrincipalOperationException("unavailable"));

        Assert.Throws<PrincipalOperationException>(
            () => WindowsPasswordAuthenticator.ReadResolvableGroups(groups, static _ => { }));
    }

    [Fact]
    public void ReadResolvableGroups_WhenServerIsDown_ThrowsInsteadOfReturningPartialGroups()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var groups = new FakeGroups(
            () => "first",
            () => throw new PrincipalServerDownException("down"));

        Assert.Throws<PrincipalServerDownException>(
            () => WindowsPasswordAuthenticator.ReadResolvableGroups(groups, static _ => { }));
    }

    [Fact]
    public void ReadResolvableGroups_WhenUserHasNoGroups_ReturnsEmpty()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.Empty(WindowsPasswordAuthenticator.ReadResolvableGroups(new FakeGroups(), static _ => { }));
    }

    private static WindowsPasswordAuthenticator CreateAuthenticator(
        Func<IReadOnlyCollection<string>> readTrustedDomainNames,
        IEnumerable<string>? configuredAllowedDomains = null,
        Func<string?, string, string, string?, string, WindowsPasswordAuthenticationResult>? validateCredentials = null,
        TimeProvider? timeProvider = null)
        => new(
            NullLogger<WindowsPasswordAuthenticator>.Instance,
            readTrustedDomainNames,
            configuredAllowedDomains,
            validateCredentials,
            timeProvider);

    private static WindowsPasswordAuthenticationResult SuccessfulResult()
        => WindowsPasswordAuthenticationResult.Success(
            new ClaimsPrincipal(new ClaimsIdentity(authenticationType: "test")));

    private sealed class ManualTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan duration) => _now = _now.Add(duration);
    }

    // The directory enumerator fails in Current and can still advance afterwards,
    // which an iterator method cannot reproduce.
    private sealed class FakeGroups(params Func<string>[] groups) : IEnumerable<string>, IEnumerator<string>
    {
        private int _index = -1;

        public string Current => groups[_index]();

        object IEnumerator.Current => Current;

        public bool MoveNext() => ++_index < groups.Length;

        public void Reset() => _index = -1;

        public void Dispose()
        {
        }

        public IEnumerator<string> GetEnumerator() => this;

        IEnumerator IEnumerable.GetEnumerator() => this;
    }
}
