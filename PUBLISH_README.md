# OMP publish helper

This helper publishes the currently publishable OMP projects and skips the shared library projects.

## Included projects

- OpenModulePlatform.Portal
- OpenModulePlatform.Auth
- OpenModulePlatform.Web.ContentWebAppModule
- OpenModulePlatform.Web.ContextGuardModule
- OpenModulePlatform.Web.iFrameWebAppModule
- OpenModulePlatform.Service.ExampleServiceAppModule
- OpenModulePlatform.Web.ExampleServiceAppModule
- OpenModulePlatform.Web.ExampleWebAppBlazorModule
- OpenModulePlatform.Web.ExampleWebAppModule
- OpenModulePlatform.Web.ExampleWorkerAppModule
- OpenModulePlatform.Worker.ExampleWorkerAppModule
- OpenModulePlatform.HostAgent.WindowsService
- OpenModulePlatform.WorkerManager.WindowsService
- OpenModulePlatform.WorkerProcessHost
- OpenModulePlatform.Bootstrapper
- OpenModulePlatform.HostAgent.Sentinel (standalone .NET Framework 4.8 alarm
  service; `omp-components.json` declares its payload zip, so
  `package-hostagent-first.ps1` expects this publish folder)

The list is the `$projects` array in `publish-all.ps1`.

Excluded on purpose:

- Shared libraries such as `OpenModulePlatform.Web.Shared`,
  `OpenModulePlatform.Artifacts`, `OpenModulePlatform.EventPublisher.*`,
  `OpenModulePlatform.Installation`, and `OpenModulePlatform.Worker.Abstractions`
  are included through their consuming applications rather than published as
  standalone runtime folders.
- `OpenModulePlatform.Installer` is published by
  `scripts/deployment/build-fresh-install-package.ps1` when a first-install
  package is built; it is not part of the HostAgent-first runtime publish set.

## What changed in this fixed version

- Native `dotnet` commands are now executed with `$PSNativeCommandUseErrorActionPreference = $false` in the function's own scope, not in a child script block, so the exit code and output are captured.
- Restore and publish output are captured into log files instead of surfacing as `NativeCommandError` from stderr.
- The script requires `OpenModulePlatform.slnx` in the repo root.
- Restore now writes to `artifacts\publish\restore.log`.

## Basic usage

Run the script from the repo root:

```powershell
.\publish-all.ps1 -Configuration Release -OutputRoot "G:\OMP\Publish\OMP" -Restore -CleanOutput
```

For the standard local runtime layout, copy or deploy these published folders:

```text
OpenModulePlatform.Portal                 -> G:\OMP\Sites\Portal
OpenModulePlatform.Auth                   -> G:\OMP\WebApps\auth
OpenModulePlatform.Web.ContentWebAppModule -> G:\OMP\WebApps\content
OpenModulePlatform.Web.ContextGuardModule -> G:\OMP\WebApps\context-guard
OpenModulePlatform.Web.iFrameWebAppModule -> G:\OMP\WebApps\iFrameWebAppModule
OpenModulePlatform.HostAgent.WindowsService -> G:\OMP\Services\HostAgent
OpenModulePlatform.WorkerManager.WindowsService -> G:\OMP\Services\WorkerManager
OpenModulePlatform.WorkerProcessHost      -> G:\OMP\Services\WorkerProcessHost
```

The Portal IIS application can then point to `G:\OMP\Sites\Portal`; the Windows services should point to their corresponding service folders.

## Local Windows service names

The standard local service names are:

```text
OMP.HostAgent
OMP.WorkerManager
```

Use those names when stopping or starting the runtime around publish operations.

Default usage without an explicit output root is also supported:

```powershell
.\publish-all.ps1 -Restore -CleanOutput
```

Run in parallel with four workers:

```powershell
.\publish-all.ps1 -Restore -CleanOutput -Parallel -MaxParallel 4
```

Publish for Windows x64 framework-dependent:

```powershell
.\publish-all.ps1 -Restore -CleanOutput -Parallel -MaxParallel 4 -Runtime win-x64 -SelfContained:$false
```

Publish for Windows x64 self-contained:

```powershell
.\publish-all.ps1 -Restore -CleanOutput -Parallel -MaxParallel 4 -Runtime win-x64 -SelfContained:$true
```

## Output

The default output root is:

```text
artifacts\publish\<ProjectName>
```

Each project also gets its own log file:

```text
artifacts\publish\<ProjectName>.publish.log
```

Restore also gets its own log file:

```text
artifacts\publish\restore.log
```


## Example module folder layout

First-party OMP modules such as `OpenModulePlatform.Web.ContentWebAppModule`
and `OpenModulePlatform.Web.iFrameWebAppModule` live in the repository root and
are usable platform modules. They are not examples or templates.

Example modules use this layout:

```text
examples/<ModuleName>/
  sql/
    1-setup-*.sql
    2-initialize-*.sql
  WebApp/
  WorkerApp/      # when the module includes a worker app
  ServiceApp/     # when the module includes a Windows service app
```

The folder directly under `examples` is always the module folder. Application
projects live under app-specific subfolders such as `WebApp`, `WorkerApp`, or
`ServiceApp`. SQL scripts are module-owned and stay in the module-level `sql`
folder, not under an individual app project.


## Local runtime configuration

Published service folders need runtime `appsettings.json` files with real local
paths and a real OMP database connection string. Repository defaults intentionally
keep those values empty.

For a local development machine, prefer the HostAgent-first installer in
`installer/`. HostAgent writes built-in runtime configuration files and applies
artifact configuration-file rows or config overlays during deployment.

The standard service names are:

```text
OMP.HostAgent
OMP.WorkerManager
```

The WorkerManager runtime config must point to:

```text
G:\OMP\Services\WorkerProcessHost\OpenModulePlatform.WorkerProcessHost.exe
```

and normally uses database catalog mode:

```json
"CatalogMode": "OmpDatabase"
```

## Refreshing an installed package during development

The command-line installer can rebuild an installed package from source and
stage it for import: `--refresh-installer-package`, `--refresh-and-stage-package`,
`--skip-refresh`, `--wait-for-import`, `--wait-for-import-seconds` and
`--check-developer-source-status`. They are documented together, with how they
differ from `--sync-package-objects` and how the runner signature gate behaves,
in [docs/HOST_AGENT_FIRST_INSTALL.md](docs/HOST_AGENT_FIRST_INSTALL.md#refreshing-and-staging-a-package).

For a change that touches only the installer, raise the package identity with
`.\scripts\omp\bump-version.ps1 -RepositoryOnly` -- the installer package takes
its identity from `repositoryVersion`, and there is no Bootstrapper component to
bump.
