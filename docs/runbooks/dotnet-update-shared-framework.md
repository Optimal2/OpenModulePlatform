# After a .NET or ASP.NET Core Hosting Bundle update

Use this runbook after installing, repairing, or updating the .NET runtime or
ASP.NET Core Hosting Bundle on a Windows host that runs framework-dependent OMP
processes. It covers Portal, Auth and other web apps that use the shared OMP
health endpoints, HostAgent, HostAgent-managed Windows services, and worker
processes.

For the lower-level runtime-directory watchdog, exact watchdog/reconcile log
lines, SCM recovery configuration, and a read-only process inspection script, see
[HostAgent or managed service runtime directory removed](hostagent-runtime-directory-removed.md).
For endpoint and hosting configuration, see
[Hosting OMP on Windows and IIS](../HOSTING_WINDOWS_IIS.md).

## Failure mode

A framework-dependent process resolves and loads assemblies from versioned
shared directories such as:

```text
<dotnet root>\shared\Microsoft.NETCore.App\10.0.x
<dotnet root>\shared\Microsoft.AspNetCore.App\10.0.x
```

An update can remove a directory, its `.deps.json` companion file, or individual
runtime files while an existing process still has other assemblies loaded. The
process may continue answering requests until it needs an assembly that is no
longer available. A Windows service can therefore report `Running`, and
`/health/live` can still return HTTP 200, while the process cannot safely serve
real traffic.

OMP treats both a missing loaded framework directory and an incomplete directory
as unhealthy. The integrity check reads the framework's `.deps.json` and verifies
that every listed runtime and native file still exists. It does not load new
assemblies.

A process restart makes the runtime resolver select an installed framework; it
does not restore deleted files. Do not work around this fault by pinning a
runtime, changing `RuntimeFrameworkVersion`, or changing `rollForward`. Repair or
install the supported hosting components through the normal maintenance process.
Self-contained deployments do not depend on these shared framework directories.

## How the fault is visible

### Web readiness

Portal and Auth expose anonymous endpoints:

- `/health/live` remains a process-liveness check and returns HTTP 200 when the
  process can answer. A 200 here does **not** prove runtime integrity.
- `/health/ready` returns HTTP 503 when the loaded `Microsoft.NETCore.App` or
  `Microsoft.AspNetCore.App` directory is missing or incomplete. The response
  reason names the framework, version directory, and either the missing companion
  file or the first missing runtime files and their count. Portal serializes this
  text as `error`; the shared endpoint used by Auth serializes it as `reason`.
- A complete framework and otherwise healthy application return HTTP 200 with
  `isHealthy: true`. Portal readiness also requires its normal database and
  schema checks.

Example unhealthy response text:

```text
Microsoft.NETCore.App directory '<dotnet root>\shared\Microsoft.NETCore.App\10.0.1' is incomplete: 1 of 2 runtime files are missing (first: System.Runtime.dll).
```

The scanner caches a result briefly. Allow the next readiness check after the
cache window before interpreting a response as a new disk observation.

### HostAgent health round and Host deployments

The existing HostAgent convergence cycle checks HostAgent itself, managed
service processes (including WorkerManager), and worker processes. It stores one
row per target in `omp.WebAppHealthStates` and shows the state, framework
directory/version, and message on the Portal **Host deployments** page:

| Target | Health key |
| --- | --- |
| HostAgent | `runtime:hostagent` |
| Managed service | `runtime:service:<service-name>` |
| Worker process | `runtime:worker:<worker-instance-key>` |

A missing or incomplete framework is `Unhealthy`. An inspection that cannot be
completed safely, such as an exited process or denied module enumeration, is
`Unknown`; it is not presented as proof of a runtime fault.

HostAgent writes one `Runtime integrity unhealthy` error when a process enters
the unhealthy state and one `Runtime integrity recovered` information event when
it recovers. A process that passes through `Unknown` on its way back to
`Healthy` still logs one recovery, and a process that goes from unhealthy to
no longer inspectable logs a separate `no longer inspectable` event instead of
a recovery. Repeated rounds in the same state do not create duplicate events.
Stale rows are cleaned up only within a fully enumerated category: a failed,
interrupted or capped service enumeration keeps every `runtime:service:*` row
(and likewise for workers), and a service whose process id cannot be read this
round keeps its row.
Normal HostAgent file logging is under the HostAgent installation directory:

```text
logs\OpenModulePlatform.HostAgent.WindowsService-<yyyy-MM-dd>.log
```

For the Portal, HostAgent also parses the `/health/ready` 503 reason. The normal
Portal health row on **Host deployments** contains the HTTP failure and framework
reason. Recycle and refusal actions are recorded in the same health view.

## What HostAgent does automatically

### Web application pool

When the **Portal's** readiness response contains a runtime-integrity failure,
HostAgent uses the existing IIS application-pool recycle path. This integrity
response is separate from the general `AutoRecycleAppPool` setting for other
readiness failures. The health round probes only the Portal, and only when
`HostAgent:DeployWebApps` and `HostAgent:PortalHealthCheck:Enabled` are on.

Auth and other web apps are not probed in the health round and are never
recycled automatically for this fault; a URL in `HostAgent:DeploymentHealthUrls`
is only checked when that app is deployed. Check their `/health/ready` directly
and recycle their application pools manually.

The recycle is bounded by all of these rules:

1. At most one successful recycle is recorded per uninterrupted unhealthy
   episode. A healthy readiness response ends the episode; a failed IIS call
   does not consume the attempt.
2. `PortalHealthCheck:AutoRecycleCooldownMinutes` (15 minutes by default) is
   respected across episodes.
