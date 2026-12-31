# Diagnostics Scripts

## Deployment drift

`Get-OmpDeploymentDrift.ps1` reads the same deployment-drift picture as the
Portal's Host deployments page (HostDrift summary/details) plus artifact
provisioning and worker runtime state, directly from the database. After the
version picture has been read, it requests each desired web app instance's
base path with a GET and classifies the HTTP status:

- `200`, `301`, `302`, `401`, `403` -> `Started`
- `404` -> one more GET goes to `<base path>/health/ready`. Only some OMP web
  apps map that anonymous endpoint: the auth app maps it through
  `MapOmpHealthEndpoints` in `OpenModulePlatform.Web.Shared` and the Portal
  maps it directly, while the module web apps map no health endpoint
  (`docs/ARCHITECTURE.md`). `200` there is `Started`: an app with no
  page at its root (the auth app answers only `/login` and mapped endpoints)
  is healthy but answers `404` at `/`. `500`-`599` there is `NotHealthy` (the
  status code that decided the class is recorded). Anything else there --
  another status, a redirect, or no response at all -- keeps `NotReached`
  with the `404` code: an app with neither a root page nor that endpoint
  stays `NotReached`. The health request is only sent when the base path
  answered `404`, so an app that answers at its base path is still probed
  exactly once. The row records that the health path decided the class with
  a fixed sentence in `Reason`; no URL is ever echoed.
- `500`-`599` -> `NotHealthy` (the status code is recorded)
- no response (connection refused, DNS failure, timeout, TLS failure) or no
  resolvable URL -> `Unmeasured`
- any other HTTP status (other 1xx/3xx/4xx, for example `303`, `307`, `308`,
  `400`, `405`) -> `Responded` (the status code is recorded). The app answered,
  so it started; the status is outside the started set but does not block
  convergence and does not change the exit code. The human-readable output
  lists these apps with their HTTP code so an operator can still see them.

`NotReached`, `NotHealthy` and `Unmeasured` count against convergence: the run
exits non-zero, following the script's UNVERIFIABLE philosophy (a gate that
cannot reach an app must not certify it). `Started` and `Responded` do not block
convergence. Neither request follows redirects, sends credentials, keeps
cookies, or prints setting values or URLs -- the snapshot carries only
host key, app instance key, status class, HTTP code, and a fixed-sentence
reason.

The URL comes from the OMP data model the HostAgent deploys from:
`omp.AppInstances.PublicUrl` wins when set, otherwise `omp.Hosts.BaseUrl`
plus the instance route (`RoutePath`, falling back to `InstallationName`
unless it is the site-root `portal`). `-ProbeBaseUrl` overrides the host
base address for every probe so tests can point at a stub server; production
never sets it. `-ProbeTimeoutSeconds` (default 10) bounds each request. In
`-Wait` mode the version picture is polled, but the web probe runs only once
the picture has converged, not on every poll.

## SQL access of web app runtime accounts

For every enabled web app the script also resolves the Windows account the
app runs as and checks it against the OMP database's SQL Server -- read-only:
server login present? database user present? `db_datareader`/`db_datawriter`
memberships present? A missing login or a missing database user is DRIFT
(the overall result is no longer "in sync"), with the administrator SQL an
operator runs by hand (`CREATE LOGIN [x] FROM WINDOWS;`,
`CREATE USER [x] FOR LOGIN [x];`, `ALTER ROLE ... ADD MEMBER [x];`). The
script never executes `CREATE LOGIN`, `CREATE USER`, `ALTER ROLE` or `GRANT`.

The account is resolved from what OMP already knows, then live IIS:
`HostAppDeploymentStates.ActualRuntimeIdentity` wins when recorded, else
`DesiredRuntimeIdentity`, else the pool's configured identity read from IIS
on this machine (`SpecificUser` -> that account, `ApplicationPoolIdentity`
(or an empty identity type) -> `IIS APPPOOL\<pool>`). A built-in pool identity
(`NetworkService`, `LocalSystem`, `LocalService`) or a pool that cannot be
read here is not resolved to an account.

