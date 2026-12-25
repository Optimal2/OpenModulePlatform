# Host Configurations And Config Overlays

OMP keeps global deployment objects separate from host- and
installation-scoped configuration. That separation avoids duplicating module
definitions and artifact binaries when only a server name, path, account, URL,
or customer value differs.

## Object Types

There are two configuration-scoped portable object types:

- **Host configuration** is one JSON document per host. It contains the host key
  and an opaque `values` object that generator scripts can use to create
  overlays.
- **Config overlay** is a JSON document or zip package that targets one host or
  all hosts in the connected installation. It can optionally narrow itself to a
  module, app, package type, target name, or minimum artifact version. HostAgent
  applies matching overlay configuration files on top of artifact-owned
  configuration files during deployment.

Both object types can be imported through Portal or copied into an installer
package library. For unattended HostAgent import, put the objects inside a
universal module package zip. The HostAgent import folder does not accept raw
JSON objects or standalone config-overlay zips.

## Host Configuration JSON

```json
{
  "formatVersion": 1,
  "objectType": "host-configuration",
  "hostKey": "DESKTOP-EXAMPLE",
  "configurationVersion": "1.0.0",
  "displayName": "Example host",
  "description": "Host-level input for overlay generation.",
  "values": {
    "paths": {
      "dataRoot": "<data-root>"
    },
    "identity": {
      "defaultServiceAccountKey": "default-service"
    }
  }
}
```

Host configuration imports are stored in `omp.HostConfigurationDocuments`.
OMP core interprets one key in the `values` object: `hostAgentRpc`. Repository-level
or customer-specific generation scripts decide which other values are meaningful.

`values.hostAgentRpc` records the host's HostAgent RPC endpoint for worker
provisioning (see `docs/WORKER_RUNTIME.md`). It takes precedence over the pipe a
HostAgent registers itself. Set it when the host's HostAgent is older than the
`RpcPipeName` registration in `omp.HostAgentRuntimeStates` (such an agent never
registers a pipe), when you want to pin the pipe, or to state that RPC is off:

```json
"values": {
  "hostAgentRpc": {
    "enabled": true,
    "pipeName": "<pipe-name>",
    "timeoutSeconds": 30
  }
}
```

All three properties are optional. A missing `pipeName` means the pipe an active
HostAgent registered for the host; it is never derived from the host key. When
several documents for a host are active, the one with the highest
`configurationVersion` applies. If that document cannot be read (not valid JSON,
not an object, duplicate property names), provisioning refuses with
`HostConfigurationInvalid` instead of using the registered pipe.

Operator note on downgrades: a HostAgent older than the `RpcPipeName`
registration (0.3.333) does not clear the pipe a newer agent registered on the
same runtime-state row, and keeps that row fresh. Provisioning then still uses
the registered pipe. That is intended, because the pipe name does not depend on
the agent version; the provisioning log names the registering agent's version.
If the downgraded agent serves a different `HostAgent:RpcPipeName`, set
`pipeName` here.

## Config Overlay JSON

```json
{
  "formatVersion": 1,
  "objectType": "config-overlay",
  "overlayKey": "opendocviewer-site-config",
  "overlayVersion": "1.0.0",
  "hostKey": "DESKTOP-EXAMPLE",
  "moduleKey": "opendocviewer",
  "appKey": "opendocviewer_webapp",
  "packageType": "web-app",
  "targetName": "opendocviewer",
  "configurationFiles": [
    {
      "relativePath": "odv.site.config.js",
      "fileContent": "window.OpenDocViewerSiteConfig = { apiBaseUrl: '/OpenDocViewer' };"
    }
  ]
}
```

The selectors are intentionally optional except for `overlayKey`,
`overlayVersion`, and `hostKey` (see `hostScope` below for the exception).

