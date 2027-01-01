# HostAgent

HostAgent is host-local OMP/ODV infrastructure. It is intentionally generic and
is not tied to any specific consumer module.

Artifact versions and stable identifiers follow
`docs/VERSIONING_AND_IDENTITIES.md`. HostAgent deploys the artifact selected by
OMP metadata; it does not infer the latest version from file or folder names.

## Implemented

- Windows Service project: `OpenModulePlatform.HostAgent.WindowsService`
- Shared runtime project: `OpenModulePlatform.HostAgent.Runtime`
- Host heartbeat via `omp.Hosts.LastSeenUtc`
- Desired artifact discovery from:
  - app instances assigned to the host
  - worker instances assigned to the host
  - explicit `omp.HostArtifactRequirements`
- Immutable local artifact cache under `HostAgent:LocalArtifactCacheRoot`
- Central artifact root resolution via `HostAgent:CentralArtifactRoot`
- File and directory SHA-256 verification
- Provisioning state in `omp.HostArtifactStates`
- IIS web app deployment for provisioned `web-app` artifacts when
  `HostAgent:DeployWebApps` is enabled
- Windows service deployment for provisioned `service-app` artifacts when
  `HostAgent:DeployServiceApps` is enabled
- Provisioning for `worker-host` artifacts such as WorkerProcessHost; these are
  cached for WorkerManager rather than deployed as standalone services
- HostAgent self-upgrade preparation and takeover for desired
  `host-agent` artifacts registered in `omp.HostAgentDesiredStates`
- Web app deployment state in `omp.HostAppDeploymentStates`
- Per-host Portal health state in `omp.WebAppHealthStates`
- Database-backed HostAgent job queue in `omp.HostAgentJobs`, currently used
  for central artifact store, host-local artifact cache cleanup, and
  maintenance scan/cleanup tasks requested from Portal maintenance and
  Portal web-app health operations; HostAgent itself also enqueues a
  detect-only maintenance scan for its own host on a schedule
  (`HostAgent:MaintenanceScanIntervalMinutes`, default 1440)
- Local named-pipe RPC for synchronous artifact provisioning:
  - operation: `ensureArtifact`
  - operation: `quiesce`
  - request fields: `artifactId`, optional `desiredLocalPath`
  - response fields: `success`, `state`, `localPath`, `contentSha256`, `errorMessage`

## Artifact content verification

HostAgent verifies every artifact against `omp.Artifacts.Sha256` twice: the copy
already in the local cache, and a freshly staged copy from the central artifact
root before it is moved into the cache. A cached copy that fails is moved to
`<version>.corrupt-<timestamp>` (at most one is kept) and the artifact is staged
again; a staged copy that fails ends the attempt with provisioning state
4 (hash mismatch). A verified cached copy is not re-hashed while its size and
modification-time signature is unchanged, except once an hour.

The hash of a single-file artifact is the SHA-256 of the file. The hash of a
directory artifact covers every file below it that is not reached through a
junction or symlink: relative path with `/`, UTF-8, one zero byte, then the file
content, in sorted relative-path order.

**Canonical ordering.** Relative paths are sorted with the ordinal comparer.
Everything registered since HostAgent 0.3.340 (and the Portal and Bootstrapper
built from the same source) uses this definition, in the HostAgent import, the
Portal import and upload, and the Bootstrapper.

**Rows registered before that.** Earlier versions sorted the paths
case-insensitively. For most trees both orderings are the same and so is the
hash, but not for a tree that mixes upper- and lower-case leading characters
(`B.txt` next to `a.txt`). A registered `omp.Artifacts.Sha256` is kept for as
long as the content is unchanged (see "Registered hashes are kept" below), so
every comparison between a freshly computed hash and a registered one accepts
either definition (`ArtifactRegisteredHash` in `OpenModulePlatform.Artifacts`):

- The canonical hash is compared first. Only when it differs is the older
  ordering computed, and only for a directory whose two orderings actually
  differ, so artifacts registered with the canonical hash cost nothing extra.
- Both definitions read exactly the same files and bytes with the same link
  guard. Content that changed matches neither and is refused as before.
- When the older ordering is what matches, HostAgent reports the registered
  value as the artifact's content hash. `omp.HostArtifactStates.ContentSha256`
  and `omp.HostAppDeploymentStates.ContentSha256` therefore keep the values
  they had before the upgrade and nothing is redeployed because of the
  ordering change.
- HostAgent remembers which cached artifacts matched through the older
  ordering and tries it first on the hourly re-hash, so such an artifact is
  still read once per verification.
