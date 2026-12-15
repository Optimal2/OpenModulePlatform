using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Configuration;
using System.Data;
using System.Data.SqlClient;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Security;
using System.ServiceProcess;
using System.Threading;

namespace OpenModulePlatform.HostAgent.Sentinel
{
    internal static class Program
    {
        private static void Main() { ServiceBase.Run(new SentinelService()); }
    }

    internal sealed class SentinelService : ServiceBase
    {
        internal const string Identity = "OMP.HostAgent.Sentinel";
        private const int BootTimeWarningEventId = 11;
        private readonly ManualResetEvent stopping = new ManualResetEvent(false);
        private Thread worker;
        private readonly string stateFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "OMP", "HostAgentSentinel", "fault.state");

        public SentinelService() { ServiceName = Identity; AutoLog = false; }

        protected override void OnStart(string[] args)
        {
            // AutoLog is disabled: only the installer may register an event source.
            if (!EventLog.SourceExists(Identity) || EventLog.LogNameFromSourceName(Identity, ".") != "Application")
                throw new InvalidOperationException("Run Install-HostAgentSentinel.ps1 to register the Application event source.");
            stopping.Reset();
            worker = new Thread(Monitor) { IsBackground = true, Name = "HostAgent Sentinel" };
            worker.Start();
        }

        protected override void OnStop()
        {
            stopping.Set();
            if (worker != null && Thread.CurrentThread != worker && !worker.Join(TimeSpan.FromSeconds(20)))
                ExitCode = 200;
        }

