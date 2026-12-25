# Artifact Versioning and Stable Identities

This document defines the OMP policy for deployable artifact versions and
stable identities. It is intentionally platform-neutral: consumer modules should
follow the same rules without adding environment-specific assumptions to this
repository.

## Goals

- Every deployable application must have an `omp.Artifacts` row for the exact
  build output that HostAgent should provision.
- Version changes must be explicit metadata changes, not repeated manual
  installer runs after a host has been bootstrapped.
- Human-stable keys must be used for matching across installs and upgrades.
- Database identifiers must be stable once created, but generated automatically
  for new administrator-created objects instead of copied from placeholder test
  values.
- HostAgent must execute desired state. It must not infer product-specific
  upgrade rules from file names, folder names, or consumer module conventions.

## Concepts

`Version` is the application or package version that produced an artifact. OMP
stores it as text because different module repositories may have their own
release tooling, but new deployable artifacts should use SemVer-compatible
versions whenever practical.

`Repository version` (`omp-components.json` → `repositoryVersion`) is the
source-control or release-bundle version for the repository as a whole. It is
not the version HostAgent deploys — that is always the component version on the
artifact row — but it is **not cosmetic either**, and two rules follow from
that:

- **It is the universal package's identity.** `scripts/omp/build-universal-package.ps1`
  takes the package version from `repositoryVersion`, and
  `scripts/omp/export-universal-package.ps1` writes it into the package as
  `sourceRepositoryVersion`. If it does not move, new content ships under an old
  package identity — which is exactly what HostAgent's identity guard refuses,
  discovered at import time instead of at push time.
- **It must move whenever any component version moves.** Since 2026-09-04
  `scripts/omp/validate-component-versions.ps1` fails the build when a component
  version changed against the base ref while `repositoryVersion` stayed put. The
  check compares component versions only; a module `definitionVersion` that moves
  alone is owned by the module-definition checks instead.

`scripts/omp/bump-version.ps1` raises `repositoryVersion` on every bump, so a
change made with the repository's own tooling cannot trip this. Tripping it means
`omp-components.json` was hand-edited — which is the case worth catching.

`Component version` is the version of one deployable application or package in a
repository. This is the value stored on `omp.Artifacts.Version`.

`Artifact` is an immutable deployable output for one `omp.Apps` definition. A
new build of the same app creates a new artifact row. Existing artifact rows are
kept for audit, rollback, and host-state comparison until a retention policy
removes them.

Portal may offer an explicit same-version replacement action when an operator
needs to correct a bad artifact registration whose app, package type, target,
and version already exist but whose content hash differs. Treat that as a repair
operation. Normal releases should still create a new component version and a new
artifact row, and the automatic HostAgent import folder intentionally fails
same-version conflicts instead of replacing existing content.

Artifact content is application code and static assets, not environment-owned
runtime configuration. Do not package `appsettings*.json`, generated OMP
identity files, database connection strings, passwords, or site-local files such
as `odv.site.config.js` into deployable artifacts. Simple OMP runtime
configuration is written by the bootstrap/deployment layer, and app-specific
deployment-owned files belong in `omp.ArtifactConfigurationFiles`.

**Configuration rows follow the desired artifact.** Because artifacts no longer
carry `appsettings*.json` in their payload, every mechanism that selects or
moves to an artifact must keep the operator's configuration continuous instead
of falling back to a default:

- Import-time copy and carry-forward resolve their source from the artifact the
  slot's pointers (`omp.AppInstances.ArtifactId`,
  `omp.InstanceTemplateAppInstances.DesiredArtifactId`, latest successful
  `omp.HostAppDeploymentStates`) pointed to BEFORE the import — not from the
  most recently created artifact. Without any pointer they fall back to the
  newest row carrying an operator delta, per relative path. The rule lives once
  in `ArtifactConfigurationFileImportSql` and is shared by the HostAgent
  import, the carry-forward, and the Bootstrapper.
- Moving a pointer (HostAgent apply, Portal apply, Portal version change)
  carries missing rows and operator deltas onto the target artifact BEFORE the
  pointer moves.
- Retention never deletes an artifact whose configuration rows carry an
  operator delta that no NEWER preserved version in the same slot holds
  byte-identically.
