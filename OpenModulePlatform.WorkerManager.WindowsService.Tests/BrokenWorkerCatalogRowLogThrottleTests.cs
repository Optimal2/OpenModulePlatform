// File: OpenModulePlatform.WorkerManager.WindowsService.Tests/BrokenWorkerCatalogRowLogThrottleTests.cs
using Microsoft.Extensions.Logging;
using OpenModulePlatform.TestSupport;
using OpenModulePlatform.WorkerManager.WindowsService.Models;
using OpenModulePlatform.WorkerManager.WindowsService.Services;

namespace OpenModulePlatform.WorkerManager.WindowsService.Tests;

/// <summary>
/// A broken worker catalog row must stay refused (never mapped) but must stop
/// spamming the log: one ERROR per (WorkerInstanceId, problem) episode, an hourly
/// repeat with the suppressed count while unchanged, and one INFO on recovery or
/// disappearance. The throttle below is the production helper the catalog calls,
/// driven here with a manual clock and a capturing logger.
/// </summary>
public sealed class BrokenWorkerCatalogRowLogThrottleTests
{
    private const string RuntimeKind = "windows-worker-plugin";
    private const string HostKey = "test-host";
    private const string AmbiguousProblem =
        "Worker placement is ambiguous: the role has multiple active enabled hosts (or none). Set WorkerInstances.HostId or AppInstances.HostId explicitly to prevent duplicate execution.";

    private static readonly Guid AppInstanceId = new("11111111-1111-1111-1111-111111111111");
    private static readonly Guid WorkerInstanceId = new("22222222-2222-2222-2222-222222222222");

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed record CapturedLog(LogLevel Level, string Message);

    private sealed class CapturingLogger : ILogger
    {
        public List<CapturedLog> Lines { get; } = new();

        IDisposable ILogger.BeginScope<TState>(TState state) => NullScope.Instance;

        bool ILogger.IsEnabled(LogLevel logLevel) => true;

        void ILogger.Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Lines.Add(new CapturedLog(logLevel, formatter(state, exception)));

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();