- The first time an artifact is accepted this way in a process, HostAgent logs
  one Information line with `ArtifactId` and `Version` ("verified through the
  legacy (case-insensitive) path ordering"). The imports log the same when a
  re-imported package matches a row that way.

The same rule applies where a package is compared with an already registered
version: the HostAgent and Portal package imports, the Portal artifact upload
and the Bootstrapper pre-stage gate treat unchanged content as identical, not as
"different content under the same version".

Not covered: the check that rejects a package whose content is byte-identical
to an artifact of a *different* component looks the canonical hash up in
`omp.Artifacts.Sha256`, so it does not find a twin that is still registered
with the older ordering. That check guards against a packaging mistake, not
against tampering.

**Registered hashes are kept.** No path replaces the registered hash of an
existing artifact version while its content is unchanged, so an upgrade does not
redeploy anything:

- The HostAgent and Portal package imports and the Portal artifact upload
  treat matching content as already imported and leave the row alone. They
  write a hash only for a new identity, for a row that carries no hash, or
  (Portal, with replacement confirmed) for content that differs.
- The Installer and Bootstrapper register every artifact in their package,
  also one whose version is already registered. They read the registered
  value first and store it back untouched when the content matches it under
  either definition (`RegisterArtifactContentAsync` in
  `InstallationEngine.Artifacts.cs`); the install log notes when that was the
  older ordering. Fast mode reuses the existing row without hashing at all.
- The canonical hash is written when the artifact is new, when the row has no
  hash, and when the content really differs from the registered value. Only
  the last case changes what HostAgent reports for an existing artifact, and
  then the apps using it are redeployed, as they must be.

Between the ordering change (commit a9ac390f, HostAgent 0.3.340) and this rule,
an Installer or Bootstrapper run outside fast mode wrote the canonical hash
over every artifact it registered again. For an artifact whose two orderings
differ that changed the reported hash without any change in content, and each
unbumped app using it was redeployed once, with the application pool recycle
or service restart a deployment involves. Rows rewritten that way now hold the
canonical hash and are simply verified through it.

**Possible follow-up, not implemented.** Nothing converts the older values.
Recomputing `omp.Artifacts.Sha256` with the canonical ordering everywhere is a
data migration that needs its own decision: it has to read every artifact from
the central store, it changes the value every host compares against, and the
`ContentSha256` columns above would have to move with it or each affected app
is redeployed once. Until then the two-definition comparison has to stay.

### Recovery after HostAgent 0.3.340 to 0.3.342

Those versions compared with the canonical hash only. On a host that ran one of
them, every directory artifact registered with the older ordering and a tree
whose two orderings differ was reported as "Local artifact hash mismatch", its
cached copy was moved to `<version>.corrupt-<timestamp>`, and the fresh copy
was then rejected with "Downloaded artifact hash mismatch" on every cycle.

- A HostAgent with the two-definition comparison (0.3.343 or later) stages
  those artifacts from the central artifact root again and accepts them. No
  manual step is needed for that.
- The quarantined `<version>.corrupt-<timestamp>` folders are not restored and
  not removed by this. HostAgent deletes such a folder only when the same
  artifact fails verification again, and the artifact cache cleanup job
  deletes the artifact folders it is given, not their quarantined siblings
  (read from `ArtifactProvisioner.cs` and `HostAgentJobProcessor.cs`). They
  hold a complete, unchanged copy of the artifact and can be deleted once the
  artifact is provisioned again.
- Where the cached folder was in use by a running process, the move into
  quarantine failed. Such an artifact was never quarantined; the provisioning
  attempt ended with an error on every cycle instead, and the cached copy is
  accepted in place by the corrected HostAgent.

### Mixed HostAgent versions

Derived from the code, not measured. HostAgent 0.3.339 and earlier know only
the older ordering. They therefore reject an artifact whose
`omp.Artifacts.Sha256` was registered with the canonical ordering, when its
tree is one where the two orderings differ. A row gets the canonical hash when
it is new and imported by HostAgent 0.3.340 or later, imported or uploaded
through a Portal built after the ordering change, or registered by an installer
built after it. In an installation with several hosts, upgrade HostAgent on every
host to a version with the two-definition comparison before importing new
artifacts.

## SQL objects

- `omp.HostArtifactRequirements`
- `omp.HostArtifactStates`
- `omp.HostAppDeploymentStates`
- `omp.HostAgentDesiredStates`
- `omp.HostAgentRuntimeStates`
- `omp.HostAgentLeases`
- `omp.AppDeploymentLeases`
- `omp.HostAgentJobs`
- `omp.MaintenanceFindings`
- `omp.WebAppHealthStates`
- `omp.WorkerInstances`
- `omp.WorkerInstanceRuntimeStates`

`omp.WorkerInstances` introduces process-level desired state below an `omp.AppInstances` row. This supports modules where one app instance needs multiple isolated worker processes, for example one process per channel.

A null `omp.WorkerInstances.ArtifactId` is an inheritance marker, not an unfilled
pointer: desired-state resolution uses `COALESCE(wi.ArtifactId, ai.ArtifactId)`,
so the worker uses its app instance's artifact. Artifact auto-apply deliberately
fills null app-instance and template pointers, and updates non-null worker
overrides, but leaves null worker pointers null so they continue inheriting when
the app instance moves to a newer artifact.

## HostAgent job queue

Portal and other trusted platform components can enqueue host-specific or
global work in `omp.HostAgentJobs`. Host-specific jobs have `HostId` set and are
claimed only by that host. Global jobs have `HostId = NULL` and can be claimed
by the first enabled HostAgent that sees the job. HostAgent records a lease
while it runs a job and marks the final state as succeeded, warning, or failed.
Expired running jobs may be claimed again until `MaxAttempts` is reached; after
that they are marked failed.

The cleanup job types are:

- `ArtifactRetentionCleanup` - global maintenance job created by Portal. The
  first HostAgent that claims it recomputes retention candidates, deletes only
  unreferenced old artifact rows in the database, deletes central
  `ArtifactStore` payload folders, and queues follow-up store/cache cleanup jobs
  in the same database transaction as a crash-safe fallback.
  This keeps the database and filesystem cleanup under the HostAgent security
  context, which normally has the broader database and filesystem permissions
  required for maintenance.
- `ArtifactStoreCleanup` - lower-level global cleanup job for deleting specific
  central artifact store paths below `HostAgent:CentralArtifactRoot`.
  HostAgent refuses to delete the artifact store root, `_available`, `.staging`,
  rooted paths, or paths that escape the configured root. It also skips a path if
  any remaining `omp.Artifacts` row still references the same relative path.
- `ArtifactCacheCleanup` - host-specific job created by artifact retention
  cleanup, one payload per host cache that may contain now-orphaned local
  artifact folders.
  HostAgent only deletes paths inside `HostAgent:LocalArtifactCacheRoot`, refuses
  to delete the cache root or `.staging`, and skips paths that are still
  referenced by current host state.
- `MaintenanceScan` - global or host-specific scan requested by Portal
  maintenance, or enqueued by HostAgent itself for its own host every
  `HostAgent:MaintenanceScanIntervalMinutes` minutes (default 1440; `0`
  disables the schedule; see `MaintenanceScanScheduler`). The global scan
  records stale HostAgent runtime-state rows that are inactive, unleased, and
  no longer match desired state. The host-specific scan records:
  - stopped old HostAgent Windows services and HostAgent install or staging
    directories below the configured HostAgent install root
    (`BuildHostAgentLeftoverFindings`)
  - leftover WorkerManager services (`BuildWorkerManagerLeftoverServiceFindings`)
  - orphaned service-app directories and Windows services below the services
    root that no `AppInstance` on the host owns, legacy/unprefixed duplicate
    ("twin") services of a claimed canonical service, and services under the
    services root that share a display name (`BuildOrphanServiceAppFindings`).
    Ownership is judged from two sets: what the HostAgent deploys right now,
    and every instance on the host that can show a claim whether or not it is
    enabled, allowed or desired: a recorded deployment
    (`omp.HostAppDeploymentStates.TargetPath`, which survives the instance
    being disabled) or an install path / installation name
    (`GetHostOwnedServiceAppDeploymentsAsync`). Ownership follows the
    instance's host scope: an instance moved to another host no longer owns
    the directory it left behind here. Directories below a path in
    `HostAgent:MaintenanceAllowedDirectories` (host-local, absolute paths,
    below the services root) are owned by declaration. The Windows-service
    cleanup refuses a service an instance on the host owns, active or paused. The local artifact cache, the maintenance
    quarantine, the active HostAgent directories and the credential-store
    directories are never flagged
  - orphaned `omp.Hosts` rows: hosts without an environment, not belonging to
    an active `omp.Instances` row, and with no app instances
    (`BuildOrphanHostFindings`)

  Scan jobs only create or reopen rows in `omp.MaintenanceFindings`; they do
  not delete any finding's target. A host-specific scan also sweeps the
  maintenance quarantine, which removes quarantined copies past the age or size
  limit.
- `MaintenanceCleanup` - global or host-specific cleanup request for selected
  `omp.MaintenanceFindings` rows. HostAgent revalidates every target immediately
  before cleanup. It refuses to remove the active HostAgent service, running
  services, directories outside the configured install root, the install root
  itself, the active process directory, credential-store directories (and any
  parent of them), the local artifact cache root (and anything inside or
  containing it), the maintenance quarantine (and anything inside or containing
  it), and directories still referenced by HostAgent services. A stopped Windows
  service that no instance on the host owns is deleted only when it is one the
  scan can report: its name has a known or configured HostAgent prefix, it has a
  WorkerManager name and a running WorkerManager service uses the same
  executable, or its executable is below `HostAgent:ServicesRoot`. Any other
  service is `Skipped` with the reason, and so is one without a HostAgent name
  whose executable path cannot be read. A duplicate ("twin") service has its own
  checks and may be stopped before it is deleted. A directory that
  passes every check is not deleted but moved to the maintenance quarantine
  (`HostAgent:MaintenanceQuarantine`, default `.maintenance-quarantine` below
  the services root and, when it differs, below the HostAgent install root;
  the one on the directory's own volume is used) with a `.quarantine.txt` sidecar
  naming its origin, finding and time; the quarantine is swept after each host
  maintenance job by age (`RetentionDays`, default 30) and size
  (`RetentionMaxBytes`, default 4 GB, oldest first, the newest entry always
  kept). `IsEnabled: false` restores direct deletion, while the guards keep
  protecting a quarantine folder that is still on disk. The quarantine root
  must not be named like a HostAgent install directory (`HostAgent*`), which
  the self-upgrade sweep deletes outside these guards. The orphan scan never
  flags the quarantine root. A target on another volume than the quarantine
  is refused (the entry reports Skipped) until `Path` is configured on that
  volume.
- `WebAppHealthProbe` - host-specific Portal health probe requested from the
  operations page. It calls the configured Portal readiness endpoint and writes
  `omp.WebAppHealthStates`. The request can optionally ask HostAgent to recycle
  the Portal app pool when the probe is unhealthy.
- `RecycleWebAppAppPool` - host-specific manual recycle of a managed web-app
  app pool. The first implementation targets the Portal health row and records
  the action in `omp.WebAppHealthStates`.
- `CollectWebAppLogs` - host-specific diagnostic job that reads a bounded tail
  of the latest Portal log file and stores the result on the job row for review
  from Portal.

Artifact retention cleanup protects artifact versions that are still referenced
by desired state, current app deployment state, host requirements, templates, or
active HostAgent runtime state. Portal only previews candidates and queues the
global job; the HostAgent recomputes the candidate set at execution time before
it changes the database or filesystem.

Maintenance findings use these statuses:

- `Open` - visible in Portal and eligible for cleanup or ignore.
- `Ignored` - hidden until a future scan reports the same target again.
- `CleanupQueued` - selected for a queued cleanup job.
- `Cleaned` - cleanup completed or the target was already missing.
- `Failed` - cleanup attempted but failed; the row is visible again.
- `Skipped` - HostAgent intentionally skipped the target because a safety check
  failed.

The job loop is enabled by default:

```json
{
  "HostAgent": {
    "ProcessHostAgentJobs": true,
    "MaxHostAgentJobsPerCycle": 5
  }
}
```

## Worker Manager integration

Worker Manager can be configured to call HostAgent before starting a worker process if the plugin artifact is missing locally.

```json
{
  "WorkerManager": {
    "HostAgentRpc": {
      "Enabled": true,
      "PipeName": "",
      "TimeoutSeconds": 60
    }
  }
}
```

An empty `PipeName` resolves to:

```text
OpenModulePlatform.HostAgent.{HostKey}
```

HostAgent creates the pipe with an explicit ACL. By default it allows only
local Administrators, `LocalSystem`, and the running HostAgent service
identity. `LocalService` and `NetworkService` are deliberately not included:
granting them would let any unrelated service under those well-known accounts
call the pipe. Clients that run under another account (a WorkerManager that is
not `LocalSystem`, for example) are added with `RpcAllowedClientAccounts`, or
by Windows service name with `RpcAllowedClientServiceNames`. The `quiesce`
operation is additionally restricted to `LocalSystem` and administrators
regardless of the ACL:

```json
{
  "HostAgent": {
    "EnableRpc": true,
    "RpcAllowedClientAccounts": [
      "<worker-manager-account>"
    ],
    "RpcAllowedClientServiceNames": [
      "OMP.WorkerManager"
    ]
  }
}
```

HostAgent also logs the connected caller identity after each RPC pipe
connection for audit. The pipe ACL remains the authoritative enforcement
boundary.

The manager still owns process lifecycle. HostAgent only provisions artifacts and reports host/artifact state.

## IIS web app deployment

HostAgent can deploy IIS-hosted web apps after their artifacts have been
provisioned to the local artifact cache. This is enabled with:

```json
{
  "HostAgent": {
    "DeployWebApps": true,
    "IisSiteName": "OpenModulePlatform",
    "EnsureIisSite": true,
    "IisBindingProtocol": "http",
    "IisBindingPort": 8088,
    "WebAppsRoot": "<web-apps-root>",
    "PortalPhysicalPath": "<portal-site-root>",
    "UseAppOfflineForWebAppDeployment": true
  }
}
```

The deployment handler consumes enabled `omp.AppInstances` on the local host
whose artifact has `PackageType = 'web-app'` and a successful
`omp.HostArtifactStates` row. It resolves the target path from
`AppInstances.InstallPath` when set, otherwise from the IIS route path under
`HostAgent:WebAppsRoot`. The site-root portal app uses
`HostAgent:PortalPhysicalPath`.

A deployment is skipped as already applied only when the deployed artifact id,
source path, target path, runtime name, and artifact content SHA-256 all match
the desired state. The content hash comparison uses
`omp.HostArtifactStates.ContentSha256` (desired) against
`omp.HostAppDeploymentStates.ContentSha256` (deployed), so replacing the
content behind an existing artifact id and version still triggers a
redeployment on the next cycle once the local artifact cache has been
re-provisioned.

When `HostAgent:EnsureIisSite` is enabled, HostAgent also creates or updates the
configured IIS site, app pools, and IIS applications before it mirrors files.
This is the normal HostAgent-first bootstrap path for a blank machine. Existing
installations can leave it disabled when IIS is managed outside HostAgent.
App pool names are generated from `HostAgent:IisAppPoolNamePrefix` and the OMP
app instance key. When app pools must run as a specific Windows identity, set
`HostAgent:IisAppPoolUserName` plus
`HostAgent:IisAppPoolPasswordCredentialKey`. The key is resolved from the local
HostAgent credential store. The legacy `HostAgent:IisAppPoolPassword` setting is
accepted only for old appsettings files and should not be written by new
installations.
HostAgent also clears the IIS Anonymous Authentication username and password for
managed sites and applications. That makes anonymous requests execute as the app
pool identity instead of the machine-level IUSR account, which keeps static
apps and ASP.NET apps on the same filesystem permission model.

App-pool directory grants check for reparse points strictly below `HostAgent:WebAppsRoot`
down to the application or its `logs` directory, including all intermediate directories.
The administrator-configured root itself is trusted and is never checked, even when
it is a junction or volume mount point. Ancestors above it are also never checked.
For a Portal or explicit absolute installation outside that tree, the application
directory itself is the trusted, excluded boundary. A reparse point on an application
directory below the configured root stops a required Portal grant with an error; an optional
log-directory grant emits a Warning, skips the grant, and lets deployment continue.
The same rejection applies to reparse points on intermediate directories below the
boundary. Other users of the shared reparse-point guard retain its inclusive-root checks.

These checks run before directory creation and again before `icacls`, but are
not atomic with those operations. A local principal with directory write/rename
rights can replace a path in that TOCTOU window. `icacls /L` limits traversal of
a replaced leaf link; it does not prevent replacement of an ancestor directory.
Deployment-directory ACLs must therefore restrict who can change those paths.

After a web app is deployed (or re-applied), HostAgent performs a read-only
SQL access check for the Windows account its application pool runs as.
HostAgent and the installer match the login SID to the database user, even
when the names differ. Access is sufficient for `dbo`, members of `db_owner`,
members of both `db_datareader` and `db_datawriter`, or a `sysadmin` even
without a database user.
The account is the configured pool identity (`HostAgent:IisAppPoolUserName` or
a per-app override), or `IIS AppPool\<pool>` when the pool runs as
ApplicationPoolIdentity. A visibly missing login takes precedence. When
server principals are hidden, the probe uses visible database evidence.
An unresolved check stays Unmeasured. A missing login, missing
user, or missing role membership is appended to
`omp.HostAppDeploymentStates.LastWarning` as a structured `SqlAccess.*` line
(the Portal renders it with the administrator SQL to run); the deployment
itself still succeeds. HostAgent never creates logins and never grants
server-level permissions. Each distinct account is probed once per deployment
cycle. No database schema change is involved: the check reuses the existing
`LastWarning` column.

HostAgent still reports the current SQL diagnostic on each deployment cycle.
It logs the first diagnostic per app instance after a restart and logs again
when the code, parameters, message or underlying exception type or message
changes. Unmeasured results and the clearing of a previous diagnostic are
logged at Information level. If no probe is configured for a resolved
account, HostAgent logs a previous diagnostic as cleared once. This does
not verify access. Apps absent from the cycle's desired deployment list
are forgotten silently. A returning app logs its first diagnostic again.
The Portal groups unmeasured checks by host and cause with an affected app
count and one example. These checks alone do not flag an app for attention
or establish that SQL access works. Other warnings remain on the app row.

## Overlay-owned whole files (web apps)

When a config overlay supplies a whole configuration file at a path the
artifact does not own (neither a configuration row nor a file shipped in the
artifact payload), HostAgent records it in a trusted inventory under
`HostAgent:LocalArtifactCacheRoot` in `.overlay-state/` -- HostAgent-owned
state outside every web root. The inventory file name and its content bind it
to one deployment target path and app instance (relative path, byte length and
SHA-256 per file). If the overlay later stops supplying the path, HostAgent
removes the recorded file on both the already-applied fast path and a full
apply -- but only when the file is still byte-identical, neither it nor its
parent chain is a reparse point, the path is not shipped in the artifact
payload, and it is not a reserved runtime control path. All of these comparisons
use one canonical relative-path identity, so dot-segment, duplicate-separator
and slash aliases of a reserved or payload path are treated as that path, and
unsafe or ambiguous paths are rejected before any write. A modified or unsafe
file is left in place (including across a full apply: retained files are passed
to the mirror as exclusions so its stale-entry deletion cannot remove them),
reported as a diagnostic warning on the deployment row, and kept in the
inventory so the warning repeats until an operator resolves it (edit the file
back, remove it manually, or remove the stale inventory entry by deleting the
inventory file and letting a full deployment recreate it). A recorded file
that no longer exists is dropped from the inventory silently and without a
warning: it was already removed, so the goal is achieved. Removal logs and
results report the number of files actually deleted, not the planned count.

A payload file supplied by an overlay is never deleted. The overlay content
written over the mirrored payload copy is recorded the same way, and when the
overlay stops supplying the path the current artifact payload bytes are
restored (fast path and full apply alike) only under the same byte-identical
proof, with no reparse point on either side and a readable payload source;
a modified, unverifiable or unreadable payload file is left untouched with a
diagnostic warning and stays in the inventory. When the artifact payload
inventory is unavailable or incomplete (missing or unreadable artifact
source; the inventory enumerates strictly and never silently skips an
inaccessible directory), a payload collision cannot be ruled out: removal
and restoration are skipped for that cycle with an actionable warning while
the deployment itself proceeds, and the entry is retained so a later healthy
cycle retries.
A trusted inventory whose host binding does not match names the recorded host
in its warning rather than blaming the app instance.

The legacy inventory location, `App_Data/omp-applied-overlay-files.json` in the
web app's target directory, is app-pool writable and is therefore never trusted
as proof of ownership: a file there (well-formed or not) is treated as UNKNOWN,
reported with an actionable warning, never migrated into trusted state, and
never authorizes a deletion. Trusted state is likewise read defensively: the
entire path must not be a reparse point, size and entry counts are bounded
before parsing, the serialized schema/property identity must match exactly
(case-sensitive; a missing or case-variant binding is rejected, never
defaulted), the app-instance and target-path binding must match, and untrusted
schema or file content is never echoed into diagnostics. A malformed or torn
inventory disables overlay-file removal for that cycle only; it never causes
deletion.

Inventory writes enforce the same limits as reads before persisting (at most
512 recorded files, a 1 MiB serialized inventory, relative paths of at most
1024 characters), so HostAgent never writes an inventory it would later reject.
A failed inventory write (planted directory at the leaf, reparse-point state,
I/O or ACL failure) degrades to an actionable warning and the deployment
continues without removal for that cycle; it never blocks the deployment. The
write is atomic (temp file plus move).

Reserved runtime control paths can never be supplied by a configuration
overlay. The `App_Data/...` paths in this section are relative to each
deployed web app's target directory (not the repository root); they are
created at deployment time and do not exist in the repository:
`App_Data/omp-applied-overlay-files.json`,
`App_Data/omp-deployment.lock.json` and
`App_Data/omp-runtime-stopped-for-deployment.json` are denied before apply and
classification, with a diagnostic warning. Generic user `App_Data` files remain
allowed. Service apps do not reconcile removed overlay-owned whole files yet;
see `docs/CONFIG_OVERLAYS.md`.

### Legacy proof and external writers

Payload overlay paths absent from an older inventory have no historical hash
proof. The fast path preserves them; use a reviewed full deployment when the
current artifact/overlay state must be re-established, never fabricated ownership.
The HostAgent lease and final hash checks coordinate its own operations and
reduce races. Atomic replacement is not a filesystem compare-and-swap against
an external writer that ignores that lease; such concurrency is outside the
automatic reconciliation guarantee.

## Rolling upgrades in multi-host installations

Cross-host deployment coordination is controlled by the global configuration
definitions in category `HostAgent`, editable in Portal configuration administration:

- `DeploymentLockScope = app` (default): agents can deploy different apps in
  parallel. Only one host can change the same app at a time, using `app:<AppKey>`.
  AppKey comes from the artifact's app definition, so host-specific instance
  names do not split the lock. Legacy descriptors without AppKey use ModuleInstanceKey.
- `DeploymentLockScope = host`: one host holds `host:*` for its combined web
  and service deployment sweep. Acquisition is lazy, immediately before the
  first actual change. Empty, already-applied and blocked sweeps acquire nothing.
- `DeploymentLockScope = off`: the previous behavior, without cross-host
  coordination.

With at most one enabled host (`GetEnabledHostCountAsync <= 1`), no deployment
lease is acquired or released, regardless of scope. The existing per-HostId
`omp.HostAgentLeases`, local deployment files and sequential engine loop remain
unchanged. Recovery and disabled-service cleanup retain their existing behavior;
these leases coordinate desired-artifact upgrades.

`DeploymentLeaseSeconds` defaults to 600 (valid range 1-86400). The agent reads
both database settings once per sweep. Missing, invalid or unavailable database
values fall back independently to `HostAgent:DeploymentLockScope` and
`HostAgent:DeploymentLeaseSeconds`; Information logs identify the effective
values and their source. Invalid local fallback values use `app` and 600.

Acquisition is atomic. An expired lease can be taken over and the takeover is
logged. Releases match the lease token, so an old host cannot release its
successor's lease. Release expires the row and retains the final `Reason` for
diagnosis. Removing a host also removes its deployment lease rows, preserving
the existing host-removal workflow. A crashed host blocks others for at most the remaining lease time.
Host mode renews its lease before each app. No lease is renewed while an app is
deployed, so size the lifetime above the longest deployment of one app, including
readiness checks. A web app that does not become ready can hold the lease for the
120-second readiness wait plus one probe timeout (`PortalHealthCheck:TimeoutSeconds`).
Expiry can admit another host while an unusually slow original deployment is
still running. Agents already in a sweep retain their configuration snapshot
until that sweep ends. Active host and app leases conflict across mode changes;
switching to `off` intentionally bypasses all cross-host coordination.

Identity repair of an already-applied service app (changing the service logon
account stops and restarts the service) also runs under the lease; a busy lease
defers the repair to a later cycle and reports the wait as a diagnostic warning
while the row stays already-applied. An app that was entered but not changed
(for example because a local deployment lock became active) is a skip, not a
failure: app scope releases with `Skipped: ...`, host scope keeps the sweep
lease and continues. Failures before the lease is entered (continuity gate,
provisioning) never touched the app and do not abort a host sweep. When the
enabled host count cannot be read, the agent assumes a multi-host installation
and keeps coordinating.

A busy lease skips the app without stopping its pool/service or writing its
deployment directory. The deployment warning and Information log say
`Waiting for lease app:<AppKey> held by host <HostKey> until <timestamp> UTC`.
The next `RefreshSeconds` cycle retries. In host mode a busy or failed sweep
does not acquire again for subsequent apps that cycle.

After a coordinated web deployment, the agent probes the host-local readiness
URL configured in `HostAgent:DeploymentHealthUrls`, keyed by AppKey. For the
site-root Portal, its enabled `PortalHealthCheck` URL and HostHeader are used
when no app-specific URL is present. Use a local node address, never the
load-balancer URL: a healthy peer must not mask a failed deployment. Readiness
must return HTTP 2xx; redirects and failures do not fall back to IIS state.
The agent polls the URL for up to 120 seconds, because an app can need that long
to start: connection failures, timeouts and other error statuses are retried. A
redirect, `401` or `403` fails the deployment at once, because waiting does not
change it. If readiness was the only thing missing, the next cycle probes the
running app again, with the same limit, without taking it offline. If that also
fails, the cycle after it redeploys the app.
Without a readiness URL, both the app pool and IIS site must be `Started`.
That fallback reads IIS through `appcmd.exe` (`IisAppCmd`), which needs the
HostAgent service identity to have IIS read permission even when the default
`app_offline.htm` deployment path is in use and no other step touches IIS
configuration. On a host where the identity lacks it, every coordinated web
deployment except the site-root Portal ends `Failed` with the `appcmd.exe`
error although the app is up. Give each coordinated web app a
`DeploymentHealthUrls` entry (an HTTP probe needs no IIS permission), or grant
the identity IIS read access.
Service apps must be `Running`. Checks occur before release. In host mode the
lease remains held across healthy apps and is released at the end of the sweep.
Failure or cancellation releases promptly with a reason; the remaining host
sweep changes are skipped after failure. Failed deployments still release as
requested, so serialization alone does not guarantee application availability.

Example local configuration (database settings take precedence for the two lock settings):

```json
{
  "HostAgent": {
    "DeploymentLockScope": "app",
    "DeploymentLeaseSeconds": 600,
    "DeploymentHealthUrls": {
      "example_app": "http://localhost:8088/example/health/ready"
    }
  }
}
```

Apply the updated core module definition before activating the new HostAgent
artifact on every participating host. Older agents do not honor these leases.
Package building, import and HostAgent restart are operator activation steps.

## Portal health monitoring

Portal exposes `/health/live` and `/health/ready`. Readiness requires both a
reachable database and the Portal-owned schema objects listed in
`docs/HOSTING_WINDOWS_IIS.md`; a reachable database with a stale schema is
reported as unhealthy. HostAgent can probe the
Portal readiness endpoint on each web host and write the latest result to
`omp.WebAppHealthStates`. This is intentionally application-specific health, not
a whole-node load-balancer decision. A broken Portal instance should answer with
a non-success status, while unrelated module applications on the same IIS node
can still be routed independently.

Default HostAgent settings:

```json
{
  "HostAgent": {
    "PortalHealthCheck": {
      "Enabled": true,
      "HealthKey": "portal",
      "DisplayName": "OMP Portal",
      "Path": "/health/ready",
      "TimeoutSeconds": 10,
      "FailureThreshold": 3,
      "AutoRecycleAppPool": false,
      "AutoRecycleCooldownMinutes": 15
    }
  }
}
```

When `PortalHealthCheck:HostName` is empty, HostAgent probes the host key
resolved for the agent itself (`HostAgent:HostKey`, else `HostAgent:HostName`,
else the machine name) on the configured IIS binding port; it never falls back
to `localhost`. Use `HostHeader` when the web server needs the public host header
for routing, and set `AllowInvalidTlsCertificate` only for environments where a
load balancer terminates the public certificate and the local server certificate
does not match the probed host name.

Automatic app-pool recycle after ordinary readiness failures is disabled by
default. A readiness failure with a runtime-integrity reason is the exception:
that recovery recycles the Portal app pool at most once per unhealthy episode
even when `AutoRecycleAppPool` is `false` (see the next section). Operators can
use the Portal operations page to trigger a probe, recycle the Portal app pool, or collect a
small log tail from the affected host. Enable `AutoRecycleAppPool` only when the
environment has agreed that repeated readiness failures should be remediated by
HostAgent without an operator click.

### Runtime integrity checks in the HostAgent health round

The existing HostAgent convergence cycle (the same round that runs the Portal
readiness probe; no additional timer) also verifies that shared .NET framework
directories still exist on disk and are complete according to their companion
`.deps.json` file:

- **HostAgent itself** is checked in-process on the directory containing its
  loaded `System.Private.CoreLib.dll`. A partly removed version directory is
  unhealthy, not just a missing directory.
- **Managed service processes and WorkerManager** are inspected through
  `ServiceProcessRuntimeProbe`: the directory of each process's loaded
  `coreclr.dll` must exist and pass the same deps.json completeness check.
  **Worker processes** reported in `omp.WorkerInstanceRuntimeStates` are
  inspected the same way. An inspection that cannot be completed (process
  exited, access denied, modules unavailable) stays `Unknown` and is never
  reported as unhealthy.
- **Web apps** use the readiness answer the Portal probe already fetches.
  When `/health/ready` returns 503 with a runtime-integrity reason, the reason
  (framework, directory and missing-file summary) is stored in the existing
  `LastError` column and shown in the Host deployments page message column.

Each process state is stored in the existing `omp.WebAppHealthStates` table
(no schema change) under a stable health key: `runtime:hostagent`,
`runtime:service:<service-name>` and `runtime:worker:<worker-instance-key>`.
The Host deployments page lists these rows next to the Portal health row, so
their status, probe directory and message are visible with the existing
columns. Rows for processes that no longer exist are removed only within a
fully enumerated category: a failed, interrupted or capped service
enumeration keeps every `runtime:service:*` row, and the same holds for
workers. A process whose state cannot be read this round (for example a
transient service-control failure) counts as observed, so its row is kept.
HostAgent logs exactly one error event per process when its state enters
unhealthy, one information event when it recovers - including a recovery that
passes through unknown first - and one information event when an unhealthy
process becomes no longer inspectable instead of recovering; repeated rounds
in the same state do not log again. Each event names the process, the
framework directory and version, and the reason.

Recovery recycles an affected OMP IIS application pool at most once per
unhealthy episode and only through the existing app-pool recycle path, with
the existing `AutoRecycleCooldownMinutes` cooldown, deployment-lock skip and
a precondition that applies only to this automatic recovery, not to the manual
`RecycleWebAppAppPool` job: at least one complete 10.x version of
both `Microsoft.NETCore.App` and `Microsoft.AspNetCore.App` must exist under
the dotnet root's `shared` directory (`DOTNET_ROOT`, otherwise
`%ProgramFiles%\dotnet`; overridable in tests). When no complete .NET 10
framework pair exists the pool is not recycled and the action message
`no complete .NET 10 framework on disk; recycle refused` is recorded and shown
instead.

Windows service processes are reported through the same health rows; WP2 does
not add a new automatic service restart. Existing recovery paths remain:
HostAgent itself exits on a removed runtime directory through
`RuntimeDirectoryWatchdog` (SCM recovery restarts it, see
`docs/runbooks/hostagent-runtime-directory-removed.md`), and managed service apps
on a removed runtime directory are restarted by the
`ServiceAppDeploymentService` reconcile path (bounded to three attempts per 30
minutes). The Sentinel supervises a stopped or failed HostAgent service.

An app instance with `HostId = NULL` is treated as host-neutral. HostAgent
deploys that same logical app instance on every enabled host that runs the
agent, while `omp.HostAppDeploymentStates` still tracks one deployment state per
host. First-party load-balanced IIS apps use this model so the portal menu
contains one logical app entry even when two or more web servers serve the same
public URL.

Host-neutral placement is only for apps that are intentionally identical on each
web host. Runtime apps and non-load-balanced web apps should use one concrete
app instance per host so each runtime has its own `AppInstanceId`. Active
desired rows cannot mix host-neutral and host-specific placement for the same
module/app definition.

Host-neutral placement applies to `web-app` (and `worker-host`) instances only.
A service app with `DesiredState = 2` (Stopped / should not run), or one that is
blocked (`IsAllowed = 0`), is reconciled by the inactive-service path: HostAgent stops its Windows service but retains the
service registration and files. It continues checking the service each cycle,
refreshes `LastCheckedUtc`, clears the applied timestamp, and records an explanatory
warning. Setting the desired state back to 1, or allowing the instance again,
resumes normal deployment/start behavior. Disabling the instance or setting
`DesiredState = 0` removes the service, also when the instance is blocked.
After confirmed removal (including an already missing service), HostAgent deletes
that host's matching `HostAppDeploymentStates` row. Failed or refused removal does
not clear the row. Ownership and shared-runtime guards apply to stops and removals.

When a service app gets a new Windows service name and a new folder, HostAgent
deletes the old service and copies the runtime-local files, the entries that match
`HostAgent:ServiceAppDeploymentExcludedEntries`, from the old folder to the new
one. It does not copy files the deployment writes itself, never overwrites a file
in the new folder and never follows a link. Once the new service is in place,
the old folder is moved to the maintenance quarantine, or deleted when
`HostAgent:MaintenanceQuarantine:IsEnabled` is `false`. If a file could not be
copied, or the old folder cannot be moved, the folder is kept and the deployment
row carries a warning; copy the named files by hand. A folder that HostAgent
cannot identify as this app's own is left in place.

A `service-app` instance is part of a host's desired state only when its
`HostId` is that host, or when `HostId` is `NULL` and its
`TargetHostTemplateId` names a host template with an active
`omp.HostDeploymentAssignments` row for that host
(`OmpHostArtifactRepository`, the service-app desired-state query). A
`service-app` instance with neither `HostId` nor `TargetHostTemplateId` is
selected by no host and is never deployed; nothing warns about it. A Windows
service is one process with one identity on one machine, so give a service app
a concrete host, or a host template when several hosts should each run their
own copy.

Before copying files, HostAgent writes an `app_offline.htm` marker by default,
waits briefly for ASP.NET Core to release loaded files, mirrors the provisioned
artifact into the runtime folder, removes the marker, and records the result in
`omp.HostAppDeploymentStates`. This default path does not require HostAgent to
read IIS configuration with `appcmd.exe`; the HostAgent service identity only
needs file-system access to the artifact cache and runtime web folders.

The older app-pool control path is still available by setting
`HostAgent:UseAppOfflineForWebAppDeployment` to `false` and enabling
`StopIisAppPoolForWebAppDeployment` and/or
`StartIisAppPoolAfterWebAppDeployment`. That mode requires the HostAgent service
identity to have permission to read and control IIS configuration through
`appcmd.exe`.

Runtime-local files are preserved through
`HostAgent:WebAppDeploymentExcludedEntries`. The default exclusions are
`appsettings.json`, `appsettings.*.json`, `logs`, and `App_Data`, so deployment
can update application binaries without overwriting local configuration or
runtime data.

Applications can temporarily block HostAgent from replacing their files or
restarting their runtime by writing a deployment lock file at
`App_Data/omp-deployment.lock.json` below the deployed app root. The file uses
the `OpenModulePlatform.DeploymentLock.v1` JSON schema from
`OpenModulePlatform.Artifacts.DeploymentLockFile` and contains an expiry time.
HostAgent checks the file immediately before web-app and service-app deployment
steps that would change runtime files or restart the runtime. An active or
unreadable lock makes HostAgent skip that deployment for the current cycle and
record a warning in `omp.HostAppDeploymentStates`; an expired lock is ignored.

Portal uses this lock while importing universal module packages so a package
that also selects a newer Portal artifact cannot cause HostAgent to recycle or
replace Portal before the import has finished. The lock is renewed while the
import request is running and removed when the import completes. If Portal is
terminated unexpectedly, the lock expires automatically instead of blocking
deployment forever.

Legacy artifact zips should not contain runtime configuration files. The
exclusions above are a safety net for existing runtime folders and older
packages, while Portal artifact upload rejects known runtime config files such
as `appsettings*.json` and `odv.site.config.js`. Environment-owned config is
either written by the bootstrap/deployment layer or managed through
`omp.ArtifactConfigurationFiles`.

Enabled rows in `omp.ArtifactConfigurationFiles` are written after the artifact
has been mirrored. Each row belongs to one artifact and contains a path relative
to the deployed app root plus the exact text HostAgent should write. HostAgent
uses this for deployment-owned runtime files, for example a site-local
`odv.site.config.js`, without requiring a new artifact zip for every
configuration change.

HostAgent's built-in web-app `appsettings.json` template is intentionally
neutral. It provides only the shared Portal/WebApp, OMP database, OMP auth, and
logging baseline needed by normal OMP-hosted ASP.NET Core web apps. Module
sections such as Content Web App settings, OpenDocViewer settings, and
customer-specific values must be supplied by the artifact package's
configuration files or by matching config overlays. The public Content Web App
artifact package carries its `ContentWebAppModule` defaults as a package-owned
`appsettings.json` entry.

Host-specific config overlays are applied after artifact-owned configuration
files. Matching enabled rows in `omp.ConfigOverlayDocuments` and
`omp.ConfigOverlayConfigurationFiles` are selected for the current host and the
artifact being deployed. If an overlay file uses the same relative path as an
artifact-owned file, the overlay wins for that host. This is the preferred
model for customer, server, or environment values that should not be bundled
with a global artifact package.

New artifact packages can carry those files in the manifest envelope documented
in [`ARTIFACT_PACKAGES.md`](ARTIFACT_PACKAGES.md). HostAgent registers the
configuration rows during import and only extracts the declared payload to the
artifact store.

Configuration file content may contain HostAgent tokens. Tokens are expanded per
deployment, so one artifact-level row can still produce host- or
app-instance-specific runtime configuration:

- `{{Omp.AppInstanceId}}`
- `{{Omp.AppInstanceKey}}`
- `{{Omp.HostId}}`
- `{{Omp.HostKey}}`
- `{{Omp.ArtifactId}}`
- `{{Omp.ArtifactVersion}}`
- `{{Omp.TargetName}}`
- `{{Omp.ConnectionStrings.OmpDb}}`
- `{{Omp.ConnectionStrings.OmpDb.DatabaseName}}`

HostAgent settings of the deploying host are also exposed, so an artifact-level
file can refer to host-local paths and proxy settings:

- `{{Omp.HostAgent.CentralArtifactRoot}}`
- `{{Omp.HostAgent.LocalArtifactCacheRoot}}`
- `{{Omp.HostAgent.WebAppsRoot}}`
- `{{Omp.HostAgent.PortalPhysicalPath}}`
- `{{Omp.HostAgent.ServicesRoot}}`
- `{{Omp.HostAgent.WebAppDataProtectionKeyPath}}` (the resolved key path)
- `{{Omp.HostAgent.WebAppUseForwardedHeaders}}` (`True`/`False`)
- `{{Omp.HostAgent.WebAppForwardedHeadersTrustAllProxies}}` (`True`/`False`)
- `{{Omp.HostAgent.WebAppForwardedHeadersKnownProxies}}` (comma-separated)
- `{{Omp.HostAgent.WebAppForwardedHeadersKnownNetworks}}` (comma-separated)

The list is defined in `ArtifactConfigurationFileWriter.CreateVariables`
(`OpenModulePlatform.HostAgent.Runtime/Services/ArtifactConfigurationFileWriter.cs`);
unknown `{{Omp.*}}` tokens are left as-is.

For values written inside JSON strings, use the `Omp.Json.` variants, for
example `{{Omp.Json.ConnectionStrings.OmpDb}}`. Every token above has such a
variant. Those variants escape the value for JSON string content but do not
include the surrounding quotes.

## Import folder

HostAgent can poll a folder for portable deployment objects. The feature is off
unless `HostAgent:ArtifactZipImport:IsEnabled` is set to `true`. The setting
name still contains `ArtifactZipImport` for backward compatibility with older
runtime configuration files, but the accepted object format is now universal
module package zip only.

```json
{
  "HostAgent": {
    "ArtifactZipImport": {
      "IsEnabled": true,
      "ImportPath": "<artifact-import-folder>",
      "ProcessedPath": "",
      "FailedPath": "",
      "MaxFilesPerCycle": 10,
      "MinFileAgeSeconds": 10,
      "StableSizeSeconds": 10,
      "NotReadyTimeoutMinutes": 60,
      "PreflightMode": "Warn",
      "CopyConfigurationFilesFromPreviousVersion": true
    }
  }
}
```

The import folder recognizes only top-level `.zip` files that contain
`omp-universal-package.json`. Put module definitions, artifact packages, host
configuration objects, config overlays, widgets, and widget runtime data inside
that universal package instead of dropping individual object files into the
folder.

Copy incoming packages as `<name>.zip.part` in the import folder and rename to
`<name>.zip` when the copy is complete. A separate staging folder on the same
volume is not required. Names beginning with `~` and files without a final `.zip`
extension (including `.part`, `.tmp`, `.crdownload`, and `.partial`) are ignored.

Before importing, HostAgent requires the last-write time to be at least
`MinFileAgeSeconds` old and observes an unchanged size **and** last-write time
for `StableSizeSeconds`. Both settings default to 10 seconds and accept zero
to disable that particular delay; negative values are invalid. Observations
are in memory: service restart, removal, or a newly renamed path starts a new
observation window. Changing either size or last-write time resets the window.
Import therefore normally starts on a later polling cycle, even for old files.
Use the running service for folder imports: a standalone `--run-once` process
cannot span a positive stability window, and separate invocations do not share
observations. Its initial provisioning cycle still runs; folder imports wait
for the long-running service to observe them across cycles.

HostAgent then opens the source exclusively and checks its private temporary
copy for a complete ZIP end-of-central-directory record, including ZIP64,
in-bounds central directory fields, and successful archive entry enumeration.
Young, changing, locked, and incomplete files stay in place for a later cycle;
readiness is logged once per file per state change. Waiting files do not consume
`MaxFilesPerCycle`, so they cannot block ready packages behind them.

Only a ZIP that remains structurally invalid after an observed unchanged period
of `NotReadyTimeoutMinutes` (default 60, minimum 1) moves to `failed` with an
`.error.txt` containing `incomplete or corrupt zip, unchanged for N minutes`.
The timeout does not reject locked/unreadable files, nor does an old file timestamp
skip the observation period. This checks the ZIP structure, not the semantic
validity of its contents; complete packages still fail immediately on invalid
manifests, version conflicts, or other content errors. Producers must stop writing
before the final rename; stability cannot predict a writer resuming later.

HostAgent performs only the unattended choices that are safe to automate. It
applies imported module definitions and runs their embedded idempotent SQL in
three ways: for the platform core (`omp_core`) the repair scripts run before
the definition is applied and regardless of whether the packaged
`definitionVersion` is newer than the installed one, so old installations can
bridge schema gaps; for other modules the physical schema is compared with
what the definition declares (schemas, tables, columns, indexes, constraints,
triggers) and only the scripts whose declared objects are missing are re-run,
even when the version gate otherwise skips the definition; and when a newer
non-core definition is applied without such gaps, the full repair pass runs
after apply. It imports compatible artifact packages, registers packaged
configuration files or, when `CopyConfigurationFilesFromPreviousVersion` is
enabled, copies configuration file rows from the artifact's continuity source
(the artifact the slot's pointers referenced before the import, with a
per-path fallback when no pointer names a source, never simply the most
recently created sibling), and selects imported artifacts for matching
desired app rows.

For universal package zips, HostAgent treats each inner artifact package
independently. Identical already-registered artifacts are skipped, and
compatible missing artifacts are imported. An inner artifact whose version
falls outside the `compatibleArtifacts` range of the module definition carried
in the same package is skipped as historical package content (the package's
own pre-check). The repository's slot check against the applied definition is
stricter: an artifact for which no slot exists ("does not allow artifacts") is
skipped, because a universal package may carry artifacts for modules this
installation does not have, but an artifact whose slot exists and whose
version is outside the applied definition's range counts as `Failed`, because
that is the lockstep failure the version validators exist to prevent
(`IsArtifactCompatibilityMessage` in `ArtifactZipImportService`). If the
package carries an older module definition than the one already
applied, HostAgent stores it but keeps the newer applied definition. If several
compatible versions for the same app/package/target slot are present, only the
highest compatible version is selected as desired state so an exported package
with history cannot accidentally downgrade a running installation.

The folder import is intentionally strict. Duplicate module definitions with the
same version but different JSON, duplicate artifact versions with different
content, invalid package filenames, unknown module/app/package combinations,
unsafe repair SQL, and malformed JSON fail without prompting once the ZIP is ready. An
inner artifact that the package's own module definition does not accept is
skipped as historical package content; one that the applied definition's slot
rejects on version is a failure (see above). Successful files move to
`processed`; failed files move to
`failed` with an adjacent `.error.txt`. Structurally complete ZIP files that are
not universal packages are treated as unsupported and moved to `failed` after
the readiness checks. Incomplete or corrupt ZIP files follow the timeout above;
other file extensions are ignored.

Before the first write, HostAgent runs a read-only preflight over every item of
the package, controlled by `HostAgent:ArtifactZipImport:PreflightMode`
(`Off`, `Warn`, `Block`; default `Warn`). The preflight predicts what the
import would report as `Failed` — unreadable or misnamed items, an artifact
identity that already exists with other content (row or store), a module
definition or host configuration with the same key and version but other JSON,
and a `minModuleDefinitionVersion` the newer of the packaged or installed
definition does not meet — reusing the import's own comparison code. What the
import would report as `Skipped` (compatibility skips, identical content,
missing registered hash) is not a failure, and neither is a module or app that
does not exist yet but is created by a definition in the same package. `Warn`
logs what would fail and imports exactly as without the pass; if the preflight
itself throws, `Warn` logs that and still imports (cancellation still
propagates). `Block` moves the package to `failed\` with every reason in the
`.error.txt` and writes nothing — no database rows, no artifact store content.
An unknown value (including a numeric string or an empty value) refuses startup
in settings validation, which names the setting and the allowed values.
`Warn` and `Block` unpack and hash every artifact package one extra time per
import, which takes time for packages of several GB; `Off` avoids it.

Back up before importing; see [Back up before an import](#back-up-before-an-import).

Every import that wrote something leaves
`<archived package name>.receipt.json` beside the archived package, for both
`processed\` and `failed\` ("archived package name" is the full
timestamp-prefixed file name including `.zip`, the same way `.error.txt` is
appended). The receipt holds the format version, UTC time, package file, key
and version, each item with kind, path and status, the backup notice, and each
moved pointer with table, row id, old and new artifact id and version (old
values are null when the pointer was empty). It holds identifiers, versions and
statuses only: no database access details and no configuration content. A
package that wrote nothing gets no receipt. A write counts even when no pointer
moved: restored store content, a desired-state-only change (prefix, install
root or `IsEnabled` without a pointer move), added Portal home entries, widget
maintenance findings, carried configuration rows, and a partial write before a later
failure (a registration or definition SQL that throws after earlier batches
committed) still leave a receipt. A receipt that cannot be written is
logged and never changes the import outcome. Receipts prune with their package
and are never left behind alone.

To move pointers back after a bad import, read the receipt and run
`scripts/deployment/Restore-OmpArtifactPointers.ps1 -ReceiptPath <receipt>`,
which prints the whole plan first and changes nothing without `-Apply`. The
script only restores pointers that still hold the receipt's last new value (a
pointer that has moved again is left alone and listed; several moves of one row
restore the first old value when the current value equals the last new value),
refuses unknown tables and unknown receipt format versions, restores null where
the column allows it, stamps `UpdatedUtc`, names disabled old artifacts, and
does everything in one transaction. Disable the newer artifact first, or the
next import moves the pointer forward again; schema and data are not restored. The
script prints the server and database name only, never full database access
details.

## Back up before an import

Back up before every folder import, because the import moves desired-state
pointers that a re-import will not move back on its own:

1. The SQL Server database (`BACKUP DATABASE ... WITH COPY_ONLY, CHECKSUM`,
   see the example below).
2. The central artifact store (`HostAgent:CentralArtifactRoot`).
3. The Data Protection key ring (losing it signs out every user).
4. The HostAgent credential store.

Before the first write HostAgent reads the finish time of the latest FULL
backup of the current database from `msdb` and warns when it is older than 24
hours or missing; when the history itself cannot be read it records `not
measured` in the receipt and logs it once per import with the reason type. The
notice never blocks and never takes a backup automatically.

To let the HostAgent login read the backup history for the notice, grant it
select on the backup history only, for example:

```sql
USE msdb;
CREATE USER [OMP_HostAgent] FOR LOGIN [OMP_HostAgent];
GRANT SELECT ON dbo.backupset TO [OMP_HostAgent];
```

Take the backup itself with, for example:

```sql
BACKUP DATABASE [OpenModulePlatform]
TO DISK = N'<backup-path>.bak'
WITH COPY_ONLY, CHECKSUM;
```

The repository contains no backup tooling. Restore of a bad import is a two-step
manual operation: restore the database and artifact store from backup, or
restore just the pointers with
`scripts/deployment/Restore-OmpArtifactPointers.ps1` from the import receipt
(which restores no schema and no data). See also the Backup section in
[`ARCHITECTURE.md`](ARCHITECTURE.md).

## Runtime file mirrors

HostAgent can mirror environment-owned files from a shared folder to local
runtime folders on every host. This is useful for multi-server web apps where
operators maintain content files centrally, but the application should read from
local `App_Data` folders during normal requests.

```json
{
  "HostAgent": {
    "FileMirrors": [
      {
        "SourcePath": "<shared-content-reports-folder>",
        "TargetPath": "<content-reports-app-data-folder>",
        "DeleteStaleTargetEntries": true
      },
      {
        "SourcePath": "<shared-content-pages-folder>",
        "TargetPath": "<content-pages-app-data-folder>",
        "DeleteStaleTargetEntries": true
      }
    ]
  }
}
```

Mirrors run after artifact provisioning and app deployment in each HostAgent
cycle. The target path must not be a drive or share root, and the source and
target paths must not contain each other, also when `DeleteStaleTargetEntries` is
`false` or the nested folder is listed in `ExcludedEntries`. HostAgent skips a
mirror with nested paths and logs the failure; the other mirrors still run. A
missing path, two identical paths or a root as target are found when the settings
are validated, so HostAgent does not start until such a mirror is corrected or gets
`IsEnabled: false`.
`ExcludedEntries` uses the same simple entry and filename-wildcard matching as
app deployment exclusions.

## Windows service app deployment

HostAgent can also deploy service-backed app instances after their artifacts
have been provisioned. This is enabled with:

```json
{
  "HostAgent": {
    "DeployServiceApps": true,
    "ServicesRoot": "<services-root>"
  }
}
```

The deployment handler consumes enabled `omp.AppInstances` whose artifact has
`PackageType = 'service-app'` and a successful `omp.HostArtifactStates` row. It
resolves the target folder from `AppInstances.InstallPath` when set. Relative
install paths are resolved under `HostAgent:ServicesRoot`; empty install paths
fall back to a folder derived from the resolved Windows service name.

The Windows service name is resolved from `AppInstances.InstallationName` when
that value is set to a specific service name. Generic values such as `default`
are ignored, and HostAgent falls back to the single executable name in the
artifact root. Service artifacts with multiple root executables must use a
specific `InstallationName`.

HostAgent can stop an existing service, mirror the provisioned artifact into
the runtime folder, create or update the Windows service with `sc.exe`, start
the service, and record the result in `omp.HostAppDeploymentStates`.

Service app deployment requires the HostAgent service identity to have Windows
service-control rights for the target service. The agent must be able to query,
stop, configure, and start the service before it can safely replace binaries in
the runtime folder. If `sc.exe query` fails with access denied, HostAgent treats
that as a deployment failure instead of assuming the service is missing; copying
over files while the service may still be running can leave assemblies locked.

Runtime-local files are preserved through
`HostAgent:ServiceAppDeploymentExcludedEntries`. The default exclusions are the
same as for web apps: `appsettings.json`, `appsettings.*.json`, `logs`, and
`App_Data`. They are kept when the same host updates the app and are copied when
its service gets a new name, but they are not copied to another host.

Changing `HostId` or `TargetHostTemplateId` deploys the service app on the new
host. The previous host's HostAgent removes the Windows service there on its next
cycle, keeps the files, and deletes its `omp.HostAppDeploymentStates` row. That
host must still be enabled in `omp.Hosts`. Do not change `InstallPath` in the same
step: HostAgent refuses to remove a service whose recorded folder no longer
matches the configured one.

The two hosts work independently, so both services can run for a short time. To
avoid that, or to copy runtime-local files first, set `DesiredState = 0` and wait
until the previous host's `omp.HostAppDeploymentStates` row for the instance is
gone. Then change the placement, copy the files you need, and set
`DesiredState = 1`.

Service app deployment uses the same `omp.ArtifactConfigurationFiles` mechanism
as web apps. If a configured file is missing or differs from the database value,
HostAgent treats the app as needing deployment so it can stop the runtime,
mirror the artifact, rewrite the configuration files, and start the service
again.

Service app deployment also uses the same content-hash change detection as web
apps: a deployment is only skipped as already applied when the deployed
artifact content SHA-256 matches the desired
`omp.HostArtifactStates.ContentSha256`, so changed content behind an unchanged
artifact id and version is redeployed.

Service app identity resolution is explicit and credential-safe. HostAgent
first checks `HostAgent:ServiceAppIdentityOverrides` using the app instance key,
installation name, target name, and resolved Windows service name. If no
override applies, it uses `HostAgent:ServiceAppUserName`,
`HostAgent:ServiceAppPassword`, and
`HostAgent:ServiceAppPasswordCredentialKey`. When those service-app defaults are
empty, HostAgent falls back to the self-upgrade service account settings so a
single bootstrap identity can be reused intentionally. Password values are never
logged.

HostAgent compares the desired and current Windows service accounts with
normalized account names. If the credential store automation mode is `Full`, it
can apply a mismatch automatically. If the mode is `PortalAdminApproved`, it
applies only after a Portal repair request. With automation disabled, HostAgent
records manual action required and leaves the service account unchanged. The
logs record the non-secret identity source, normalized desired and actual
account names, automation mode, repair request state, and whether HostAgent will
apply or defer the mismatch.

## HostAgent self-upgrade

HostAgent can prepare and hand over to a newer HostAgent artifact without using
the generic `service-app` deployment handler against the running service.
HostAgent artifacts use `PackageType = 'host-agent'` and are selected per host
through `omp.HostAgentDesiredStates`.

The active service publishes runtime information to
`omp.HostAgentRuntimeStates` and acquires a short lease in
`omp.HostAgentLeases` before each cycle. A normal HostAgent skips work when
another service currently owns that host lease. A HostAgent started in takeover
mode may take the lease so the new service can become the only active agent for
the host.

The published runtime state includes `RpcPipeName`: the named pipe the process
actually serves its RPC on (`HostAgent:RpcPipeName`, or
`OpenModulePlatform.HostAgent.{HostKey}` when that setting is empty). It is NULL
while RPC is disabled or not yet started, and always NULL for a HostAgent older
than the column. It also includes `RefreshSeconds`, the `HostAgent:RefreshSeconds`
the current cycle runs with. Worker provisioning reads the pipe only from an
active row seen within ten minutes, or within three of the agent's own refresh
intervals when that is longer, so `RefreshSeconds` has no upper bound for this
purpose (see `docs/WORKER_RUNTIME.md`). Against a database that predates either
column, HostAgent keeps publishing the rest of its state.

A downgrade to a HostAgent older than `RpcPipeName` leaves the pipe the newer
agent wrote on the row (and `RefreshSeconds` too); the older agent keeps the row
fresh, so provisioning keeps using that pipe. That is accepted, because the pipe
name does not depend on the agent version.

When the current HostAgent sees an enabled desired state with a different
artifact version, it provisions that artifact, copies it to a versioned folder
below `HostAgent:SelfUpgrade:InstallRoot`, writes a takeover appsettings file,
creates or updates a versioned Windows service, and starts it with:

```text
--service-name=<new service> --runtime-mode=Takeover --takeover-from=<old service>
```

The takeover service first validates that its own executable and required
credential-store entries are readable. Only after that readiness check
succeeds does it retire the old service — recording it as quiescing, stopping
it, optionally deleting it — and reconfigure its own Windows service command
line back to normal mode before continuing as the active HostAgent. If the
old service's executable path cannot be read, or it is not the HostAgent
executable, the old service and its folder are left alone and a warning is
logged. `SelfUpgrade:DeletePreviousServiceAfterTakeover` controls only the
retirement step: with `false` the old service entry is left behind, but the
superseded-service cleanup that runs right after in the same takeover
normally removes it anyway. That cleanup deletes every recognised superseded
HostAgent service (and its install folder, under the same rules) without
reading the setting; it only runs when self-upgrade is enabled, this version
is the desired one, and the service name is the expected one, and it also
runs about hourly during normal operation. The previous install directory is
otherwise always a deletion candidate — a `HostAgent-*` folder below the
install root that does not hold the active credential-store file is removed,
and a failure to remove it is only logged. No copy of the old folder is kept.
If the readiness check fails, the new service marks its runtime state as
failed, releases the host lease, and stops its own loop so the old service
can resume the upgrade work on a later cycle.

A new version that cannot be prepared does not end the cycle. The current
HostAgent logs the error, publishes the reason and the number of consecutive
failures in its `omp.HostAgentRuntimeStates` row, and continues with file mirrors,
jobs and telemetry. It retries on each cycle and publishes a recovery message when
the step succeeds.

Minimal configuration:

```json
{
  "HostAgent": {
    "ServiceName": "OMP.HostAgent",
    "Version": "0.3.10",
    "SelfUpgrade": {
      "IsEnabled": true,
      "InstallRoot": "<services-root>",
      "ServiceNamePrefix": "OMP.HostAgent",
      "ServiceAccountName": "",
      "ServiceAccountPasswordCredentialKey": "",
      "TakeoverStopTimeoutSeconds": 45,
      "DeletePreviousServiceAfterTakeover": true,
      "StartPreparedService": true,
      "PreparedServiceStartupVerificationDelaySeconds": 3
    },
    "CredentialStore": {
      "AutomationMode": "Full",
      "FilePath": "<credential-store-file>",
      "ProtectionScope": "LocalMachine",
      "EntropyPurpose": "OpenModulePlatform.HostAgent.CredentialStore.v1"
    }
  }
}
```

`ServiceAccountName` and `ServiceAccountPasswordCredentialKey` are optional.
Leave them empty for built-in service accounts. If HostAgent runs as a Windows
or AD account and needs that identity for IIS, SQL, or artifact-store access,
the bootstrapper writes the password to the local HostAgent credential store and
puts only the credential key in appsettings. The credential store uses Windows
DPAPI; with `ProtectionScope = "LocalMachine"` the encrypted password can only
be decrypted on the same Windows machine. Every writer of the store (bootstrapper,
`set-hostagent-credential-store.ps1`, HostAgent itself and the self-upgrade copy)
leaves the file with a non-inherited ACL limited to Administrators, SYSTEM, the
writing identity and the HostAgent service account.
`set-hostagent-credential-store.ps1` does not add the writing identity: it grants
only Administrators, SYSTEM and the service account, replaces earlier grants on
the file, and stops without writing the credential if the account cannot be
resolved or the ACL cannot be set.

During self-upgrade the old HostAgent copies the credential store into the new
versioned install folder and rewrites the new appsettings to point at that local
copy. Cleanup of superseded HostAgent folders will not remove a folder that is
still referenced by the active credential-store path; this keeps interrupted or
legacy upgrades resumable until the next successful version has its own local
credential-store file.

`PreparedServiceStartupVerificationDelaySeconds` controls how long the current
HostAgent waits after starting the prepared takeover service before checking
that it is still running. The default is `3`, matching the original fixed
delay.

The desired version also performs cleanup during normal cycles. This makes the
upgrade idempotent if the process is interrupted after the new service starts:
the desired service can force the host lease, finish takeover bookkeeping, and
remove superseded HostAgent services and orphaned versioned folders later.
If Windows Service Control Manager refuses a stop command for a superseded
HostAgent with `1061` ("cannot accept control messages"), the desired HostAgent
waits briefly and then terminates the old HostAgent process before deleting the
old service. This recovery is intentionally limited to versioned HostAgent
services managed by the self-upgrade flow.

For a desired upgrade, insert or update one row in
`omp.HostAgentDesiredStates` for the concrete host and point it at the desired
`host-agent` artifact. The artifact must already be present in
`omp.Artifacts`, and its files must exist below `HostAgent:CentralArtifactRoot`.
When the import folder is enabled and a universal package carrying a valid
`host-agent` artifact zip is imported by a HostAgent, the importer also points
`omp.HostAgentDesiredStates` at that artifact for the importing host. The
`host-agent` artifact must travel inside a universal package: a bare
`host-agent` zip dropped into the import folder is rejected as an unsupported
import file. This makes the file-drop import path self-contained: a universal
package with a new HostAgent zip can be dropped into the import folder and the
local HostAgent will prepare the versioned replacement service on its next
cycles.

The HostAgent-first package builder emits a normal bootstrap HostAgent zip for
first install and a standard `host-agent` artifact package for later
self-upgrades.

### Legacy service-name prefixes

HostAgent recognises its own services and WorkerManager services by service-name
prefix. The built-in prefixes are `OMP.HostAgent` and `OpenModulePlatform.HostAgent`
for HostAgent, and `OMP.WorkerManager` and `OpenModulePlatform.WorkerManager` for
WorkerManager; `HostAgent:SelfUpgrade:ServiceNamePrefix` is added to the HostAgent
list. A host whose services were installed under an older prefix lists that prefix in
one of two optional settings:

| Setting (HostAgent appsettings) | Type | Default | Used by |
| --- | --- | --- | --- |
| `HostAgent:LegacyHostAgentServiceNamePrefixes` | string array | `[]` | Self-upgrade (superseded-service cleanup, protected install directories), maintenance scan and cleanup (HostAgent leftovers, service deletion scope, orphan sweep and duplicate-twin detection), disabled service-app removal. |
| `HostAgent:LegacyWorkerManagerServiceNamePrefixes` | string array | `[]` | Maintenance scan and cleanup (WorkerManager leftovers, service deletion scope, orphan directory and service sweeps), service-app rename cleanup and disabled service-app removal, runtime-integrity process targets. |

A service named exactly like a listed prefix, or starting with the prefix followed by
a dot (`Legacy.HostAgent.1.2.3`), is treated like a built-in one: never reported or
removed as an orphan service app, and included where HostAgent or WorkerManager services
are enumerated. Entries are trimmed, a trailing dot is ignored, and comparison is
case-insensitive. A listed prefix must carry at least two dot-separated segments
(`Legacy.HostAgent`): a single-segment entry such as `Legacy` is ignored, because it
would match every service below it (`Legacy.Finance`). Ignored entries are named in a
warning — in the HostAgent log where the lists are evaluated, and in the installer
output — and the built-in prefixes and `HostAgent:SelfUpgrade:ServiceNamePrefix` are
not subject to this rule. An empty list changes nothing.

```json
{
  "HostAgent": {
    "LegacyHostAgentServiceNamePrefixes": [ "Legacy.HostAgent" ],
    "LegacyWorkerManagerServiceNamePrefixes": [ "Legacy.WorkerManager" ]
  }
}
```

The installation profile (bootstrap configuration) has the same two optional lists
under `HostAgent`: `HostAgent.LegacyHostAgentServiceNamePrefixes` and
`HostAgent.LegacyWorkerManagerServiceNamePrefixes` (JSON keys are case-insensitive,
for example `hostAgent.legacyHostAgentServiceNamePrefixes`). The installer and the
bootstrapper use the HostAgent list to detect an existing HostAgent (already-installed
check, install-or-update intent, duplicate-service handling). When the installer writes
the HostAgent appsettings it merges both profile lists into the matching
`HostAgent:Legacy*ServiceNamePrefixes` values already in the file: a value already
present is kept on every upgrade, even when the profile does not repeat it, and nothing
is written while both sides are empty. Self-upgrade carries the current settings into
the new version, so the lists survive a self-upgrade as well.

## Operator runbook

This section is for operators who need to recover from common HostAgent failure
modes without reading source code. All SQL examples assume the `OpenModulePlatform`
database and the `omp` schema. Take a database backup or run manual updates inside
a transaction whenever possible.

For a framework-dependent HostAgent or managed service whose .NET runtime
directory was removed while its process was running, use the focused
[runtime-directory removal runbook](runbooks/hostagent-runtime-directory-removed.md).
It covers the exact watchdog/reconcile log lines, automatic restart limits,
Sentinel prefix configuration, a read-only process check, and manual recovery.

### Stuck `Pending` / `Running` HostDeployments after HostAgent crash

- **Symptom:** A host deployment request is not making progress. `omp.HostDeployments`
  shows a row in `Status = 0` (`Pending`) or `Status = 1` (`Running`) with an old
  `RequestedUtc`/`StartedUtc` and `CompletedUtc` is `NULL`. New deployment requests
  for the same host may not materialize.
- **Cause:** The HostAgent Windows service crashed or was killed while the row was
  in `Running`. The deployment row was never moved to a terminal state (`Succeeded`,
  `Failed`, or `Warning`) because the lease expired before the agent could complete it.
- **Automatic recovery:** `omp.HostDeployments` uses the same lease/attempt model as
  `omp.HostAgentJobs`:
  - `AttemptCount` starts at `0` and is incremented each time a row is claimed.
  - The limit is `HostAgent:HostDeploymentMaxAttempts` (default `3`). HostAgent
    writes it to the row's `MaxAttempts` at each claim, so changing `MaxAttempts`
    on a row has no effect.
  - `LeaseUntilUtc` and `LeaseToken` are set when the row is claimed.
  - A healthy HostAgent automatically reclaims a `Running` row when its lease has
    expired, provided `AttemptCount < MaxAttempts`.
  - If `AttemptCount >= MaxAttempts` when the lease expires, the row is moved to
    `Status = 3` (`Failed`) with `OutcomeMessage` set to
    "HostDeployment lease expired after the maximum number of attempts."
  - The default lease duration is `300` seconds and is renewed while materialization
    runs. Operators can tune `HostDeploymentLeaseSeconds` in `appsettings.json`.
- **Recovery:**
  1. Identify the stuck row:
     ```sql
     SELECT HostDeploymentId, HostId, HostTemplateId, Status, RequestedUtc, StartedUtc,
            AttemptCount, MaxAttempts, ClaimedByServiceName, ClaimedUtc, LeaseUntilUtc, OutcomeMessage
     FROM omp.HostDeployments
     WHERE HostId = @HostId
       AND Status IN (0, 1)
       AND CompletedUtc IS NULL
     ORDER BY RequestedUtc;
     ```
  2. Wait one or two HostAgent refresh cycles (default 30 seconds). A `Pending`
     row should be claimed when the agent is healthy again, and an expired `Running`
     row should be reclaimed automatically if `AttemptCount < MaxAttempts`.
  3. If a `Running` row is still stuck and `AttemptCount < MaxAttempts`, the lease
     may not have expired yet. You can release the lease manually so the next cycle
     can reclaim it:
     ```sql
     UPDATE omp.HostDeployments
     SET LeaseUntilUtc = DATEADD(second, -1, SYSUTCDATETIME()),
         UpdatedUtc = SYSUTCDATETIME()
     WHERE HostDeploymentId = @HostDeploymentId
       AND Status = 1;
     ```
  4. If the row has reached `MaxAttempts` and is now `Failed`, investigate the
     underlying error in `OutcomeMessage`, fix the root cause, and then insert a
     new deployment request. Do not manually reset a `Failed` row to `Pending`
     unless you have resolved the failure; otherwise the same error will simply
     repeat.
- **Note:** `omp.HostAgentJobs` has `MaxAttempts` (default 3) and `AttemptCount`.
  `omp.HostDeployments` now has the same counters. If a deployment repeatedly fails,
  investigate the underlying error in `OutcomeMessage` instead of retrying indefinitely.
- **Verification:** Within one refresh cycle the row should move to `Status = 1`
  (`Running`), then to `Status = 2`, `3`, or `4` with `CompletedUtc` set. Check
  `omp.HostAppDeploymentStates` and the HostAgent logs for the resulting app
  deployment state.

### HostAgent lease loss

- **Symptom:** A host stops provisioning artifacts and deploying apps even though
  the HostAgent Windows service appears to be running. No new work is processed.
- **Cause:** HostAgent uses a per-host database lease in `omp.HostAgentLeases`. The
  default lease duration is 90 seconds and it is renewed every 30 seconds. The lease
  can be lost if the service loses database connectivity, if the service process is
  hung, or if another HostAgent service took over the host. A dead process can also
  leave the lease row appearing "held" even though it is no longer updating it.
- **Recovery:**
  1. Inspect the current lease:
     ```sql
     SELECT HostId, ServiceName, LeaseToken, RuntimeMode, LeaseUntilUtc, UpdatedUtc
     FROM omp.HostAgentLeases
     WHERE HostId = @HostId;
     ```
  2. Compare `ServiceName` with the service that is actually running on the host.
     If `LeaseUntilUtc` is in the past and the listed service is dead, the lease is
     orphaned.
  3. Prefer waiting: if `LeaseUntilUtc` has expired, a healthy HostAgent on that
     host should reclaim the lease on its next cycle. If the host is still not
     processing work, release the stale lease manually:
     ```sql
     DELETE FROM omp.HostAgentLeases
     WHERE HostId = @HostId
       AND ServiceName = @DeadServiceName
       AND LeaseUntilUtc < SYSUTCDATETIME();
     ```
     Only delete the row when you are sure the listed service is no longer running.
     If `ServiceName` points to an unexpected live service, another host has taken
     over and you should investigate instead of deleting the lease.
- **Verification:** A new lease row appears with the current `ServiceName` and a
  future `LeaseUntilUtc`, and the host resumes processing deployments within one
  refresh cycle.

### Deployment lock file left behind

- **Symptom:** A single app target, such as Portal, refuses to redeploy even though
  HostAgent ran and other apps on the same host deployed successfully. The HostAgent
  log mentions the per-app deployment lock.
- **Cause:** The app or HostAgent holds a deployment lock file at
  `App_Data/omp-deployment.lock.json` below the app's runtime root. The default TTL
  is 5 minutes. If the holder crashed, the lock blocks until `ExpiresUtc` and is then
  ignored automatically. A lock that keeps blocking after that is one HostAgent cannot
  evaluate: an unreadable file, invalid JSON, an unsupported schema, or a
  junction/symlink. The deployment warning names the reason.
- **Recovery:**
  1. Locate the lock file under the deployed app's root, for example:
     ```text
     <omp-root>\Sites\Portal\App_Data\omp-deployment.lock.json
     ```
  2. Open the file and check the expiry timestamp. The file uses the
     `OpenModulePlatform.DeploymentLock.v1` schema and contains an `ExpiresUtc` value.
     If `ExpiresUtc` is in the future, wait for it to expire or for the running import
     or deployment to finish.
  3. If the file cannot be evaluated and no import or deployment is running, delete
     only that lock file; do not delete other `App_Data` contents.
- **Verification:** On the next HostAgent cycle the app deploys successfully. The
  lock file is gone and `omp.HostAppDeploymentStates` for that host/app instance is
  updated with a recent `LastAppliedUtc` and no lock-related warning.

### Retry exhaustion on HostAgent jobs

- **Symptom:** A HostAgent job, such as an artifact cleanup or health probe, is
  stuck and HostAgent is no longer retrying it.
- **Cause:** `AttemptCount` is incremented each time a job is claimed. A run that
  fails is marked `Failed` (`Status = 3`) at once and is not retried, whatever its
  `AttemptCount`. Only a `Running` job whose lease has expired, for example after a
  HostAgent crash, is claimed again automatically, until `AttemptCount` reaches
  `MaxAttempts` (default 3); then it is also marked `Failed`.
- **Recovery:**
  1. Identify failed jobs:
     ```sql
     SELECT HostAgentJobId, HostId, JobType, Status, AttemptCount, MaxAttempts, LastError
     FROM omp.HostAgentJobs
     WHERE Status = 3   -- Failed (2 = Succeeded, 4 = Warning, 5 = Cancelled)
     ORDER BY RequestedUtc;
     ```
  2. Review `LastError` and fix the underlying problem before retrying.
  3. Reset the attempt counter and release the lease so HostAgent can claim the job
     again:
     ```sql
     UPDATE omp.HostAgentJobs
     SET Status = 0,
         AttemptCount = 0,
         ClaimedByServiceName = NULL,
         ClaimedUtc = NULL,
         LeaseUntilUtc = NULL,
         LeaseToken = NULL,
         StartedUtc = NULL,
         CompletedUtc = NULL,
         LastError = NULL,
         UpdatedUtc = SYSUTCDATETIME()
     WHERE HostAgentJobId = @HostAgentJobId;
     ```
- **Verification:** The next HostAgent cycle claims the job (`Status` becomes 1,
  `StartedUtc` is set), runs it, and records a terminal result. `AttemptCount`
  increments and the job either succeeds or fails with a fresh `LastError`.

### Same-version / different-content import failure

- **Symptom:** A universal package zip dropped into the import folder is moved to
  `failed/` and an adjacent `.error.txt` reports a hash mismatch or "different
  content for an existing identity".
- **Cause:** HostAgent computes the SHA-256 of each imported artifact payload and
  stores it in `omp.Artifacts.Sha256`. For a given identity
  `(AppId, Version, PackageType, TargetName)`, HostAgent rejects a package whose
  hash differs from the already-registered artifact. This prevents silent
  replacement of a released version with different binaries.
- **Recovery:** Do **not** bypass this check by editing the database or deleting
  the existing artifact row. The correct fix is to bump the component version in
  `omp-components.json`, rebuild the universal package, and import the new package.
  1. Find the failed package and the error text. The archive name carries
     a UTC timestamp prefix; the reason is appended as `.error.txt` to the
     full archived name:
     ```text
     <omp-root>\ArtifactImports\failed\<yyyyMMdd-HHmmss-fff>-<package-name>.zip
     <omp-root>\ArtifactImports\failed\<yyyyMMdd-HHmmss-fff>-<package-name>.zip.error.txt
     ```
  2. Read the error file to confirm the identity and hash mismatch.
  3. Update the relevant component version in `omp-components.json`, run the build
     scripts, and drop the new universal package into the import folder.
- **Verification:** The new package is moved to `processed/` and a row appears in
  `omp.Artifacts` with the bumped `Version`, the same `AppId`, `PackageType`, and
  `TargetName`, and the new `Sha256`. The desired app instance pointers move to
  the new artifact during the import itself
  (`ApplyImportedArtifactToMatchingApplicationsAsync`, called from
  `ImportArtifactPackageAsync`); provisioning and rollout of the new binaries
  follow later in the same HostAgent cycle, which runs the import first and
  then the web and service app deployments — unless `MaxArtifactsPerCycle`
  moves the rest to later cycles.

### What `failed/` and `processed/` mean after an import

- **Symptom:** A package sits in `failed/` (or in `processed/`) and it is
  unclear what was applied and whether re-importing is safe.
- **Cause:** A package lands in `failed/` when at least one of its items
  failed or the package itself could not be read — for example a non-universal
  zip, an unreadable manifest, or a version conflict. A package stopped by the
  preflight (`HostAgent:ArtifactZipImport:PreflightMode=Block`, see "Import
  folder") also lands in `failed/`, but it wrote nothing: every predicted
  failure is in the `.error.txt` and there is no receipt. The reason is written
  to the `.error.txt` file beside the timestamp-prefixed archive copy.
- **What already happened:** Items that succeeded were already imported, with
  their desired-state pointers moved, before the package was archived. The
  `.receipt.json` beside the archive lists every moved pointer with table, row
  id, and old and new artifact id and version — use it with
  `scripts/deployment/Restore-OmpArtifactPointers.ps1` to move pointers back
  (schema and data are not restored; disable the newer artifact first).
  Re-importing the same package processes every item again: identical
  artifacts are skipped as content, but the pointer auto-apply runs for them
  again and module definition SQL can run. That is still safe — nothing is
  stored twice. A pointer moves only when it is empty or points at an older
  version, and only the newest compatible artifact per app slot in the package
  is applied; the rest are kept as historical packages. When the import is
  cancelled mid-way the package stays in the import folder and is imported
  again; moves already made are named in the HostAgent log (there is no receipt
  until the package archives), and the retry sees them as already applied.
- **Deferred definition SQL:** When an artifact package of a module in the
  package fails, that module's definition is stored but its SQL is normally
  deferred until an import where every artifact of the module imports cleanly
  (the `omp_core` platform definition is the exception: its repairs run
  first). A package in `failed/` can therefore leave a module with new
  artifacts but without its new SQL.
- **What `processed/` does not mean:** `processed/` means no item failed, not
  that every item was imported. Items incompatible with the installed module
  definition, and items of an unsupported kind, are reported as skipped. The
  per-import counts are in the HostAgent log line "Imported universal module
  package from HostAgent import folder" (Imported/Skipped/Failed). It also
  says nothing about the rollout: provisioning and deployment run later in
  the cycle — or in a later cycle when `MaxArtifactsPerCycle` caps the page —
  and a web app refused by the configuration continuity gate is left on its
  currently deployed version and evaluated again on every cycle. That
  re-evaluation does not depend on the previous deployment state
  (`GetDesiredWebAppDeploymentsAsync` does not filter on it), so it also
  applies after a takeover, when the new HostAgent runs the same cycle.
- **Verification:** If the cause is in the installation, fix it and import the
  same package again. If the cause is inside the package — for example a
  version conflict — bump the version, rebuild, and import the new package
  (see "Same-version / different-content import failure" above). Confirm the
  rollout separately through `omp.HostAppDeploymentStates` and the deployed
  apps, not through the archive folder.

### Load-balanced DataProtection key check

- **Symptom:** Authentication works on one IIS node but users see login loops or
  role switching fails on another node behind a load balancer.
- **Cause:** Every OMP web app that shares a DNS name must use the same
  `OmpAuth:DataProtectionKeyPath`. If one node points to a local-only key folder,
  cookies created on another node cannot be decrypted there. This is an
  operational configuration issue, not a HostAgent code bug.
- **Manual verification (no source-code or AI Orchestrator access needed):**
  1. On each IIS node, open the runtime `appsettings.json` for the affected app
     (for example `<omp-root>\Sites\Portal\appsettings.json`).
  2. Confirm that `OmpAuth:DataProtectionKeyPath` is set to the same shared path
     on every node.
  3. Confirm the shared folder exists and that each application pool identity has
     read/write access to it.
  4. Cross-reference the load-balancer scenario in
     [`HOSTING_WINDOWS_IIS.md`](HOSTING_WINDOWS_IIS.md) for additional checks such
     as forwarded headers, WebSockets, and sticky sessions.
- **Verification:** After aligning the path and permissions, recycle the app pools
  on all nodes and test authentication and role switching from each node. Auth
  cookies should now decrypt consistently across the farm.

## Artifact layout

Recommended central layout:

```text
<central-artifact-share>\worker\contoso\1.0.0\...
<central-artifact-share>\channel-type\file-drop\0.1.0\...
<central-artifact-share>\channel-type\file-drop\0.2.0\...
```

Recommended local layout is managed by HostAgent:

```text
<omp-root>\Artifacts\worker\contoso\1.0.0\...
<omp-root>\Artifacts\channel-type\file-drop\0.1.0\...
<omp-root>\Artifacts\channel-type\file-drop\0.2.0\...
```

## Stabilization note

The named-pipe RPC response writer uses an `async Task` method and awaits `StreamWriter.WriteLineAsync(...)` directly. This avoids SDK-specific return-type issues around `WriteLineAsync` and keeps the implementation compatible with the .NET 10 SDK used by the project.

## Not implemented yet

- HTTP/S3/Azure Blob download sources (artifacts are read from the central
  artifact root or the import folder)
- artifact signing/certificate verification
- remote HostAgent management API (only the local named-pipe RPC exists)
- automatic service credential rotation (credentials are written to the
  host-local credential store by the installer and read by HostAgent)

## v2.2 stabilization note

HostAgent remains the owner of artifact provisioning. WorkerManager should not copy artifacts directly; it should consume provisioned local paths from HostAgent or the local immutable artifact cache.

The repository build helper now only passes `--no-restore` to `dotnet build` when the caller explicitly uses `-NoRestore`. This keeps normal local builds sensitive to dependency changes while still allowing CI-style no-restore builds when requested.

## v2.3 stabilization note

Path handling in `ArtifactProvisioner` now uses explicit root-bound resolution for relative artifact paths and staging paths. This avoids `Path.Combine` behavior where a rooted later argument can silently discard earlier root arguments.

The HostAgent services now use explicit expected exception types in recovery paths instead of broad catch-all handlers. RPC timeout handling remains non-fatal for the service.

The legacy dev install script now creates the `omp_portal` schema and registers the `omp_portal` module with `SchemaName = 'omp_portal'`, matching the newer modular initialization scripts.

## Operator checklist: OmpAuth runtime configuration

This section documents the runtime rules that make cross-application sign-in and role switching work. It is grounded in `OpenModulePlatform.Web.Shared/Options/OmpAuthOptions.cs` and `OpenModulePlatform.HostAgent.Runtime/Services/ArtifactConfigurationFileWriter.cs`.

> **Portal visibility for OmpAuth warnings.** As of this implementation, non-blocking OmpAuth configuration warnings are automatically surfaced in the Portal's **HostDeployments** page as a "Warning" column. If HostAgent detects a deviation in an app's runtime `OmpAuth` configuration (for example, a value that could break cross-app sign-in or role switching), the warning appears as an amber pill badge on that row with a tooltip describing the issue. Operators should use this page as the first place to spot OmpAuth drift; the manual checklist below remains the authoritative fallback when you need to verify the underlying runtime files in depth.

### The must-match-across-apps rule

Every OMP web app that shares sign-in and role switching must use identical values in its **runtime** `appsettings.json` for these `OmpAuth` fields:

- `OmpAuth:CookieName` — default `.OpenModulePlatform.Auth`.
- `OmpAuth:ApplicationName` — default `OpenModulePlatform`. This is the ASP.NET Core Data Protection application discriminator.
- `OmpAuth:DataProtectionKeyPath` — must point to the same shared key ring folder for all apps, and for all IIS nodes in a load-balanced setup.
- `OmpAuth:DpapiNgProtectionDescriptor` / `OmpAuth:DataProtectionCertificateThumbprint` / `OmpAuth:DataProtectionRetiredCertificateThumbprints` / `OmpAuth:ProtectKeysWithDpapi` / `OmpAuth:DpapiProtectToLocalMachine` — keep these the same across all apps and nodes that share a ring. `ProtectKeysWithDpapi` defaults to `false` since 2026-08-23; the key directory's NTFS permissions are the control until one of the two encryption-at-rest modes (AD-backed DPAPI-NG descriptor, or an X.509 certificate that needs no AD) is configured.
  Changing the setting does not strand existing keys, because each key records its own `decryptorType` in the key XML and is decrypted through that rather than through whatever is configured now. What a mismatch actually breaks is a key that cannot be decrypted **in the context where it is read** — a machine-scoped DPAPI key on another node, or a user-scoped key under a different app-pool account.
  Turning protection **off** therefore leaves a *mixed* ring: existing keys stay encrypted and host-bound, new ones are clear text. That matters, because the host-bound keys keep causing `/auth/login` loops if the ring moves or a pool changes account — the very incident class this default change is meant to end. To leave it behind completely, stop all apps, delete the old key files from `DataProtectionKeyPath`, and start again; every user re-authenticates once. `ProtectKeysWithDpapi` defaults to `false` since 2026-08-23 — the key directory's NTFS permissions are the control until one of the two encryption-at-rest modes is configured: an AD group SID as the DPAPI-NG descriptor, or an X.509 certificate thumbprint (`OmpAuth:DataProtectionCertificateThumbprint`) where there is no AD. See "Load-balanced deployments" below for which mode fits which topology.

Affected apps include the Portal, `OpenModulePlatform.Auth`, and every consumer module web app such as Contoso, AdventureWorks, Northwind, Fabrikam, and Tailwind. See `OmpAuthOptions.cs` for the section shape and defaults.

### Auth cookie vs `omp_active_role` cookie

The shared auth cookie (`.OpenModulePlatform.Auth` by default) holds the authenticated identity and is encrypted/signed with the Data Protection key ring. If `ApplicationName` or `DataProtectionKeyPath` differ between two apps, one app cannot decrypt the cookie issued by the other. The user then appears logged out, or role switch fails silently when navigating from Portal to a consumer app.

The active-role cookie (`omp_active_role`) is a separate, plain-text cookie that only carries the active `RoleId`. It is **not** protected by Data Protection. It only needs the same cookie name and path (`/` by default) across apps. Cross-app role switch therefore relies on **both** cookies being readable by the consumer app:

1. The auth cookie must decrypt — requires matching `CookieName`, `ApplicationName`, and `DataProtectionKeyPath`.
2. The active-role cookie must be present — requires matching `omp_active_role` name and path.

### Committed vs runtime appsettings

The committed `appsettings.json` files in the repositories are intentionally neutral. Most apps do not contain an `OmpAuth` section at all; apps that do still use the same defaults.

At runtime, HostAgent generates a built-in `appsettings.json` for each deployed web app. That generated file includes an `OmpAuth` section with hardcoded `CookieName`, `ApplicationName`, login/logout/access-denied paths, and a resolved `DataProtectionKeyPath` (from `HostAgent:WebAppDataProtectionKeyPath` or a host-local fallback). This is done in `ArtifactConfigurationFileWriter.cs`.

Config overlays can override any `OmpAuth` field per host, app, or artifact. HostAgent only **warns** when an app's `CookieName` or `ApplicationName` differs from the OMP default, when its `DataProtectionKeyPath` differs from the host's key path, or when that path is not a UNC path in a multi-host installation. It does not block the deployment, compare apps with each other, or check the other `OmpAuth` fields. Operators must keep overrides aligned manually.

**Manual edits to the deployed runtime `appsettings.json` are overwritten by HostAgent on the next materialization cycle.** Do not edit the file directly on the server. Change the value through a config overlay or, for `DataProtectionKeyPath`, through `HostAgent:WebAppDataProtectionKeyPath`, then let HostAgent redeploy the app.

### Operator checklist for inconsistent role switch

Run this on the deployed Windows server using only Notepad and folder access. For each app, the runtime content root is typically `<omp-root>\WebApps\<route path>` for module apps (or the app instance's `InstallPath` when set) or `<omp-root>\Sites\Portal` for the Portal app; use the actual runtime root for the environment.

1. **Confirm the `OmpAuth` section exists.**
   - *Where:* open `appsettings.json` in the app's runtime root.
   - *Expected:* a top-level `"OmpAuth"` object with `CookieName`, `ApplicationName`, and `DataProtectionKeyPath`.
   - *If wrong:* HostAgent has not materialized the file, the app is running from a different root, or an overlay has removed the section.

2. **Confirm `CookieName` is identical across all apps.**
   - *Expected:* `.OpenModulePlatform.Auth` unless the environment explicitly overrides it.
   - *If wrong:* one app will look for a cookie that does not exist and treat the user as anonymous.

3. **Confirm `ApplicationName` is identical across all apps.**
   - *Expected:* `OpenModulePlatform` unless explicitly overridden.
   - *If wrong:* the Data Protection application discriminator differs, so auth cookies cannot be decrypted across apps even when the key folder is the same.

4. **Confirm `DataProtectionKeyPath` points to the same folder for all apps.**
   - *Where:* compare the path in each app's `appsettings.json`.
   - *Expected:* identical path, and the folder exists on disk.
   - *If wrong:* apps use different key rings and cannot decrypt each other's auth cookies.

5. **Confirm app pool identities can read and write the key folder.**
   - *Where:* right-click the `DataProtectionKeyPath` folder → Security.
   - *Expected:* every relevant IIS app pool identity has Read and Write permissions.
   - *If wrong:* one app may fail to load keys and fall back to its own isolated key ring, breaking cookie sharing.

6. **For load-balanced setups, confirm the path is shared across nodes.**
   - *Expected:* a UNC/network path or the same SAN-mounted path on every node, not a drive-local path on a single node.
   - *If wrong:* a cookie issued on node A cannot be decrypted on node B, causing login loops and role-switch failures.

7. **Browser check: role switch follows the user across apps.**
   - *Steps:* sign in to Portal, switch role in the topbar, then navigate to a consumer app.
   - *Expected:* the consumer app's topbar shows the same active role.
   - *If it reverts:* suspect a Data Protection mismatch (`ApplicationName` or `DataProtectionKeyPath`) in the consumer app.

8. **Browser check: both cookies are visible.**
   - *Steps:* open browser developer tools → Application/Storage → Cookies.
   - *Expected:* `.OpenModulePlatform.Auth` and `omp_active_role` are both present for the site with Path `/`.
   - *If missing:* the cookie name or path has diverged, or the app is hosted under a different domain/path.

#### Symptom → cause → fix

| Symptom | Cause | Fix |
|---|---|---|
| Role switch works in Portal but the consumer app shows the old role, or logs the user out. | `OmpAuth:DataProtectionKeyPath` or `OmpAuth:ApplicationName` differs between the apps. The consumer app cannot decrypt the auth cookie. | Align `DataProtectionKeyPath` via `HostAgent:WebAppDataProtectionKeyPath` or a config overlay, and `ApplicationName` via config overlays, then redeploy. |
| Log messages mention a cookie name mismatch or the user is always anonymous in one app. | `OmpAuth:CookieName` differs between apps. | Remove the deviating config overlay value, or set the same `CookieName` for every app via config overlays. HostAgent has no setting for `CookieName` or `ApplicationName`; it always generates the defaults. |
| Role switch appears to work but the active role is not honored in the consumer app. | The `omp_active_role` cookie name or path differs (rare; normally consistent across apps). | Inspect the cookie in browser dev tools and align the active-role cookie configuration. |
| Exactly ONE app loops on `/auth/login` while every other app accepts the same cookie, and its pool runs as a different account than the rest. | A key file in the shared ring is DPAPI-protected to the CURRENT USER of the account that created it (the default before the machine-scope change), so a pool on another account can read the XML but cannot decrypt the master key. Log symptom is a generic "exception was encountered while reading the key ring" warning. | On a single host, upgrade to builds where `OmpAuth:DpapiProtectToLocalMachine` defaults to machine scope; on a load-balanced farm, set `OmpAuth:DpapiNgProtectionDescriptor` to `SID=<domain group SID>` instead (see "Load-balanced deployments"). Either way, delete the old current-user-protected key files from `DataProtectionKeyPath` during the upgrade window (all apps stopped; every user re-authenticates once). Leftover current-user key files keep producing this symptom until removed or rotated out. |

### Load-balanced deployments

In a load-balanced IIS deployment, **every node must share the same `OmpAuth:DataProtectionKeyPath`**. A local-only folder per node means cookies issued by node A cannot be decrypted by node B. The symptom is usually a login loop or role switch that works only when the browser stays on one node.

Use a UNC share or equivalent shared storage for the Data Protection key ring, grant read/write access to every relevant app pool identity, and verify the same path is configured in the runtime `appsettings.json` on every node. See the load-balancer scenario in [`HOSTING_WINDOWS_IIS.md`](HOSTING_WINDOWS_IIS.md) for additional checks such as forwarded headers, WebSockets, and sticky sessions.

**Choose the at-rest protection that matches the topology.** Legacy DPAPI —
both current-user DPAPI (the R3-E8 default until the machine-scope change) and
machine-scope DPAPI (`OmpAuth:DpapiProtectToLocalMachine`, the default after
it) — binds the key to ONE machine: a key created by node A can never be
decrypted by node B, and the key file format holds exactly one encrypted
secret — there is no multi-recipient encryption. The supported choices are:

- **Load-balanced farm (more than one node), two supported modes — pick ONE:**
  - **With Active Directory:** set
    `OmpAuth:DpapiNgProtectionDescriptor` to `SID=<domain group SID>` on every
    app and node, where the domain group contains every OMP app pool identity.
    CNG DPAPI-NG is backed by Active Directory, so a key created on any node can
    be decrypted on every other domain-joined node by the accounts in the group.
    An invalid descriptor fails startup loudly with a clear message — the ring
    never silently falls back to another protection scope.
  - **Without Active Directory (or when the AD group cannot be created):** set
    `OmpAuth:DataProtectionCertificateThumbprint` to the thumbprint of an X.509
    certificate installed in **LocalMachine\My** on every node, with each app
    pool identity granted read access to the certificate's private key (in
    `certlm.msc`: right-click the certificate → All Tasks → Manage Private
    Keys). This is Microsoft's primary key-encryption-at-rest path
    (`ProtectKeysWithCertificate`) and works across nodes without any domain
    dependency — the shared key folder carries the ring, the certificate
    carries the trust. A missing certificate, a missing/inaccessible private
    key, or an expired/not-yet-valid certificate fails startup loudly with the
    thumbprint named in the message; there is never a silent fallback. For
    certificate rotation, list the outgoing certificate's thumbprint in
    `OmpAuth:DataProtectionRetiredCertificateThumbprints` so existing key files
    stay readable (`UnprotectKeysWithAnyCertificate`); expired retired
    certificates are accepted on purpose, and a retired entry is removed only
    when no key file is still encrypted to it.
  - **Priority order:** a set descriptor or a set certificate thumbprint wins
    over `ProtectKeysWithDpapi`. Setting BOTH the
    descriptor and a certificate thumbprint is a startup error — the platform
    refuses to guess which at-rest mode was intended. A retired-thumbprints
    list without an active certificate thumbprint is likewise a startup error.
- **Default since 2026-08-23: no at-rest encryption.**
  `ProtectKeysWithDpapi` now defaults to **`false`**, so an out-of-the-box key
  ring is written in clear text and the **NTFS permissions on
  `DataProtectionKeyPath` are the whole control**. Grant read access only to the
  app-pool identities that must share the ring, and keep the directory off any
  file share. Anyone who can read that directory can forge auth cookies.
  This is a deliberate, temporary trade (operator decision): machine-scoped DPAPI
  ties the ring to the host that wrote it and repeatedly cost working
  installations their sign-in when pools ran as different accounts or a ring
  moved between nodes.
- **The way back to encryption is a farm-wide mode, not the flag.** Set
  `OmpAuth:DpapiNgProtectionDescriptor` to `SID=<group SID>` when an AD group
  exists, or `OmpAuth:DataProtectionCertificateThumbprint` when it does not.
  Both work on every node that shares the ring and take precedence over
  `ProtectKeysWithDpapi`. Turning `ProtectKeysWithDpapi=true` back on instead
  reintroduces the single-host limitation that caused the original problem.
- **Single host, several app-pool accounts:** if you do enable legacy DPAPI, use
  `ProtectKeysWithDpapi=true` together with `DpapiProtectToLocalMachine=true`.
  Machine scope lets every pool on that host decrypt the shared ring.
- **Single host, single account:** machine scope is fine; current-user scope
  (`DpapiProtectToLocalMachine=false`) adds per-account isolation if wanted.

A farm that upgrades from pre-R3-E8 builds (unencrypted keys) or from
DPAPI-protected builds to DPAPI-NG must **delete the old key files from
`DataProtectionKeyPath` during the upgrade window** (all apps stopped; every
user re-authenticates once): leftover keys protected to a single node or a
single account keep causing `/auth/login` loops until removed or rotated out.
Creating the domain group and adding the pool accounts to it is an operator
step done once per environment, outside the application deployment.

**Post-deploy verification for DPAPI-NG.** Startup validation checks grammar and
that the descriptor can be created, but a syntactically valid descriptor with a
nonexistent principal — for example a mistyped `SID=...` or a
`CERTIFICATE=HashId:...` thumbprint that does not match any certificate in the
target store — is accepted by `NCryptCreateProtectionDescriptor` and only fails
later, when the first key is written. Verify during the upgrade window, before
the old key files are rotated away, that DPAPI-NG is actually protecting live
keys and that every node can decrypt them:

1. Start the first updated app or IIS node with the descriptor configured and
   log in (or otherwise trigger an ASP.NET Core Data Protection key creation).
2. In the shared `DataProtectionKeyPath` folder, open the newest `.xml` key file.
   The `<encryptedSecret>` element's `decryptorType` attribute must name
   `DpapiNGXmlDecryptor`, and the inner `<encryptedKey>` carries the comments
   `<!-- This key is encrypted with Windows DPAPI-NG. -->` and
   `<!-- Rule: SID=... -->` echoing your descriptor. Do NOT judge by the base64
   `<value>` prefix: `AQAAANCMnd8BFdERjHoAwE/Cl+sBAAAA` is the *legacy* DPAPI
   (`CryptProtectData`) blob header — seeing it means the file is still
   plain-DPAPI-protected (configuration drift, exactly what this check exists to
   catch). A genuine DPAPI-NG value is an ASN.1 envelope and typically starts
   with `MII...`.
3. From a **second** domain-joined node (or a second app pool on the same host
   if the descriptor targets a group), read that same key file and trigger key
   ring load — for example by issuing a request that uses the shared auth cookie
   or by calling `IDataProtector.Protect` from a small test endpoint. The load
   must succeed and the app must be able to decrypt the master key; any
   `CryptographicException` or "an exception was encountered while reading the
   key ring" warning here means the descriptor principal does not cover that
   node/account.
4. If the newest key file is unencrypted XML (no `<encryptedSecret>`), names
   `DpapiXmlDecryptor` in `decryptorType`, or shows the legacy-DPAPI marker from
   step 2, the descriptor did not take effect; review
   `OmpAuth:DpapiNgProtectionDescriptor`, `OmpAuth:DataProtectionKeyPath`, and
   the application startup log (the guard added in this feature throws at
   startup when a set descriptor cannot take effect — its message names the
   cause), then delete the wrongly-protected key files and repeat the
   verification. Never delete key files that passed steps 2–3.

Catching a form-valid-but-wrong principal in the upgrade window prevents a
silent single-node protection that only surfaces weeks later as intermittent
`/auth/login` loops.

**Post-deploy verification for X.509 certificate mode.** The startup guard
already proves the certificate exists in LocalMachine\My, holds a private key
accessible to the pool account, and is inside its validity period — a
misconfigured thumbprint never reaches production traffic. What remains to
verify after the first login is that live key files really are
certificate-encrypted and that every node can decrypt them:

1. Start the first updated app or IIS node with
   `OmpAuth:DataProtectionCertificateThumbprint` configured and log in (or
   otherwise trigger an ASP.NET Core Data Protection key creation).
2. In the shared `DataProtectionKeyPath` folder, open the newest `.xml` key
   file. The element form below was verified empirically on .NET 10
   (2026-08-26, by persisting a real key through the certificate path in a
   test) — do NOT assume a certificate-specific decryptor name:
   - The `<encryptedSecret>` element's `decryptorType` attribute names
     **`EncryptedXmlDecryptor`**
     (`Microsoft.AspNetCore.DataProtection.XmlEncryption.EncryptedXmlDecryptor, ...`),
     not `CertificateXmlDecryptor`. The certificate path uses the XML
     Encryption standard format.
   - Inside it, an `<EncryptedData>` block (namespace
     `http://www.w3.org/2001/04/xmlenc#`) whose `<EncryptedKey>` uses
     `<EncryptionMethod Algorithm="http://www.w3.org/2001/04/xmlenc#rsa-1_5"/>`
     and embeds the encrypting certificate as `<X509Data><X509Certificate>…`.
     The embedded base64 certificate can be compared with the deployed
     certificate (`certutil -dump` or re-export the public part) to confirm
     WHICH certificate protects the ring.
   - Red flags: no `<encryptedSecret>` at all (ring still unencrypted),
     `DpapiXmlDecryptor` or `DpapiNGXmlDecryptor` in `decryptorType`, or a
     `<value>` starting with the legacy-DPAPI blob header
     `AQAAANCMnd8BFdERjHoAwE/Cl+sBAAAA` — all mean the certificate mode did
     not take effect on that key file.
3. From a **second** node, read that same key file and trigger key ring load
   (a request using the shared auth cookie is enough). Any
   `CryptographicException` or "an exception was encountered while reading the
   key ring" warning means the certificate is missing on that node or its
   private key is not readable by that pool account.
4. During a **rotation**, the newest key file embeds the NEW certificate while
   older files keep the old one; both must decrypt as long as the old
   thumbprint remains in
   `OmpAuth:DataProtectionRetiredCertificateThumbprints`. Verify one old and
   one new key file per node before removing a retired thumbprint.

### Which apps must share the key ring — and how one app leaves it

Sharing the ring is **by design** for the SSO family and harmful nowhere else,
because the shared auth cookie is the whole point of the family:

- **Must share the ring (SSO family):** the Portal, `OpenModulePlatform.Auth`,
  and every module web app that accepts the shared cookie (Content, iFrame and
  Context Guard web app modules, the example modules, and consumer apps such as Contoso,
  AdventureWorks, Northwind, Fabrikam, Tailwind). These all run with
  the same `CookieName`, `ApplicationName`, and `DataProtectionKeyPath` —
  isolation between them would break cross-app sign-in and role switching.
- **May NOT need the shared ring:** an app that never reads the OMP auth
  cookie — for example a standalone service web app with its own sign-in, or a
  worker dashboard without SSO. Today HostAgent assigns ONE shared key folder
  per host (`HostAgent:WebAppDataProtectionKeyPath`, fallback
  `<runtimeRoot>\DataProtectionKeys`, resolved by
  `ArtifactConfigurationFileWriter.ResolveWebAppDataProtectionKeyPath`), and
  every deployed web app inherits it through the generated `appsettings.json`
  written by that class. `WebAppDeploymentService` calls the same method for
  its OmpAuth validation, so the two cannot drift.
- **How a non-SSO app gets its own ring (no code change made here — this is
  the documented path, any change is a separate decision):** give the app a
  config overlay that sets a DIFFERENT `OmpAuth:DataProtectionKeyPath` (and,
  for full Data Protection isolation, a different `OmpAuth:ApplicationName`)
  for that app only. The overlay wins over the HostAgent-generated value, so
  the app reads and writes its own key folder with its own protection mode.
  Note the operational consequence: that app can no longer decrypt the shared
  auth cookie — which is exactly the intent for an app outside the SSO family.
  A first-class per-app HostAgent setting (for example a
  `DataProtectionKeyPath` override on the deployment descriptor) does not
  exist today and would be a separate feature decision.
