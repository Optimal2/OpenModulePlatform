// File: OpenModulePlatform.Auth/Services/WindowsPasswordAuthenticator.cs
using System.ComponentModel;
using System.DirectoryServices.AccountManagement;
using System.Runtime.ExceptionServices;
using System.Runtime.Versioning;
using System.Security.Claims;
using System.Security.Principal;
using Microsoft.Extensions.Options;

namespace OpenModulePlatform.Auth.Services;

public sealed class WindowsPasswordAuthenticator
{
    private const string AuthenticationType = "WindowsPassword";
    internal static readonly TimeSpan TrustSnapshotLifetime = TimeSpan.FromMinutes(2);
    internal static readonly TimeSpan TrustFailureLifetime = TimeSpan.FromSeconds(15);

    private readonly ILogger<WindowsPasswordAuthenticator> _log;
    private readonly Func<IReadOnlyCollection<string>> _readTrustedDomainNames;
    private readonly IReadOnlyCollection<string> _configuredAllowedDomains;
    private readonly Func<string?, string, string, string?, string, WindowsPasswordAuthenticationResult>? _validateCredentials;
    private readonly TimeProvider _timeProvider;
    private readonly object _trustSnapshotLock = new();
    private IReadOnlyCollection<string>? _trustedDomainNames;
    private DateTimeOffset _trustedDomainNamesExpireUtc;
    private int _trustReadErrorCode;
    private DateTimeOffset _trustReadErrorExpiresUtc;

    public WindowsPasswordAuthenticator(
        ILogger<WindowsPasswordAuthenticator> log,
        IOptions<WindowsPasswordAuthenticationOptions> options)
        : this(log, WindowsDomainTrustReader.ReadTrustedDomainNames, options.Value.AllowedDomains)
    {
    }

    internal WindowsPasswordAuthenticator(
        ILogger<WindowsPasswordAuthenticator> log,
        Func<IReadOnlyCollection<string>> readTrustedDomainNames)
        : this(log, readTrustedDomainNames, [])
    {
    }

