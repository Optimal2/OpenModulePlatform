using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using OpenModulePlatform.Installer.Install;

namespace OpenModulePlatform.Installer.Tests;

public class AccountPasswordLogonTypeTests
{
    [Fact]
    public void Account_denied_network_logon_still_has_a_valid_password()
    {
        const int logonTypeNotGranted = 1385;

        Assert.True(ValidateWithLogonError(logonTypeNotGranted, out var error));
        Assert.Equal(string.Empty, error);
    }

    [Theory]
    [InlineData(1326)] // Unknown user name or bad password.
    [InlineData(1327)] // Account restriction.
    public void Other_logon_errors_are_still_rejected(int win32Error)
    {
        Assert.False(ValidateWithLogonError(win32Error, out var error));
        Assert.NotEqual(string.Empty, error);
    }

    private static bool ValidateWithLogonError(int win32Error, out string error)
    {
        try
        {
            return AccountPasswordValidator.Validate("user", "CONTOSO", "password", out error, FailingLogon);
        }
        finally
        {
            // The last error is per thread and must not leak into another test.
            Marshal.SetLastPInvokeError(0);
        }

        bool FailingLogon(
            string user, string? logonDomain, string secret, int logonType, int logonProvider,
            out SafeAccessTokenHandle token)
        {
            token = new SafeAccessTokenHandle(IntPtr.Zero);
            Marshal.SetLastPInvokeError(win32Error);
            return false;
        }
    }
}