- A web app deployment whose previous on-disk `appsettings.json` provably had a
  section or second-level key the new resolution no longer provides fails unless
  the artifact declares that setting retired. The error names the undeclared
  losses, and the currently deployed version keeps running. The operator either
  provides the settings again (a config overlay or the artifact configuration
  file for that app instance) or, when the removal is intended, deletes the
  settings from the previously deployed `appsettings.json` on that host and
  retries.
  The previous file is read the way ASP.NET Core reads it: comments, trailing
  commas and a byte order mark are accepted. A previous file that exists but
  cannot be read, or is not a JSON object, also fails the deployment, naming
  the file but never its content: it is no evidence that the host had nothing.
  The operator corrects the file, or deletes it when the artifact configuration
  or a config overlay provides every setting the app instance needs, and
  retries. A missing previous file (first deploy) has no settings to compare.

**Host-owned configuration keys.** These top-level `appsettings.json` keys
belong to the host, not to the module. Host-owned means the value on the host
holds. A module may leave them out of its packaged configuration. When the new
resolution (artifact configuration, built-in configuration and overlays) does
not set such a key, but the previously deployed `appsettings.json` on the host
has it, HostAgent copies the previous value into the new file and logs the key
name (never the value). When the artifact or an overlay sets the key, the new
resolution wins. Because the value is carried over rather than lost, the
continuity gate ignores these keys, including everything below them:

| Key | What the host keeps |
| --- | --- |
| `AllowedHosts` | The host filter the previous file had, for example `localhost;127.0.0.1` or a value the operator put there. HostAgent does not derive it from the site bindings. Nothing sets it on a first deploy: without it ASP.NET Core applies no host filtering, so set it through a config overlay when the app needs one. |
| `Logging` | The log levels the previous file had. The built-in web app configuration always provides a `Logging` section, so for web apps this is only carried when the resolution drops the section entirely. |

Only the exact top-level names match, case-insensitively. A module section
whose name only starts with one of them (for example `LoggingSettings`), or a
key with the same name nested inside a module section, is module configuration.
To remove a carried value on purpose, set the key through a config overlay, or
edit the deployed file on that host. The list lives in
`ConfigurationContinuityGate.HostOwnedTopLevelKeys`. Change both together.

`Desired artifact` is the artifact currently selected by an app instance,
desired installation app row, worker instance, or host artifact requirement. HostAgent
deploys that selected artifact. It does not choose the highest version on its
own.

Idempotent module repair SQL may seed a packaged baseline artifact row so a
clean installation has something to reference, but it must not downgrade an
existing desired row when newer compatible artifacts are already registered. If
repair SQL has to repair app or template desired state, it should resolve the
latest enabled artifact for the same app/package type/target slot and only fall
back to the packaged baseline when no newer row exists.

`Stable key` is a text key such as `ModuleKey`, `AppKey`, `InstanceKey`,
`ModuleInstanceKey`, `AppInstanceKey`, `HostKey`, or `WorkerInstanceKey`.
Installers, installation topology, and administrators should use these keys to match
existing rows across reruns.

`Database identity` is the primary key persisted in OMP. Definition and
artifact tables use integer identities. Concrete instance rows use GUIDs because
they may be referenced by runtime state, portal entries, logs, and external
automation.

### Declaring retired web app settings

A web app artifact may declare intentional removals from `appsettings.json` by
shipping `appsettings.retired-keys.json` as a root-relative artifact configuration
file. HostAgent reads the effective declaration for the continuity gate and
excludes it from file comparisons and writes to the deployment target.

```json
{"formatVersion": 1, "retiredKeys": ["OldSection", "Feature:OldKey"]}
```

Matching is case-insensitive. `OldSection` retires the whole top-level section.
`Feature:OldKey` retires just that second-level key and still requires the
`Feature` section to be present if it was present before. Settings the new
resolution still provides remain in effect. Declarations for `AllowedHosts`,
`Logging`, or their children are ignored, and host-owned carry-over still applies.

An invalid declaration fails the deployment, including on first deploy. The
error names the file and omits its contents.

```text
the artifact configuration file appsettings.retired-keys.json is invalid; expected a JSON object with formatVersion 1 and a retiredKeys array of one- or two-segment paths. Correct the file and retry the deployment.
```

Undeclared losses continue to use the existing message, with only undeclared
paths listed in `<keys>` and the deployed file path in `<appsettings path>`.

```text
the previous deploy had configuration the new artifact resolution no longer provides: <keys>; refusing to silently fall back to the built-in default configuration. The currently deployed version keeps running. To continue, do one of: (1) if the app still needs those settings, add them to a config overlay (or the artifact configuration file) for this app instance so the new resolution provides them, then retry; (2) if the removal is intended, delete those sections from <appsettings path> on this host and retry the deployment
```