Each distinct account is checked ONCE (apps sharing one identity are reported
once, listing the apps) with one `SqlAccess` record per account carrying
`Account`, `Kind` (`SpecificUser`, `AppPoolIdentity`, `Reported`, `Desired`,
`BuiltIn`, `Unknown`), `Access` (`Ok`, `LoginMissing`, `UserMissing`,
`RoleIncomplete`, `Unmeasured`), the using apps and pools, the individual
findings, the remediation SQL, and a fixed-sentence reason. `LoginMissing`,
`UserMissing` and `RoleIncomplete` fail convergence. A check that cannot be
made is `Unmeasured`. It remains visible in `SqlAccess` with its reason and
no remediation SQL. It neither confirms access nor affects convergence.
Examples include the following conditions.

- a lookup fails for one account. The reason includes the SQL error number
  when available, and checks continue for the other accounts.
- the caller cannot read server principals (needs `VIEW ANY DEFINITION` or
  `sysadmin`/`securityadmin` membership; without it a missing login is
  indistinguishable from an invisible one, so nothing is claimed);
- the pool identity cannot be read on this machine (run the script on the web
  host, where the IIS `WebAdministration` module sees the pools; anywhere else
  those accounts stay unverified).

Keep `DeploymentDiagnostics.ps1` beside both deployment scripts. They report
stored `SqlAccess.Unmeasured` lines with one or two string parameters under
`Information` in JSON and separately in console output. Other warning lines
still count as warnings. Failures take precedence.

```powershell
.\Get-OmpDeploymentDrift.ps1
.\Get-OmpDeploymentDrift.ps1 -Json
.\Get-OmpDeploymentDrift.ps1 -Wait -TimeoutSeconds 300
```

Both the human-readable and the `-Json` output carry per-app health
(`WebHealth`: host key, app instance key, status class, HTTP code).

This folder contains operational diagnostics that are safe to run on an OMP host
without changing IIS, Windows service state, or SQL data.

## HostAgent

Run the administrator diagnostics from an elevated PowerShell session:

```powershell
.\Test-HostAgentAdminDiagnostics.ps1 `
  -ServiceName 'OMP.HostAgent' `
  -AppPath 'D:\OMP\Services\HostAgent' `
  -OutputPath '.\hostagent-admin.json'
```

Run the runtime-identity diagnostics from a PowerShell session started as the
same Windows account that runs the HostAgent service:

```powershell
.\Test-HostAgentRuntimeIdentityDiagnostics.ps1 `
  -ServiceName 'OMP.HostAgent' `
  -AppPath 'D:\OMP\Services\HostAgent' `
  -OutputPath '.\hostagent-runtime.json'
```

The runtime script does not execute a HostAgent cycle by default. Add `-RunOnce`
only when you intentionally want to run one cycle and potentially process files
already waiting in the configured import folder.

## OMP Web App

Run web-app diagnostics from an elevated PowerShell session on the target host.
The script is read-only and collects IIS, deployed-file, OMP database, log,
event-log, and optional HTTP probe data for one web application:

```powershell
.\Test-OmpWebAppDiagnostics.ps1 `
  -ServiceName 'OMP.HostAgent' `
  -HostAgentPath 'D:\OMP\Services\HostAgent' `
  -RoutePath 'my-web-app' `
  -AppInstanceKey 'my_web_app' `
  -Url 'https://example.invalid/my-web-app' `
  -OutputPath '.\omp-webapp-my-web-app.json'
```

Module-specific checks live outside this repository. Pass one or more scripts
with `-ModuleCheckScript`, or place them in a `module-checks` folder next to
the diagnostics script (the folder is gitignored). Each script is dot-sourced
with `-Config <effective appsettings>` after the shared checks, so it can call
`Add-Check`, `Get-ConfigValue`, `Invoke-SqlRows` and the other helper functions
defined by `Test-OmpWebAppDiagnostics.ps1`:

```powershell
param([System.Collections.IDictionary]$Config)

if (-not $Config.Contains('ExampleModule')) { return }
$schema = [string](Get-ConfigValue -Config $Config -Path 'ExampleModule:DataSchema' -Default 'omp_example_module')
Add-Check 'Module compatibility' 'ExampleModule data schema' 'Info' "DataSchema=$schema"
```