3. An active deployment lock skips the recycle.
4. At least one complete `10.x` version of **both** `Microsoft.NETCore.App` and
   `Microsoft.AspNetCore.App` must exist under the dotnet root's `shared`
   directory. The root is `DOTNET_ROOT` when set, otherwise
   `%ProgramFiles%\dotnet`.
5. The installed candidates are checked with the same `.deps.json` completeness
   scan. An incomplete newest version does not hide a complete older `10.x`
   version.

If rule 4 fails, HostAgent does not recycle the pool. It records and displays:

```text
no complete .NET 10 framework on disk; recycle refused
```

After a complete pair has been installed or repaired, allow the next HostAgent
health round to run or request a new probe from the Portal operations surface.
A new recycle still remains subject to the cooldown and deployment lock.

### Windows services and workers

WP2 adds health reporting but **no new automatic Windows-service or worker
restart**. Only these existing recovery paths apply:

- **HostAgent itself:** after a healthy observation,
  `RuntimeDirectoryWatchdog` detects a removed runtime directory/core library,
  writes its dedicated error line, and exits with code `1`. Configured SCM
  recovery restarts the service; Sentinel supplies its existing stopped/failed
  HostAgent supervision. If the runtime is already absent at process startup,
  the watchdog waits instead of entering a crash loop. See the
  [runtime-directory runbook](hostagent-runtime-directory-removed.md#hostagent)
  for the exact limits.
- **Managed service apps, including WorkerManager:** the existing
  `ServiceAppDeploymentService` reconcile path stops and starts a managed service
  when its loaded `coreclr.dll` directory or file is missing. Runtime-missing
  restarts share the existing limit of three start attempts within 30 minutes;
  deployment stop markers suppress the automatic start. This path is specific to
  a missing runtime directory/core library. WP2's detection of a partly removed
  `.deps.json` or listed runtime file adds an unhealthy health row, not another
  restart mechanism.
- **Worker processes:** WP2 reports their state only. Restart remains with the
  existing owning-process/service recovery procedure.

Consequently, manual intervention is still required when an existing path does
not apply: for example, a fault in Auth or another web app than the Portal, an
incomplete managed-service framework whose `coreclr.dll` remains present, a
worker-only fault, a suppressed reconcile start, or a service that has exhausted
its restart ledger.

## Step-by-step checks after the update

1. **Confirm the installed shared frameworks on every affected host.** Run:

   ```powershell
   dotnet --list-runtimes
   ```

   Confirm that the intended `10.x` entries exist for both
   `Microsoft.NETCore.App` and `Microsoft.AspNetCore.App`. This command shows
   installed versions; OMP readiness and HostAgent health rows provide the
   additional on-disk completeness check.

2. **Check each web application directly.** Query every Portal/Auth instance,
   including each node behind a load balancer, so one healthy node cannot mask a
   broken peer. From PowerShell 7:

   ```powershell
   $ready = Invoke-WebRequest -Uri 'https://portal.example.com/health/ready' -SkipHttpErrorCheck
   $ready.StatusCode
   $ready.Content
   ```

   HTTP 503 with a framework reason means the loaded runtime is missing or
   incomplete. HTTP 503 with a database/schema error is a different readiness
   failure. HTTP 200 is expected only after both runtime integrity and the app's
   other readiness checks pass.

3. **Inspect Host deployments.** Review the normal Portal health row and the
   `runtime:hostagent`, `runtime:service:*`, and `runtime:worker:*` rows for every
   host. Record the named framework directory and missing files. Check the latest
   action for either a recycle or the explicit refusal message.

4. **Inspect the events.** Find the single unhealthy transition and any recovery
   event in the normal HostAgent log. For a HostAgent runtime watchdog exit or a
   managed-service missing-runtime restart, use the exact dedicated log lines and
   diagnostics in the
   [runtime-directory runbook](hostagent-runtime-directory-removed.md#exact-log-lines-and-locations).

5. **Repair missing prerequisites before restarting.** If no complete framework
   pair is available, repair or install the supported .NET/ASP.NET Core Hosting
   Bundle through the normal maintenance process. Do not repeatedly recycle or
   restart processes while the refusal persists.

6. **Use the existing recovery path, or restart manually when required.** Allow
   the bounded Portal app-pool recycle, HostAgent watchdog/SCM recovery, or
   managed service missing-runtime reconcile to complete. For cases listed above
   as manual, use the normal app-pool recycle or service/worker restart procedure
   only after confirming that a compatible complete runtime is installed. Do not
   change runtime roll-forward settings as a workaround.

## Verify recovery

- `/health/ready` returns HTTP 200 and `isHealthy: true` for each affected web
  app on every node. `/health/live` alone is not sufficient.
- The affected Host deployments rows become `Healthy`; the framework reason no
  longer appears as the current error. `Runtime integrity recovered` is logged
  only when the *same* process becomes healthy again, for example after the
  files were restored. A restarted HostAgent, service or worker has a new
  process ID and logs no recovery event, so use the health row as the proof.
  For the Portal, the event is `Web app readiness recovered after a .NET shared
  framework integrity failure`; HostAgent logs it only if it has not itself
  restarted since it saw the failure.
- The Portal app pool has at most one recorded recycle for the unhealthy episode, and a
  later failure inside the cooldown has not caused another recycle.
- HostAgent completes subsequent convergence/deployment rounds without new
  assembly-load errors. Managed services remain `Running`, and workers resume
  their normal reported activity.
- The read-only process inspection in the
  [runtime-directory runbook](hostagent-runtime-directory-removed.md#read-only-process-check)
  no longer identifies the restarted process. Remember that an inaccessible
  process is skipped by that script; correlate its result with the HostAgent
  health row rather than treating an empty result as proof on its own.
- If a service reached the three-attempt crash-loop threshold, verify that a
  later healthy reconcile clears the old diagnostic and that no manual-action
  warning remains active.
