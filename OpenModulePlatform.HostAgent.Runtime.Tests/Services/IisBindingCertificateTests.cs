using OpenModulePlatform.HostAgent.Runtime.Models;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

/// <summary>
/// The HTTPS binding is shared by every app on the port, so a deployment must not remove a
/// working one. netsh and the certificate store are test doubles.
/// </summary>
public sealed class IisBindingCertificateTests
{
    private const string OldHash = "1111111111111111111111111111111111111111";
    private const string NewHash = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

    private readonly List<string> _commands = [];

    [Fact]
    public void MissingCertificate_LeavesTheBindingAlone()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Ensure(OldHash, certificateInstalled: false));

        Assert.Contains(NewHash, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_commands, command => IsChange(command));
    }

    [Fact]
    public void MatchingBinding_IsNotRewritten()
    {
        Ensure(NewHash.ToLowerInvariant());

        Assert.DoesNotContain(_commands, command => IsChange(command));
    }

    [Fact]
    public void DifferentCertificate_ReplacesTheBinding()
    {
        Ensure(OldHash);

        var changes = _commands.Where(IsChange).ToList();
        Assert.Equal(2, changes.Count);
        Assert.StartsWith("http delete sslcert ipport=0.0.0.0:443", changes[0], StringComparison.Ordinal);
        Assert.Contains($"certhash={NewHash}", changes[1], StringComparison.Ordinal);
    }

    [Fact]
    public void NoBinding_AddsOne()
    {
        Ensure(currentHash: null);

        Assert.Contains($"certhash={NewHash}", _commands[^1], StringComparison.Ordinal);
    }

    [Fact]
    public void FailedAdd_RestoresThePreviousBinding()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Ensure(OldHash, addFails: true));

        Assert.Contains("add failed", ex.Message, StringComparison.Ordinal);
        Assert.Equal(
            $"http add sslcert ipport=0.0.0.0:443 certhash={OldHash} appid={{4dc3e181-e14b-4a21-b022-59fc669b0914}} certstorename=My",
            _commands[^1]);
    }

    private static bool IsChange(string command) => !command.StartsWith("http show", StringComparison.Ordinal);

    private void Ensure(string? currentHash, bool certificateInstalled = true, bool addFails = false)
    {
        var settings = new HostAgentSettings
        {
            IisBindingProtocol = "https",
            IisBindingPort = 443,
            IisBindingCertificateThumbprint = NewHash
        };

        WebAppDeploymentService.EnsureIisBindingCertificate(
            settings,
            (_, arguments) =>
            {
                var command = string.Join(' ', arguments);
                _commands.Add(command);
                if (command.StartsWith("http show", StringComparison.Ordinal))
                {
                    return currentHash is null
                        ? new HostAgentProcessResult(1, string.Empty, "not found")
                        : new HostAgentProcessResult(0, ShowOutput(currentHash), string.Empty);
                }

                return addFails && command.Contains($"certhash={NewHash}", StringComparison.Ordinal)
                    ? new HostAgentProcessResult(1, string.Empty, "add failed")
                    : new HostAgentProcessResult(0, string.Empty, string.Empty);
            },
            (_, _) => certificateInstalled);
    }

    // Translated labels: the reader must not depend on the display language.
    private static string ShowOutput(string hash)
        => string.Join(
            "\r\n",
            "SSL-certifikatbindningar:",
            "-------------------------",
            "",
            "    IP:port                      : 0.0.0.0:443",
            $"    Certifikathash               : {hash}",
            "    Program-ID                   : {4dc3e181-e14b-4a21-b022-59fc669b0914}",
            "    Certifikatarkivets namn      : My",
            "    Kontrollera återkallande     : Aktiverad");
}