## Version Policy

Source repositories should expose one authoritative component version for each
deployable build output. Installation scripts may pass that value into SQL, but
SQL initialization files should not become the long-term source of truth for
normal release versions.

A repository may contain one deployable app or several deployable apps. In a
single-app repository, the repository version and component version can be the
same value. In a multi-app repository, each deployable component must be able to
move independently. A repository tag or release can still group the work for
human review, but OMP must register artifacts by component version.

For example, a repository containing a web app and a backend service should be
able to register a new `service-app` artifact without registering a new
`web-app` artifact. The web app instance keeps pointing to its existing
`ArtifactId`, while the service app instance or desired installation app row is
moved to the new service artifact.

Repositories should keep a root `omp-components.json` manifest. The recommended
shape for multi-app repositories is a component list keyed by stable OMP
identity fields:

```text
repository key
repository release version   (repositoryVersion — gated, see Concepts above)
components:
  - module key
  - app key
  - package type
  - target name
  - component version
  - package relative path
  - package hash
```

The combination of `module key`, `app key`, `package type`, and `target name`
identifies which deployable component the version belongs to. `component
version` identifies the specific build output for that component.

Repositories should avoid `registrationMode = bootstrap` for runtime code. The
only components that declare it are Auth, which the installer treats as
bootstrap-required although HostAgent can deploy it as a web app, and the
independent HostAgent Sentinel, which is installed with
`Install-HostAgentSentinel.ps1` (see
[OMP_COMPONENT_MANIFEST.md](OMP_COMPONENT_MANIFEST.md)). The installer also
places the HostAgent binary for the first service installation or repair before
HostAgent can manage its own upgrades. Other compiled runtime components, including WorkerManager and
WorkerProcessHost, must be represented as ordinary OMP apps with compatible
artifacts.

When a new code-only artifact version is produced:

1. Publish or copy the package contents into the central artifact store.
2. Register a new `omp.Artifacts` row with the app, version, package type,
   relative path, and content hash.
3. Point the desired app instance or desired installation app row to the new
   `ArtifactId`.
4. Let HostAgent provision and deploy the selected artifact on each matching
   host.

This path does not raise `moduleDefinition.minVersion` when the module's SQL and
OMP metadata contract did not change. Module definitions define artifact slots
and the compatible version range. A non-null `maxVersion` is an enforced ceiling:
`scripts/omp/bump-version.ps1` raises it and `definitionVersion` with every
component bump, so ship the bumped definition with the artifact. If an artifact really does need a newer module
definition, the artifact package should declare `moduleDefinition.minVersion`
and the package import will wait until that definition has been applied.

Changing `omp.AppInstances.ArtifactId` or
`omp.InstanceTemplateAppInstances.DesiredArtifactId` is the version switch.
Disabling or deleting old artifacts is a cleanup decision, not the upgrade
mechanism.

Both pointers are owned by artifact auto-apply, and since 2026-09-02 the HostAgent
folder import and the portal package import re-run that auto-apply for the whole
module right after the module definition's SQL phase, so rows the SQL just created
get their pointer in the same import. Auto-apply only ever fills an empty pointer
or moves it to a newer version; it never downgrades. One consequence for manual
pins: a `DesiredArtifactId` set to an OLDER artifact in the portal is moved
forward by the next definition import as well, not only by the next artifact
import. Pin by disabling the newer artifact instead if the pin has to survive.

Package type describes the deployment contract that HostAgent or another OMP
runtime component should execute. Use stable values such as:

- `web-app` for IIS-hosted web applications.
- `service-app` for Windows services.
- `host-agent` for HostAgent self-upgrade packages. These are Windows service
  binaries, but they use a dedicated takeover contract instead of the normal
  service-app stop/copy/start handler.
- `worker-host` for the WorkerProcessHost runtime executable consumed by
  WorkerManager.
- `worker` for worker plugins consumed by WorkerManager. Do not use
  `worker-plugin`: some tools accept the name, but such an artifact is not
  compatible with a `Worker` app and WorkerManager refuses to start it.

Archive or transport format should be modeled separately if OMP later supports
zip, NuGet, HTTP, or cloud-backed artifact sources. Package type should not be
overloaded to mean both "what this app is" and "how these bytes are packed".

## GUID and Identity Policy

Stable text keys are the preferred cross-install identity. GUID primary keys are
runtime identities and should be treated as persisted database state.