        private void Monitor()
        {
            try
            {
                var settings = SentinelSettings.Read(ConfigurationManager.AppSettings);
                var connectionString = ValidateConnection(settings);
                var state = new SentinelState(File.Exists(stateFile), DateTime.UtcNow,
                    settings.StartupGraceSeconds, settings.FaultConfirmations);
                var recheckDelay = TimeSpan.FromSeconds(settings.FaultRecheckSeconds);
                var startGrace = TimeSpan.FromSeconds(Math.Max(settings.StartupGraceSeconds, settings.FaultRecheckSeconds));
                DateTime? bootUtc = null;
                var bootTimeWarningReported = false;
                StartAttemptLedger attempts = null;
                string attemptedAgent = null;
                bool recheckStart;
                do
                {
                    recheckStart = false;
                    var snapshots = ReadAgent(settings.ServiceNamePrefix);
                    var agent = snapshots.Count == 1 ? snapshots[0] : null;
                    if (settings.StartHostAgentAfterFailedStart && agent != null)
                    {
                        if (!string.Equals(attemptedAgent, agent.Name, StringComparison.OrdinalIgnoreCase)) attemptedAgent = null;
                        if (SentinelPolicy.EvaluateStartRecovery(agent, false, 0, attemptedAgent != null, settings)
                            == StartRecoveryAction.Recovered)
                        {
                            WriteEvent((int)StartRecoveryAction.Recovered, "HostAgent " + agent.Name + " is running after a start attempt.");
                            attemptedAgent = null;
                        }
                        if (attemptedAgent != null && agent.Status == "StartPending"
                            && DateTime.UtcNow - attempts.Get(agent.Name).LastUtc < startGrace)
                        {
                            recheckStart = true;
                            continue;
                        }
                        if (SentinelPolicy.IsStopped(agent))
                        {
                            bootUtc = bootUtc ?? SentinelBootTime.Read(ReadBootTime, warning =>
                            {
                                if (bootTimeWarningReported) return;
                                bootTimeWarningReported = true;
                                WriteEvent(BootTimeWarningEventId, warning);
                            });
                            if (bootUtc.HasValue && ReadFailedStartEvidence(agent.Name, bootUtc.Value))
                            {
                                if (attempts == null)
                                    attempts = new StartAttemptLedger(Path.ChangeExtension(stateFile, "start-attempts.state"), bootUtc.Value,
                                        settings.ServiceNamePrefix);
                                var prior = attempts.Get(agent.Name);
                                if (SentinelPolicy.EvaluateStartRecovery(agent, true, prior.Count, false, settings)
                                    == StartRecoveryAction.Attempt)
                                {
                                    recheckStart = true;
                                    if (DateTime.UtcNow - prior.LastUtc < recheckDelay) continue;
                                    var outcome = RequestStart(agent.Name, () => attempts.Reserve(agent.Name, DateTime.UtcNow));
                                    if (outcome != null)
                                    {
                                        attemptedAgent = agent.Name;
                                        WriteEvent((int)StartRecoveryAction.Attempt, "Start attempt " + (prior.Count + 1)
                                            + "/" + settings.StartAttempts + " for HostAgent " + agent.Name + ". " + outcome);
                                        continue;
                                    }
                                    snapshots = ReadAgent(settings.ServiceNamePrefix);
                                }
                            }
                        }
                    }
                    else
                    {
                        attemptedAgent = null;
                    }

                    var observation = SentinelPolicy.Evaluate(snapshots, settings.ServiceNamePrefix);
                    if (observation.EventId == 0 && settings.DatabaseEnabled)
                        observation = ReadDatabase(connectionString, settings.EffectiveHostKey, settings.HeartbeatStaleMinutes) ?? observation;
                    var events = state.Apply(observation, DateTime.UtcNow, settings.OkHeartbeatMinutes);
                    if (state.ReportedEventId == 100) attemptedAgent = null;
                    var stop = SentinelState.ShouldStop(state.ReportedEventId, settings.StopSelfWhenHostAgentDown);
                    if (state.Faulted && !File.Exists(stateFile)) File.WriteAllText(stateFile, state.ReportedEventId.ToString());
                    foreach (var eventId in events)
                        WriteEvent(eventId, (eventId == 1 ? "Recovered. " : "") + observation.Message + (stop
                            ? " Sentinel now stops with SCM exit code " + eventId + " so that the configured recovery"
                              + " restarts it; the System log (7023) renders that code as an unrelated Win32 text."
                            : ""));
                    if (!state.Faulted && File.Exists(stateFile)) File.Delete(stateFile);
                    if (stop)
                    {
                        // ServiceBase exposes the SCM Win32 exit code. Nonzero plus failureflag=1
                        // enables recovery for this orderly, intentional alarm stop.
                        ExitCode = state.ReportedEventId;
                        Stop();
                        return;
                    }
                } while (!stopping.WaitOne(state.Pending || recheckStart ? recheckDelay
                    : TimeSpan.FromSeconds(settings.PollIntervalSeconds)));
            }
            catch (Exception ex)
            {
                SentinelFaultHandler.Handle(
                    ex,
                    () => { if (!File.Exists(stateFile)) File.WriteAllText(stateFile, "200"); },
                    WriteEvent,
                    () => { ExitCode = 200; },
                    Stop);
            }
        }

        private static List<AgentSnapshot> ReadAgent(string serviceNamePrefix)
        {
            var snapshots = new List<AgentSnapshot>();
            foreach (var service in ServiceController.GetServices())
            {
                using (service)
                {
                    if (!SentinelPolicy.IsAgent(service.ServiceName, serviceNamePrefix)) continue;
                    var snapshot = new AgentSnapshot { Name = service.ServiceName, Status = "Unknown" };
                    snapshots.Add(snapshot);
                    try
                    {
                        snapshot.Status = service.Status.ToString();
                        if (service.Status != ServiceControllerStatus.Running) continue;
                        ReadAgentProcess(snapshot);
                        service.Refresh();
                        snapshot.Status = service.Status.ToString();
                    }
                    catch (ArgumentException) { snapshot.ProcessAlive = false; }
                    catch (InvalidOperationException) { snapshot.ProcessAlive = false; }
                    catch (Win32Exception) { snapshot.ProcessAlive = false; }
                }
            }
            return snapshots;
        }

