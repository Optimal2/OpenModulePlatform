# HostAgent-First Installation Package

This file is the authoritative HostAgent-first installation guide. Package
builders copy it to generated installer packages as `INSTALLATION.md`; do not
maintain separate long-form installer instructions in private package folders.

The HostAgent-first package is the preferred installation model for new OMP
environments. The package performs only the bootstrap work that cannot be done
by HostAgent itself:

1. Run the initial SQL setup and initialization scripts.
2. Prepare the central ArtifactStore with the package's component artifacts.
3. Install or update the HostAgent Windows service.
4. Start HostAgent so it can materialize templates, create/update the IIS site
   and app pools when configured, and deploy web apps, service apps, workers,
   and runtime configuration files from OMP metadata.

This keeps normal application deployment in the database/template model instead
of in one-off PowerShell installation logic.

**Installation is one-time work.** Once an environment is set up, routine change
is made with artifact packages, the Portal and HostAgent — not by running the
installer again. Re-running the installer is reserved for the deliberate cases
named further down (repair, a full reconfiguration pass, or uninstall), and it
is an operator decision each time, never a routine step and never an automated
one. Where neither a package nor the Portal can express the change, the
remaining path is manual SQL run by the operator, not an installer re-run.

## Windows service startup

The installer and HostAgent use **Automatic (Delayed Start)** for services
configured for automatic startup under custom accounts. LocalSystem
(including an empty account), LocalService, NetworkService and virtual
`NT SERVICE\<name>` accounts retain their existing start mode.
To retain immediate automatic startup, set
`hostAgent.useDelayedAutoStartForCustomAccounts` to `false` in the bootstrap
profile or `HostAgent:UseDelayedAutoStartForCustomAccounts` to `false` in
HostAgent's runtime settings. The manual HostAgent installer and example
service-app installer expose the same opt-out as
`-NoDelayedAutoStartForCustomAccounts`.

A domain service account can fail to log on when the machine cannot reach the
domain yet at boot. Service Control Manager (SCM) reports event 7000 for the
failed start and does not retry it. Windows service recovery actions apply
after a service has started, so they do not retry event 7000. Delayed startup
gives the machine more time to reach the domain.

## HostAgent Sentinel

HostAgent Sentinel provides the fixed Windows service name `OMP.HostAgent.Sentinel`
and display name `OMP HostAgent Sentinel`. Its executable stays in
`<OMP-root>\Services\HostAgentSentinel`; HostAgent upgrades do not rename it.
Sentinel has its own `omp-hostagent-sentinel` component version, independent of
`omp-hostagent-service`; the current number is the manifest entry in
`omp-components.json`, and the exe's file version is read from that entry at
build time. Its runtime dependencies are
**Windows + .NET Framework 4.8, nothing else**: no NuGet packages, modern .NET
runtime, PowerShell worker, OMP libraries or network dependency in the default mode.
The optional DB mode also needs an available OMP SQL database and Windows access.

**Upgrade HostAgent to 0.3.263 or later before installing Sentinel.** Earlier
HostAgent cleanup treats every `OMP.HostAgent.*` service as a HostAgent candidate
and can stop/delete Sentinel. The compatibility fix excludes the fixed Sentinel
identity from takeover and retirement. This is a one-time HostAgent prerequisite,
not a requirement to upgrade Sentinel alongside future HostAgent versions.

### Build and install

Build on Windows with the repository SDK and the .NET Framework 4.8 targeting
pack (also available on the Windows CI image):

```powershell
dotnet build OpenModulePlatform.HostAgent.Sentinel -c Release
& ".\scripts\omp\Install-HostAgentSentinel.ps1" -OmpRoot "<omp-root>"
```

For distribution, use the published payload: `publish-all.ps1` publishes the
Sentinel project as `net48` next to the other components, and
`package-hostagent-first.ps1` copies it into the installer package as
`payload/OpenModulePlatform.HostAgent.Sentinel.zip` (executable, `.exe.config`
and `Install-HostAgentSentinel.ps1`, which the project copies into its publish
output). The bootstrapper never installs it: the zip is not a manifest artifact,
so it does not appear in the bootstrap manifest or in desired state. Extract the
zip to a standalone folder on the target server and install with `-SourceDir`
pointing to that folder; no SDK is needed on the receiving machine.
Use this standalone installer, not a normal version-named HostAgent service-app
deployment. No module definition, desired-state registration, SQL migration or
universal-package import is needed for Sentinel itself.

To install on a target server, run the following on that server:

```powershell
& ".\Install-HostAgentSentinel.ps1" -SourceDir "." -OmpRoot "<omp-root>"
```

The script requests elevation when necessary, infers the root from exactly one
HostAgent when `-OmpRoot`/`OMP_ROOT`/`-InstallDir` is omitted, and installs as
LocalSystem with Automatic startup. LocalSystem avoids additional credentials
and can inspect SCM/WMI/processes. The installer restricts the executable/config
and state directories to LocalSystem and Administrators. It registers the
Application event source and verifies a fresh event 10 within two minutes.
An installed Sentinel retains its settings until you run the installer again.
On reinstall the script writes `-StartHostAgentAfterFailedStart` (default
`true`) and `-StartAttempts` (default `3`) to the installed configuration
while preserving the other settings. Uninstall removes the service and event
source and retains payload, configuration and state for inspection.

```powershell
& ".\Install-HostAgentSentinel.ps1" -Uninstall -OmpRoot "<omp-root>"
```

### Alarm contract and configuration

Alert when `OMP.HostAgent.Sentinel` is no longer Running. In the Application
log, alert on events 100–103 from source `OMP.HostAgent.Sentinel` and use event
200 to detect Sentinel monitoring failures. Use events 110 and 111 to trace
HostAgent start attempts and recovery. Event 11 (Warning) means Sentinel could
not read the Windows boot time, so it skips automatic HostAgent start recovery
and events 110/111 will not appear while it is present; monitoring itself
continues. Event 11 is written only on the start-recovery path (enabled
`StartHostAgentAfterFailedStart`, exactly one HostAgent service, and that
HostAgent stopped), so its absence does not prove WMI is healthy. When 11
appears, check that the WMI service `Winmgmt` is running,
that LocalSystem can query `Win32_OperatingSystem`, and that the WMI repository
and its permissions are healthy.

| ID | Level | Meaning and action |
| --- | --- | --- |
| 100 | Error | One HostAgent exists but is not Running, or its SCM/WMI process is not alive. Sentinel stops by default if HostAgent remains down after the configured start attempts. |
| 101 | Error | Multiple versioned HostAgent services, including stopped/orphaned ones. Sentinel keeps running; resolve the duplicate through normal HostAgent maintenance. |
| 102 | Error | No service matches the versioned HostAgent identity. Sentinel stops by default. |
| 103 | Error | Optional database heartbeat is stale/missing, or the query failed. Sentinel keeps running. |
| 110 | Information | Sentinel made a HostAgent start attempt. The message includes the attempt number and outcome. |
| 111 | Information | HostAgent recovered after a Sentinel start attempt. |
| 1 | Information | Recovered from a fault to healthy; emitted once per recovery, including after Sentinel restarts. |
| 10 | Information | Immediate healthy startup/recovery, then periodic OK; includes HostAgent name and process start time in UTC. |
| 11 | Warning | Sentinel could not read the Windows boot time (`ManagementException`, `COMException`, `UnauthorizedAccessException` or `ArgumentException` from the `Win32_OperatingSystem` query), written once per service run: "Sentinel could not read the Windows boot time (<exception type>). Automatic HostAgent start recovery requires a confirmed boot time." Without a confirmed boot time Sentinel skips automatic HostAgent start recovery, so events 110/111 will not appear. Written only on the start-recovery path (enabled `StartHostAgentAfterFailedStart`, exactly one HostAgent service, and that HostAgent stopped). Monitoring itself continues. Check that the WMI service `Winmgmt` is running, that LocalSystem can query `Win32_OperatingSystem`, and that the WMI repository and its permissions are healthy. |
| 200 | Error | Invalid configuration or inability to monitor (for example WMI/state-directory failure). Sentinel stops with code 200. |

`OpenModulePlatform.HostAgent.Sentinel.exe.config` accepts:

| Setting | Default | Range/behavior |
| --- | --- | --- |
| `ServiceNamePrefix` | `OMP.HostAgent` | Prefix of the versioned HostAgent service name; must not be empty and must match `HostAgent:SelfUpgrade:ServiceNamePrefix` on the machine. Set it with `Install-HostAgentSentinel.ps1 -ServiceNamePrefix`; when the parameter is omitted, an installed value is preserved. |
| `PollIntervalSeconds` | `30` | 1–3600 seconds; check runs immediately on startup, then this delay after each check. |
| `OkHeartbeatMinutes` | `10` | 1–1440 minutes; evaluated on each polling cycle. |
| `StopSelfWhenHostAgentDown` | `true` | Stop with SCM exit code 100 if HostAgent remains down, or 102 if no HostAgent matches. Set `false` to keep running and report the fault through events. |
| `StartHostAgentAfterFailedStart` | `true` | Attempt to start a stopped HostAgent when SCM records a failed start for that service during the current boot. Set `false` to disable these attempts. |
| `StartAttempts` | `3` | Maximum start attempts per HostAgent service and machine boot. The count survives Sentinel restarts. |
| `CheckDatabaseHeartbeat` | `false` | Enables optional SQL check only when the connection string is also nonempty. |
| `HeartbeatStaleMinutes` | `15` | 1–10080 minutes; strictly older than this limit is stale. |
| `DatabaseConnectionString` | empty | Integrated Security only, with an explicit database; no username/password or attached database allowed. |
| `HostKey` | empty | `omp.Hosts.HostKey` for the heartbeat query. Empty means `Environment.MachineName`, which is also HostAgent's default; set it when `HostAgent:HostKey` is configured to something else, or the check reports 103 for a host that is alive. |
| `StartupGraceSeconds` | `120` | 0–3600 seconds; a fault first seen within this time after Sentinel started is held, not reported. Covers boot, where Sentinel usually reaches Running before HostAgent. A healthy sample clears the hold; a fault that persists past the grace is reported at the next sample. |
| `FaultConfirmations` | `2` | 1–10 consecutive samples that must report the same fault before it is logged (and, for 100/102, before Sentinel stops). `1` restores single-sample reporting. |
| `FaultRecheckSeconds` | `10` | 1–3600 seconds between samples while a fault is unconfirmed, and between start attempts. Outside the startup grace period, the default sampling schedule confirms a persistent fault within about 40 seconds. |

Fresh faults require confirmation after the startup grace period. A fault that
has already been reported, including one remembered in `fault.state` when SCM
restarts Sentinel after a self-stop, is repeated on every sample without grace
or confirmation. When Sentinel stops itself, SCM schedules its next restart
after five minutes. An overlapping HostAgent self-upgrade logs 101 when the
overlap outlasts the configured confirmation period. Restart Sentinel after
changing configuration. The service name must match
`^<ServiceNamePrefix>\.\d+\.\d+\.\d+$` (case-insensitive SCM names); Sentinel itself,
unversioned agents and agents with another prefix are excluded. Healthy means exactly one match,
Running, and a live PID. Process start time is used for the OK message; SCM does
not supply a historical Running-transition timestamp. Default checks detect
service/process loss, **not a hung HostAgent loop**. During an upgrade, a temporary
duplicate produces 101 and a gap can produce 102; coordinate alarm maintenance
windows as appropriate. Repeated faults are logged on every check.