Use deterministic GUIDs only for built-in seed rows where the identity is part
of the bootstrap contract and must survive repeated setup runs. Such values must
be documented next to the seed data.

Use generated GUIDs for:

- administrator-created instances, hosts, app instances, and worker instances;
- rows materialized from installation topology when no matching stable key already exists;
- environment-specific rows created by local or deployment configuration.

Do not copy obvious placeholder or test GUIDs into production-oriented module
configuration. If a deployment needs a stable row across reruns, the stable text
key should be used to find the row first; only a brand-new row should receive a
new GUID.

Source-controlled SQL initialization should therefore resolve existing rows by
stable keys before inserting new rows with `NEWID()`. Hardcoded GUID literals are
acceptable only for explicitly documented built-in seed rows where the GUID is a
contract, not a convenience.

Portal create pages and stored procedures should generate GUIDs for new rows
when the caller does not provide one. Portal may expose a "generate" action for
new or draft objects, but regeneration should not be offered for persisted rows
that may already be referenced by runtime state, portal entries, permissions,
logs, or HostAgent deployment state.

HostAgent should not invent application identities during deployment. It may
materialize installation topology rows through OMP stored procedures, and those procedures
may generate GUIDs for new concrete rows after matching by stable keys.

## Installation Topology and HostAgent Rules

Installation topology describes desired metadata and placement. Concrete rows
are matched by stable keys:

- module instances by `(InstanceId, ModuleInstanceKey)`;
- app instances by `(ModuleInstanceId, AppInstanceKey)`;
- hosts by `(InstanceId, HostKey)`;
- worker instances by `(AppInstanceId, WorkerInstanceKey)`.

Host-neutral web app instances use `HostId = NULL`. Each HostAgent deploys the
same logical app locally, while host-specific deployment state remains keyed by
the concrete host. Use this only when the web app is intentionally identical on
all web hosts, for example behind one load-balanced public URL.

Host-specific services, worker processes, and non-load-balanced web apps should
use concrete hosts. For active desired rows of web apps (`AppType` `Portal` or
`WebApp`) whose app definition has `AllowMultipleActiveInstances = 0`, OMP allows
only one row per app definition, module instance and host placement. It also
prevents mixing a host-neutral row and host-specific rows for the same app
definition in the same module instance, because a HostAgent would otherwise see
two desired deployments for the same app on a concrete host. The database does
not enforce these rules for service apps and workers, so check for duplicates
before adding a row. One service app can run once on `host-a` and once on
`host-b`, but those are two concrete `AppInstanceId` values. Its
code must still handle multi-host execution according to the app's own runtime
contract.

Runtime identity is not the same thing as artifact identity. An artifact can be
deployed to several hosts, but the runtime should identify itself with the
concrete row that owns its state:

- Host-neutral IIS apps normally use the same `AppInstanceId` on every web host.
  Their deployment state is host-specific through
  `omp.HostAppDeploymentStates(HostId, AppInstanceId)`, while their user-facing
  content and portal entry remain one logical app.
- Services that run concurrently on several hosts normally need one
  host-specific `AppInstance` per host, because app runtime state and heartbeat
  rows are keyed by `AppInstanceId`.
- Worker plugins use `WorkerInstanceId` below `AppInstanceId` when several
  independent processes must run for the same app, especially on the same host.

Artifact configuration files may use HostAgent tokens such as
`{{Omp.AppInstanceId}}` and `{{Omp.HostId}}` so a single artifact configuration
template can write the correct runtime identity for each concrete deployment.

## Roadmap

1. Keep this document as the shared contract for OMP and consumer module
   repositories.
2. Teach package and installer scripts to consume `omp-components.json` so they
   can read component versions, app keys, package types, package paths, hashes,
   and stable seed identities from one source.
3. Done: the unique index `UX_omp_Artifacts_App_Version_Package_Target` prevents
   duplicate artifacts for the same app/version/package/target combination. On a
   database that already contains duplicates, applying the module definition
   fails until they are cleaned up.
4. Improve Portal artifact administration so selecting a new artifact for an
   app instance or desired installation app row is the standard upgrade path.
5. Improve Portal and stored-procedure creation flows so new GUID identities are
   generated consistently and placeholder GUIDs are not needed in configuration.
6. Add drift, rollout, rollback, and retention views around HostAgent
   deployment state.
7. Keep PowerShell packages for bootstrap, schema changes, service account and
   IIS site setup, HostAgent repair, ACLs, and disaster recovery. Use HostAgent
   for regular artifact version changes after bootstrap.