    internal WindowsPasswordAuthenticator(
        ILogger<WindowsPasswordAuthenticator> log,
        Func<IReadOnlyCollection<string>> readTrustedDomainNames,
        IEnumerable<string>? configuredAllowedDomains,
        Func<string?, string, string, string?, string, WindowsPasswordAuthenticationResult>? validateCredentials = null,
        TimeProvider? timeProvider = null)
    {
        _log = log;
        _readTrustedDomainNames = readTrustedDomainNames;
        _configuredAllowedDomains = configuredAllowedDomains?.ToArray() ?? [];
        _validateCredentials = validateCredentials;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public WindowsPasswordAuthenticationResult Authenticate(string accountName, string password)
    {
        if (!OperatingSystem.IsWindows())
        {
            return WindowsPasswordAuthenticationResult.Failed("Alternate Windows sign-in is only available on Windows.");
        }

        if (!TrySplitAccountName(accountName, out var userName, out var domain))
        {
            return WindowsPasswordAuthenticationResult.Failed("Enter a Windows account name.");
        }

        if (string.IsNullOrEmpty(password))
        {
            return WindowsPasswordAuthenticationResult.Failed("Enter a Windows password.");
        }

        return AuthenticateWindows(accountName.Trim(), userName, domain, password);
    }

    [SupportedOSPlatform("windows")]
    private WindowsPasswordAuthenticationResult AuthenticateWindows(
        string accountName,
        string userName,
        string? domain,
        string password)
    {
        // PrincipalContext treats the domain as the name of the server to contact, so
        // only a name from this server's own trust list may reach it, never form text.
        var directoryName = domain;
        if (!string.IsNullOrWhiteSpace(domain) && !IsLocalDomain(domain))
        {
            try
            {
                var allowedDomains = WindowsDomainTrustReader.MergeDomainNames(
                    GetTrustedDomainNames(),
                    _configuredAllowedDomains);
                directoryName = FindTrustedDomainName(domain, allowedDomains);
            }
            catch (Win32Exception ex)
            {
                _log.LogWarning(ex, "Alternate Windows sign-in could not read the trusted domains for '{AccountName}'.", accountName);
                return WindowsPasswordAuthenticationResult.InfrastructureError("Windows credentials could not be validated because the directory service is unavailable.");
            }

            if (directoryName is null)
            {
                _log.LogWarning(
                    "Alternate Windows sign-in was rejected for account '{AccountName}' because domain '{Domain}' is not trusted by this server.",
                    accountName,
                    domain);
                return WindowsPasswordAuthenticationResult.DomainNotAllowed(
                    "The Windows account domain is not allowed on this server.");
            }
        }

        return (_validateCredentials ?? ValidateCredentials)(directoryName, accountName, userName, domain, password);
    }

    private IReadOnlyCollection<string> GetTrustedDomainNames()
    {
        // Trust discovery can call several domain controllers. Serialize refreshes so
        // concurrent attempts cannot each start the same remote enumeration, and keep
        // a failure for a short time so that waiting attempts do not each time out.
        lock (_trustSnapshotLock)
        {
            var now = _timeProvider.GetUtcNow();
            if (_trustedDomainNames is not null && now < _trustedDomainNamesExpireUtc)
            {
                return _trustedDomainNames;
            }

            if (now < _trustReadErrorExpiresUtc)
            {
                throw new Win32Exception(_trustReadErrorCode);
            }

            IReadOnlyCollection<string> names;
            try
            {
                names = WindowsDomainTrustReader.MergeDomainNames(_readTrustedDomainNames());
            }
            catch (Win32Exception ex)
            {
                // The read itself can take longer than the lifetime, so start it now.
                _trustReadErrorCode = ex.NativeErrorCode;
                _trustReadErrorExpiresUtc = _timeProvider.GetUtcNow().Add(TrustFailureLifetime);
                throw;
            }

            _trustedDomainNames = names;
            _trustedDomainNamesExpireUtc = now.Add(TrustSnapshotLifetime);
            return names;
        }
    }

    [SupportedOSPlatform("windows")]
    private WindowsPasswordAuthenticationResult ValidateCredentials(
        string? directoryName,
        string accountName,
        string userName,
        string? domain,
        string password)
    {
        try
        {
            using var context = CreatePrincipalContext(directoryName);
            if (!context.ValidateCredentials(userName, password, ContextOptions.Negotiate))
            {
                _log.LogWarning(
                    "Alternate Windows sign-in validation failed for account '{AccountName}' using domain '{Domain}'.",
                    accountName,
                    domain);
                return WindowsPasswordAuthenticationResult.Failed("The Windows account name or password is incorrect.");
            }

            var user = FindUserPrincipal(context, userName);

            IReadOnlyList<Principal> groups;
            try
            {
                groups = GetAuthorizationGroups(user, accountName);
            }
            catch (Exception ex) when (ex is PrincipalException or UnauthorizedAccessException)
            {
                // A session issued without its group roles would lack access until it
                // expires, and the password was correct, so this is not a failed attempt.
                _log.LogWarning(ex, "Could not enumerate authorization groups for alternate Windows sign-in account '{AccountName}'.", accountName);
                return WindowsPasswordAuthenticationResult.InfrastructureError("Windows group memberships could not be read because the directory service is unavailable.");
            }

            var principal = CreateClaimsPrincipal(user, groups, accountName, userName, domain);
            return WindowsPasswordAuthenticationResult.Success(principal);
        }
        catch (PrincipalServerDownException ex)
        {
            // The domain controller is unreachable: this is an infrastructure fault,
            // not a bad-credential attempt, so it must not count toward the account
            // lockout that is meant to bound password guessing (R5-F8).
            _log.LogWarning(ex, "Alternate Windows sign-in could not reach the account authority for '{AccountName}'.", accountName);
            return WindowsPasswordAuthenticationResult.InfrastructureError("Windows credentials could not be validated because the directory service is unavailable.");
        }
        catch (PrincipalException ex)
        {
            _log.LogWarning(ex, "Alternate Windows sign-in failed for account '{AccountName}'.", accountName);
            return WindowsPasswordAuthenticationResult.Failed("Windows credentials could not be validated.");
        }
        catch (UnauthorizedAccessException ex)
        {
            _log.LogWarning(ex, "Alternate Windows sign-in was denied while validating account '{AccountName}'.", accountName);
            return WindowsPasswordAuthenticationResult.Failed("Windows credentials could not be validated.");
        }
    }

    [SupportedOSPlatform("windows")]
    private static PrincipalContext CreatePrincipalContext(string? domain)
    {
        if (string.IsNullOrWhiteSpace(domain))
        {
            return new PrincipalContext(ContextType.Domain);
        }

        return IsLocalDomain(domain)
            ? new PrincipalContext(ContextType.Machine, Environment.MachineName)
            : new PrincipalContext(ContextType.Domain, domain);
    }

    /// <summary>
    /// Returns the trust list's own spelling of <paramref name="domain"/>, or null
    /// when this server does not trust a domain with that NetBIOS or DNS name.
    /// </summary>
    internal static string? FindTrustedDomainName(string domain, IEnumerable<string> trustedDomainNames)
        => trustedDomainNames.FirstOrDefault(
            name => string.Equals(name, domain, StringComparison.OrdinalIgnoreCase));

    [SupportedOSPlatform("windows")]
    private static UserPrincipal? FindUserPrincipal(PrincipalContext context, string userName)
    {
        if (userName.Contains('@', StringComparison.Ordinal))
        {
            return UserPrincipal.FindByIdentity(context, IdentityType.UserPrincipalName, userName)
                   ?? UserPrincipal.FindByIdentity(context, userName);
        }

        return UserPrincipal.FindByIdentity(context, IdentityType.SamAccountName, userName)
               ?? UserPrincipal.FindByIdentity(context, userName);
    }

    [SupportedOSPlatform("windows")]
    private static ClaimsPrincipal CreateClaimsPrincipal(
        UserPrincipal? user,
        IReadOnlyList<Principal> groups,
        string accountName,
        string userName,
        string? domain)
    {
        var canonicalName = GetCanonicalAccountName(user, accountName, userName, domain);
        var identity = new ClaimsIdentity(AuthenticationType, ClaimTypes.Name, ClaimTypes.Role);
        identity.AddClaim(new Claim(ClaimTypes.Name, canonicalName));

        if (!string.IsNullOrWhiteSpace(user?.Sid?.Value))
        {
            identity.AddClaim(new Claim(ClaimTypes.PrimarySid, user.Sid.Value));
            identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, user.Sid.Value));
        }

