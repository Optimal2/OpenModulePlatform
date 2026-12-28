using OpenModulePlatform.Web.Shared.Options;
using System.Security.Claims;

namespace OpenModulePlatform.Web.Shared.Security;

public sealed class OmpOidcResolvedClaims
{
    public string ProviderName { get; init; } = OmpAuthDefaults.OidcProviderDisplayName;
    public string Subject { get; init; } = "";
    public string Issuer { get; init; } = "";
    public string ProviderUserKey { get; init; } = "";
    public IReadOnlyList<string> ProviderUserKeyCandidates { get; init; } = [];
    public string UserName { get; init; } = "";

    /// <summary>
    /// True when <see cref="UserName"/> was read from the "name" claim. That claim is a display
    /// name, so the value may be shown and stored but must not be matched against role rows.
    /// </summary>
    public bool UserNameIsDisplayName { get; init; }

    public string DisplayName { get; init; } = "";
    public IReadOnlyList<string> UserPrincipalCandidates { get; init; } = [];
    public IReadOnlyList<string> Groups { get; init; } = [];
}

public static class OmpOidcClaimResolver
{
    private static readonly string[] SubjectFallbackClaimTypes =
    [
        "sub",
        ClaimTypes.NameIdentifier
    ];

    private static readonly string[] ProviderUserKeyFallbackClaimTypes =
    [
        ClaimTypes.PrimarySid,
        "objectsid",
        "sid",
        ClaimTypes.NameIdentifier,
        "sub"
    ];

    private static readonly string[] NameFallbackClaimTypes =
    [
        "preferred_username",
        "upn",
        ClaimTypes.Upn,
        ClaimTypes.WindowsAccountName,
        "samaccountname",
        "sAMAccountName",
        "email",
        "name",
        ClaimTypes.Email,
        ClaimTypes.Name
    ];

    private static readonly string[] UserSidFallbackClaimTypes =
    [
        ClaimTypes.PrimarySid,
        "objectsid",
        "sid"
    ];

    private static readonly string[] UpnFallbackClaimTypes =
    [
        "upn",
        ClaimTypes.Upn,
        "preferred_username"
    ];

    private static readonly string[] SamAccountNameFallbackClaimTypes =
    [
        "samaccountname",
        "sAMAccountName",
        "sam_account_name",
        "accountname"
    ];

    // ADFS commonly emits the account name as unique_name (short name or the
    // full WS URI) or windowsaccountname. Reading them as user-principal
    // candidates makes the DOMAIN\name form independent of the
    // SamAccountNameClaimType/DomainClaimType mapping: a single misconfigured
    // claim type must not strip every AD-linked role (2026-08-20 incident).
    private static readonly string[] UniqueNameFallbackClaimTypes =
    [
        "unique_name",
        ClaimTypes.Name
    ];

    private static readonly string[] WindowsAccountNameFallbackClaimTypes =
    [
        "windowsaccountname",
        ClaimTypes.WindowsAccountName
    ];

    private static readonly string[] DomainFallbackClaimTypes =
    [
        "domain",
        "netbiosname",
        "netbios_domain"
    ];

    public static OmpOidcResolvedClaims? Resolve(
        ClaimsPrincipal principal,
        OmpOidcOptions options,
        IOmpSidAccountTranslator? sidTranslator = null)
    {
        ArgumentNullException.ThrowIfNull(principal);
        ArgumentNullException.ThrowIfNull(options);

        var subject = FindFirstValue(
            principal,
            options.ClaimTypes.UserIdClaimType,
            SubjectFallbackClaimTypes);
        if (string.IsNullOrWhiteSpace(subject))
        {
            return null;
        }

        var providerUserKeyClaimValue = FindFirstValue(
            principal,
            options.ClaimTypes.ProviderUserKeyClaimType,
            [options.ClaimTypes.UserIdClaimType, .. ProviderUserKeyFallbackClaimTypes]) ?? subject;
        var issuer = FindFirstValue(principal, "iss") ?? "";
        var providerUserKey = string.IsNullOrWhiteSpace(issuer)
            ? providerUserKeyClaimValue.Trim()
            : string.Concat(issuer.Trim(), "|", providerUserKeyClaimValue.Trim());

        var userNameClaimType = EnumerateClaimTypes(options.ClaimTypes.NameClaimType, NameFallbackClaimTypes)
            .FirstOrDefault(claimType => FindFirstValue(principal, claimType) is not null);
        var userName = FindFirstValue(principal, userNameClaimType) ?? subject;

        var displayName = FindFirstValue(
            principal,
            options.ClaimTypes.DisplayNameClaimType,
            ["name", ClaimTypes.Name]) ?? userName;

        var samAccountName = FindFirstValue(
            principal,
            options.ClaimTypes.SamAccountNameClaimType,
            SamAccountNameFallbackClaimTypes);
        var userPrincipalCandidates = BuildUserPrincipalCandidates(
            principal, options, samAccountName, sidTranslator);

        return new OmpOidcResolvedClaims
        {
            ProviderName = NormalizeProviderName(options.ProviderName),
            Subject = subject.Trim(),
            Issuer = issuer.Trim(),
            ProviderUserKey = providerUserKey,
            ProviderUserKeyCandidates = BuildProviderUserKeyCandidates(
                providerUserKey,
                subject,
                userPrincipalCandidates),
            UserName = userName.Trim(),
            UserNameIsDisplayName = string.Equals(userNameClaimType, "name", StringComparison.OrdinalIgnoreCase),
            DisplayName = displayName.Trim(),
            UserPrincipalCandidates = userPrincipalCandidates,
            Groups = ResolveGroups(principal, options, sidTranslator)
        };
    }