- If `moduleKey` is omitted, the overlay can match any module on that host.
- If `appKey` is omitted, it can match any app in the selected module scope.
- If `packageType`, `targetName`, or `artifactVersion` are omitted, those
  fields do not constrain the match.
- `artifactVersion` is a **minimum** version (ADR 0006), compared with
  `ArtifactVersionComparer`: an overlay with `artifactVersion: "0.3.183"`
  applies to artifact `0.3.183` and later (for example `0.3.229`) but not to
  `0.3.100`. When an enabled overlay matches every other selector but not the
  version floor, the deployment still succeeds and its result carries a
  diagnostic warning naming the overlay and both versions.

**Leave `artifactVersion` out unless the overlay genuinely requires a minimum
build.** An environment overlay should describe the host, not the build - key
it on `hostKey`, `moduleKey`, `appKey`, `packageType` and `targetName`, and
bump `overlayVersion` when its content changes. Before ADR 0006 the field was
an exact match, and a pinned overlay silently stopped applying at the next
artifact upgrade: measured on a customer test host in August 2026, an Auth
overlay pinned to one version lost its OIDC section at the following upgrade.
The minimum semantics keep a pinned overlay applying across upgrades; a
rollback below the minimum excludes it again, with a deployment warning.

Configuration files are stored in `omp.ConfigOverlayConfigurationFiles`.
HostAgent loads artifact-owned configuration first, then matching overlay files.
If both define the same `relativePath`, the overlay wins for that host.

## Installation-wide scope (`hostScope`, ADR 0007)

An overlay normally targets one host. Add `"hostScope": "AllHosts"` to target
every host in the same OMP installation instead — useful for equivalent
load-balanced hosts — optionally narrowed by `moduleKey`, `appKey`,
`packageType`, `targetName`, or the `artifactVersion` minimum:

```json
{
  "overlayKey": "opendocviewer-site-config",
  "overlayVersion": "1.0.0",
  "hostScope": "AllHosts",
  "configurationFiles": [ ]
}
```

- Absent/`"Host"` keeps exact-host semantics and requires `hostKey`.
  `"AllHosts"` makes `hostKey` optional (omitted or `"*"` only). Unknown
  scope values and wildcard host keys without explicit AllHosts are rejected,
  and legacy rows default to Host scope, so nothing silently broadcasts.
- Scope is installation-local only: it resolves against the connected
  database and never carries values across installations.
- Per file, precedence is artifact base, then AllHosts, then host-specific.
  A host-specific overlay beats a matching AllHosts overlay even with an
  older `overlayVersion`; within one scope the highest `overlayVersion`
  wins. Merge/replace layers in that order (see below).

## Per-file mergeMode

For Portal administration, save behavior on older schemas and effective-source
provenance, see the [administration contract](CONFIG_OVERLAY_ADMIN_CONTRACT.md).

Each `configurationFiles` entry accepts an optional `mergeMode`
(`"merge"` or `"replace"`, case-insensitive):

```json
"configurationFiles": [
  {
    "relativePath": "odv.site.config.js",
    "fileContent": "window.OpenDocViewerSiteConfig = { apiBaseUrl: '/OpenDocViewer' };",
    "mergeMode": "replace"
  }
]
```

- **Default (field omitted):** `"merge"` when `relativePath` ends in `.json`,
  `"replace"` otherwise. The default is applied at deployment time; the stored
  column stays `NULL`.
- **"merge":** the overlay file is deep-merged on top of the artifact-owned
  configuration row (the base) with the same semantics as the built-in web app
  configuration merge: objects merge recursively, every other value is replaced
  by the overlay. The overlay only needs to carry the keys it changes. Merge
  requires both sides to be JSON objects - a merge-mode overlay whose content
  (or whose artifact base) is not a JSON object fails the deployment loudly
  instead of silently dropping the base. Set `"replace"` for non-JSON content.
- **"replace":** the overlay file replaces the artifact-owned row entirely
  (the historical behavior for all files).