The installer sets `sc.exe failure` to restart after 300 seconds for the first,
second and subsequent failures, with the failure count reset after 86400 seconds.
Windows repeats the last configured action after the third failure. It also sets
`failureflag 1`, so an orderly nonzero stop triggers recovery. See
[Windows non-crash recovery semantics](https://learn.microsoft.com/en-us/windows/win32/api/winsvc/ns-winsvc-service_failure_actions_flag).
The tradeoff is deliberate: generic service monitoring sees a clear five-minute
alarm interval, but continuous polling pauses during that interval. A poll-based
alarm system should sample more frequently than five minutes. Setting
`StopSelfWhenHostAgentDown=false` leaves event monitoring responsible for all
HostAgent alarms; configuration/monitoring failures still stop Sentinel.
In the Windows System log, SCM event 7023 renders the Sentinel service exit
code as unrelated Win32 error text. Code `100` may appear as "Cannot create
another system semaphore". Use the numeric exit code in the event details and
correlate it with Application event 100 from `OMP.HostAgent.Sentinel`. Code
`100` is Sentinel's deliberate alarm when HostAgent remains down after the
configured attempts, or when attempts are disabled. Code `102` means that no
HostAgent matched. SCM may also log event 7031 before restarting Sentinel.
Recovery state is retained in `%ProgramData%\OMP\HostAgentSentinel\fault.state`,
so a real fault is remembered across Sentinel restarts. Only the installer
registers the event source; the running service never creates one.

The optional SQL query reads `omp.Hosts.LastSeenUtc WHERE HostKey = @hostKey`, with
`@hostKey` from the `HostKey` setting or, when it is empty, `Environment.MachineName`.
It uses inbox `System.Data.SqlClient`, a parameterized read, and five-second
connect/command timeouts. LocalSystem connects locally
as SYSTEM and, on a domain-joined machine, remotely using the machine account.
An operator must grant that existing identity least-privilege SELECT access; the
installer never grants SQL permissions or obtains credentials. Do not enable it
unless that identity is already suitable. Never include secrets in this config.

### Operator acceptance test

Run this during an approved service window and restore both services and their
settings after the test.

1. Record `Get-CimInstance Win32_Service` for the exact current HostAgent name.
   For a custom account, verify Automatic (Delayed Start) in Services.
2. Verify recovery on a test host with start attempts enabled and a controlled
   HostAgent startup failure. Check for SCM event 7000 for the stopped HostAgent
   during the current boot. Resolve the cause while attempts remain. Verify
   event 110 records each attempt and outcome, event 111 records recovery, and
   both services are Running. A clean stop alone does not produce a start attempt.
3. To verify the alarm independently, set `StartHostAgentAfterFailedStart` to
   `false` with `StopSelfWhenHostAgentDown` enabled, restart Sentinel, and stop
   HostAgent after the startup grace period. Verify Application event 100,
   Sentinel Stopped and SCM event 7023 for exit code 100.
4. Start HostAgent, restore Sentinel's configuration and start Sentinel.
   Verify recovery and a fresh event 10 with both services Running.
5. Read evidence with `Get-WinEvent -FilterHashtable @{LogName='Application';
   ProviderName='OMP.HostAgent.Sentinel'; Id=1,10,11,100,101,102,103,110,111,200}`.

If endpoint protection blocks the new executable/service, stop and have the
operator resolve the block. Do not silently change the fixed name/path.

## Package Layout

Developer checkouts can use the shorter runner layout below. This is the layout
used by the public sample installer and by private installation repositories:

```text
installer/
  OpenModulePlatform.Bootstrapper.exe
  data/                         # generated and ignored
  payload/                      # generated and ignored
  sql/                          # generated and ignored
  tools/                        # generated and ignored
hosts/
  <profile>/
    bootstrap.json
    package.psd1
    sql/
    host-configs/
    config-overlays/
```

`installer` is the runnable package root. `hosts/<profile>` is the source of
truth for machine-specific bootstrap settings and optional host-specific inputs.
Generated data is repopulated by the installer sync action on developer
machines and should not be committed.

The bootstrapper supports this package shape, and new package builds should
produce it for copied/zipped release packages:

```text
OpenModulePlatformHostAgentFirst-<version>/
  OpenModulePlatform.Bootstrapper.exe
  data/
    global/
      artifacts/
        omp_portal__omp_portal__web-app__omp-portal__<version>.zip
        content_webapp__content_webapp_webapp__web-app__content-webapp__<version>.zip
        opendocviewer__opendocviewer_webapp__web-app__opendocviewer__<version>.zip
        <other module artifact packages available for install/import>
      module-definitions/
        omp_core.module-definition.json
        omp_portal.module-definition.json
        <other module definitions available for install/import>
      sql/
        bootstrap-local.sql
    hosts/
      <profile>/
        sql/
        artifacts/
        files/
  payload/
    OpenModulePlatform.HostAgent.WindowsService.zip
    OpenModulePlatform.HostAgent.Sentinel.zip
  install-hostagent-first.cmd
  install-hostagent-first-console.cmd
  uninstall-hostagent-first.cmd
  uninstall-hostagent-first-clean.cmd
  uninstall-hostagent-first.ps1
  manifest.json
  tools/
    OpenModulePlatform.Bootstrapper/
      OpenModulePlatform.Bootstrapper.exe
```

The package has two data levels: `data/global` contains portable objects shared
by every host in the package, while `data/hosts/<profile>` contains only
bootstrap helper files that are unique to that host. Private universal
installer repositories should keep the canonical host profile outside generated
package content:

```text
hosts/<profile>/bootstrap.json
hosts/<profile>/package.psd1
hosts/<profile>/sql/
hosts/<profile>/host-configs/
hosts/<profile>/config-overlays/
```

The selected `bootstrap.json` file is the host profile; there is no separate
installation-instance layer in the package layout. Runtime differences that
belong to modules or artifacts are represented as host configuration and config
overlay objects rather than by duplicating global module or artifact packages.
Generated package folders such as `data` and `sql` are output caches and should
not be treated as the source of truth.

The package library has no separate `initial` and `available` folders. All
portable module definitions and artifact package objects live in
`data/global`; the selected bootstrap configuration decides which artifact
versions should be installed or selected immediately. Top-level `payload` is
reserved for the direct HostAgent service zip needed before HostAgent can deploy
itself from an artifact package, and for the HostAgent Sentinel zip, which is
installed separately.

The root bootstrapper is published separately with single-file settings so the
operator entry point stays as small and obvious as the .NET runtime allows. The
full bootstrapper publish output is still kept below `tools/` for scripted
console usage and troubleshooting.

The package can be zipped and copied as a single file, or generated as an
expanded folder by setting `Package.SkipZip = $true` or passing `-SkipZip`.
The expanded package is self-contained except for environment-specific values in
the bootstrap configuration files. The graphical installer reads
`hosts\<profile>\bootstrap.json` beside the package, and still supports
package-local `configs\*.json` for older layouts. It automatically selects the
one profile that matches the local computer name. The root-level
`bootstrap.local.sample.json` is kept only for command-line and older automation
compatibility.

## Environment Configuration Model

Use one bootstrapper executable and one package layout for an environment type.
Values that differ between machines, developers, test, production, and customer
installations should live in configuration files or protected package payloads,
not in separate source-code branches or hand-edited installer scripts.

The public OMP repository should keep only neutral package generation and sample
configuration. Private installation repositories can carry:

- environment-specific bootstrap JSON files
- protected `.psd1` package-build configuration
- customer SQL extension files
- customer or machine-specific payload files
- local wrapper scripts that call public OMP helpers with private defaults

This keeps the OMP repository focused on platform code while still letting each
installation have its own service account, host keys, paths, artifact payloads,
and Content file mirror settings.

## Building A Package

Local development example:

```powershell
.\scripts\deployment\package-hostagent-first.ps1 `
  -ConfigPath .\scripts\deployment\hostagent-first.local.psd1 `
  -OutputRoot .\artifacts\hostagent-first
```

Folder-only local/private package example:

```powershell
.\scripts\deployment\package-hostagent-first.ps1 `
  -ConfigPath .\scripts\deployment\hostagent-first.local.psd1 `
  -OutputRoot .\artifacts\hostagent-first `
  -SkipZip
```

Neutral public package example:

```cmd
scripts\deployment\package-hostagent-first-public.cmd
```

Package source selection is explicit. `RepositoryRoot` and `OpenDocViewerRoot`
are included, along with every repository in the semicolon-separated
`DeveloperSource.SourceRoot` configuration value and the
`-AdditionalSourceRoots` command-line value. Relative configuration paths are
resolved from the package configuration file. For example:

```powershell
DeveloperSource = @{
    SourceRoot = '..\ExampleModule;..\ExampleService'
}
```

The builder warns when a direct sibling of `RepositoryRoot` has an
`omp-components.json` manifest but was not selected. The warning names the
omitted checkout and the two selection settings; it never adds that checkout to
the package automatically.

This uses `scripts\deployment\hostagent-first.config.sample.psd1` and writes a
non-customer-specific package to `artifacts\hostagent-first-public`. Protected
customer packages should use `.local.psd1` files outside source control.

The script reads `omp-components.json` so each deployable component keeps its own
artifact version. The repository version can still be used as the package
version, but it is not forced onto every app artifact. Components with normal
OMP module/app metadata are packaged as manifest-based artifact package objects.
HostAgent is included twice by design: once as a direct installer payload for
the first manual service bootstrap, and once as a manifest-based `host-agent`
artifact package that later HostAgent self-upgrade can consume. Other compiled
runtime components, including WorkerManager and WorkerProcessHost, are packaged
only as OMP artifact packages with module/app metadata; the exception is
HostAgent Sentinel, which is only a direct payload zip.

During bootstrap the installer also records the current `host-agent` artifact in
`omp.HostAgentDesiredStates` for the configured host. The configured
`HostAgent:ServiceName` is treated as the stable service-name prefix, so the
initial Windows service is created with the current artifact version appended
for example `OMP.HostAgent.0.3.35`. The initial runtime folder follows the same
versioned convention as later self-upgrades:
`HostAgent:ServicesRoot\HostAgent-<version>`, for example
`<omp-root>\Services\HostAgent-0.3.35`. Future HostAgent artifact imports can then
update the desired row. The running HostAgent provisions the new artifact,
creates the next side-by-side versioned service and folder, starts it in
takeover mode, and the new service removes the previous Windows service after it
has acquired the host lease.

OpenDocViewer is also packaged as a manifest-based OMP artifact package. The
deployable `dist` output is stored as the package payload. When
`Package.OpenDocViewerPackageZip` supplies a prebuilt artifact package, its
version must be available in `omp-artifact-package.json` or in the canonical
`module__app__type__target__version.zip` file name. Packaging stops when an
available package version differs from the resolved `opendocviewer-web`
component version instead of relabelling the payload. An unversioned legacy
`dist` zip can still be wrapped under the resolved version. Site-specific
`odv.site.config.js` belongs in a host config overlay, not in the global
artifact package. Put protected overlay packages below
`hosts/<profile>/config-overlays` in a private installer repository or import
them later through Portal.

## Installing

1. Expand the package on the target server.
2. Put one or more environment-specific bootstrap JSON files in
   `hosts/<profile>/bootstrap.json` beside the package. Keeping profile names
   such as `developer-laptop`, `customer-test`, `customer-production`, and
   `staging` lets one package carry multiple installation profiles. For older
   disposable local environments, editing `configs\bootstrap.local.sample.json`
   in place is also acceptable.
   Profiles can include a `profile` section:

   ```json
   {
     "profile": {
       "displayName": "Contoso Production - Server01",
       "machineNames": [ "SERVER01", "server01.example.com" ]
     }
   }
   ```

   When the graphical installer starts, it must find exactly one profile whose
   `profile.machineNames`, `hostAgent.hostName`, or `hostAgent.hostKey` matches
   the local computer name. If no profile matches, or if more than one profile
   matches, the installer stops with instructions instead of falling back to a
   potentially wrong configuration. Create or adjust the machine-specific
   config file in the private installer repository before running the installer.
3. Set at least:
   - `sql.server`
   - `sql.database`
   - `sql.bootstrapPortalAdminPrincipal`
   - `artifactStoreRoot`
   - `hostAgent.serviceName`
   - `hostAgent.serviceAccountName`, when HostAgent must run as a specific
     Windows account instead of LocalSystem
   - `security.portableEncryptionKey` plus encrypted password values when the
     config must carry service or IIS app-pool passwords
   - `hostAgent.installPath`
   - `hostAgent.hostKey`, when the environment should use a real host key
     instead of the neutral `sample-host` bootstrap default
   - `hostAgent.webAppsRoot`
   - `hostAgent.portalPhysicalPath`
   - `hostAgent.servicesRoot`

   The sample `bootstrap.json` sets `sql.trustServerCertificate` to `true` for
   local development only. Production packages should leave it at the default
   `false` and use a trusted SQL Server certificate.

   `sql.bootstrapPortalAdminPrincipal` is added to `PortalAdmins` only while that
   role has no principal other than the sample value `DOMAIN\UserOrGroup`. Later
   runs do not add it, so manage administrators in the Portal. If the first
   install used a wrong principal and no administrator can sign in, run a manually
   edited copy of `sql/2-initialize-openmoduleplatform.sql` with the correct
   database name, principal and `@DefaultHostKey`, and `@AllowBootstrapReseed = 1`.
   That mode also resets operator changes to the core rows, so do not use it for
   anything else.

4. Double-click `OpenModulePlatform.Bootstrapper.exe` in the package root, or
   run:

```cmd
install-hostagent-first.cmd
```

Both entry points open the graphical installer. The EXE requests administrator
rights, loads `hosts\<profile>\bootstrap.json` and `configs\*.json` beside the
package in the same pass (`bootstrap.local.sample.json` is the legacy fallback
when neither exists), locks onto the profile matching the local
computer (exactly one profile must match; the GUI has no profile selector),
and shows common SQL, path, HostAgent, and IIS settings as read-only
values. Operational changes are made in the JSON file and then loaded with
`Reload config`.

The first visible action is intentionally the safe/common action:

- If no existing installation is detected from the configured HostAgent service,
  Portal path, or IIS site, the recommended action is `Install OpenModulePlatform`.
- If an existing installation is detected, the recommended action is
  `Upgrade existing installation`.

The initial bootstrap seeds the standard host roles `IISHost` and `ServiceHost`
alongside the default development host. Local single-machine installs assign the
same concrete host to both roles so role-targeted desired apps work immediately.

On machines where the matched config resolves valid source repositories, the
recommended action has a checked option to refresh package objects from source
before it runs. The refresh first updates each configured
source repository with `git fetch --prune` of the branch's single configured
upstream followed by `git merge --ff-only` (a branch with zero or several
upstreams stops the refresh) so the object archive is built from the latest clean upstream
state. If Git cannot fast-forward a repository, the refresh stops and the Git
state must be resolved manually before continuing. Typical causes include a
dirty worktree, a detached HEAD, or commits that require a merge. Run
`git status` in the affected repository, commit or stash pending changes, and
run `git pull --ff-only` to confirm the repository is current. Each fetch and
merge has a two-minute timeout so a network or credential prompt cannot block the installer
indefinitely. After the repository update, the refresh copies newer or missing
module definitions and artifact packages, and treats same-version artifacts
with different content as something to fix before continuing. On production
servers without source repositories, source-dependent actions are disabled and
hidden from the normal path.

Advanced actions such as full bootstrap/reinstall, package-only refresh,
complete package rebuild, and uninstall are behind `Show other functions`.
They are still available for deliberate maintenance, but the default UI keeps
them out of the normal operator path.

The `Upgrade / complete` action is a package catch-up action for an existing
installation. It imports missing, newer, or changed module definition documents,
copies missing artifact folders, publishes missing package-library files, and
installs HostAgent only if no HostAgent service is present. It recognizes the
current `OMP.HostAgent` naming standard, older `OpenModulePlatform.HostAgent`
services, and HostAgent services whose executable is already using the target
HostAgent folder. Three cases exist (`RunUpgradeOrCompleteAsync` in
`OpenModulePlatform.Bootstrapper/Program.cs`):

- The service with the exact versioned name from the selected package already
  exists: the bootstrapper rewrites its `appsettings` and credential store from
  the host profile (`RefreshExistingHostAgentRuntimeSettingsAsync`) and, when
  `hostAgent.startService` is true (the default), stops and starts it so the
  refreshed settings take effect. The install directory and artifact folders
  are not touched. If a password and its credential key are both blank in the
  profile, the existing credential reference is kept as long as the account is
  the same. Set `credentialStore.automationMode` to `Disabled` to turn the store
  off instead.
- Only a HostAgent service with another version suffix exists: the runtime
  installation is left unchanged so HostAgent self-upgrade can complete the
  version switch. The running desired HostAgent also cleans up duplicate
  HostAgent services, including older service-name prefixes, without deleting
  the active install directory.
- No HostAgent service exists: HostAgent is installed.

Existing artifact folders are deliberately left unchanged; use
`Install or update` when a full bootstrap/reconfiguration pass is intended.
When the selected package contains newer standard artifact packages than the
versions pinned in an older host profile, the bootstrapper selects the newest
available package for each matching app slot at runtime. This keeps portable
packages from accidentally re-selecting stale desired artifact versions while
still allowing older package files to remain in the archive as history.
If a HostAgent service with another version suffix exists but is stopped or
failed, `Upgrade / complete` still leaves it unchanged. Start the intended
service manually with Windows Services or `sc.exe start <service-name>`, or
run a full `Install or update` when the service should be reconfigured from
the selected host profile.

Use `Install or update` for first installation, deliberate repair, or a full
reconfiguration pass. That path runs the full bootstrap, uses install/update
artifact handling, and reconfigures the HostAgent service from the selected host
profile when HostAgent installation is enabled. For ordinary existing-installation
upgrades, use `--refresh-and-stage-package`. Use `Upgrade / complete` only for
deliberate package catch-up with its runtime-settings and credential-store
refresh behavior understood; it is not a core-only migration action.

The graphical installer enables `Fast mode (trust version numbers)` by default.
Fast mode skips expensive same-version content verification during package
object refresh and existing-installation catch-up: if the object archive or the
database already has the same version, the bootstrapper trusts the version and
moves on. Clear the option before deliberate same-version repair, checksum
investigation, or recovery from a package that was previously built with the
same version but different content. The equivalent CLI opt-out is
`--full-content-check` for `--upgrade-or-complete`, `--sync-package-objects`,
`--sync-package-objects-before-action`, or `--refresh-and-stage-package`.

When imported module definitions include validation SQL, the bootstrapper runs
the read-only validation script first. Idempotent repair SQL runs only when the
validation reports an unhealthy state or the validation itself cannot complete.
`Upgrade / complete` uses the same repair path for already-applied definitions,
including platform core definitions, so a package catch-up can add missing
idempotent schema objects without requiring a full reinstall.

When a configured artifact has no package-owned configuration files, the
bootstrapper copies configuration-file rows from the artifact's continuity
source in the same app slot if the new artifact has no rows yet. The source is
the artifact the slot's pointers referenced before the import, with a per-path
fallback when no pointer names a source; it is never simply the most recently
created artifact version. This is the same SQL HostAgent and Portal use. This keeps
artifact-only code releases from losing `appsettings.json` or similar
artifact-owned configuration.

On a development machine where the installer package still lives below an
OpenModulePlatform source checkout, the graphical installer can also compare
the package and installed database with the source repository manifest:

- `Check source objects` reads `omp-components.json`, the module definition
  files, the current package payload, and the target database. It reports
  module definitions or artifact entries whose versions or content differ from
  source. When an `OpenDocViewer` repository exists as a sibling of
  `OpenModulePlatform`, its component manifest is checked as well.
- `Create updated installer package` saves the current installer settings,
  starts a separate refresh process, rebuilds a fresh HostAgent-first package
  from source, replaces the current package folder after the installer exits,
  and starts the updated installer. This keeps the running EXE from locking the
  package files that need to be replaced.
- `Sync package objects` is the normal lightweight developer action. It fills
  the package object library from source manifests and selectively builds only
  missing .NET artifact packages. It first fast-forwards each configured source
  repository with `git fetch --prune` and `git merge --ff-only` of the single
  configured upstream; a repository that needs merge/conflict
  handling stops the sync instead of continuing with stale source. Git commands are
  limited to two minutes each. Use this before install/upgrade when a
  private developer package is intentionally minimal. It may update artifact
  targets in the running installer
  configuration so the current install/upgrade action uses the freshly synced
  versions, but it does not rewrite the tracked host profile files. Persisting
  host config changes is an explicit package refresh or manual config-editing
  step. The exception is `Refresh + stage global package` (and the CLI verb
  `--refresh-and-stage-package`): when its refresh step updated artifact
  targets, they are written back to the host profile config after the stage
  (and the awaited import, if any) succeeded, so the tracked config describes
  the versions that actually shipped. A failed write-back is reported as a
  warning and does not fail the run.
- `Prepare all host profiles` materializes host-specific portable objects for
  every discovered host profile in the installer package. It copies
  profile-local and profile-declared `host-configs`, `config-overlays`,
  `widgets`, and `widget-data` into `data/hosts/<host-profile>/...`. Profiles
  do not need source repository links. When local source roots are available,
  the action also runs optional repository-owned host-profile object hooks for
  each target profile, but it does not pull repositories, build artifacts, or
  refresh shared package objects. Use `Refresh object archive` for shared
  objects, then use this action before creating a host-specific universal
  package from a developer installer that contains profiles for other target
  hosts.
- `Import universal package` imports a universal module package zip into the
  installer-local object archive. It updates `data/global` and, for
  host-specific paths such as `config-overlays/<host-key>/...`,
  `data/hosts/<host-key>` inside the installer package. It does not install
  anything into the target OMP database or ArtifactStore.

Private developer installer repositories can keep the committed package small:
the root `OpenModulePlatform.Bootstrapper.exe` plus host profiles below
`hosts/<profile>`. Generated package folders such as `data`, `payload`, `sql`,
and `tools` can be ignored in Git and repopulated locally by `Sync package
objects` before the main install or upgrade action. If that refresh option is
disabled or developer source roots are unavailable, the package must already
contain the required generated files.

When only installer code changed, update just the committed executable:

```powershell
.\scripts\deployment\update-installer-runner-only.ps1 `
  -PackageRoot "<installer-package-root>"
```

This runner-only update refreshes the root executable and, when present, the
Bootstrapper copy and zip below `tools/`. It does not rebuild or commit module
definitions, artifact zips, SQL payloads, manifests, or package libraries. It is the
preferred private-installer-repository path when the installer binary changed
but the package contents should remain generated on each developer machine.

Do not run `scripts/deployment/package-hostagent-first.ps1` directly with the
existing universal installer package as its output target. That script creates a
fresh package from one package config and can legitimately omit package-local
host configs that belong to a universal/private package. To refresh an existing
package from the command line, use the package-preserving wrapper instead:

```powershell
.\scripts\deployment\refresh-existing-hostagent-first-package.ps1 `
  -PackageRoot "<installer-package-root>" `
  -ConfigName developer-laptop
```

The wrapper copies the package-local bootstrapper runner to a temporary folder
and lets the bootstrapper perform its normal refresh from outside the package
directory. This preserves host profiles, host-specific data, and private package
contents while still updating generated payloads and metadata. The GUI
button `Create updated installer package` uses the same detached-runner idea.

If the package has been copied outside the source tree, use the `Developer` tab
to point the installer at the source repository roots and, when needed, a
specific package `.psd1` config. The source-root field accepts semicolon-
separated paths. The list must include the `OpenModulePlatform` repository and
may include sibling consumer repositories when their `omp-components.json`
manifests should be included in the source comparison. This developer workflow
is intentionally local; production updates should still use controlled
artifact/module-definition packages.

HostAgent-first packages keep one shared portable object library under
`data/global`:

- `module-definitions` contains module definitions that the bootstrapper can
  import and Portal can later present as package-library items.
- `artifacts` contains artifact package objects that the bootstrapper can copy
  into ArtifactStore and Portal can later import.
- `host-configs` contains host configuration JSON/zip objects.
- `config-overlays` contains host-specific config overlay JSON/zip objects.
- `widgets` contains widget definition JSON objects.
- `widget-data` contains widget runtime data zip objects.

During bootstrap these files are copied, without deleting older files, into
  `ArtifactStoreRoot\_available\module-definitions`,
  `ArtifactStoreRoot\_available\artifacts`,
  `ArtifactStoreRoot\_available\host-configs`,
  `ArtifactStoreRoot\_available\config-overlays`,
  `ArtifactStoreRoot\_available\widgets`, and
  `ArtifactStoreRoot\_available\widget-data`. Portal reads those folders
  from the `ArtifactUpload` settings so admins can import modules and
  host-specific overlays after the base installation is complete. External
  module artifacts are copied here from
  `HostAgentFirst.AvailableArtifactArchiveRoots` and from
  `RuntimeRoot\ArtifactArchive`. The package builder also scans `artifacts`
  folders below the configured source repositories. Matching standard
  artifact-package file names are copied when found.

The same shape is used by repository-level object generation. Run
`build-omp-objects.ps1` from an OMP-related repository, or call
`scripts/omp/build-repository-objects.ps1` from the OpenModulePlatform
repository with `-RepositoryRoot`, and use the package's `data/global` folder as
`-OutputRoot` when the generated objects should be added to an installer
package. Host-specific values live in the selected
`hosts\<profile>\bootstrap.json` file and in generated host config/config
overlay objects, not in the global module definition or artifact package. If
the bootstrapper itself needs host-local helper files, place them below
`data/hosts/<profile>`.

The GUI action `Sync package objects` is the lightweight alternative to
`Create updated installer package`. It first fast-forwards the configured source
repositories, then uses the same source manifest comparison as `Check source
objects`, updates module-definition JSON files, and copies already-built
standard artifact packages into the shared package library as needed. When a
required standard artifact package is
missing and the component manifest points at a single .NET project through
`projectPath`, the bootstrapper first reuses a matching standard package from
the source repository `artifacts` folders when fast mode is enabled. If no
matching package exists, it publishes only that project, wraps the publish
output as an OMP artifact package, and writes it to `RuntimeRoot\ArtifactArchive`
for reuse. This avoids a full package rebuild when one or two compiled
artifacts are missing. Non-.NET artifacts, such as externally built web bundles,
must still exist in the package, `ArtifactStoreRoot\_available`,
`RuntimeRoot\ArtifactArchive`, or a source repository `artifacts` folder.
For minimal developer packages it also restores the configured bootstrap SQL
files, including the package-local include tree, from the configured source
repositories and private package config folder. If the configured HostAgent
package is absent, the current run can use the synced standard HostAgent
artifact package directly.
The sync action writes a timestamped diagnostic log to the user's temp folder
(`omp-installer-sync-*.log`) and keeps tracked host config files unchanged.
The command-line installer can use the same behavior before a bootstrap or
upgrade with `--sync-package-objects-before-action`.

`Prepare all host profiles` prepares every readable host profile regardless of
whether that profile has source repository paths. It writes each profile's
host-specific object archive under `data/hosts/<host-profile>`. Profile-local
folders and entries declared in `hostConfigurationFiles`, `configOverlayFiles`,
`widgetFiles`, and `widgetDataFiles` are copied there. If the installer running
on the current machine has usable local source roots, the action also calls any
repository `scripts/omp/build-host-profile-objects.ps1` hooks for each profile
so repositories can generate module-owned host-specific objects from the
selected profile. It never runs the normal shared object sync; run `Refresh
object archive` separately when global module definitions or artifact packages
need to be refreshed. This is intended for private developer installer packages
that can export universal packages for machines other than the one currently
running the installer. Profiles are skipped only when their config cannot be
read or parsed.

`Import universal package` is the inverse staging operation for installers that
do not have source repository access. It reads a universal package zip and copies
the contained portable objects into this installer package's object archive. A
later install, upgrade, or export can then use those objects as if they had been
generated locally.

For non-interactive console installation, run:

```cmd
tools\OpenModulePlatform.Bootstrapper\OpenModulePlatform.Bootstrapper.exe --config bootstrap.local.sample.json
```

When using a profile below `hosts`, pass the profile JSON and the package root
explicitly for console automation:

```cmd
OpenModulePlatform.Bootstrapper.exe --config ..\hosts\developer-laptop\bootstrap.json --payload-root .
```

Use `--yes` only for controlled automated runs:

```cmd
tools\OpenModulePlatform.Bootstrapper\OpenModulePlatform.Bootstrapper.exe --config bootstrap.local.sample.json --yes
```

The bootstrapper intentionally prompts with `[Y/N, default N]` when `--yes` is
not supplied.

## Refreshing And Staging A Package

These options belong to the command-line installer
(`OpenModulePlatform.Bootstrapper.exe`) and cover the loop an operator runs while
developing: rebuild the package from source, put it where the host agent will
import it, and wait for the import to finish. They were implemented long before
they were written down; this section is that catch-up.

The verbs below are listed as the usage text in
`OpenModulePlatform.Bootstrapper/Program.cs` (`WriteUsage`) prints them.

| Option | What it does |
| --- | --- |
| `--maintain-platform-core` | Explicit existing-database maintenance: imports exactly the canonical `omp_core` definition through the guarded InstallationEngine importer and compiled platform migration. Requires `--config`, `--payload-root`, and `--expected-core-version`. `--plan-only` performs offline preflight; otherwise confirmation or `--yes` is required. No artifact stage, service installation, runtime-settings write, credential-store write, database creation, or runtime access grant. |
| `--refresh-installer-package` | Pulls the configured source repositories, rebuilds the whole installer package from source (`scripts/deployment/package-hostagent-first.ps1`, including the installer binaries) and swaps the installed package root for the rebuilt one. This is a different, much slower operation than the data-folder refresh below. Optional: `--parent-process-id`, `--restart-gui`, `--log-file`. |
| `--refresh-and-stage-package` | Refreshes the installer's data folder (`data/global`, `data/hosts`) from every configured source repository, builds one global universal package and stages it in this host's HostAgent import folder so the next import picks it up. It does not rebuild the installer binaries. This is the normal loop for updating an existing installation. Optional: `--full-content-check`, `--release-signing` (runs the release identity gate and component signing during the refresh; cannot be combined with `--skip-refresh`), `--skip-refresh`, and one of `--wait-for-import` or `--wait-for-import-seconds <n>`. |
| `--skip-refresh` | With `--refresh-and-stage-package`: stages what is already in the data folder without refreshing it first. Use it when the data folder was just refreshed by another step. |
| `--wait-for-import` | With `--refresh-and-stage-package`: blocks until the host agent has finished importing the staged package, with the built-in limit of 180 seconds, instead of returning as soon as the files are in place. Without it a script can race ahead and check a state the import has not reached yet. |
| `--wait-for-import-seconds <n>` | Alternative to `--wait-for-import` with an explicit limit in seconds. Reaching the limit is reported as a failure, not as a completed import: an import that has not finished must never read as one that has. |
| `--check-developer-source-status` | Compares the developer source manifests with this installer package and with the installed database (applied module definitions and artifact versions), without changing anything. Read-only. Exit codes: `0` = up to date, `2` = updates pending, `1` = the check could not be completed. Optional: `--json`. |

### How this differs from `--sync-package-objects`

`--sync-package-objects` refreshes package OBJECTS (module definitions, artifacts,
host object archives) in the installer library from configured source repositories.
It can pull those repositories and build missing or changed artifact packages;
it does not stage/import objects into SQL or update the installer runner.
`--refresh-installer-package` goes the other way round: it rebuilds from source
and replaces the installed package. Reach for the sync options when the
installation needs the objects a package already contains; reach for the refresh
options when the source repository has moved ahead of the installation.

### Existing-installation executor-before-core transition

A new HostAgent inside a staged package cannot update the process already
importing that package. When portable core SQL needs a newer compiled platform
migration, update the standalone Bootstrapper executor first, apply core with
that executor, and only then stage artifacts. Installing a service manually
before its module minimum is satisfied is not a substitute.

The expected core version must equal the `definitionVersion` in the package's
`omp_core.module-definition.json`; the maintenance verb rejects any other value
and any version below `0.3.270`. The Bootstrapper/installer package containing
this maintenance verb is repository version `0.3.1031` or later. The core
definition and its SQL are unchanged by the maintenance verb. The minimum core
version of each `omp_core` artifact is its `minModuleDefinitionVersion` in
`omp-components.json` (currently `0.3.302` for HostAgent, WorkerManager and
WorkerProcessHost); their executors do not have to be running before this
maintenance.

Prerequisites: select the intended host's existing trusted bootstrap profile,
check its explicit `sql.server` and `sql.database`, and use SQL credentials with
the existing core import's DDL/DML/catalog permissions. The profile must retain
its valid `sql.bootstrapPortalAdminPrincipal`: the standard guarded core import
also validates/repairs embedded, idempotent baseline SQL. The principal is not
added when `PortalAdmins` already has a real principal. This is not a schema-only
SQL runner. The existing Bootstrapper EXE manifest requests Administrator
elevation, including for `--plan-only`; use an elevated operator console. The
maintenance action itself does not administer services or require a restart.
Keep other imports/repairs and package-library writers idle until
the sequence finishes; the normal SQL repair lock is retained. A runner refresh
may require closing an installer GUI and must pass the existing signing gate.

The following is a generic operator sequence, after source approval/publication.
`$omp`, `$pkg`, and `$cfg` must already identify the approved source repository,
installer package root, and selected host profile. Do not select another host's
profile or change credentials to make a failed preflight pass.

```powershell
& "$omp\scripts\deployment\update-installer-runner-only.ps1" -PackageRoot $pkg -RepositoryRoot $omp
if ($LASTEXITCODE -ne 0) { throw 'Runner refresh failed; stop.' }
$exe = Join-Path $pkg 'OpenModulePlatform.Bootstrapper.exe'

# The Bootstrapper is a GUI-subsystem executable: `& $exe` neither waits for it
# nor sets $LASTEXITCODE. Wait for the process and read its own exit code.
function Invoke-Bootstrapper([string[]]$Arguments, [string]$Failure) {
    $all = $Arguments + @('--config', ('"{0}"' -f $cfg), '--payload-root', ('"{0}"' -f $pkg.TrimEnd('\')))
    $process = Start-Process -FilePath $exe -ArgumentList $all -NoNewWindow -PassThru
    $null = $process.Handle
    $process.WaitForExit()
    if ($process.ExitCode -ne 0) { throw $Failure }
}

# Refresh the old object library without staging anything. Stop on any warning.
Invoke-Bootstrapper @('--sync-package-objects', '--full-content-check') 'Object refresh failed; stop.'
$core = Join-Path $pkg 'data\global\module-definitions\omp_core.module-definition.json'
$coreHash = (Get-FileHash -LiteralPath $core -Algorithm SHA256).Hash
$coreVersion = (Get-Content -LiteralPath $core -Raw | ConvertFrom-Json).definitionVersion

Invoke-Bootstrapper @('--maintain-platform-core', '--expected-core-version', $coreVersion, '--plan-only') 'Offline preflight failed; stop.'
# Review target, canonical definition path, version and normalized JSON hash.
Invoke-Bootstrapper @('--maintain-platform-core', '--expected-core-version', $coreVersion, '--yes') 'Core maintenance failed; do not stage artifacts.'
if ((Get-FileHash -LiteralPath $core -Algorithm SHA256).Hash -ne $coreHash) {
    throw 'Core payload changed; repeat maintenance before staging.'
}

# Preserve the just-verified payload; do not refresh core again during stage.
Invoke-Bootstrapper @('--refresh-and-stage-package', '--skip-refresh', '--full-content-check', '--wait-for-import-seconds', '180') 'Artifact stage/import did not complete successfully.'
```

Plan exit `0` means offline preflight only: it opens no SQL connection and cannot
prove the database identity, permissions, or upgrade. Apply requires exactly one
canonical applied core row in an existing database. It refuses an older target,
same-version hash drift (including an unapplied target-version document), duplicate
or wrong identities, missing/ambiguous definitions, malformed payloads, invalid
embedded SQL hashes, non-idempotent setup, and SQL ownership/safety violations.
Other installer modes and bootstrap/refresh modifiers cannot be combined with
this verb. It reads only the canonical core from `data/global/module-definitions`;
it does not import other definitions or use `sql.scripts` from the profile.

Apply success additionally verifies the exact applied core version/hash, successful
SQL execution history, healthy core validation, and the HostScope column with its
enabled, trusted constraint. It always ensures the idempotent compiled migration,
even when an older executor recorded portable SQL success without upgrading the
existing configuration table. Repeating the same healthy core revalidates without
executing portable setup SQL again; failed SQL remains repairable through the same importer.
As with ordinary import, catalog storage precedes repair: a failed repair can
leave the definition stored/applied. Its version alone is therefore never proof
that staging is safe. A failure or cancellation (`2`) stops this sequence; there
is no automatic fallback to bootstrap, manual SQL, or version stamping.

Keep the successful maintenance output and payload hash with deployment evidence.
The existing definition-library and artifact version/content stage gates still
apply, including with `--skip-refresh`. If source/payload/core changes, repeat
preflight and maintenance rather than treating an earlier success as durable
authorization. After import, verify desired/runtime artifact convergence and
feature behavior using the normal operator acceptance workflow.

### The runner signature gate

`scripts/deployment/update-installer-runner-only.ps1` rebuilds
`OpenModulePlatform.Bootstrapper.exe` and replaces it in the package root, the
tools copy and the tools zip. If the runner already in the package carries a
valid Authenticode signature, an unsigned or invalidly signed replacement is
REFUSED before any file is touched (`scripts/deployment/assert-runner-signature.ps1`)
-- a package is never left partially replaced. Signing itself stays optional:
`sign-artifacts.ps1` is a no-op unless signing is configured, so unsigned
developer packaging works unchanged. What the gate forbids is the downgrade:
quietly putting an unsigned binary where a signed one was. The gate is
invoked only by that script; `--refresh-installer-package` swaps the whole
package root without a signature comparison, so use the script when a signed
runner must be preserved.

### Version identity for installer-only changes

The installer package takes its identity from `repositoryVersion` in
`omp-components.json`, and there is no Bootstrapper component to bump. For a
change that touches only the installer, raise the repository version on its own:

```powershell
.\scripts\omp\bump-version.ps1 -RepositoryOnly
```

`-RepositoryOnly` cannot be combined with a component, module, widget, cascade or
interactive target, and not with `-SkipRepositoryVersion` -- those combinations
ask for opposite things, and obeying either silently would bump an artifact
nobody asked to change. When a product artifact's output really did change, bump
that component key as well with the same script.

## Uninstalling

The graphical installer also includes uninstall actions:

- `Uninstall runtime` removes the HostAgent service, the services listed in
  `hostAgent.additionalServiceNamesToRemove`, runtime services whose
  executables live below the configured HostAgent install path or services
  root, every Windows service whose name starts with `OMP.` or
  `OpenModulePlatform.` regardless of where its executable lives
  (`RemoveWindowsServices` in `OpenModulePlatform.Bootstrapper/Program.cs`),
  the configured IIS site, and IIS app pools that use the configured app-pool
  prefix. Runtime files and database objects are kept. The name-prefix rule
  also applies to `Clean uninstall` and `Full uninstall`, so a product-named
  service installed outside the configured roots on the same machine is removed
  too.
- `Clean uninstall` performs the runtime uninstall and also removes configured
  runtime folders such as Portal, WebApps, Services, ArtifactStore,
  ArtifactCache, DataProtectionKeys, and artifact import folders.
- `Full uninstall` performs the clean uninstall and removes all user objects
  from the configured SQL database. The database itself is never dropped.

Folder packages still include script helpers for non-GUI runtime cleanup:

```text
uninstall-hostagent-first.cmd
uninstall-hostagent-first-clean.cmd
```

When `uninstall-hostagent-first-clean.cmd` removes runtime folders, it never
follows a junction or symbolic link: a link inside a runtime folder is removed as
a link and its target is kept, and a configured runtime folder that is itself a
link or a drive root is refused with a message that names it.

Before it asks for confirmation, the clean helper lists the folders it will delete.
The helper and the graphical `Clean uninstall` and `Full uninstall` actions keep
folders on a network path, including a mapped network drive, because other nodes
can use them; delete them by hand after the last node is removed. A shared folder
that is configured by its local path on the file server counts as local and is
deleted.

Without `-ConfigPath`, `uninstall-hostagent-first.ps1` uses the host profile whose
`profile.machineNames`, `hostAgent.hostName` or `hostAgent.hostKey` matches this
computer, with or without a domain suffix. A `*.sample.json` profile counts only
when no other profile matches. If several profiles match, or the package has host
profiles but none matches, nothing is removed and the script asks for
`-ConfigPath`. Also pass `-ConfigPath` when the computer was installed from an
edited sample config in the package root. The script warns and returns exit code
`1` when it found nothing to uninstall, and `2` when the operator cancelled.

Those helpers do not remove SQL Server databases or database objects. Use the
GUI full-uninstall action when database objects should be removed as part of the
same operator-confirmed uninstall.

## SQL Files

Package builds also generate a package-local SQL entry point:

```text
sql/bootstrap-local.sql
```

That file uses SQLCMD-style `:r` includes. The bootstrapper expands those
includes and applies environment patches:

- replace `USE [OpenModulePlatform]` with the configured database name
- inject the bootstrap portal admin principal
- inject component artifact versions from the package manifest

The neutral bootstrap registers the shared Auth app as the `/auth` web
application. Auth is not shown as a portal module entry, but it is deliberately
modeled as a normal web-app artifact so HostAgent can create the IIS child
application and keep its runtime configuration in
`omp.ArtifactConfigurationFiles` like other deployable apps.

## Auth / OIDC Configuration

The public Auth artifact configuration contains only neutral OMP settings such
as the shared cookie name, login/logout paths, database connection placeholder,
and Data Protection key path. Environment-specific OIDC or AD FS values belong
in protected runtime configuration, normally an Auth `appsettings.json` config
overlay carried by a private installer repository or imported after the base
install.

Set OIDC values under `OmpAuth:Oidc` for the `omp_auth` web app:

```json
{
  "OmpAuth": {
    "Oidc": {
      "Enabled": true,
      "DisplayName": "OpenID Connect",
      "ProviderName": "ADFS",
      "Authority": "https://idp.example.invalid/adfs",
      "MetadataAddress": "",
      "ClientId": "omp-auth",
      "ClientSecret": "<server-side-secret>",
      "CallbackPath": "/signin-oidc",
      "ResponseType": "code",
      "Scopes": [ "openid", "profile" ],
      "ClaimTypes": {
        "ProviderUserKeyClaimType": "sub",
        "UserIdClaimType": "sub",
        "NameClaimType": "upn",
        "DisplayNameClaimType": "name",
        "UserSidClaimType": "objectsid",
        "UpnClaimType": "upn",
        "SamAccountNameClaimType": "samaccountname",
        "DomainClaimType": "netbiosname",
        "GroupsClaimType": "groups",
        "GroupClaimTypes": [],
        "GroupSidClaimTypes": [ "group_sid" ],
        "GroupNameClaimTypes": [ "group_name" ]
      }
    }
  }
}
```

The values above are neutral examples only. Do not commit real identity-provider
hostnames, client ids, client secrets, group names, or customer-specific claim
names to the public OMP repository. Store the client secret server-side only.
AD FS must register the external redirect URI that reaches the Auth
application, normally `https://<omp-host>/auth/signin-oidc` when
`CallbackPath` is left at its default. If AD FS only emits required claims into
the access token, administrators may add `allatclaims` to `Scopes` so those
claims appear in the `id_token`; this is optional and depends on the AD FS
claim issuance policy.

After creating or updating an Auth config overlay, import it into the package
object library or through Portal, then let HostAgent apply desired state to the
Auth web app. Refresh/import the affected config overlay package; a code
artifact refresh is not required when only runtime OIDC settings changed.

## Content File Mirroring

Content pages can be backed by HTML files and server-report JSON files. In
HostAgent-managed installations those files should usually live outside the
immutable web-app artifact and be mirrored into the local Content web app
runtime folder.

Use these `ContentWebApp` settings in the deployment config when a shared source
folder should be mirrored to the local IIS runtime:

```powershell
ContentWebApp = @{
    ServerReportsPath = 'App_Data/ContentReports'
    HtmlFilesPath = 'App_Data/ContentPages'
    SharedServerReportsPath = '<shared-data-root>\ContentReports'
    SharedHtmlFilesPath = '<shared-data-root>\ContentPages'
}
```

`package-hostagent-first.ps1` converts the two shared paths into
`HostAgent:FileMirrors` in the generated bootstrap JSON. HostAgent then mirrors:

```text
SharedServerReportsPath -> <WebAppsRoot>\<ContentWebAppPath>\App_Data\ContentReports
SharedHtmlFilesPath     -> <WebAppsRoot>\<ContentWebAppPath>\App_Data\ContentPages
```

`<ContentWebAppPath>` is the relative web-app folder for the Content artifact
below `hostAgent.webAppsRoot`, for example `content` when the Content web app is
deployed to `<WebAppsRoot>\content`.

For a single-machine development install, the shared paths can simply be two
folders on the same disk as the runtime. For a multi-server install, point the
shared paths at the common file share and keep the target paths local on each
web server. The Content app reads the local target paths, so both cases exercise
the same runtime behavior.

The Content module setup SQL intentionally creates no sample pages. For local
smoke testing, use `scripts/dev/seed-content-webapp-test-pages.ps1`; it creates
one page of each supported type and only queries OMP-owned tables.

Customer-specific packages should keep customer-specific SQL values outside the
public repository and inject them into the package configuration or generated
SQL during protected package creation.

## Customer-Specific Package Extensions

The public repository contains only neutral local bootstrap behavior. Customer
packages should generate their own protected `bootstrap.<environment>.json` and,
when needed, customer SQL files that seed hosts, templates, shared content
mirrors, service names, and paths for that environment.

The example below is intentionally generic and safe to publish. Keep real
customer names, paths, host keys, and package values in a private installer
repository.

`package-hostagent-first.ps1` can include protected customer SQL files and
module-definition JSON files from the deployment config without committing them
to the public repository:

```powershell
HostAgentFirst = @{
    # Optional cleanup list for legacy Windows services whose executable paths
    # no longer live below the configured HostAgent/Services roots.
    AdditionalServiceNamesToRemove = @(
        'OpenModulePlatform.HostAgent',
        'OpenModulePlatform.WorkerManager',
        'OpenModulePlatform.Service.ExampleServiceAppModule'
    )

    AdditionalSqlFiles = @(
        'customer-test-bootstrap.sql',
        @{ Source = 'customer-production-bootstrap.sql'; Destination = 'Customer\customer-production-bootstrap.sql' }
    )

    AdditionalModuleDefinitionFiles = @(
        '..\ExampleConsumer\example-consumer.module-definition.json',
        '..\ExampleService\example-service.module-definition.json'
    )

    AdditionalArtifactFiles = @(
        @{
            Source = '..\ExampleConsumer\artifacts\archive\example_consumer__example_web__web-app__example-web__1.0.0.zip'
            Payload = 'data\global\artifacts\example_consumer__example_web__web-app__example-web__1.0.0.zip'
            Target = 'example-consumer/web/1.0.0'
        }
    )
}
```

The package script copies host-specific bootstrap SQL files into the active
host data folder and adds those files as separate bootstrap SQL steps after the
neutral OMP initialization script. Module-definition source files normally live
at each module root and are listed in `omp-components.json`; the package script
copies module definitions into `data/global/module-definitions`. Additional
artifact files are copied into `data/global/artifacts` and listed in the
matching config file. Host configuration and config overlay objects are copied
into `data/global/host-configs` and `data/global/config-overlays`. The installer
executable is unchanged and only the selected host config differs between
environments.

Artifact source paths in a bootstrap config can also be written relative to the
selected data level, for example `artifacts/<package>.zip`. The bootstrapper
looks below `data/hosts/<config-file-name-without-extension>` first, then
`data/profiles/<config-file-name-without-extension>`, and then falls back to
`data/global` (`EnumerateHostAndGlobalDataRoots` in
`OpenModulePlatform.Installation/InstallationEngine.Services.cs`). Runtime configuration differences should normally
be captured as config overlay objects in the central library; host-local
artifact overrides should be reserved for bootstrap repair scenarios.

For example, a protected customer package can set:

- `hostAgent.serviceName` to the actual service name used on the servers
- `hostAgent.additionalServiceNamesToRemove` when uninstall packages must remove
  older runtime services that are no longer discoverable from the current
  runtime folder
- `artifactStoreRoot` to the shared ArtifactStore UNC path
- `hostAgent.ensureIisSite`, `hostAgent.iisBinding*`, and app pool identity
  settings when HostAgent should create or repair the IIS site and app pools
- `HostAgent.IisAppPoolOverrides` when one web app must run under a dedicated
  IIS app-pool account. Override keys are matched against app instance key,
  route path, and final app-pool name; apps without a match
  keep using the package-level app-pool identity.
- `HostAgent:FileMirrors` in `hostAgent.appSettings` for shared Content files
- separate SQL/bootstrap JSON files for test and production if paths or host
  keys differ

## Password Handling

New HostAgent-first packages should not store clear-text passwords in either
bootstrap JSON or generated HostAgent appsettings.

The bootstrap JSON may contain portable encrypted values in these fields:
`hostAgent.serviceAccountPassword`, `hostAgent.iisAppPoolPassword`,
`hostAgent.iisAppPoolOverrides.*.password`, `hostAgent.serviceAppPassword`,
and `hostAgent.serviceAppIdentityOverrides.*.password` (the same five that
`scripts/protect-bootstrap-config-secrets.ps1` encrypts and that
`ResolveInstallerSecret` in `OpenModulePlatform.Installation/InstallationEngine.HostAgent.cs`
decrypts). The protection script and fresh-install package builder share this
field list in `scripts/bootstrap-secret-fields.ps1`. The builder also rejects
clear-text `sql.password`, any case-insensitive `*Password` key anywhere under
`hostAgent.appSettings`, `Password=` / `Pwd=` credentials in connection strings,
and `*Password` fields in an adjacent `package.psd1`. Diagnostics name only the
field path, never its value. Empty values are allowed. Encrypted values must
have a valid base64 nonce (12 bytes), nonempty ciphertext, and tag (16 bytes);
the builder checks the envelope structure, not cryptographic authenticity.
The protection script requires **PowerShell 7.4 or later (`pwsh`)** for its
AES-GCM APIs; the package builder also supports Windows PowerShell 5.1.
The protection script does not encrypt arbitrary appsettings or SQL values.
Both scripts reject encrypted `sql.password`: the installation engine does not
decrypt that field. Use SQL integrated security and leave `sql.password` empty
in fresh-install profiles. Configure appsettings through the runtime's supported
secret mechanism instead. Invalid bootstrap JSON produces only a generic error
and the file path, never the parser exception text (which may contain secrets).
Produce values in the
`enc:aesgcm:v1:...` format before packaging the private installer profile. The
portable key can be stored as `security.portableEncryptionKey` or supplied
through `security.portableEncryptionKeyEnvironmentVariable`. When that variable is
named, `scripts/protect-bootstrap-config-secrets.ps1` encrypts with the key from it
and stops if it is not set. The script never generates a new key for a config that
already has encrypted passwords. This encryption is
package-portable by design so the installer can run on the target machine; keep
the key with the same care as the installer package.

A package refresh clears the passwords and `security.portableEncryptionKey` in the
active package-local config and in `configs/*.json`, including `*Password` values
under `hostAgent.appSettings` and passwords in connection strings. Configs outside
the package are not changed. The next install on a host that already has a stored
credential for the same account keeps using it. In other cases, put the password
back first, or name a stored credential with the matching credential key, such as
`passwordCredentialKey` for a per-app override. The installer window has a field
only for the service account password.

During installation the bootstrapper decrypts those values only in memory,
writes them into `hostagent.credentials.json`, and protects that file with
Windows DPAPI using `HostAgent:CredentialStore:ProtectionScope`. Generated
HostAgent appsettings contain only credential keys such as
`HostAgent:IisAppPoolPasswordCredentialKey` and
`HostAgent:SelfUpgrade:ServiceAccountPasswordCredentialKey`. With the default
`LocalMachine` protection scope, the stored password cannot be moved to another
computer and decrypted there. Because any process on the machine that can read
the file could decrypt it under that scope, the bootstrapper also replaces the
file's inherited ACL with one that grants access only to Administrators, SYSTEM,
the installing identity and the HostAgent service account; the HostAgent applies
the same ACL when it writes or copies the store itself. The backup folder that an
install makes of the previous HostAgent installation grants access only to
Administrators, SYSTEM and the installing identity. Every HostAgent install also
applies that restriction to earlier backups and shows a warning for a backup that
cannot be restricted.

Only HostAgent should need a manual service bootstrap. Once HostAgent is running,
application versions should be changed through OMP artifacts and instance
templates.