            public void Dispose()
            {
            }
        }
    }

    private static WorkerCatalogRow BrokenRow(Guid? workerInstanceId = null) => new()
    {
        AppInstanceId = AppInstanceId,
        WorkerInstanceId = workerInstanceId ?? WorkerInstanceId,
        WorkerInstanceKey = "test-worker",
        WorkerTypeKey = "test.worker",
        ArtifactId = 302,
        PackageType = "worker",
        InstallPath = @"C:\workers\test-worker",
        IsProvisionedFromHostArtifactCache = false,
        PluginRelativePath = "Test.Worker.dll",
        ConfigurationJson = null,
        ArtifactVersion = "0.3.128",
        RoleHostCount = 2
    };

    private static int ErrorCount(CapturingLogger logger) =>
        logger.Lines.Count(line => line.Level == LogLevel.Error);

    private static int InfoCount(CapturingLogger logger) =>
        logger.Lines.Count(line => line.Level == LogLevel.Information);

    [Fact]
    public void Two_hundred_forty_identical_reconciliations_emit_exactly_one_error()
    {
        // One host reconciles every 15 s: 240 passes cover one hour.
        var clock = new ManualTimeProvider();
        var logger = new CapturingLogger();
        var throttle = new BrokenWorkerCatalogRowLogThrottle(clock);
        var row = BrokenRow();

        for (var pass = 0; pass < 240; pass++)
        {
            throttle.ReportBrokenRow(logger, row, AmbiguousProblem, HostKey, RuntimeKind);
            throttle.ReportPassCompleted(logger, new HashSet<Guid> { row.WorkerInstanceId });
            clock.Advance(TimeSpan.FromSeconds(15));
        }

        Assert.Equal(1, ErrorCount(logger));
    }

    [Fact]
    public void After_one_hour_the_next_occurrence_repeats_the_error_with_the_suppressed_count()
    {
        var clock = new ManualTimeProvider();
        var logger = new CapturingLogger();
        var throttle = new BrokenWorkerCatalogRowLogThrottle(clock);
        var row = BrokenRow();

        for (var pass = 0; pass < 240; pass++)
        {
            throttle.ReportBrokenRow(logger, row, AmbiguousProblem, HostKey, RuntimeKind);
            throttle.ReportPassCompleted(logger, new HashSet<Guid> { row.WorkerInstanceId });
            clock.Advance(TimeSpan.FromSeconds(15));
        }

        Assert.Equal(1, ErrorCount(logger));

        clock.Advance(TimeSpan.FromSeconds(15));
        throttle.ReportBrokenRow(logger, row, AmbiguousProblem, HostKey, RuntimeKind);
        throttle.ReportPassCompleted(logger, new HashSet<Guid> { row.WorkerInstanceId });

        Assert.Equal(2, ErrorCount(logger));
        Assert.Contains("239", logger.Lines.Last(line => line.Level == LogLevel.Error).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_changed_problem_text_emits_a_new_error_immediately()
    {
        var clock = new ManualTimeProvider();
        var logger = new CapturingLogger();
        var throttle = new BrokenWorkerCatalogRowLogThrottle(clock);
        var row = BrokenRow();
        const string newProblem = "Artifact package type 'web' is incompatible with runtime kind 'windows-worker-plugin'.";

        for (var pass = 0; pass < 10; pass++)
        {
            throttle.ReportBrokenRow(logger, row, AmbiguousProblem, HostKey, RuntimeKind);
            throttle.ReportPassCompleted(logger, new HashSet<Guid> { row.WorkerInstanceId });
            clock.Advance(TimeSpan.FromSeconds(15));
        }

        throttle.ReportBrokenRow(logger, row, newProblem, HostKey, RuntimeKind);
        throttle.ReportPassCompleted(logger, new HashSet<Guid> { row.WorkerInstanceId });

        Assert.Equal(2, ErrorCount(logger));
        Assert.Contains(newProblem, logger.Lines.Last(line => line.Level == LogLevel.Error).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_recovered_row_emits_exactly_one_info_line()
    {
        var clock = new ManualTimeProvider();
        var logger = new CapturingLogger();
        var throttle = new BrokenWorkerCatalogRowLogThrottle(clock);
        var row = BrokenRow();

        throttle.ReportBrokenRow(logger, row, AmbiguousProblem, HostKey, RuntimeKind);
        throttle.ReportPassCompleted(logger, new HashSet<Guid> { row.WorkerInstanceId });
        Assert.Equal(1, ErrorCount(logger));

        // The row is healthy again: the pass reports no broken rows.
        throttle.ReportPassCompleted(logger, new HashSet<Guid>());
        throttle.ReportPassCompleted(logger, new HashSet<Guid>());

        Assert.Equal(1, InfoCount(logger));
        Assert.Contains(
            row.WorkerInstanceId.ToString(),
            logger.Lines.Single(line => line.Level == LogLevel.Information).Message,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_disappeared_row_emits_exactly_one_info_line()
    {
        var clock = new ManualTimeProvider();
        var logger = new CapturingLogger();
        var throttle = new BrokenWorkerCatalogRowLogThrottle(clock);
        var row = BrokenRow();
        var otherRow = BrokenRow(Guid.NewGuid());

        throttle.ReportBrokenRow(logger, row, AmbiguousProblem, HostKey, RuntimeKind);
        throttle.ReportPassCompleted(logger, new HashSet<Guid> { row.WorkerInstanceId });

        // The row is gone from the catalog; an unrelated broken row remains.
        throttle.ReportBrokenRow(logger, otherRow, AmbiguousProblem, HostKey, RuntimeKind);
        throttle.ReportPassCompleted(logger, new HashSet<Guid> { otherRow.WorkerInstanceId });
        throttle.ReportPassCompleted(logger, new HashSet<Guid> { otherRow.WorkerInstanceId });

        var infos = logger.Lines.Where(line => line.Level == LogLevel.Information).ToList();
        Assert.Single(infos);
        Assert.Contains(row.WorkerInstanceId.ToString(), infos[0].Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Recovered_rows_leave_no_state_behind()
    {
        var clock = new ManualTimeProvider();
        var logger = new CapturingLogger();
        var throttle = new BrokenWorkerCatalogRowLogThrottle(clock);

        var broken = new HashSet<Guid>();
        for (var i = 0; i < 3; i++)
        {
            var row = BrokenRow(Guid.NewGuid());
            broken.Add(row.WorkerInstanceId);
            throttle.ReportBrokenRow(logger, row, AmbiguousProblem, HostKey, RuntimeKind);
        }

        throttle.ReportPassCompleted(logger, broken);

        Assert.Equal(3, throttle.TrackedRowCount);

        throttle.ReportPassCompleted(logger, new HashSet<Guid>());

        Assert.Equal(0, throttle.TrackedRowCount);
    }

    [Fact]
    public void A_rebroken_row_after_recovery_emits_an_error_again()
    {
        var clock = new ManualTimeProvider();
        var logger = new CapturingLogger();
        var throttle = new BrokenWorkerCatalogRowLogThrottle(clock);
        var row = BrokenRow();

        throttle.ReportBrokenRow(logger, row, AmbiguousProblem, HostKey, RuntimeKind);
        throttle.ReportPassCompleted(logger, new HashSet<Guid> { row.WorkerInstanceId });
        throttle.ReportPassCompleted(logger, new HashSet<Guid>());
        Assert.Equal(1, InfoCount(logger));

        throttle.ReportBrokenRow(logger, row, AmbiguousProblem, HostKey, RuntimeKind);
        throttle.ReportPassCompleted(logger, new HashSet<Guid> { row.WorkerInstanceId });

        Assert.Equal(2, ErrorCount(logger));
        Assert.Equal(1, InfoCount(logger));
    }

    [Fact]
    public void The_catalog_routes_broken_rows_through_the_throttle_with_an_injectable_clock()
    {
        // Source guard for the wiring no unit test can drive without SQL Server:
        // the per-row ERROR must go through the throttle, and the throttle must
        // read time from an injected TimeProvider rather than DateTime.UtcNow.
        var catalog = OmpRepositoryFiles.ReadRepositoryTextFile(
            "OpenModulePlatform.WorkerManager.WindowsService", "Services", "OmpDatabaseWorkerInstanceCatalog.cs");
        var throttle = OmpRepositoryFiles.ReadRepositoryTextFile(
            "OpenModulePlatform.WorkerManager.WindowsService", "Services", "BrokenWorkerCatalogRowLogThrottle.cs");

        Assert.Contains("BrokenWorkerCatalogRowLogThrottle", catalog);
        Assert.Contains("ReportBrokenRow(", catalog);
        Assert.Contains("ReportPassCompleted(", catalog);
        Assert.Contains("TimeProvider", throttle);
        Assert.Contains("TimeProvider.System", throttle);
        Assert.DoesNotContain("DateTime.UtcNow", throttle);
        Assert.DoesNotContain("DateTimeOffset.UtcNow", throttle);
    }
}