An overlay file whose path has no artifact-owned row stands alone in both
modes. The mode is stored per file in
`omp.ConfigOverlayConfigurationFiles.MergeMode` (added by the
`sql/1-setup-openmoduleplatform.sql` migration for ADR 0006).

## Removing an overlay: whole-file ownership (web and service apps)

An overlay file whose relative path the artifact does not own is an
*overlay-owned whole file*. When such an overlay is removed (or stops matching)
and no artifact or lower overlay supplies the path, the file would otherwise
stay on disk forever. HostAgent records the overlay-owned whole files it
applied in a trusted inventory under `HostAgent:LocalArtifactCacheRoot`
(`.overlay-state/`, outside every deployed app root; path, byte length and
SHA-256 per file, bound to the app instance and the deployment target path).
The same mechanism runs for web apps and service apps. On later cycles -- both the already-applied fast path
and a full apply -- it removes a recorded file only when it is still
byte-identical, not a reparse point, not shipped in the artifact payload, and
not a reserved runtime control path (`App_Data/omp-applied-overlay-files.json`,
`App_Data/omp-deployment.lock.json`,
`App_Data/omp-runtime-stopped-for-deployment.json` can never be supplied by an
overlay). Reserved, payload-collision, inventory and writer-target comparisons
all use one canonical relative-path identity, so dot segments, duplicate
separators and slash variants (`App_Data/./omp-deployment.lock.json`,
`App_Data//omp-deployment.lock.json`, `./x`, `x//y`) cannot bypass a control-path
restriction or a payload collision check; unsafe or ambiguous paths are rejected
before any write. A modified, unsafe or reparse-point file is left in place
with a diagnostic warning and stays in the inventory, so cleanup is retried
instead of forgotten. A file that no longer exists was already removed: it is
dropped from the rewritten inventory silently, without a warning, because the
reconciliation goal is already achieved -- that idempotent treatment is
intentional, and it is the one case that leaves neither a file nor an inventory
entry. Paths the artifact owns as configuration rows, files merged onto an
artifact base, the built-in `appsettings.json`, and operator files that were
never recorded are never removed by this mechanism.

A payload file the overlay supplied is a separate case: it is never deleted,
but the overlay content the writer placed over the mirrored payload copy is
recorded (path, byte length and SHA-256) so it can be undone. When the overlay
stops supplying such a path, HostAgent restores the actual current artifact
payload bytes -- on the already-applied fast path as well as on a full apply --
only when the on-disk file is still byte-identical to the recorded overlay
content, neither side is a reparse point, and the payload source is readable.
A modified file keeps its modified content, an unverifiable or unreadable
payload leaves the file untouched, and both stay in the inventory with a
diagnostic warning; no payload file is ever deleted or overwritten on
suspicion. When the artifact payload inventory is unavailable or incomplete
(missing or unreadable artifact source -- the deletion/restoration inventory
enumerates strictly and never silently skips an inaccessible directory), a
payload collision cannot be ruled out, so removal and restoration are skipped
for that cycle with an actionable warning while the deployment itself
proceeds; the entry is retained so a later healthy cycle retries instead of
forgetting it.

The legacy `App_Data/omp-applied-overlay-files.json` location is app-pool
writable and is never trusted as proof of ownership: it is treated as UNKNOWN,
reported with an actionable warning, and never migrated. The trusted inventory
is written atomically (temp file plus move) with the same limits enforced on
write as on read (512 files, 1 MiB, 1024-character paths), and read
defensively: the whole path must not be a reparse point, the file is size- and
entry-count-bounded before deserialization, the serialized schema/property
identity must match exactly (case-sensitive), and a malformed, torn,
foreign-instance or otherwise invalid inventory -- or a failed inventory write
-- disables removal for that cycle with an actionable warning while the
deployment continues (no untrusted schema or file content is echoed). To
recover, delete the stale inventory file and let a full deployment recreate
it; nothing is deleted based on an unreadable inventory.

