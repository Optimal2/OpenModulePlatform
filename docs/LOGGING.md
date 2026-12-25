# Logging with NLog

This solution uses NLog as the shared logging provider for the web hosts, the classic example worker service, and the Windows worker runtime executables.
The guidance in this document applies to the current `0.3.x` release line.

## Web applications

All web projects that call `AddOmpWebDefaults(...)` inherit the same NLog bootstrap from `OpenModulePlatform.Web.Shared`.
This keeps the logging provider and package version centralized while allowing each application to keep its own `appsettings.json` values, such as the log file name.

## Worker service

`OpenModulePlatform.Service.ExampleServiceAppModule` registers NLog directly on its generic host because it runs as its own process and does not consume the shared web project.

## Worker manager and child host

`OpenModulePlatform.WorkerManager.WindowsService` and `OpenModulePlatform.WorkerProcessHost` both register NLog on their generic hosts.

Manager-driven worker plugins, such as `OpenModulePlatform.Worker.ExampleWorkerAppModule`, do not bootstrap logging on their own. They receive `ILogger` dependencies from the child host service provider.

### Worker process host: one file per process

WorkerManager starts one `OpenModulePlatform.WorkerProcessHost` process per worker
instance, all from the same provisioned folder, so they share one log directory:
`<host folder>\..\Logs\WorkerProcessHost` (a sibling of the versioned host folder,
on the drive the host was provisioned to). Each process writes its own file:

- `OpenModulePlatform.WorkerProcessHost-yyyy-MM-dd-<process id>.log`

The first line of every file names the worker instance it belongs to
(`Worker process host starting. BaseDirectory=…, WorkerInstanceKey=…`). Until
0.3.75 all processes wrote to one file per day, and only the process that opened
it first wrote anything: every other worker's lines were lost (measured on one
installation: 36 worker process starts in a day, 2 host start lines on disk, and
no line from any worker of one module in four days of files).

The configuration that runs is the one `Program.cs` sets before the host is built
(`ConfigureDefaultNLog`); `UseNLog()` does not replace it, so the `NLog` section in
the host's `appsettings.json` is not used by a running host (and artifact payloads
strip `appsettings.json` anyway). That section is kept in step with the same file
name.

What the naming guarantees: two worker processes never write the same file, so
no process loses its lines to another, whichever starts first. Files are kept 14
days: every host process deletes this host's files (`OpenModulePlatform.WorkerProcessHost-*.log`,
the old single-file name included) older than 14 days by last write when it
starts, and NLog's `MaxArchiveDays` cleans a running process's own files when it
rolls over to a new day. The startup cleanup keeps a file whose process id
belongs to a running process whatever its age: NLog shares the file for delete,
so without that check a host that has been silent for 14 days would lose its file
and every line it writes until its next day roll-over. A process id that Windows
has reused keeps an expired file until a later start finds the id free. What it
does not guarantee: one file per worker per day
(a worker that is restarted starts a new file, so a day can hold several files
for one worker; find them by the `WorkerInstanceKey` on the first line), and it
does not change the WorkerManager service's own log, which is one process.

## Central system log

Portal, Auth, HostAgent, and WorkerManager also write warnings and errors to
`omp.SystemLog` through an asynchronous NLog database target. File logging remains
the fallback when the database is unavailable. Portal administrators can read the
rows at `/admin/systemlog` with permission `OMP.Portal.SystemLog.View`.

HostAgent prunes rows older than `HostAgent:SystemLogRetentionDays` (90 days by
default; `0` disables pruning). Database logging does not replace the per-process
files described above. Module hosts can adopt the same target, but must configure
it explicitly.

Where the target comes from differs. Portal and Auth declare it in their `NLog`
section (checked in and in `Packaging/appsettings.json`). HostAgent and
WorkerManager attach it in code at startup (`SystemLogNLogTarget.Attach` in each
service), because both run on a settings file that is generated on the host: the
generated WorkerManager and HostAgent configurations described below therefore
contain no `systemlog` target, and do not need one. A `systemlog` target already
present in the configuration is left as it is, and without an `OmpDb` connection
string no target is attached.

## Configuration

Each web host and each .NET service or worker host (HostAgent, WorkerManager,
WorkerProcessHost and the example service) has an `NLog` section in
`appsettings.json`. The Bootstrapper, the Installer and HostAgent Sentinel do not
use NLog.
By default logs are written to:

- `logs/<AppName>-yyyy-MM-dd.log` (one file per process name and day; a host
  that runs several processes of the same executable needs a per-process name,
  see the worker process host above)
- the console output of the running process

The log directory is ignored by Git through `.gitignore`.

Every NLog file target the repository checks in or generates sets
`maxArchiveDays` to 14, so NLog removes a process's own day files older than 14
days when it rolls over to a new day. The sources are:

- the checked-in `appsettings.json` of every web, service and worker host
  project, the example modules included;
- the `Packaging/appsettings.json` of the packaged web apps listed below;
- the `appsettings.json` that `scripts/deployment/package-hostagent-first.ps1`
  registers on the WorkerManager artifact
  (`New-WorkerManagerArtifactConfigurationFile`). A registered file replaces
  HostAgent's built-in template, so this is the configuration a WorkerManager
  installed from that package runs with;
- HostAgent's built-in WorkerManager template, used when no artifact
  configuration file is registered (`ArtifactConfigurationFileWriter.cs`);
- the `NLog` section a HostAgent self-upgrade writes into the next version's
  settings when they have none (`HostAgentSelfUpgradeService.cs`);
- the worker process host, which builds its file target in code
  (`WorkerHostLogFile.RetentionDays`).

`NLogFileTargetRetentionTests` in the HostAgent runtime tests finds the
checked-in sections and the generators by scanning the repository rather than
from a list, so a new source without the limit fails the build.

The limit reaches an existing installation only through new configuration. A
HostAgent self-upgrade adds an `NLog` section only when the settings have none,
so a HostAgent that already carries a section without the limit keeps it until
an operator adds `maxArchiveDays` there. Whether an installed WorkerManager
picks the limit up depends on its registered artifact configuration file being
replaced by the one from a newer package; this has not been measured on a host.

The iFrame web app module is the exception in the other direction: its
checked-in `appsettings.json` has an `NLog` section with the same limit, but the
module has no `Packaging/appsettings.json`, so a deployed iFrame module gets no
`NLog` section from the package and writes no log files unless an operator
supplies one as an artifact configuration file or config overlay.

### Packaged web apps

The checked-in `appsettings.json` of a packaged web app never reaches a host: the
artifact payload strips `appsettings*.json`, and HostAgent writes the component's
`Packaging/appsettings.json` (merged over its built-in web-app template) instead.
The built-in template carries no `NLog` section, so a component packaged without
one runs with no log targets at all. The Portal, Auth, Content, and Context Guard
components therefore supply an artifact configuration file from
`Packaging/appsettings.json`; components without such a row need another explicit
runtime configuration source if file logging is required.
`PackagedNLogConfigurationTests` in the Portal test project parses the Portal,
Auth, Content and Context Guard packaged and checked-in sections, plus the iFrame
checked-in section, the way NLog does at startup, and checks that each file
target keeps 14 days. Web apps that go through
`UseOmpWebDefaults` render the request correlation id with
`${scopeproperty:item=CorrelationId}` in their layouts (see
`docs/conventions/logging.md`); the Auth app has its own pipeline without that
scope and leaves the renderer out.
