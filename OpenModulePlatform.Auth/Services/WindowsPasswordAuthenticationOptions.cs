namespace OpenModulePlatform.Auth.Services;

/// <summary>
/// Configures alternate Windows password sign-in.
/// </summary>
public sealed class WindowsPasswordAuthenticationOptions
{
    /// <summary>
    /// Additional exact DNS or NetBIOS domain names that the server is allowed to
    /// contact for password validation. These supplement the server's discovered
    /// domain and forest trusts; they do not create a Windows trust by themselves.
    /// </summary>
    public string[] AllowedDomains { get; set; } = [];
}
