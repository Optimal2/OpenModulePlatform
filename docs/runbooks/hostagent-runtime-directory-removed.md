# HostAgent or managed service runtime directory removed

Use this runbook when a framework-dependent HostAgent or HostAgent-managed
Windows service keeps running after a .NET hosting bundle update has removed
the `shared\Microsoft.NETCore.App\<version>` directory from which its process
started.

For the complete post-update workflow, including web readiness, Host deployments
health rows, the bounded app-pool recycle, and recovery verification, see
[After a .NET or ASP.NET Core Hosting Bundle update](dotnet-update-shared-framework.md).

## Fault and symptoms

Already loaded assemblies can keep the process alive after their runtime
directory has been deleted. Every assembly that has not yet been loaded then
fails to resolve. The resulting `FileNotFoundException` can have an empty
message. Examples include a reference to `'mscorlib, Version=2.0.0.0'` while
resolving IIS types, or `'System.IO.FileSystem.AccessControl'` during
HostAgent self-upgrade. Artifact deployment and self-upgrade can consequently
fail on every HostAgent cycle even though the Windows service still reports
`Running`.

A process restart makes .NET resolve its shared framework again; it does not
restore deleted runtime files. If no compatible installed runtime remains,
repair or reinstall the .NET hosting bundle through the normal platform
maintenance process before restarting the service. Do not work around the
fault by changing `RuntimeFrameworkVersion` or `rollForward`, or by pinning a
runtime version.

## Automatic recovery

### HostAgent

HostAgent checks the directory containing its loaded core library before every
convergence cycle and independently every 30 seconds. The directory must both
exist and still contain that library.

- After HostAgent has observed a healthy runtime, the first failed check writes
  one `ERROR` line and exits the process with code `1`. Repeated checks cannot
  write a stream of duplicate errors or request a second exit.
- The HostAgent installers and self-upgrade flow configure Windows Service
  Control Manager (SCM) recovery with a failure-counter reset period of 86400
  seconds (24 hours) and actions `restart/5000/restart/30000/none/0`: restart
  5 seconds after the first failure, 30 seconds after the second, and take no
  action on the third. The counter resets after 24 hours without a failure.
- If the runtime is already missing when a new process starts, the loop guard
  writes one `ERROR` line with `Waiting for the runtime to become available.`
  and does **not** exit. HostAgent waits instead of crash-looping. Once a check
  has seen a healthy runtime, a later removal follows the exit-and-restart path.

The recovery actions are applied when HostAgent is installed or reinstalled and
when self-upgrade prepares or validates a takeover service. An older existing
service may not have them until one of those supported flows runs.

### Managed service apps

On the already-applied reconcile path, HostAgent identifies the managed Windows
service process and inspects its loaded `coreclr.dll`. If that module's
directory or file no longer exists, HostAgent stops and starts the service.
An inconclusive process inspection is not treated as a missing runtime.

- Runtime-missing restarts and ordinary stopped-service starts share the same
  per-service attempt ledger: at most three start attempts within 30 minutes.
  The counter decays after 30 minutes since the last real attempt, and a
  healthy running observation clears it. After the threshold, reconcile logs a
  crash-loop warning and records a manual-intervention diagnostic instead of
  restarting on every cycle.
- `sc.exe start` exit code `1056` (`ERROR_SERVICE_ALREADY_RUNNING`) is accepted
  because another start request may have won the race. HostAgent still waits
  for the service to reach `Running`.
- A deployment runtime stop-marker suppresses this automatic start so reconcile
  does not fight an intentional deployment stop.

### HostAgent Sentinel

The Sentinel identifies versioned agents as
`<ServiceNamePrefix>.<major>.<minor>.<patch>`. Its `ServiceNamePrefix` appSetting
in `OpenModulePlatform.HostAgent.Sentinel.exe.config` defaults to
`OMP.HostAgent` and must equal `HostAgent:SelfUpgrade:ServiceNamePrefix` on the
same machine. A custom prefix such as `Contoso.HostAgent` therefore produces a
service name such as `Contoso.HostAgent.1.2.3`.

Set the prefix explicitly when installing or reinstalling the Sentinel with
`scripts/omp/Install-HostAgentSentinel.ps1 -ServiceNamePrefix`. An installed
Sentinel otherwise retains its current setting. If the prefixes differ, the
Sentinel does not recognize the versioned HostAgent service and cannot provide
its normal stopped/failed-start supervision.

## Exact log lines and locations

### HostAgent runtime watchdog

The watchdog writes synchronously to:

```text
<HostAgent installation directory>\logs\hostagent-runtime-error.log
```

Each line begins with a UTC timestamp and `ERROR`. The message template in
`RuntimeDirectoryWatchdog.cs` is exactly:

```text
HostAgent runtime directory '{missingDirectory}' is missing or no longer contains its core library. Running runtime: {_framework}. {action}
```

`{action}` is exactly one of:

```text
Requesting service restart.
Waiting for the runtime to become available.
```

The first value accompanies exit code `1`; the second is the startup loop
guard. This dedicated file is used because normal logging providers may
themselves require assemblies from the removed runtime.

### Managed service reconcile

The normal HostAgent NLog file target writes warnings to the following default
path, and warnings also go to `omp.SystemLog` when that target is configured:

```text
<HostAgent installation directory>\logs\OpenModulePlatform.HostAgent.WindowsService-<yyyy-MM-dd>.log
```

The restart message template in `ServiceAppDeploymentService.cs` is exactly:

```text
Service app reconcile detected a {RuntimeFault} and will restart the managed service. AppInstanceId={AppInstanceId}, ServiceName={ServiceName}, ProcessId={ProcessId}, RuntimeDirectory={RuntimeDirectory}, Reason={Reason}, Attempt={Attempt}
```

`{RuntimeFault}` is `missing .NET runtime directory` in this line. An incomplete
directory does not trigger a restart; it logs a separate warning that begins
`Service app reconcile detected an incomplete .NET runtime directory and will not restart the managed service.`

When the shared attempt ledger reaches its limit, the exact warning template
is:

```text
Service app reconcile will not restart a service because the crash-loop threshold has been reached. AppInstanceId={AppInstanceId}, ServiceName={ServiceName}, ProcessId={ProcessId}, Attempts={Attempts}, MissingRuntimeDirectory={MissingRuntimeDirectory}, Reason={Reason}
```

The accompanying persistent deployment diagnostic for the runtime fault is:

```text
Service '<serviceName>' has a missing .NET runtime directory and has exceeded the maximum number of restart attempts (3). Manual intervention required.
```

## Read-only process check

Run the following in an **elevated** PowerShell prompt. Elevation is needed to
enumerate modules for services running under other identities. The check only
reads process module paths and tests file-system paths; it does not stop,
start, restart, or reconfigure anything.

```powershell
$affected = foreach ($process in Get-Process) {
    try {
        $coreClrModules = @($process.Modules |
            Where-Object { $_.ModuleName -eq 'coreclr.dll' })
    }
    catch {
        # The process exited, access was denied, or modules are unavailable.
        continue
    }

    foreach ($module in $coreClrModules) {
        if ([string]::IsNullOrWhiteSpace($module.FileName)) {
            continue
        }

        $runtimeDirectory = Split-Path -Parent $module.FileName
        $coreLibraryPath = Join-Path $runtimeDirectory 'mscorlib.dll'
        $directoryExists = Test-Path -LiteralPath $runtimeDirectory -PathType Container
        $coreLibraryExists = Test-Path -LiteralPath $coreLibraryPath -PathType Leaf

        if (-not $directoryExists -or -not $coreLibraryExists) {
            [pscustomobject]@{
                ProcessName      = $process.ProcessName
                Id               = $process.Id
                RuntimeDirectory = $runtimeDirectory
                DirectoryExists  = $directoryExists
                CoreLibraryExists = $coreLibraryExists
            }
        }
    }
}

$affected | Format-Table -AutoSize
```

Each result identifies a process whose loaded `coreclr.dll` directory no longer
exists or no longer contains `mscorlib.dll`. Processes that cannot be inspected
are skipped, so an empty result alone does not prove that every service process
was accessible.

## Manual recovery when automation did not restart the service

1. Run the read-only process check and inspect the exact watchdog and reconcile
   log lines above. Confirm which service and runtime directory are affected.
2. From an elevated prompt, inspect the configured SCM recovery actions. Use
   the real service name; this example is neutral:

   ```powershell
   sc.exe qfailure Contoso.HostAgent.1.2.3
   ```

   For HostAgent, expect a 24-hour reset period and restarts after 5000 and
   30000 milliseconds, followed by no action. If those actions are absent, run
   the supported HostAgent installation/reinstallation or self-upgrade flow
   after the immediate incident is stable; do not assume an old service has
   the new recovery configuration.
3. Restart the affected service manually after confirming that a compatible
   shared runtime is installed. For example:

   ```powershell
   Restart-Service -Name 'Contoso.HostAgent.1.2.3'
   ```

   For a managed service app, use its resolved Windows service name instead.
   If restart fails because the runtime is unavailable, repair or reinstall the
   hosting bundle through the normal maintenance process and retry.
4. Verify that the service remains `Running`, that a new process no longer
   appears in the read-only check, and that HostAgent completes deployment and
   self-upgrade cycles without the previous assembly-load errors. For a managed
   service app, also verify that the crash-loop/manual-intervention warning
   clears on a later healthy reconcile.