        private static void ReadAgentProcess(AgentSnapshot snapshot)
        {
            using (var query = new ManagementObjectSearcher("SELECT ProcessId FROM Win32_Service WHERE Name='"
                + snapshot.Name + "'"))
            {
                query.Options.Timeout = TimeSpan.FromSeconds(5);
                using (var results = query.Get())
                foreach (ManagementObject row in results)
                using (row)
                {
                    var processId = Convert.ToInt32(row["ProcessId"]);
                    if (processId <= 0) continue;
                    using (var process = Process.GetProcessById(processId))
                    {
                        snapshot.StartedUtc = process.StartTime.ToUniversalTime();
                        snapshot.ProcessAlive = !process.HasExited;
                    }
                }
            }
        }

        private static DateTime? ReadBootTime()
        {
            using (var query = new ManagementObjectSearcher("SELECT LastBootUpTime FROM Win32_OperatingSystem"))
            {
                query.Options.Timeout = TimeSpan.FromSeconds(5);
                using (var results = query.Get())
                foreach (ManagementObject row in results)
                using (row)
                    return ManagementDateTimeConverter.ToDateTime((string)row["LastBootUpTime"]).ToUniversalTime();
            }
            return null;
        }

        private static bool ReadFailedStartEvidence(string serviceName, DateTime bootUtc)
        {
            try
            {
                using (var service = new ServiceController(serviceName))
                    return SentinelPolicy.HasFailedStart(serviceName, service.DisplayName, ReadScmRecords(bootUtc));
            }
            catch (Exception ex) when (ex is EventLogException || ex is UnauthorizedAccessException
                || ex is SecurityException || ex is InvalidOperationException || ex is Win32Exception)
            {
                // Without positive, readable SCM evidence, use the normal alarm path.
                return false;
            }
        }

        private static IEnumerable<(int EventId, string[] Insertions)> ReadScmRecords(DateTime bootUtc)
        {
            var query = new EventLogQuery("System", PathType.LogName,
                "*[System[Provider[@Name='Service Control Manager'] and "
                + "(EventID=7000 or EventID=7009 or EventID=7036 or EventID=7038 or EventID=7041) and "
                + "TimeCreated[@SystemTime >= '" + bootUtc.ToString("O", CultureInfo.InvariantCulture) + "']]]")
            {
                ReverseDirection = true
            };
            using (var reader = new EventLogReader(query))
            {
                EventRecord record;
                while ((record = reader.ReadEvent()) != null)
                using (record)
                    yield return (record.Id, record.Properties.Select(property => property.Value as string).ToArray());
            }
        }

        private string RequestStart(string serviceName, Action reserveAttempt)
        {
            using (var service = new ServiceController(serviceName))
            {
                // Recheck immediately before the request in case SCM or an operator has
                // already restarted HostAgent. A failed check never authorizes a start.
                try
                {
                    if (service.Status != ServiceControllerStatus.Stopped) return null;
                    var snapshot = new AgentSnapshot { Name = serviceName };
                    ReadAgentProcess(snapshot);
                    service.Refresh();
                    if (snapshot.ProcessAlive || service.Status != ServiceControllerStatus.Stopped) return null;
                }
                catch (Exception ex) when (ex is InvalidOperationException || ex is Win32Exception || ex is ArgumentException
                    || ex is ManagementException || ex is COMException || ex is UnauthorizedAccessException) { return null; }
                if (stopping.WaitOne(0)) return null;

                reserveAttempt();
                try
                {
                    service.Start();
                    return "SCM accepted the start request.";
                }
                catch (InvalidOperationException ex)
                {
                    var error = ex.InnerException as Win32Exception;
                    return error == null ? "SCM start request failed."
                        : "SCM start request failed with Win32 error " + error.NativeErrorCode + ".";
                }
                catch (Win32Exception ex)
                {
                    return "SCM start request failed with Win32 error " + ex.NativeErrorCode + ".";
                }
            }
        }

