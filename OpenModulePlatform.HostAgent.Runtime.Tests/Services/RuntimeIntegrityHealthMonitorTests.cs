using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using OpenModulePlatform.HostAgent.Runtime.Models;
using OpenModulePlatform.HostAgent.Runtime.Services;
using OpenModulePlatform.Shared.RuntimeIntegrity;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

public sealed class RuntimeIntegrityHealthMonitorTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("omp-runtime-health-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception)
        {
            // Best-effort cleanup of the test-owned temp folder.
        }
    }

    [Fact]
    public async Task IncompleteSelfAndMissingService_AreUnhealthy_UnknownWorkerStaysUnknown()
    {
        var incompleteNetCore = RuntimeIntegrityTestSupport.CreateFrameworkDirectory(
            _root, "Microsoft.NETCore.App", "10.0.1");
        File.Delete(Path.Combine(incompleteNetCore, "System.Runtime.dll"));
        var missingDirectory = Path.Combine(
            _root, "shared", "Microsoft.NETCore.App", "10.0.0");

        var repository = new FakeOmpHostArtifactRepository();
        var processProbe = new FakeServiceProcessRuntimeProbe(processId => processId switch
        {
            20 => ServiceProcessRuntimeProbeResult.Missing(missingDirectory),
            30 => ServiceProcessRuntimeProbeResult.Unknown(),
            _ => ServiceProcessRuntimeProbeResult.Unknown()
        });
        var targets = new FakeTargetProvider
        {
            Targets =
            [
                new RuntimeIntegrityProcessTarget(RuntimeIntegrityHealthMonitor.HostAgentKind, "OMP.HostAgent", RuntimeIntegrityHealthMonitor.SelfHealthKey, 10),
                new RuntimeIntegrityProcessTarget(RuntimeIntegrityHealthMonitor.ServiceKind, "Service OMP.WorkerManager", "runtime:service:OMP.WorkerManager", 20),
                new RuntimeIntegrityProcessTarget(RuntimeIntegrityHealthMonitor.WorkerKind, "Worker w1", "runtime:worker:w1", 30)
            ]
        };
        var logger = new ListLogger<RuntimeIntegrityHealthMonitor>();
        var monitor = CreateMonitor(
            repository,
            processProbe,
            new FakeSelfProbe(incompleteNetCore),
            targets,
            logger);

        var hostId = Guid.NewGuid();
        var states = await monitor.RunAsync(hostId, CancellationToken.None);

        Assert.Equal(3, states.Count);
        Assert.Equal(RuntimeIntegrityState.Unhealthy, states[0].State);
        Assert.Equal("10.0.1", states[0].FrameworkVersion);
        Assert.Contains("incomplete", states[0].Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(incompleteNetCore, states[0].Reason, StringComparison.Ordinal);
        Assert.Equal(RuntimeIntegrityState.Unhealthy, states[1].State);
        Assert.Equal("10.0.0", states[1].FrameworkVersion);
        Assert.Contains(missingDirectory, states[1].Reason, StringComparison.Ordinal);
        Assert.Equal(RuntimeIntegrityState.Unknown, states[2].State);
        Assert.Null(states[2].Reason);

        Assert.Equal(3, repository.UpsertedWebAppHealthStates.Count);
        Assert.All(repository.UpsertedWebAppHealthStates, entry => Assert.Equal("runtime", entry.Probe.AppKey));
        Assert.Equal(WebAppHealthStatuses.Unhealthy, repository.UpsertedWebAppHealthStates[0].Probe.Status);
        Assert.Equal(WebAppHealthStatuses.Unhealthy, repository.UpsertedWebAppHealthStates[1].Probe.Status);
        Assert.Equal(WebAppHealthStatuses.Unknown, repository.UpsertedWebAppHealthStates[2].Probe.Status);
        Assert.Null(repository.UpsertedWebAppHealthStates[2].Probe.Error);

        var errors = logger.Entries.Where(entry => entry.Level == LogLevel.Error).ToList();
        Assert.Equal(2, errors.Count);
        Assert.Contains(errors, entry =>
            entry.Message.Contains("OMP.HostAgent", StringComparison.Ordinal)
            && entry.Message.Contains("10.0.1", StringComparison.Ordinal)
            && entry.Message.Contains("incomplete", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(errors, entry =>
            entry.Message.Contains("Service OMP.WorkerManager", StringComparison.Ordinal)
            && entry.Message.Contains(missingDirectory, StringComparison.Ordinal)
            && entry.Message.Contains("missing", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(errors, entry => entry.Message.Contains("Worker w1", StringComparison.Ordinal));

        // A second identical round logs nothing new: one event per process per state change.
        await monitor.RunAsync(hostId, CancellationToken.None);
        Assert.Equal(2, logger.Entries.Count(entry => entry.Level == LogLevel.Error));
        Assert.Equal(0, logger.Entries.Count(entry => entry.Level == LogLevel.Information));
    }

    [Fact]
    public async Task StateChange_LogsExactlyOneEventPerProcessPerTransition()
    {
        var netCore = RuntimeIntegrityTestSupport.CreateFrameworkDirectory(_root, "Microsoft.NETCore.App", "10.0.1");
        var serviceResult = ServiceProcessRuntimeProbeResult.Missing(
            @"C:\dotnet\shared\Microsoft.NETCore.App\10.0.0");
        var processProbe = new FakeServiceProcessRuntimeProbe(_ => serviceResult);
        var targets = new FakeTargetProvider
        {
            Targets =
            [
                new RuntimeIntegrityProcessTarget(RuntimeIntegrityHealthMonitor.HostAgentKind, "OMP.HostAgent", RuntimeIntegrityHealthMonitor.SelfHealthKey, 10),
                new RuntimeIntegrityProcessTarget(RuntimeIntegrityHealthMonitor.ServiceKind, "Service OMP.WorkerManager", "runtime:service:OMP.WorkerManager", 20)
            ]
        };
        var logger = new ListLogger<RuntimeIntegrityHealthMonitor>();
        var monitor = CreateMonitor(
            new FakeOmpHostArtifactRepository(),
            processProbe,
            new FakeSelfProbe(netCore),
            targets,
            logger);

        await monitor.RunAsync(Guid.NewGuid(), CancellationToken.None);
        await monitor.RunAsync(Guid.NewGuid(), CancellationToken.None);
        Assert.Equal(1, logger.Entries.Count(entry => entry.Level == LogLevel.Error));
        Assert.Equal(0, logger.Entries.Count(entry => entry.Level == LogLevel.Information));

        serviceResult = ServiceProcessRuntimeProbeResult.Healthy(@"C:\dotnet\shared\Microsoft.NETCore.App\10.0.1");
        await monitor.RunAsync(Guid.NewGuid(), CancellationToken.None);
        await monitor.RunAsync(Guid.NewGuid(), CancellationToken.None);
        Assert.Equal(1, logger.Entries.Count(entry => entry.Level == LogLevel.Error));
        var recovered = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Information);
        Assert.Contains("Service OMP.WorkerManager", recovered.Message, StringComparison.Ordinal);
        Assert.Contains("recovered", recovered.Message, StringComparison.OrdinalIgnoreCase);

        serviceResult = ServiceProcessRuntimeProbeResult.Incomplete(
            @"C:\dotnet\shared\Microsoft.NETCore.App\10.0.1",
            "Microsoft.NETCore.App directory 'C:\\dotnet\\shared\\Microsoft.NETCore.App\\10.0.1' is incomplete: 1 of 2 runtime files are missing (first: System.Runtime.dll).");
        await monitor.RunAsync(Guid.NewGuid(), CancellationToken.None);
        Assert.Equal(2, logger.Entries.Count(entry => entry.Level == LogLevel.Error));
        var incompleteError = logger.Entries.Last(entry => entry.Level == LogLevel.Error);
        Assert.Contains("10.0.1", incompleteError.Message, StringComparison.Ordinal);
        Assert.Contains("System.Runtime.dll", incompleteError.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnhealthyToUnknown_LogsNoLongerInspectableInsteadOfRecovered()
    {
        // A process that goes from Unhealthy to Unknown did not recover; it
        // can no longer be inspected at all. The transition must be logged as
        // "no longer inspectable", still exactly once, and never as recovered.
        var netCore = RuntimeIntegrityTestSupport.CreateFrameworkDirectory(_root, "Microsoft.NETCore.App", "10.0.1");
        var missingDirectory = Path.Combine(
            _root, "shared", "Microsoft.NETCore.App", "10.0.0");
        var serviceProbe = ServiceProcessRuntimeProbeResult.Missing(missingDirectory);
        var targets = new FakeTargetProvider
        {
            Targets =
            [
                new RuntimeIntegrityProcessTarget(RuntimeIntegrityHealthMonitor.HostAgentKind, "OMP.HostAgent", RuntimeIntegrityHealthMonitor.SelfHealthKey, 10),
                new RuntimeIntegrityProcessTarget(RuntimeIntegrityHealthMonitor.ServiceKind, "Service OMP.WorkerManager", "runtime:service:OMP.WorkerManager", 20)
            ]
        };
        var logger = new ListLogger<RuntimeIntegrityHealthMonitor>();
        var monitor = CreateMonitor(
            new FakeOmpHostArtifactRepository(),
            new FakeServiceProcessRuntimeProbe(_ => serviceProbe),
            new FakeSelfProbe(netCore),
            targets,
            logger);

        await monitor.RunAsync(Guid.NewGuid(), CancellationToken.None);
        Assert.Equal(1, logger.Entries.Count(entry => entry.Level == LogLevel.Error));

        serviceProbe = ServiceProcessRuntimeProbeResult.Unknown();
        await monitor.RunAsync(Guid.NewGuid(), CancellationToken.None);
        await monitor.RunAsync(Guid.NewGuid(), CancellationToken.None);

        var information = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Information);
        Assert.Contains("Service OMP.WorkerManager", information.Message, StringComparison.Ordinal);
        Assert.Contains("no longer inspectable", information.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("recovered", information.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, logger.Entries.Count(entry => entry.Level == LogLevel.Error));
    }

    [Fact]
    public async Task InconclusiveProcessInspection_StaysUnknownAndNeverLogsUnhealthy()
    {
        var netCore = RuntimeIntegrityTestSupport.CreateFrameworkDirectory(_root, "Microsoft.NETCore.App", "10.0.1");
        var repository = new FakeOmpHostArtifactRepository();
        var processProbe = new FakeServiceProcessRuntimeProbe(_ => throw new UnauthorizedAccessException("access denied"));
        var targets = new FakeTargetProvider
        {
            Targets =
            [
                new RuntimeIntegrityProcessTarget(RuntimeIntegrityHealthMonitor.HostAgentKind, "OMP.HostAgent", RuntimeIntegrityHealthMonitor.SelfHealthKey, 10),
                new RuntimeIntegrityProcessTarget(RuntimeIntegrityHealthMonitor.WorkerKind, "Worker w1", "runtime:worker:w1", 20)
            ]
        };
        var logger = new ListLogger<RuntimeIntegrityHealthMonitor>();
        var monitor = CreateMonitor(
            repository,
            processProbe,
            new FakeSelfProbe(netCore),
            targets,
            logger);

        var states = await monitor.RunAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.Equal(RuntimeIntegrityState.Healthy, states[0].State);
        Assert.Equal(RuntimeIntegrityState.Unknown, states[1].State);
        Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
        Assert.Equal(
            WebAppHealthStatuses.Unknown,
            repository.UpsertedWebAppHealthStates.Last().Probe.Status);
    }

    [Fact]
    public async Task VanishedProcess_StaleRuntimeRowIsRemovedWhileOtherRowsAreKept()
    {
        // A runtime row whose process no longer exists must not stay Unhealthy
        // forever: at the end of each round the monitor removes this host's
        // runtime:* rows that no target produced, while non-runtime rows and
        // other hosts' rows are never touched.
        var netCore = RuntimeIntegrityTestSupport.CreateFrameworkDirectory(_root, "Microsoft.NETCore.App", "10.0.1");
        var hostId = Guid.NewGuid();
        var otherHostId = Guid.NewGuid();
        var repository = new FakeOmpHostArtifactRepository();
        repository.UpsertedWebAppHealthStates.Add((hostId, new WebAppHealthProbeResult
        {
            HealthKey = "runtime:service:Retired",
            Status = WebAppHealthStatuses.Unhealthy
        }));
        repository.UpsertedWebAppHealthStates.Add((hostId, new WebAppHealthProbeResult
        {
            HealthKey = "portal",
            Status = WebAppHealthStatuses.Healthy
        }));
        repository.UpsertedWebAppHealthStates.Add((otherHostId, new WebAppHealthProbeResult
        {
            HealthKey = "runtime:service:Retired",
            Status = WebAppHealthStatuses.Unhealthy
        }));

        var targets = new FakeTargetProvider
        {
            Targets =
            [
                new RuntimeIntegrityProcessTarget(RuntimeIntegrityHealthMonitor.HostAgentKind, "OMP.HostAgent", RuntimeIntegrityHealthMonitor.SelfHealthKey, 10),
                new RuntimeIntegrityProcessTarget(RuntimeIntegrityHealthMonitor.ServiceKind, "Service OMP.WorkerManager", "runtime:service:OMP.WorkerManager", 20)
            ]
        };
        var monitor = CreateMonitor(
            repository,
            new FakeServiceProcessRuntimeProbe(_ => ServiceProcessRuntimeProbeResult.Unknown()),
            new FakeSelfProbe(netCore),
            targets,
            new ListLogger<RuntimeIntegrityHealthMonitor>());

        var states = await monitor.RunAsync(hostId, CancellationToken.None);

        Assert.Equal(2, states.Count);
        var deleted = Assert.Single(repository.DeletedStaleRuntimeHealthKeys);
        Assert.Equal(hostId, deleted.HostId);
        Assert.Equal("runtime:service:Retired", deleted.HealthKey);
        Assert.DoesNotContain(
            repository.UpsertedWebAppHealthStates,
            entry => entry.HostId == hostId && entry.Probe.HealthKey == "runtime:service:Retired");
        Assert.Contains(
            repository.UpsertedWebAppHealthStates,
            entry => entry.HostId == hostId && entry.Probe.HealthKey == "portal");
        Assert.Contains(
            repository.UpsertedWebAppHealthStates,
            entry => entry.HostId == otherHostId && entry.Probe.HealthKey == "runtime:service:Retired");
        Assert.Contains(
            repository.UpsertedWebAppHealthStates,
            entry => entry.HostId == hostId && entry.Probe.HealthKey == "runtime:service:OMP.WorkerManager");
    }

    [Fact]
    public async Task FailedServiceEnumeration_KeepsServiceRowsWhileRemovingVanishedWorkerRow()
    {
        // A failed managed-service enumeration is incomplete: every
        // runtime:service:* row is kept, while a vanished worker row is still
        // removed because the worker category was complete.
        var netCore = RuntimeIntegrityTestSupport.CreateFrameworkDirectory(_root, "Microsoft.NETCore.App", "10.0.1");
        var hostId = Guid.NewGuid();
        var otherHostId = Guid.NewGuid();
        var repository = new FakeOmpHostArtifactRepository();
        repository.UpsertedWebAppHealthStates.Add((hostId, new WebAppHealthProbeResult
        {
            HealthKey = "runtime:service:OldService",
            Status = WebAppHealthStatuses.Unhealthy
        }));
        repository.UpsertedWebAppHealthStates.Add((hostId, new WebAppHealthProbeResult
        {
            HealthKey = "runtime:worker:OldWorker",
            Status = WebAppHealthStatuses.Unhealthy
        }));
        repository.UpsertedWebAppHealthStates.Add((hostId, new WebAppHealthProbeResult
        {
            HealthKey = "portal",
            Status = WebAppHealthStatuses.Healthy
        }));
        repository.UpsertedWebAppHealthStates.Add((otherHostId, new WebAppHealthProbeResult
        {
            HealthKey = "runtime:service:OldService",
            Status = WebAppHealthStatuses.Unhealthy
        }));

        var targets = new FakeTargetProvider
        {
            Targets =
            [
                new RuntimeIntegrityProcessTarget(RuntimeIntegrityHealthMonitor.HostAgentKind, "OMP.HostAgent", RuntimeIntegrityHealthMonitor.SelfHealthKey, 10),
                new RuntimeIntegrityProcessTarget(RuntimeIntegrityHealthMonitor.WorkerKind, "Worker w1", "runtime:worker:w1", 30)
            ],
            ManagedServicesComplete = false
        };
        var monitor = CreateMonitor(
            repository,
            new FakeServiceProcessRuntimeProbe(_ => ServiceProcessRuntimeProbeResult.Unknown()),
            new FakeSelfProbe(netCore),
            targets,
            new ListLogger<RuntimeIntegrityHealthMonitor>());

        await monitor.RunAsync(hostId, CancellationToken.None);

        var deleted = Assert.Single(repository.DeletedStaleRuntimeHealthKeys);
        Assert.Equal(hostId, deleted.HostId);
        Assert.Equal("runtime:worker:OldWorker", deleted.HealthKey);
        Assert.DoesNotContain(
            repository.UpsertedWebAppHealthStates,
            entry => entry.HostId == hostId && entry.Probe.HealthKey == "runtime:worker:OldWorker");
        Assert.Contains(
            repository.UpsertedWebAppHealthStates,
            entry => entry.HostId == hostId && entry.Probe.HealthKey == "runtime:service:OldService");
        Assert.Contains(
            repository.UpsertedWebAppHealthStates,
            entry => entry.HostId == hostId && entry.Probe.HealthKey == "portal");
        Assert.Contains(
            repository.UpsertedWebAppHealthStates,
            entry => entry.HostId == otherHostId && entry.Probe.HealthKey == "runtime:service:OldService");
    }

    [Fact]
    public async Task RetainedServiceKey_KeepsThatRowWithoutProbingIt()
    {
        // A key the provider could not resolve this round (for example a
        // transient service-control failure) counts as observed: its row is
        // kept and no probe result is written for it, while a vanished worker
        // row under a complete category is still removed.
        var netCore = RuntimeIntegrityTestSupport.CreateFrameworkDirectory(_root, "Microsoft.NETCore.App", "10.0.1");
        var hostId = Guid.NewGuid();
        var repository = new FakeOmpHostArtifactRepository();
        repository.UpsertedWebAppHealthStates.Add((hostId, new WebAppHealthProbeResult
        {
            HealthKey = "runtime:service:Flaky",
            Status = WebAppHealthStatuses.Unhealthy
        }));
        repository.UpsertedWebAppHealthStates.Add((hostId, new WebAppHealthProbeResult
        {
            HealthKey = "runtime:worker:OldWorker",
            Status = WebAppHealthStatuses.Unhealthy
        }));
        var storedBeforeRound = repository.UpsertedWebAppHealthStates.Count;

        var targets = new FakeTargetProvider
        {
            Targets =
            [
                new RuntimeIntegrityProcessTarget(RuntimeIntegrityHealthMonitor.HostAgentKind, "OMP.HostAgent", RuntimeIntegrityHealthMonitor.SelfHealthKey, 10)
            ],
            RetainedHealthKeys = ["runtime:service:Flaky"]
        };
        var monitor = CreateMonitor(
            repository,
            new FakeServiceProcessRuntimeProbe(_ => ServiceProcessRuntimeProbeResult.Unknown()),
            new FakeSelfProbe(netCore),
            targets,
            new ListLogger<RuntimeIntegrityHealthMonitor>());

        await monitor.RunAsync(hostId, CancellationToken.None);

        var deleted = Assert.Single(repository.DeletedStaleRuntimeHealthKeys);
        Assert.Equal("runtime:worker:OldWorker", deleted.HealthKey);
        Assert.Contains(
            repository.UpsertedWebAppHealthStates,
            entry => entry.HostId == hostId && entry.Probe.HealthKey == "runtime:service:Flaky");
        Assert.DoesNotContain(
            repository.UpsertedWebAppHealthStates.Skip(storedBeforeRound),
            entry => entry.Probe.HealthKey == "runtime:service:Flaky");
    }

    [Fact]
    public async Task NoCompleteCategory_DeletesNothing()
    {
        // With no complete category there are no cleanup prefixes, so the
        // round must not delete anything.
        var netCore = RuntimeIntegrityTestSupport.CreateFrameworkDirectory(_root, "Microsoft.NETCore.App", "10.0.1");
        var hostId = Guid.NewGuid();
        var repository = new FakeOmpHostArtifactRepository();
        repository.UpsertedWebAppHealthStates.Add((hostId, new WebAppHealthProbeResult
        {
            HealthKey = "runtime:service:OldService",
            Status = WebAppHealthStatuses.Unhealthy
        }));
        repository.UpsertedWebAppHealthStates.Add((hostId, new WebAppHealthProbeResult
        {
            HealthKey = "runtime:worker:OldWorker",
            Status = WebAppHealthStatuses.Unhealthy
        }));

        var targets = new FakeTargetProvider
        {
            Targets =
            [
                new RuntimeIntegrityProcessTarget(RuntimeIntegrityHealthMonitor.HostAgentKind, "OMP.HostAgent", RuntimeIntegrityHealthMonitor.SelfHealthKey, 10)
            ],
            ManagedServicesComplete = false,
            WorkerManagerServicesComplete = false,
            WorkerProcessesComplete = false
        };
        var monitor = CreateMonitor(
            repository,
            new FakeServiceProcessRuntimeProbe(_ => ServiceProcessRuntimeProbeResult.Unknown()),
            new FakeSelfProbe(netCore),
            targets,
            new ListLogger<RuntimeIntegrityHealthMonitor>());

        await monitor.RunAsync(hostId, CancellationToken.None);

        Assert.Empty(repository.DeletedStaleRuntimeHealthKeys);
        Assert.Contains(
            repository.UpsertedWebAppHealthStates,
            entry => entry.HostId == hostId && entry.Probe.HealthKey == "runtime:service:OldService");
        Assert.Contains(
            repository.UpsertedWebAppHealthStates,
            entry => entry.HostId == hostId && entry.Probe.HealthKey == "runtime:worker:OldWorker");
    }

    [Fact]
    public async Task DeleteStale_EmptyPrefixes_ReturnsZeroAndKeepsRows()
    {
        // An empty prefix set means "delete all" is not bounded, so the
        // repository must return 0 without touching the database.
        var repository = new FakeOmpHostArtifactRepository();
        var hostId = Guid.NewGuid();
        repository.UpsertedWebAppHealthStates.Add((hostId, new WebAppHealthProbeResult
        {
            HealthKey = "runtime:service:OldService",
            Status = WebAppHealthStatuses.Unhealthy
        }));

        var removed = await repository.DeleteStaleRuntimeHealthStatesAsync(
            hostId,
            [],
            [],
            CancellationToken.None);

        Assert.Equal(0, removed);
        Assert.Empty(repository.DeletedStaleRuntimeHealthKeys);
        Assert.Contains(
            repository.UpsertedWebAppHealthStates,
            entry => entry.HostId == hostId && entry.Probe.HealthKey == "runtime:service:OldService");
    }

    [Fact]
    public async Task DeleteStale_EmptyObservedSetWithPrefixes_RemovesOnlyUnobservedPrefixedRows()
    {
        // An empty observed set is only meaningful together with prefixes,
        // which bound the delete to the complete categories.
        var repository = new FakeOmpHostArtifactRepository();
        var hostId = Guid.NewGuid();
        repository.UpsertedWebAppHealthStates.Add((hostId, new WebAppHealthProbeResult
        {
            HealthKey = "runtime:service:OldService",
            Status = WebAppHealthStatuses.Unhealthy
        }));
        repository.UpsertedWebAppHealthStates.Add((hostId, new WebAppHealthProbeResult
        {
            HealthKey = "runtime:worker:OldWorker",
            Status = WebAppHealthStatuses.Unhealthy
        }));
        repository.UpsertedWebAppHealthStates.Add((hostId, new WebAppHealthProbeResult
        {
            HealthKey = "portal",
            Status = WebAppHealthStatuses.Healthy
        }));

        var removed = await repository.DeleteStaleRuntimeHealthStatesAsync(
            hostId,
            [],
            [RuntimeProcessTargetProvider.RuntimeServiceHealthKeyPrefix],
            CancellationToken.None);

        Assert.Equal(1, removed);
        var deleted = Assert.Single(repository.DeletedStaleRuntimeHealthKeys);
        Assert.Equal("runtime:service:OldService", deleted.HealthKey);
        Assert.Contains(
            repository.UpsertedWebAppHealthStates,
            entry => entry.HostId == hostId && entry.Probe.HealthKey == "runtime:worker:OldWorker");
        Assert.Contains(
            repository.UpsertedWebAppHealthStates,
            entry => entry.HostId == hostId && entry.Probe.HealthKey == "portal");
    }

    [Fact]
    public async Task DeleteStale_EmptyPrefixes_DoesNotTouchTheDatabase()
    {
        // The guard returns before any connection is created: a factory that
        // throws on Create proves no database access happens.
        var repository = new OmpHostArtifactRepository(new ThrowingConnectionFactory());

        var removed = await repository.DeleteStaleRuntimeHealthStatesAsync(
            Guid.NewGuid(),
            ["runtime:service:OldService"],
            [],
            CancellationToken.None);

        Assert.Equal(0, removed);
    }

    [Fact]
    public async Task UnhealthyUnknownHealthy_LogsRecoveredOnce()
    {
        // A process that goes Unhealthy -> Unknown -> Healthy did recover; the
        // recovery must be logged once even though the previous state at the
        // healthy round is Unknown, not Unhealthy.
        var netCore = RuntimeIntegrityTestSupport.CreateFrameworkDirectory(_root, "Microsoft.NETCore.App", "10.0.1");
        var missingDirectory = Path.Combine(
            _root, "shared", "Microsoft.NETCore.App", "10.0.0");
        var serviceProbe = ServiceProcessRuntimeProbeResult.Missing(missingDirectory);
        var targets = new FakeTargetProvider
        {
            Targets =
            [
                new RuntimeIntegrityProcessTarget(RuntimeIntegrityHealthMonitor.HostAgentKind, "OMP.HostAgent", RuntimeIntegrityHealthMonitor.SelfHealthKey, 10),
                new RuntimeIntegrityProcessTarget(RuntimeIntegrityHealthMonitor.ServiceKind, "Service OMP.WorkerManager", "runtime:service:OMP.WorkerManager", 20)
            ]
        };
        var logger = new ListLogger<RuntimeIntegrityHealthMonitor>();
        var monitor = CreateMonitor(
            new FakeOmpHostArtifactRepository(),
            new FakeServiceProcessRuntimeProbe(_ => serviceProbe),
            new FakeSelfProbe(netCore),
            targets,
            logger);

        await monitor.RunAsync(Guid.NewGuid(), CancellationToken.None);
        Assert.Equal(1, logger.Entries.Count(entry => entry.Level == LogLevel.Error));

        serviceProbe = ServiceProcessRuntimeProbeResult.Unknown();
        await monitor.RunAsync(Guid.NewGuid(), CancellationToken.None);
        await monitor.RunAsync(Guid.NewGuid(), CancellationToken.None);
        Assert.Single(
            logger.Entries,
            entry => entry.Level == LogLevel.Information
                && entry.Message.Contains("no longer inspectable", StringComparison.OrdinalIgnoreCase));

        serviceProbe = ServiceProcessRuntimeProbeResult.Healthy(netCore);
        await monitor.RunAsync(Guid.NewGuid(), CancellationToken.None);
        await monitor.RunAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.Equal(1, logger.Entries.Count(entry => entry.Level == LogLevel.Error));
        var recovered = Assert.Single(
            logger.Entries,
            entry => entry.Level == LogLevel.Information
                && entry.Message.Contains("recovered", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("Service OMP.WorkerManager", recovered.Message, StringComparison.Ordinal);
        Assert.Single(
            logger.Entries,
            entry => entry.Level == LogLevel.Information
                && entry.Message.Contains("no longer inspectable", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task DuplicateHealthKeys_AreEvaluatedOncePerRound()
    {
        var netCore = RuntimeIntegrityTestSupport.CreateFrameworkDirectory(_root, "Microsoft.NETCore.App", "10.0.1");
        var processProbe = new FakeServiceProcessRuntimeProbe(_ => ServiceProcessRuntimeProbeResult.Unknown());
        var targets = new FakeTargetProvider
        {
            Targets =
            [
                new RuntimeIntegrityProcessTarget(RuntimeIntegrityHealthMonitor.ServiceKind, "Service OMP.WorkerManager", "runtime:service:OMP.WorkerManager", 20),
                new RuntimeIntegrityProcessTarget(RuntimeIntegrityHealthMonitor.ServiceKind, "Service OMP.WorkerManager", "runtime:service:OMP.WorkerManager", 20)
            ]
        };
        var monitor = CreateMonitor(
            new FakeOmpHostArtifactRepository(),
            processProbe,
            new FakeSelfProbe(netCore),
            targets,
            new ListLogger<RuntimeIntegrityHealthMonitor>());

        var states = await monitor.RunAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.Single(states);
        Assert.Single(processProbe.ProcessIds);
    }

    private static RuntimeIntegrityHealthMonitor CreateMonitor(
        FakeOmpHostArtifactRepository repository,
        IServiceProcessRuntimeProbe processProbe,
        IRuntimeSelfIntegrityProbe selfProbe,
        IRuntimeProcessTargetProvider targets,
        ListLogger<RuntimeIntegrityHealthMonitor> logger)
        => new(
            repository,
            processProbe,
            selfProbe,
            targets,
            logger,
            new ManualTimeProvider(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero)));

    private sealed class ThrowingConnectionFactory : ISqlConnectionFactory
    {
        public string GetConnectionString() => throw new InvalidOperationException("The database must not be touched.");

        public SqlConnection Create() => throw new InvalidOperationException("The database must not be touched.");
    }

    private sealed class FakeTargetProvider : IRuntimeProcessTargetProvider
    {
        public IReadOnlyList<RuntimeIntegrityProcessTarget> Targets { get; set; } = [];

        public IReadOnlyList<string> RetainedHealthKeys { get; set; } = [];

        public bool ManagedServicesComplete { get; set; } = true;

        public bool WorkerManagerServicesComplete { get; set; } = true;

        public bool WorkerProcessesComplete { get; set; } = true;

        public Task<RuntimeIntegrityTargetSnapshot> GetTargetsAsync(CancellationToken cancellationToken)
            => Task.FromResult(
                new RuntimeIntegrityTargetSnapshot(
                    Targets,
                    RetainedHealthKeys,
                    ManagedServicesComplete,
                    WorkerManagerServicesComplete,
                    WorkerProcessesComplete));
    }

    private sealed class FakeSelfProbe(string? directory) : IRuntimeSelfIntegrityProbe
    {
        public string? ResolveNetCoreAppDirectory() => directory;
    }

    private sealed class FakeServiceProcessRuntimeProbe(
        Func<int, ServiceProcessRuntimeProbeResult> probe) : IServiceProcessRuntimeProbe
    {
        public List<int> ProcessIds { get; } = [];

        public ServiceProcessRuntimeProbeResult Probe(int processId)
        {
            ProcessIds.Add(processId);
            return probe(processId);
        }
    }
}