The same classification and reconciliation run for service-app configuration:
the service already-applied fast path removes recorded overlay-owned whole
files and restores recorded payload files exactly as the web app path does, and
service apps refuse reserved HostAgent control paths before any write.

### Previous inventories and concurrent writers

An older agent may have omitted payload-owned overlay paths from its inventory.
An upgrade cannot reconstruct the missing ownership/hash proof. Those legacy
files are retained on the fast path rather than inferred to be safe to restore.
A normal reviewed full deployment may be needed to establish the current
artifact/overlay state; never manufacture inventory records or delete unknown files.

The deployment lease coordinates HostAgent operations. Final content checks and
atomic replacement reduce races, but do not provide an operating-system
compare-and-swap against an uncoordinated external writer. External changes must
respect that deployment boundary; modified or unprovable files remain diagnostic
cases rather than being claimed as safely reconciled.

## The other layer: artifact-owned configuration

Overlays are only half of the model, and the other half is easy to miss because
it is never shipped inside the artifact zip. Artifact-owned configuration files
live in `omp.ArtifactConfigurationFiles`, keyed by `ArtifactId` + `RelativePath`.
HostAgent loads those first and then applies matching overlay files on top, so
an operator editing a deployed `appsettings.json` on disk is editing something
that HostAgent will overwrite on the next deployment.

**A new artifact version does not inherit configuration automatically - it is
copied from the slot's continuity source.** The installation engine's
`CopyMissingArtifactConfigurationFilesFromPreviousVersionAsync`
(`OpenModulePlatform.Installation/InstallationEngine.Artifacts.cs`) uses the same
SQL as HostAgent and Portal
(`ArtifactConfigurationFileImportSql.CopyConfigurationFilesFromContinuitySource`)
and behaves as follows:

1. It runs **only if the target artifact has zero configuration files**.
2. The source is the artifact that the slot's pointers reference: app instances,
   instance-template rows, or the last successful deployment. If the pointers
   disagree, the most recently created pointed-to artifact with configuration
   rows wins.
3. If no pointer names a source, all other enabled versions in the slot are
   searched per relative path. The newest row with an operator edit wins,
   otherwise the newest row that exists.
4. The copy is `INSERT ... WHERE NOT EXISTS` on `RelativePath`, so it never
   overwrites a file the target already has.

Rows that the new artifact lacks are also copied when an application pointer
moves to it, from the artifact the pointer referenced before
(`CarryConfigurationRowsOnPointerMove`). This happens when an import is applied
automatically to matching applications, when the Portal template upgrade action
is used, and when a newer artifact is saved in the template app editor.

Artifact configuration is shared by every host that runs the artifact. Anything
that must follow the environment rather than the build belongs in a config
overlay keyed on `hostKey` - see the `artifactVersion` warning above.

## Live OMP connection scope

HostAgent's `ForceLiveOmpConnectionString` protects `ConnectionStrings:OmpDb`
only in the configuration row whose `relativePath` is `appsettings.json`
(case-insensitive). After overlays have been applied, a web app gets the live
connection in that file; a service app's existing `OmpDb` entry is replaced. The
flat root key `"ConnectionStrings:OmpDb"` is treated the same way, in any letter
case, and only one entry is kept.
An explicit `null` or empty string is a foreign value in either case and is
replaced with a warning once per artifact ID and version. Neither value means
"inherit": omit the key to avoid declaring a connection, or use the
`{{Omp.Json.ConnectionStrings.OmpDb}}` placeholder. The artifact packaging guard
rejects both null and empty connection entries, just as it rejects literals;
runtime replacement keeps already-shipped packages deployable.