        foreach (var group in groups)
        {
            AddGroupClaims(identity, group);
        }

        return new ClaimsPrincipal(identity);
    }

    [SupportedOSPlatform("windows")]
    private IReadOnlyList<Principal> GetAuthorizationGroups(UserPrincipal? user, string accountName)
    {
        if (user is null)
        {
            return [];
        }

        return ReadResolvableGroups(
            user.GetAuthorizationGroups(),
            ex => _log.LogWarning(
                ex,
                "Skipped an authorization group that could not be resolved for alternate Windows sign-in account '{AccountName}'.",
                accountName));
    }

    /// <summary>
    /// Reads the groups one at a time and skips those that cannot be resolved, such
    /// as an orphaned SID. Throws when the directory is unreachable, when the
    /// enumeration itself fails, or when groups exist but none could be read.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static IReadOnlyList<T> ReadResolvableGroups<T>(
        IEnumerable<T> groups,
        Action<PrincipalException> onSkipped)
    {
        var result = new List<T>();
        PrincipalException? lastFailure = null;
        using var enumerator = groups.GetEnumerator();
        while (enumerator.MoveNext())
        {
            try
            {
                result.Add(enumerator.Current);
            }
            catch (PrincipalException ex) when (ex is not PrincipalServerDownException)
            {
                lastFailure = ex;
                onSkipped(ex);
            }
        }

        if (result.Count == 0 && lastFailure is not null)
        {
            ExceptionDispatchInfo.Throw(lastFailure);
        }

        return result;
    }

    [SupportedOSPlatform("windows")]
    private static void AddGroupClaims(ClaimsIdentity identity, Principal group)
    {
        if (!string.IsNullOrWhiteSpace(group.Sid?.Value))
        {
            identity.AddClaim(new Claim(ClaimTypes.GroupSid, group.Sid.Value));

            var ntAccount = TryTranslateSidToNtAccount(group.Sid);
            if (!string.IsNullOrWhiteSpace(ntAccount))
            {
                identity.AddClaim(new Claim(ClaimTypes.Role, ntAccount));
            }
        }
        else if (!string.IsNullOrWhiteSpace(group.Name))
        {
            identity.AddClaim(new Claim(ClaimTypes.Role, group.Name));
        }
    }

    /// <summary>
    /// Produces a stable canonical key for an alternate-Windows account so the
    /// login throttle counts the different spellings of one account against a
    /// single budget. "operator", ".\operator" and "MACHINE\operator" all resolve
    /// to the same local account, so without this each spelling got its own
    /// failure budget and multiplied the allowed guesses (R4-F1).
    /// </summary>
    public static string BuildCanonicalAccountKey(string? accountName)
    {
        if (!TrySplitAccountName(accountName, out var userName, out var domain))
        {
            return (accountName ?? string.Empty).Trim().ToLowerInvariant();
        }

        return string.IsNullOrWhiteSpace(domain)
            ? userName.ToLowerInvariant()
            : $"{domain.ToLowerInvariant()}\\{userName.ToLowerInvariant()}";
    }

    private static bool TrySplitAccountName(
        string? accountName,
        out string userName,
        out string? domain)
    {
        userName = string.Empty;
        domain = null;

        accountName = accountName?.Trim();
        if (string.IsNullOrWhiteSpace(accountName))
        {
            return false;
        }

        var slashIndex = accountName.IndexOf('\\');
        if (slashIndex >= 0)
        {
            domain = NormalizeLocalDomain(accountName[..slashIndex].Trim());
            userName = accountName[(slashIndex + 1)..].Trim();
            return !string.IsNullOrWhiteSpace(domain) && !string.IsNullOrWhiteSpace(userName);
        }

        userName = accountName;
        domain = accountName.Contains('@', StringComparison.Ordinal) ? null : Environment.MachineName;
        return true;
    }

    [SupportedOSPlatform("windows")]
    private static string GetCanonicalAccountName(
        UserPrincipal? user,
        string accountName,
        string userName,
        string? domain)
    {
        if (accountName.Contains('\\', StringComparison.Ordinal))
        {
            return accountName;
        }

        if (!string.IsNullOrWhiteSpace(domain))
        {
            return domain + "\\" + (user?.SamAccountName ?? userName);
        }

        return user?.UserPrincipalName ?? accountName;
    }

    private static string? NormalizeLocalDomain(string? domain)
        => string.Equals(domain, ".", StringComparison.Ordinal)
            ? Environment.MachineName
            : domain;

    private static bool IsLocalDomain(string domain)
        => string.Equals(domain, Environment.MachineName, StringComparison.OrdinalIgnoreCase);

    [SupportedOSPlatform("windows")]
    private static string? TryTranslateSidToNtAccount(SecurityIdentifier sid)
    {
        try
        {
            return sid.Translate(typeof(NTAccount)) is NTAccount account
                ? account.Value
                : null;
        }
        catch (IdentityNotMappedException)
        {
            return null;
        }
        catch (SystemException)
        {
            return null;
        }
    }
}

public sealed record WindowsPasswordAuthenticationResult(
    ClaimsPrincipal? Principal,
    string? ErrorMessage,
    bool IsInfrastructureError = false,
    bool IsDomainNotAllowed = false)
{
    public bool Succeeded => Principal is not null;

    public static WindowsPasswordAuthenticationResult Success(ClaimsPrincipal principal)
        => new(principal, null);

    public static WindowsPasswordAuthenticationResult Failed(string errorMessage)
        => new(null, errorMessage);

    public static WindowsPasswordAuthenticationResult DomainNotAllowed(string errorMessage)
        => new(null, errorMessage, IsDomainNotAllowed: true);

    // A non-credential failure (e.g. the directory service is unreachable). The caller
    // must not count this toward the account lockout (R5-F8).
    public static WindowsPasswordAuthenticationResult InfrastructureError(string errorMessage)
        => new(null, errorMessage, IsInfrastructureError: true);
}
