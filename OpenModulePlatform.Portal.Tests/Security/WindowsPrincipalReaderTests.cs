using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Extensions.Logging.Abstractions;
using OpenModulePlatform.Auth.Services;

namespace OpenModulePlatform.Portal.Tests.Security;

[SupportedOSPlatform("windows")]
public sealed class WindowsPrincipalReaderTests
{
    [Fact]
    public void CollectGroupPrincipals_WhenOneTranslationThrowsSystemException_KeepsTheSidAndContinues()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var untranslatable = new SecurityIdentifier("S-1-5-21-1-2-3-1001");
        var translatable = new SecurityIdentifier("S-1-5-21-1-2-3-1002");
        var reader = new WindowsPrincipalReader(NullLogger<WindowsPrincipalReader>.Instance);

        var principals = reader.CollectGroupPrincipals(
            [untranslatable, translatable],
            sid => sid.Equals(untranslatable)
                ? throw new SystemException("The trust relationship failed.")
                : @"EXAMPLE\Readers");

        Assert.Equal(
            new[] { untranslatable.Value, translatable.Value, @"EXAMPLE\Readers" }.Order(),
            principals.Order());
    }
}