An overlay in a separate environment file such as
`appsettings.Production.json` is deliberately left untouched by this safeguard.
Protected connections (DPAPI) are delivered through these environment files,
and replacing their values would discard that protected configuration. With
standard .NET configuration ordering, the environment file can override
`appsettings.json`; the safeguard therefore does not guarantee the final
effective connection across all configuration providers. Deliver protected or
environment-specific connections as host overlays, not artifact-owned literals.

## Config Overlay Package Zip

Use a zip package when the overlay contains JavaScript, HTML, XML, or other text
that security products may block as raw form posts, or when the overlay should
keep reviewable sidecar files.

```text
DESKTOP-EXAMPLE__opendocviewer-site-config__overlay__1.0.0.zip
  omp-config-overlay.json
  files/odv.site.config.js
  sql/repair.sql
```

The manifest can reference files with `source` or `path`:

```json
{
  "formatVersion": 1,
  "objectType": "config-overlay",
  "overlayKey": "opendocviewer-site-config",
  "overlayVersion": "1.0.0",
  "hostKey": "DESKTOP-EXAMPLE",
  "moduleKey": "opendocviewer",
  "appKey": "opendocviewer_webapp",
  "packageType": "web-app",
  "configurationFiles": [
    {
      "relativePath": "odv.site.config.js",
      "source": "files/odv.site.config.js"
    }
  ]
}
```

Portal and HostAgent normalize referenced files into the stored JSON before the
object is saved. The stored object is therefore self-contained even if the
source zip used separate files for code review.

## Config overlay SQL scripts

Config overlays may contain a `sqlScripts` array for legacy compatibility, but
**OMP does not execute SQL scripts from config overlays**. Database changes
belong in module-definition `sqlScripts` or in dedicated DBA-run scripts.

Portal and HostAgent imports now surface a clear warning when a config overlay
contains `sqlScripts`, while still storing the overlay and its configuration
files normally.

## Installer Package Layout

HostAgent-first packages use one global portable object library:

```text
data/global/module-definitions
data/global/artifacts
data/global/host-configs
data/global/config-overlays
```

The selected host profile contains all host-specific installer settings. Private
universal installer packages should keep profiles outside generated package
content:

```text
hosts/<profile>/bootstrap.json
hosts/<profile>/package.psd1
hosts/<profile>/sql
hosts/<profile>/host-configs
hosts/<profile>/config-overlays
```

`bootstrap.json` is the profile selected by the GUI. `package.psd1` and the
optional `sql`, `host-configs`, and `config-overlays` folders are source inputs
used by developer refresh tooling. Generated package folders such as `sql` and
`data` are build output and should not be treated as the source of truth.

Older packages may still place bootstrap JSON files directly below `configs`;
the bootstrapper continues to support that layout for compatibility. If a
package must carry host-only helper files for the bootstrapper itself, place
them below:

```text
data/hosts/<config-file-name-without-extension>
```

The bootstrapper copies the global library into:

```text
ArtifactStoreRoot\_available\module-definitions
ArtifactStoreRoot\_available\artifacts
ArtifactStoreRoot\_available\host-configs
ArtifactStoreRoot\_available\config-overlays
```

Portal reads these folders from the `ArtifactUpload` settings and offers the
objects for later import. The HostAgent import folder instead accepts only a
top-level universal module package zip containing `omp-universal-package.json`.
Use Portal or the universal package builder to wrap host configurations and
config overlays before dropping them into the watched folder.

## Tooling

- Portal: `/admin/configoverlays` administers saved overlays in the connected
  installation and explains saved effective sources. See the
  [administration guide](CONFIG_OVERLAY_ADMINISTRATION.md).
- Portal: `/admin/modulepackageimport` imports and exports host configurations
  and config overlays through universal packages.
- Standalone: `tools/universal-package-builder/index.html` can assemble
  universal packages that include host configurations and config overlays.

Repository build scripts should create global module definitions and artifact
packages from neutral source data. Customer or host-specific values should live
in the private installation repository and be passed to generator scripts that
write host configurations or config overlays.