        private static string ValidateConnection(SentinelSettings settings)
        {
            if (!settings.DatabaseEnabled) return null;
            var builder = new SqlConnectionStringBuilder(settings.DatabaseConnectionString);
            if (!builder.IntegratedSecurity || builder.UserID.Length > 0 || builder.Password.Length > 0
                || builder.AttachDBFilename.Length > 0 || builder.UserInstance
                || builder.DataSource.Length == 0 || builder.InitialCatalog.Length == 0)
                throw new ArgumentException("Use an existing database with Integrated Security and no credentials.");
            builder.ConnectTimeout = 5;
            builder.ApplicationName = Identity;
            return builder.ConnectionString;
        }

        private static Observation ReadDatabase(string connectionString, string hostKey, int staleMinutes)
        {
            try
            {
                using (var connection = new SqlConnection(connectionString))
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = "SELECT LastSeenUtc FROM omp.Hosts WHERE HostKey = @hostKey";
                    command.CommandTimeout = 5;
                    command.Parameters.Add("@hostKey", SqlDbType.NVarChar, 200).Value = hostKey;
                    connection.Open();
                    var result = command.ExecuteScalar();
                    var lastSeen = result == null || result == DBNull.Value ? (DateTime?)null
                        : DateTime.SpecifyKind((DateTime)result, DateTimeKind.Utc);
                    return SentinelPolicy.DatabaseHeartbeat(lastSeen, DateTime.UtcNow, staleMinutes);
                }
            }
            catch (SqlException)
            {
                return new Observation(103, "HostAgent database heartbeat could not be read. Check SQL availability and Windows account permissions.");
            }
        }

        private static void WriteEvent(int eventId, string message)
        {
            // EventLog.WriteEntry can implicitly CREATE a missing source. The native writer
            // only opens a logging handle and never modifies source registration, even if
            // an operator removes the source after OnStart has checked it.
            using (var handle = RegisterEventSource(null, Identity))
            {
                if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
                var type = eventId >= 100 && eventId != (int)StartRecoveryAction.Attempt && eventId != (int)StartRecoveryAction.Recovered
                    ? EventLogEntryType.Error : EventLogEntryType.Information;
                if (eventId == BootTimeWarningEventId) type = EventLogEntryType.Warning;
                if (!ReportEvent(handle, (ushort)type, 0, (uint)eventId, IntPtr.Zero, 1, 0,
                    new[] { message }, IntPtr.Zero)) throw new Win32Exception(Marshal.GetLastWin32Error());
            }
        }

        private sealed class SafeEventSourceHandle : Microsoft.Win32.SafeHandles.SafeHandleZeroOrMinusOneIsInvalid
        {
            private SafeEventSourceHandle() : base(true) { }
            protected override bool ReleaseHandle() { return DeregisterEventSource(handle); }
        }

        // CodeQL cs/unmanaged-code: kept - opening an existing event source must not create registration.
        [DllImport("advapi32.dll", EntryPoint = "RegisterEventSourceW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeEventSourceHandle RegisterEventSource(
            [MarshalAs(UnmanagedType.LPWStr)] string server,
            [MarshalAs(UnmanagedType.LPWStr)] string source);
        // CodeQL cs/unmanaged-code: kept - native reporting preserves existing-source-only event logging behavior.
        [DllImport("advapi32.dll", EntryPoint = "ReportEventW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ReportEvent(SafeEventSourceHandle handle, ushort type, ushort category, uint eventId,
            IntPtr userSid, ushort stringCount, uint dataSize,
            [In, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr, SizeParamIndex = 5)] string[] strings,
            IntPtr rawData);
        // CodeQL cs/unmanaged-code: kept - an event-source handle requires its matching deregistration API.
        [DllImport("advapi32.dll", EntryPoint = "DeregisterEventSource", ExactSpelling = true, CharSet = CharSet.None)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeregisterEventSource(IntPtr handle);
    }
}