    private static string NormalizeProviderName(string? providerName)
        => string.IsNullOrWhiteSpace(providerName)
            ? OmpAuthDefaults.OidcProviderDisplayName
            : providerName.Trim();

    /// <summary>
    /// Every key returned here selects the OMP account to sign in, and provisioning stores all
    /// of them, so a display name that two people can share must never be included. The bare
    /// sAMAccountName is unique only inside one domain, so it is not an account key either:
    /// only the domain-qualified DOMAIN\sam form (which passes <see cref="IsAccountIdentifier"/>)
    /// and SID/UPN values select an account. The short name stays in
    /// <see cref="OmpOidcResolvedClaims.UserPrincipalCandidates"/> for role matching.
    /// </summary>
    private static IReadOnlyList<string> BuildProviderUserKeyCandidates(
        string providerUserKey,
        string subject,
        IReadOnlyList<string> userPrincipalCandidates)
    {
        var keys = new List<string>
        {
            providerUserKey,
            string.IsNullOrWhiteSpace(subject) ? "" : "sub:" + subject
        };

        foreach (var principal in userPrincipalCandidates.Where(IsAccountIdentifier))
        {
            if (IsSid(principal))
            {
                keys.Add("sid:" + principal);
            }

            if (principal.Contains('@', StringComparison.Ordinal))
            {
                keys.Add("upn:" + principal);
            }

            keys.Add("name:" + principal);
            keys.Add(principal);
        }

        return NormalizeDistinct(keys);
    }

    private static IReadOnlyList<string> BuildUserPrincipalCandidates(
        ClaimsPrincipal principal,
        OmpOidcOptions options,
        string? samAccountName,
        IOmpSidAccountTranslator? sidTranslator)
    {
        var candidates = new List<string>();

        AddFirstClaimValue(
            candidates,
            principal,
            options.ClaimTypes.UserSidClaimType,
            UserSidFallbackClaimTypes);
        AddFirstClaimValue(
            candidates,
            principal,
            options.ClaimTypes.UpnClaimType,
            UpnFallbackClaimTypes);
        if (!string.IsNullOrWhiteSpace(samAccountName))
        {
            candidates.Add(samAccountName);
        }

        AddFirstClaimValue(
            candidates,
            principal,
            null,
            UniqueNameFallbackClaimTypes);
        AddFirstClaimValue(
            candidates,
            principal,
            null,
            WindowsAccountNameFallbackClaimTypes);

        var domain = FindFirstValue(
            principal,
            options.ClaimTypes.DomainClaimType,
            DomainFallbackClaimTypes);
        if (!string.IsNullOrWhiteSpace(domain) &&
            !string.IsNullOrWhiteSpace(samAccountName))
        {
            candidates.Add(domain.Trim() + "\\" + samAccountName.Trim());
        }

        if (options.TranslateSidClaimsToAccountNames && sidTranslator is not null)
        {
            // Mirror of the Windows sign-in path, which stores both the SID and
            // the translated DOMAIN\name form for every account. A role row
            // stored in either form must match regardless of which form the
            // provider sends.
            foreach (var accountName in candidates
                .Where(IsSid)
                .ToList()
                .Select(sidTranslator.TryTranslateSidToAccountName)
                .Where(name => !string.IsNullOrWhiteSpace(name)))
            {
                candidates.Add(accountName!);
            }
        }

        // The "name" claim is a display name that some providers let users edit, so its value is
        // not an account identifier even when it is written like one.
        var nameClaimType = options.ClaimTypes.NameClaimType?.Trim();
        if (!string.IsNullOrWhiteSpace(nameClaimType) &&
            !string.Equals(nameClaimType, "name", StringComparison.OrdinalIgnoreCase))
        {
            var accountName = FindFirstValue(principal, nameClaimType)?.Trim();
            if (accountName is not null && IsAccountIdentifier(accountName))
            {
                candidates.Add(accountName);
            }
        }

        return NormalizeDistinct(candidates);
    }

