using System.Collections.Specialized;
using System.Reflection;
using System.Xml.Linq;
using OpenModulePlatform.HostAgent.Runtime.Services;
using OpenModulePlatform.HostAgent.Sentinel;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

public sealed class HostAgentSentinelTests
{
    private static readonly DateTime Now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private static AgentSnapshot Agent(string name = "OMP.HostAgent.1.2.3", string status = "Running", bool alive = true)
        => new() { Name = name, Status = status, ProcessAlive = alive, StartedUtc = Now.AddHours(-1) };

    [Theory]
    [InlineData("OMP.HostAgent.1.2.3", true)]
    [InlineData("omp.hostagent.10.20.300", true)]
    [InlineData("OMP.HostAgent.Sentinel", false)]
    [InlineData("OMP.HostAgent", false)]
    [InlineData("OMP.HostAgent.1.2.3.preview", false)]
    [InlineData("OMP.HostAgent.1.2.3\n", false)]
    [InlineData("Other.OMP.HostAgent.1.2.3", false)]
    [InlineData("OMP.HostAgent.1.2", false)]
    public void SelectionUsesOnlyVersionedServiceNames(string name, bool expected)
        => Assert.Equal(expected, SentinelPolicy.IsAgent(name));

    [Theory]
    [InlineData("Contoso.HostAgent.1.2.3", true)]
    [InlineData("contoso.hostagent.10.20.300", true)]
    [InlineData("Contoso.HostAgent.Sentinel", false)]
    [InlineData("Contoso.HostAgent", false)]
    [InlineData("Contoso.HostAgent.1.2.3.preview", false)]
    [InlineData("Contoso.HostAgent.1.2.3\n", false)]
    [InlineData("Other.Contoso.HostAgent.1.2.3", false)]
    [InlineData("Contoso.HostAgent.1.2", false)]
    [InlineData("ContosoXHostAgent.1.2.3", false)]
    [InlineData("OMP.HostAgent.1.2.3", false)]
    public void SelectionUsesConfiguredServiceNamePrefix(string name, bool expected)
        => Assert.Equal(expected, SentinelPolicy.IsAgent(name, "Contoso.HostAgent"));

    [Fact]
    public void EvaluationUsesConfiguredPrefixAndIgnoresOtherPrefixes()
    {
        var result = SentinelPolicy.Evaluate(
            [Agent("Contoso.HostAgent.1.2.3"), Agent("OMP.HostAgent.1.2.2", "Stopped", false)],
            "Contoso.HostAgent");

        Assert.Equal(0, result.EventId);
        Assert.Contains("Contoso.HostAgent.1.2.3", result.Message);
    }

    [Fact]
    public void ConfiguredServiceNamePrefixIsTrimmed()
    {
        var settings = SentinelSettings.Read(new NameValueCollection { { "ServiceNamePrefix", " Contoso.HostAgent " } });
        Assert.Equal("Contoso.HostAgent", settings.ServiceNamePrefix);
    }

    [Fact]
    public void MissingAgentIncludingSentinelOnlyProduces102()
    {
        Assert.Equal(102, SentinelPolicy.Evaluate([]).EventId);
        Assert.Equal(102, SentinelPolicy.Evaluate([Agent("OMP.HostAgent.Sentinel")]).EventId);
    }

    [Fact]
    public void SingleRunningAgentWithLiveProcessIsHealthy()
    {
        var result = SentinelPolicy.Evaluate([Agent(), Agent("OMP.HostAgent.Sentinel")]);
        Assert.Equal(0, result.EventId);
        Assert.Contains(Now.AddHours(-1).ToString("O"), result.Message);
    }

    [Theory]
    [InlineData("Stopped", false)]
    [InlineData("StartPending", true)]
    [InlineData("StopPending", true)]
    [InlineData("Running", false)]
    public void NonRunningOrDeadProcessProduces100(string status, bool alive)
        => Assert.Equal(100, SentinelPolicy.Evaluate([Agent(status: status, alive: alive)]).EventId);

