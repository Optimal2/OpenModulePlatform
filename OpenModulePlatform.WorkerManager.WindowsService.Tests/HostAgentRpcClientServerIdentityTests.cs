// File: OpenModulePlatform.WorkerManager.WindowsService.Tests/HostAgentRpcClientServerIdentityTests.cs
using System.IO.Pipes;
using System.Security.Principal;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OpenModulePlatform.WorkerManager.WindowsService.Models;
using OpenModulePlatform.WorkerManager.WindowsService.Services;

namespace OpenModulePlatform.WorkerManager.WindowsService.Tests;

/// <summary>
/// The answer to ensureArtifact decides where worker code is loaded from, so the client must
/// know who serves the pipe before it uses the pipe. The tests serve their own pipe under a
/// random name and never talk to an installed HostAgent.
/// </summary>
public sealed class HostAgentRpcClientServerIdentityTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(30);

    [WindowsFact]
    public async Task A_pipe_server_of_the_same_account_is_answered_as_before()
    {
        var pipeName = NewPipeName();
        await using var server = CreateServer(pipeName);
        var serve = ServeOneRequestAsync(server);

        var response = await new HostAgentRpcClient(
                new FixedSettingsMonitor(CreateSettings(pipeName)),
                NullLogger<HostAgentRpcClient>.Instance)
            .EnsureArtifactAsync(7, desiredLocalPath: null, CancellationToken.None);

        Assert.NotNull(response);
        Assert.True(response.Success, response.ErrorMessage);
        Assert.Equal("artifact-root", response.LocalPath);
        Assert.Contains("\"artifactId\":7", await serve.WaitAsync(TestTimeout), StringComparison.Ordinal);
    }

    [WindowsFact]
    public async Task An_untrusted_pipe_server_gets_no_request_and_its_answer_is_not_used()
    {
        var pipeName = NewPipeName();
        await using var server = CreateServer(pipeName);
        var serve = ServeOneRequestAsync(server);

        var response = await new HostAgentRpcClient(
                new FixedSettingsMonitor(CreateSettings(pipeName)),
                NullLogger<HostAgentRpcClient>.Instance,
                _ => "untrusted server")
            .EnsureArtifactAsync(7, desiredLocalPath: null, CancellationToken.None);

        Assert.NotNull(response);
        Assert.False(response.Success);
        Assert.Null(response.LocalPath);
        Assert.Equal("untrusted server", response.ErrorMessage);
        Assert.Null(await serve.WaitAsync(TestTimeout));
    }

    [Fact]
    public void Only_privileged_accounts_and_hostagent_service_accounts_are_trusted()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        var serviceAccount = new SecurityIdentifier("S-1-5-21-1000000000-1000000000-1000000000-1001");

        Assert.Null(HostAgentPipeServerIdentity.FindOwnerRejectionReason(system, () => []));
        Assert.Null(HostAgentPipeServerIdentity.FindOwnerRejectionReason(administrators, () => []));
        Assert.Null(HostAgentPipeServerIdentity.FindOwnerRejectionReason(serviceAccount, () => [serviceAccount]));

        Assert.NotNull(HostAgentPipeServerIdentity.FindOwnerRejectionReason(null, () => [serviceAccount]));
        Assert.NotNull(HostAgentPipeServerIdentity.FindOwnerRejectionReason(users, () => [serviceAccount]));
        Assert.NotNull(HostAgentPipeServerIdentity.FindOwnerRejectionReason(serviceAccount, () => []));
    }

    [Theory]
    [InlineData("LocalSystem", WellKnownSidType.LocalSystemSid)]
    [InlineData(@"NT AUTHORITY\NetworkService", WellKnownSidType.NetworkServiceSid)]
    [InlineData(@"NT AUTHORITY\LocalService", WellKnownSidType.LocalServiceSid)]
    public void Built_in_service_accounts_are_resolved_on_every_system_language(
        string startName,
        WellKnownSidType expected)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var account = HostAgentPipeServerIdentity.ResolveServiceAccount(startName);

        Assert.NotNull(account);
        Assert.True(account.IsWellKnown(expected));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData(@".\omp-test-account-that-does-not-exist")]
    public void An_unknown_service_account_resolves_to_no_account(string? startName)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.Null(HostAgentPipeServerIdentity.ResolveServiceAccount(startName));
    }

    private static string NewPipeName() => $"omp-test-{Guid.NewGuid():N}";

    private static NamedPipeServerStream CreateServer(string pipeName)
        => new(
            pipeName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);

    /// <summary>Returns the request line, or null when the client left without sending one.</summary>
    private static async Task<string?> ServeOneRequestAsync(NamedPipeServerStream server)
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        await server.WaitForConnectionAsync(timeout.Token);
        using var reader = new StreamReader(server, leaveOpen: true);
        var request = await reader.ReadLineAsync(timeout.Token);
        if (request is null)
        {
            return null;
        }

        await using var writer = new StreamWriter(server, leaveOpen: true) { AutoFlush = true };
        await writer.WriteLineAsync("{\"success\":true,\"localPath\":\"artifact-root\"}".AsMemory(), timeout.Token);
        return request;
    }

    private static WorkerManagerSettings CreateSettings(string pipeName)
        => new()
        {
            HostKey = "test-host",
            HostAgentRpc = new HostAgentRpcSettings
            {
                Enabled = true,
                PipeName = pipeName,
                TimeoutSeconds = 20
            }
        };

    private sealed class FixedSettingsMonitor(WorkerManagerSettings settings) : IOptionsMonitor<WorkerManagerSettings>
    {
        public WorkerManagerSettings CurrentValue => settings;

        public WorkerManagerSettings Get(string? name) => settings;

        public IDisposable? OnChange(Action<WorkerManagerSettings, string?> listener) => null;
    }
}