    private static bool IsAccountIdentifier(string value)
        => IsSid(value) ||
            value.Contains('@', StringComparison.Ordinal) ||
            IsDomainQualifiedName(value);

    private static void AddFirstClaimValue(
        List<string> values,
        ClaimsPrincipal principal,
        string? configuredClaimType,
        IReadOnlyList<string> fallbackClaimTypes)
    {
        var value = FindFirstValue(principal, configuredClaimType, fallbackClaimTypes);
        if (!string.IsNullOrWhiteSpace(value))
        {
            values.Add(value);
        }
    }

    private static IReadOnlyList<string> ResolveGroups(
        ClaimsPrincipal principal,
        OmpOidcOptions options,
        IOmpSidAccountTranslator? sidTranslator)
    {
        var groups = FindAllValues(principal, ResolveGroupClaimTypes(options.ClaimTypes));
        if (!options.TranslateSidClaimsToAccountNames || sidTranslator is null)
        {
            return groups;
        }

        // Enrich in both directions so a role row matches whether the provider
        // sends the group as a SID or as DOMAIN\Group.
        var enriched = new List<string>(groups);
        foreach (var group in groups)
        {
            if (IsSid(group))
            {
                var accountName = sidTranslator.TryTranslateSidToAccountName(group);
                if (!string.IsNullOrWhiteSpace(accountName))
                {
                    enriched.Add(accountName);
                }
            }
            else if (IsDomainQualifiedName(group))
            {
                var sid = sidTranslator.TryTranslateAccountNameToSid(group);
                if (!string.IsNullOrWhiteSpace(sid))
                {
                    enriched.Add(sid);
                }
            }
        }

        return NormalizeDistinct(enriched);
    }

    private static bool IsDomainQualifiedName(string value)
    {
        var slashIndex = value.IndexOf('\\', StringComparison.Ordinal);
        return slashIndex > 0 && slashIndex < value.Length - 1;
    }

    private static IReadOnlyList<string> ResolveGroupClaimTypes(
        OmpOidcClaimTypeOptions claimTypes)
    {
        var result = new List<string>
        {
            claimTypes.GroupsClaimType
        };
        result.AddRange(claimTypes.GroupClaimTypes);
        result.AddRange(claimTypes.GroupSidClaimTypes);
        result.AddRange(claimTypes.GroupNameClaimTypes);
        result.Add(ClaimTypes.GroupSid);
        result.Add(ClaimTypes.Role);
        return NormalizeDistinct(result);
    }

    private static string? FindFirstValue(
        ClaimsPrincipal principal,
        string? configuredClaimType,
        IReadOnlyList<string>? fallbackClaimTypes = null)
        => EnumerateClaimTypes(configuredClaimType, fallbackClaimTypes)
            .Select(claimType => principal.FindFirst(claimType)?.Value)
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

    private static IReadOnlyList<string> FindAllValues(
        ClaimsPrincipal principal,
        IReadOnlyList<string> claimTypes)
    {
        var values = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var claimType in claimTypes)
        {
            foreach (var value in principal.FindAll(claimType)
                .Select(claim => claim.Value)
                .Where(value => !string.IsNullOrWhiteSpace(value)))
            {
                values.Add(value.Trim());
            }
        }

        return values.ToList();
    }

    private static IReadOnlyList<string> NormalizeDistinct(IEnumerable<string?> values)
        => values
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static bool IsSid(string value)
        => value.StartsWith("S-", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> EnumerateClaimTypes(
        string? configuredClaimType,
        IReadOnlyList<string>? fallbackClaimTypes)
    {
        if (!string.IsNullOrWhiteSpace(configuredClaimType))
        {
            yield return configuredClaimType.Trim();
        }

        if (fallbackClaimTypes is null)
        {
            yield break;
        }

        foreach (var claimType in fallbackClaimTypes
            .Where(type => !string.IsNullOrWhiteSpace(type))
            .Where(type => !string.Equals(configuredClaimType, type, StringComparison.Ordinal)))
        {
            yield return claimType;
        }
    }
}
