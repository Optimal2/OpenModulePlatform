// File: OpenModulePlatform.Auth/Services/WindowsPrincipalReader.cs
using Microsoft.Extensions.Logging;
using System.Runtime.Versioning;
using System.Security.Claims;
using System.Security.Principal;

namespace OpenModulePlatform.Auth.Services;

public sealed class WindowsPrincipalReader
{
    private readonly ILogger<WindowsPrincipalReader> _logger;

    public WindowsPrincipalReader(ILogger<WindowsPrincipalReader> logger)
    {
        _logger = logger;
    }

    public string? GetUserName(ClaimsPrincipal principal)
        => principal.Identity?.IsAuthenticated == true
            ? principal.Identity.Name
            : null;

    public string? GetUserSid(ClaimsPrincipal principal)
        => OperatingSystem.IsWindows()
            ? GetWindowsUserSid(principal)
            : principal.FindFirstValue(ClaimTypes.PrimarySid);

    public IReadOnlyCollection<string> GetGroupPrincipals(ClaimsPrincipal principal)
    {
        if (!OperatingSystem.IsWindows())
        {
            return GetGroupPrincipalsFromClaims(principal);
        }

        return GetWindowsGroupPrincipals(principal);
    }

    private IReadOnlyCollection<string> GetGroupPrincipalsFromClaims(ClaimsPrincipal principal)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var claim in principal.FindAll(ClaimTypes.GroupSid)
                     .Concat(principal.FindAll(ClaimTypes.Role))
                     .Where(claim => !string.IsNullOrWhiteSpace(claim.Value)))
        {
            result.Add(claim.Value);
        }

        return result;
    }

    [SupportedOSPlatform("windows")]
    private static string? GetWindowsUserSid(ClaimsPrincipal principal)
        => principal.Identity is WindowsIdentity windowsIdentity
            ? windowsIdentity.User?.Value
            : principal.FindFirstValue(ClaimTypes.PrimarySid);

    [SupportedOSPlatform("windows")]
    private IReadOnlyCollection<string> GetWindowsGroupPrincipals(ClaimsPrincipal principal)
        => principal.Identity is WindowsIdentity windowsIdentity
            ? GetGroupPrincipalsFromWindowsIdentity(windowsIdentity)
            : GetGroupPrincipalsFromClaims(principal);

    [SupportedOSPlatform("windows")]
    private IReadOnlyCollection<string> GetGroupPrincipalsFromWindowsIdentity(WindowsIdentity windowsIdentity)
    {
        if (windowsIdentity.Groups is null)
        {
            return [];
        }

        return CollectGroupPrincipals(
            windowsIdentity.Groups,
            static sid => (sid.Translate(typeof(NTAccount)) as NTAccount)?.Value);
    }

    [SupportedOSPlatform("windows")]
    internal IReadOnlyCollection<string> CollectGroupPrincipals(
        IEnumerable<IdentityReference> sids,
        Func<IdentityReference, string?> translateToAccountName)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sid in sids)
        {
            if (!string.IsNullOrWhiteSpace(sid.Value))
            {
                // Keep the SID even when NTAccount translation succeeds. Role principals may
                // intentionally target either the stable SID or the readable account name.
                result.Add(sid.Value);
            }

            try
            {
                var accountName = translateToAccountName(sid);
                if (!string.IsNullOrWhiteSpace(accountName))
                {
                    result.Add(accountName);
                }
            }
            catch (SystemException ex)
            {
                // SID translation depends on Windows account lookup infrastructure. Besides
                // unmapped SIDs and access limitations, it reports a broken domain trust or an
                // unreachable domain controller as a plain SystemException. The SID principal
                // is already collected, so one failed lookup must not stop the sign-in.
                LogSkippedSidTranslation(ex, sid.Value);
            }
        }

        return result;
    }

    private void LogSkippedSidTranslation(Exception ex, string sidValue)
    {
        _logger.LogDebug(ex, "Skipped SID to NTAccount translation for SID {SidValue}.", sidValue);
    }
}