    [Theory]
    [InlineData(3)]
    [InlineData(1)]
    public void FailedStartUsesConfiguredAttemptsThenAlarmsAndStops(int limit)
    {
        var settings = SentinelSettings.Read(new NameValueCollection { { "StartAttempts", limit.ToString() } });
        var agent = Agent(status: "Stopped", alive: false);
        var state = new SentinelState(false);

        for (var used = 0; used < limit; used++)
        {
            var decision = SentinelPolicy.EvaluateStartRecovery(agent, true, used, used > 0, settings);
            Assert.Equal(StartRecoveryAction.Attempt, decision);
            Assert.Equal(110, (int)decision);
            Assert.False(SentinelState.ShouldStop((int)decision, settings.StopSelfWhenHostAgentDown));
        }

        Assert.Equal(StartRecoveryAction.Monitor, SentinelPolicy.EvaluateStartRecovery(agent, true, limit, true, settings));
        Assert.Equal([100], state.Apply(SentinelPolicy.Evaluate([agent]), Now, 10));
        Assert.True(SentinelState.ShouldStop(state.ReportedEventId, settings.StopSelfWhenHostAgentDown));
    }

    [Fact]
    public void SuccessfulAttemptEmits111WithoutAnAlarmOrStop()
    {
        var settings = SentinelSettings.Read(new NameValueCollection());
        var stopped = Agent(status: "Stopped", alive: false);
        var running = Agent();
        var state = new SentinelState(false);

        Assert.Equal(StartRecoveryAction.Attempt, SentinelPolicy.EvaluateStartRecovery(stopped, true, 0, false, settings));
        var recovery = SentinelPolicy.EvaluateStartRecovery(running, false, 1, true, settings);
        Assert.Equal(StartRecoveryAction.Recovered, recovery);
        Assert.Equal(111, (int)recovery);
        Assert.Equal([10], state.Apply(SentinelPolicy.Evaluate([running]), Now, 10));
        Assert.False(SentinelState.ShouldStop(state.ReportedEventId, settings.StopSelfWhenHostAgentDown));
        Assert.Equal(StartRecoveryAction.Monitor, SentinelPolicy.EvaluateStartRecovery(running, false, 1, false, settings));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void OrderlyStopOrDisabledRecoveryUsesTheExistingAlarm(bool enabled, bool failedStart)
    {
        var settings = SentinelSettings.Read(new NameValueCollection { { "StartHostAgentAfterFailedStart", enabled.ToString() } });
        var agent = Agent(status: "Stopped", alive: false);
        var state = new SentinelState(false);

        Assert.Equal(StartRecoveryAction.Monitor, SentinelPolicy.EvaluateStartRecovery(agent, failedStart, 0, false, settings));
        var observation = SentinelPolicy.Evaluate([agent]);
        Assert.Equal("HostAgent OMP.HostAgent.1.2.3 status=Stopped; process alive=False.", observation.Message);
        Assert.Equal([100], state.Apply(observation, Now, 10));
        Assert.True(SentinelState.ShouldStop(state.ReportedEventId, settings.StopSelfWhenHostAgentDown));
    }

    [Theory]
    [InlineData("Stopped", true)]
    [InlineData("StartPending", false)]
    [InlineData("StopPending", false)]
    [InlineData("Running", false)]
    public void RetryRequiresStoppedServiceWithoutALiveProcess(string status, bool alive)
    {
        var settings = SentinelSettings.Read(new NameValueCollection());
        Assert.Equal(StartRecoveryAction.Monitor,
            SentinelPolicy.EvaluateStartRecovery(Agent(status: status, alive: alive), true, 0, false, settings));
    }

    [Theory]
    [InlineData(7000, "omp.hostagent.1.2.3")]
    [InlineData(7009, "OMP HostAgent 1.2.3")]
    [InlineData(7038, "OMP HostAgent 1.2.3")]
    [InlineData(7041, "OMP.HostAgent.1.2.3")]
    public void ScmStartFailuresMatchServiceNameOrDisplayName(int eventId, string insertion)
    {
        string[] fields = eventId == 7009 ? ["30000", insertion] : [insertion];
        Assert.True(SentinelPolicy.HasFailedStart("OMP.HostAgent.1.2.3", "OMP HostAgent 1.2.3",
            [(7036, ["OMP HostAgent 1.2.30", "running"]), (eventId, fields)]));
        Assert.False(SentinelPolicy.HasFailedStart("OMP.HostAgent.1.2.3", "OMP HostAgent 1.2.3",
            [(eventId, eventId == 7009 ? [insertion, "Unrelated service"] : ["Unrelated service", insertion])]));
    }

    [Fact]
    public void LaterSuccessfulScmStartSupersedesFailedStart()
    {
        var stopped = Agent(status: "Stopped", alive: false);
        var failedStart = SentinelPolicy.HasFailedStart(stopped.Name, "OMP HostAgent 1.2.3",
            [(7036, ["OMP HostAgent 1.2.3", "running"]), (7000, [stopped.Name])]);

        Assert.False(failedStart);
        Assert.Equal(StartRecoveryAction.Monitor,
            SentinelPolicy.EvaluateStartRecovery(stopped, failedStart, 0, false, SentinelSettings.Read(new NameValueCollection())));
    }

    [Fact]
    public void UnavailableBootTimeReportsFailureAndAllowsMonitoringToContinue()
    {
        var warnings = new List<string>();
        var result = SentinelBootTime.Read(
            () => throw new UnauthorizedAccessException("sensitive exception details"),
            warnings.Add);

        Assert.Null(result);
        var warning = Assert.Single(warnings);
        Assert.Contains(nameof(UnauthorizedAccessException), warning);
        Assert.DoesNotContain("sensitive exception details", warning);
    }

    [Fact]
    public void UnavailableBootTimeStillReturnsNullWhenTheEventLogCannotBeWritten()
    {
        var warningAttempted = false;
        var result = SentinelBootTime.Read(
            () => throw new UnauthorizedAccessException(),
            _ =>
            {
                warningAttempted = true;
                throw new System.ComponentModel.Win32Exception();
            });

        Assert.True(warningAttempted);
        Assert.Null(result);
    }

    [Fact]
    public void StartBudgetSurvivesSentinelRestartAndResetsOnWindowsBoot()
    {
        var path = Path.Join(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".state");
        var boot = Now.AddMinutes(-5);
        var name = Agent().Name;
        var otherName = Agent("OMP.HostAgent.1.2.4").Name;
        try
        {
            var ledger = new StartAttemptLedger(path, boot);
            ledger.Reserve(name, Now.AddSeconds(-10));
            ledger.Reserve(otherName, Now);

            var restarted = new StartAttemptLedger(path, boot);
            Assert.Equal((1, Now.AddSeconds(-10)), restarted.Get(name));
            restarted.Reserve(name, Now);
            var nextRestart = new StartAttemptLedger(path, boot);
            Assert.Equal((2, Now), nextRestart.Get(name));
            Assert.Equal((1, Now), nextRestart.Get(otherName));

            var nextBoot = new StartAttemptLedger(path, Now.AddHours(1));
            Assert.Equal(0, nextBoot.Get(name).Count);
            nextBoot.Reserve(name, Now.AddHours(1));
            Assert.Equal((1, Now.AddHours(1)), new StartAttemptLedger(path, Now.AddHours(1)).Get(name));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void StartBudgetAcceptsConfiguredServiceNamePrefix()
    {
        var path = Path.Join(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".state");
        const string name = "Contoso.HostAgent.1.2.3";
        try
        {
            var ledger = new StartAttemptLedger(path, Now, "Contoso.HostAgent");
            ledger.Reserve(name, Now);

            var restarted = new StartAttemptLedger(path, Now, "Contoso.HostAgent");
            Assert.Equal((1, Now), restarted.Get(name));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void StartBudgetSkipsAndDropsEntriesFromPreviousServiceNamePrefix()
    {
        var path = Path.Join(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".state");
        const string oldName = "OMP.HostAgent.1.2.2";
        const string currentName = "Contoso.HostAgent.1.2.3";
        var previousAttempt = Now.AddSeconds(-20);
        try
        {
            File.WriteAllLines(path,
            [
                Now.Ticks.ToString(),
                oldName + " " + Now.AddSeconds(-30).Ticks,
                currentName + " " + previousAttempt.Ticks
            ]);

            var ledger = new StartAttemptLedger(path, Now, "Contoso.HostAgent");
            Assert.Equal(0, ledger.Get(oldName).Count);
            Assert.Equal((1, previousAttempt), ledger.Get(currentName));

            ledger.Reserve(currentName, Now);

            Assert.DoesNotContain(File.ReadLines(path),
                line => line.StartsWith("OMP.HostAgent.", StringComparison.OrdinalIgnoreCase));
            var reloaded = new StartAttemptLedger(path, Now, "Contoso.HostAgent");
            Assert.Equal(0, reloaded.Get(oldName).Count);
            Assert.Equal((2, Now), reloaded.Get(currentName));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void DuplicateIncludesStoppedOldServiceAndTakesPrecedence()
        => Assert.Equal(101, SentinelPolicy.Evaluate([Agent(), Agent("OMP.HostAgent.1.2.2", "Stopped", false)]).EventId);

    [Fact]
    public void RecoveryOccursExactlyOnceAndHeartbeatIsPeriodic()
    {
        var state = new SentinelState(false);
        var ok = SentinelPolicy.Evaluate([Agent()]);
        Assert.Equal([10], state.Apply(ok, Now, 10));
        Assert.Empty(state.Apply(ok, Now.AddMinutes(9), 10));
        Assert.Equal([10], state.Apply(ok, Now.AddMinutes(10), 10));
        Assert.Equal([100], state.Apply(new Observation(100, "down"), Now.AddMinutes(11), 10));
        Assert.Equal([100], state.Apply(new Observation(100, "down"), Now.AddMinutes(12), 10));
        Assert.True(state.Faulted);
        Assert.Equal([1, 10], state.Apply(ok, Now.AddMinutes(13), 10));
        Assert.False(state.Faulted);
        Assert.Empty(state.Apply(ok, Now.AddMinutes(14), 10));
    }

    [Fact]
    public void RestartRestoresFaultAndEmitsRecoveryOnlyOnce()
    {
        var state = new SentinelState(true);
        var ok = SentinelPolicy.Evaluate([Agent()]);
        Assert.Equal([1, 10], state.Apply(ok, Now, 10));
        Assert.Empty(state.Apply(ok, Now.AddSeconds(30), 10));
    }

    [Fact]
    public void FreshFaultIsHeldDuringStartupGraceAndClearedByOk()
    {
        var state = new SentinelState(false, Now, 120, 2);
        var down = new Observation(100, "down");
        Assert.Empty(state.Apply(down, Now.AddSeconds(5), 10));
        Assert.True(state.Pending);
        Assert.Equal(0, state.ReportedEventId);
        Assert.False(state.Faulted);
        Assert.Empty(state.Apply(down, Now.AddSeconds(15), 10));
        Assert.Empty(state.Apply(down, Now.AddSeconds(119), 10));
        Assert.False(state.Faulted);
        Assert.Equal([10], state.Apply(SentinelPolicy.Evaluate([Agent()]), Now.AddSeconds(30), 10));
        Assert.False(state.Pending);
        Assert.False(SentinelState.ShouldStop(state.ReportedEventId, true));
    }

    [Fact]
    public void PersistentFaultIsReportedWhenGraceExpires()
    {
        var state = new SentinelState(false, Now, 60, 2);
        var missing = new Observation(102, "missing");
        Assert.Empty(state.Apply(missing, Now.AddSeconds(10), 10));
        Assert.Empty(state.Apply(missing, Now.AddSeconds(50), 10));
        Assert.Equal([102], state.Apply(missing, Now.AddSeconds(60), 10));
        Assert.Equal(102, state.ReportedEventId);
        Assert.True(state.Faulted);
        Assert.False(state.Pending);
    }

    [Fact]
    public void FreshFaultNeedsConsecutiveAgreeingSamples()
    {
        var state = new SentinelState(false, Now, 0, 2);
        Assert.Empty(state.Apply(new Observation(100, "down"), Now, 10));
        Assert.True(state.Pending);
        // A different fault restarts the count: 100 then 102 is not a confirmation.
        Assert.Empty(state.Apply(new Observation(102, "missing"), Now.AddSeconds(10), 10));
        Assert.Equal([102], state.Apply(new Observation(102, "missing"), Now.AddSeconds(20), 10));
        Assert.True(SentinelState.ShouldStop(state.ReportedEventId, true));
        // Once reported, the fault repeats on every sample without further debounce.
        Assert.Equal([102], state.Apply(new Observation(102, "missing"), Now.AddSeconds(30), 10));
        Assert.Equal([1, 10], state.Apply(SentinelPolicy.Evaluate([Agent()]), Now.AddSeconds(40), 10));
        // After recovery a new fault is debounced again.
        Assert.Empty(state.Apply(new Observation(100, "down"), Now.AddSeconds(50), 10));
    }

    [Fact]
    public void FaultRestoredFromStateFileIsRepeatedImmediately()
    {
        var state = new SentinelState(true, Now, 120, 2);
        Assert.Equal([100], state.Apply(new Observation(100, "down"), Now, 10));
        Assert.Equal(100, state.ReportedEventId);
    }

    [Fact]
    public void LegacyConstructorReportsOnFirstSample()
    {
        var state = new SentinelState(false);
        Assert.Equal([100], state.Apply(new Observation(100, "down"), Now, 10));
    }

    [Theory]
    [InlineData(100, true)]
    [InlineData(102, true)]
    [InlineData(101, false)]
    [InlineData(103, false)]
    [InlineData(0, false)]
    public void OnlyMissingOrDownAgentStopsService(int id, bool expected)
    {
        Assert.Equal(expected, SentinelState.ShouldStop(id, true));
        Assert.False(SentinelState.ShouldStop(id, false));
    }

    [Fact]
    public void DatabaseHeartbeatBoundaryAndMissingRow()
    {
        Assert.Null(SentinelPolicy.DatabaseHeartbeat(Now.AddMinutes(-15), Now, 15));
        Assert.Equal(103, SentinelPolicy.DatabaseHeartbeat(Now.AddMinutes(-15).AddTicks(-1), Now, 15).EventId);
        Assert.Equal(103, SentinelPolicy.DatabaseHeartbeat(null, Now, 15).EventId);
    }

    [Fact]
    public void DefaultsMatchShippedConfiguration()
    {
        var values = new NameValueCollection();
        var document = XDocument.Load(Path.Join(AppContext.BaseDirectory, "Sentinel.config"));
        foreach (var add in document.Root!.Element("appSettings")!.Elements("add"))
            values.Add((string)add.Attribute("key")!, (string)add.Attribute("value")!);
        foreach (var config in new[] { SentinelSettings.Read(new NameValueCollection()), SentinelSettings.Read(values) })
        {
            Assert.Equal(30, config.PollIntervalSeconds);
            Assert.Equal(10, config.OkHeartbeatMinutes);
            Assert.Equal("OMP.HostAgent", config.ServiceNamePrefix);
            Assert.Equal(15, config.HeartbeatStaleMinutes);
            Assert.True(config.StopSelfWhenHostAgentDown);
            Assert.False(config.CheckDatabaseHeartbeat);
            Assert.False(config.DatabaseEnabled);
            Assert.Equal(string.Empty, config.HostKey);
            Assert.Equal(Environment.MachineName, config.EffectiveHostKey);
            Assert.Equal(120, config.StartupGraceSeconds);
            Assert.Equal(2, config.FaultConfirmations);
            Assert.Equal(10, config.FaultRecheckSeconds);
            Assert.True(config.StartHostAgentAfterFailedStart);
            Assert.Equal(3, config.StartAttempts);
        }
    }

    [Theory]
    [InlineData("PollIntervalSeconds", "0")]
    [InlineData("PollIntervalSeconds", "3601")]
    [InlineData("PollIntervalSeconds", "2147483648")]
    [InlineData("OkHeartbeatMinutes", "-1")]
    [InlineData("HeartbeatStaleMinutes", "no")]
    [InlineData("StartupGraceSeconds", "-1")]
    [InlineData("StartupGraceSeconds", "3601")]
    [InlineData("FaultConfirmations", "0")]
    [InlineData("FaultConfirmations", "11")]
    [InlineData("FaultRecheckSeconds", "0")]
    [InlineData("StartAttempts", "0")]
    [InlineData("ServiceNamePrefix", "")]
    [InlineData("ServiceNamePrefix", " ")]
    [InlineData("StartHostAgentAfterFailedStart", "1")]
    [InlineData("StopSelfWhenHostAgentDown", "1")]
    [InlineData("CheckDatabaseHeartbeat", "")]
    public void InvalidConfigurationIsRejected(string key, string value)
        => Assert.Throws<ArgumentException>(() => SentinelSettings.Read(new NameValueCollection { { key, value } }));

    [Fact]
    public void OverridesAndEmptyDatabaseConnectionAreHonored()
    {
        var values = new NameValueCollection
        {
            { "PollIntervalSeconds", "5" }, { "OkHeartbeatMinutes", "2" },
            { "HeartbeatStaleMinutes", "3" }, { "StopSelfWhenHostAgentDown", "false" },
            { "CheckDatabaseHeartbeat", "true" }, { "DatabaseConnectionString", " " },
            { "StartupGraceSeconds", "0" }, { "FaultConfirmations", "1" }, { "FaultRecheckSeconds", "1" }
        };
        var config = SentinelSettings.Read(values);
        Assert.Equal(5, config.PollIntervalSeconds);
        Assert.Equal(2, config.OkHeartbeatMinutes);
        Assert.Equal(3, config.HeartbeatStaleMinutes);
        Assert.Equal(0, config.StartupGraceSeconds);
        Assert.Equal(1, config.FaultConfirmations);
        Assert.Equal(1, config.FaultRecheckSeconds);
        Assert.False(config.StopSelfWhenHostAgentDown);
        Assert.False(config.DatabaseEnabled);
        values["DatabaseConnectionString"] = "Server=localhost;Database=example;Integrated Security=true";
        Assert.True(SentinelSettings.Read(values).DatabaseEnabled);
        values["HostKey"] = " app-host-01 ";
        Assert.Equal("app-host-01", SentinelSettings.Read(values).EffectiveHostKey);
    }

    [Theory]
    [InlineData(typeof(IOException), typeof(IOException))]
    [InlineData(typeof(IOException), typeof(UnauthorizedAccessException))]
    [InlineData(typeof(UnauthorizedAccessException), typeof(IOException))]
    [InlineData(typeof(UnauthorizedAccessException), typeof(UnauthorizedAccessException))]
    public void FaultHandlerReportsOriginalAndPersistenceFailureTypesWithoutSecrets(
        Type monitoringFailureType,
        Type persistenceFailureType)
    {
        var monitoringFailure = (Exception)Activator.CreateInstance(monitoringFailureType, "monitoring-private-detail")!;
        var persistenceFailure = (Exception)Activator.CreateInstance(persistenceFailureType, "persistence-private-detail")!;
        string? message = null;
        var eventId = 0;
        var exitCode = 0;
        var stopCalls = 0;

        SentinelFaultHandler.Handle(
            monitoringFailure,
            () => throw persistenceFailure,
            (id, text) => { eventId = id; message = text; },
            () => { exitCode = 200; },
            () => { stopCalls++; });

        Assert.Equal(200, eventId);
        Assert.Equal(200, exitCode);
        Assert.Equal(1, stopCalls);
        Assert.NotNull(message);
        Assert.Contains(monitoringFailureType.Name, message, StringComparison.Ordinal);
        Assert.Contains(persistenceFailureType.Name, message, StringComparison.Ordinal);
        Assert.Contains("restart fault restoration is unavailable", message, StringComparison.Ordinal);
        Assert.DoesNotContain("monitoring-private-detail", message, StringComparison.Ordinal);
        Assert.DoesNotContain("persistence-private-detail", message, StringComparison.Ordinal);
    }

    [Fact]
    public void FaultHandlerStopsWithExitCode200WhenEventReportingFails()
    {
        var reportingFailure = new InvalidOperationException("event-source-private-detail");
        var exitCode = 0;
        var stopCalls = 0;

        var thrown = Assert.Throws<InvalidOperationException>(() => SentinelFaultHandler.Handle(
            new IOException("monitoring-private-detail"),
            () => { },
            (_, _) => throw reportingFailure,
            () => { exitCode = 200; },
            () => { stopCalls++; }));

        Assert.Same(reportingFailure, thrown);
        Assert.Equal(200, exitCode);
        Assert.Equal(1, stopCalls);
    }

    [Theory]
    [InlineData("OMP.HostAgent.Sentinel", false)]
    [InlineData("omp.hostagent.sentinel", false)]
    [InlineData("OMP.HostAgent.0.3.262", true)]
    [InlineData("OMP.HostAgent", true)]
    public void UpgradeAndRetirementEnumerationNeverIncludesSentinel(string name, bool expected)
    {
        var method = typeof(HostAgentSelfUpgradeService).GetMethod("IsHostAgentServiceName", BindingFlags.Static | BindingFlags.NonPublic)!;
        Assert.Equal(expected, method.Invoke(null, [name, new[] { "OMP.HostAgent" }]));
    }
}
