# Universal Module Packages

Universal module packages are the preferred portable container for OMP deployment
objects. They are ordinary `.zip` files with a small manifest at the root and a
fixed folder layout for the objects they contain.

The format is intentionally sparse: every object type is optional. A package can
contain one artifact, one module definition, a bundle of many modules and
artifacts, host configuration objects, config overlays, dashboard widgets, or no
items at all beyond the manifest.

## Refresh-and-stage timings and restore reuse

For `--refresh-and-stage-package`, filter the progress log for `> [timing]`.
Each step records its UTC start and end. The end line includes elapsed seconds
from a monotonic clock, even when the step fails. Check the command result for
success. Durations include nested steps, so do not sum them.

The first component requiring a .NET publish triggers a shared restore for its
repository. Covered projects publish with `--no-restore` after a successful
restore. A failed shared restore or missing project coverage falls back to
implicit restore. The `dotnet-restore` timer measures the shared restore, while
`dotnet-restore-publish` measures each publish command.

Node projects reuse dependencies only when the Bootstrapper restore stamp at
`node_modules/.omp-npm-ci.json` matches both package manifests, the Node and npm
versions, and npm's hidden lockfile. Missing or changed evidence triggers
`npm ci`. The application build always runs. Removing the restore stamp forces a
new installation. With `--skip-refresh`, no source updates or component builds
are measured.

Unsigned package refreshes keep a hash cache file at
`<payloadRoot>/data/scoped-source-hashes.json`. Each entry combines the absolute
source path, file length, UTC last-write ticks, NTFS ChangeTime, volume serial
number and file index with the file's SHA-256. Persistence is disabled for signed
releases and runner checks, and for paths inside a Git work tree unless Git
reports the cache file as ignored; those runs still reuse hashes in memory for
one refresh. Invalid or unverifiable entries fall back to hashing. A successful
refresh saves the cache atomically and prunes entries it did not use. The
`[source-hashes]` line reports hits, misses and unusable entries, and
`source-stamp <componentKey>` timing lines show the per-component cost.

## Automatic global package retention

A successful refresh-and-stage prunes old automatic global packages from the direct
files in `<payloadRoot>/exports` immediately after the new zip has been copied to the
HostAgent import folder. It runs before the optional import wait, so a slow import does
not delay cleanup. A refused or failed refresh, build, or staging operation does not
prune anything. A later import-watch failure also does not undo a successful build and
stage, so its already-completed retention remains valid.

Set the optional top-level integer in the selected host profile `bootstrap.json`:

```json
{
  "KeepGlobalUniversalPackages": 3
}
```

An absent or `null` setting keeps `3` packages, including the newly built one. `0` disables
pruning. A negative, fractional, non-numeric, or otherwise invalid value refuses the
refresh-and-stage operation before refresh or build; silently treating a typo as
"disabled" could resume unbounded exports growth.

Retention recognizes only the complete, case-sensitive names
`omp-universal__global__yyyyMMdd-HHmm.zip` and
`omp-universal__global__yyyyMMdd-HHmm.innehall.txt`, with a culture-invariant exact
date parse. It orders by that name timestamp, never by file modification time. It does
not recurse and skips reparse points. Other package families, including `__core` and
host/customer variants, and every near-miss name are left alone.

A content list is deleted with its package when the package itself is deleted. An
orphan list is deleted only when its timestamp is older than the oldest kept package;
a list for a kept package or a newer orphan stays. The newest package's list may be
missing because external packaging tooling can write it after the installer exits.
Locked or otherwise undeletable files produce warnings without changing the operation's
exit code. If a package cannot be deleted, its paired list is kept. The log ends with a
summary of removed packages, content lists, and bytes freed.

## Manifest

Every universal package must contain this file at the zip root:

```text
omp-universal-package.json
```

Example:

```json
{
  "formatVersion": 1,
  "objectType": "universal-module-package",
  "packageKey": "omp-core-runtime",
  "packageVersion": "2026.05.25",
  "displayName": "OMP core runtime",
  "description": "Module definitions, artifact packages, and optional overlays.",
  "targetHostProfile": "customer-test",
  "items": [
    {
      "kind": "module-definition",
      "path": "module-definitions/omp_core__module-definition__0.3.56.json"
    },
    {
      "kind": "artifact-package",
      "path": "artifacts/omp_core__omp_hostagent__host-agent__omp-hostagent__0.3.51.zip"
    },
    {
      "kind": "config-overlay",
      "path": "config-overlays/customer-test__opendocviewer__2.0.4.json"
    }
  ]
}
```

`items` is optional. If it is omitted or empty, importers discover known object
types from the standard folders. Empty packages are valid as long as the manifest
exists and has `formatVersion` set to `1`.

`targetHostProfile` is optional. Leave it absent or `null` for a global package.
When the package was created for one host profile, set it to that host key or
profile key. Importers treat it as operator-facing metadata; the portable
objects themselves still carry their own identities. Host-specific objects should
also include their host key inside the object document.

**Host-scoping rule (enforced by the repository, installer, and browser
exporters):** a global package (no target host profile) must be host-agnostic. It contains module
definitions, artifacts, global dashboard widgets, and widget data, but these
exporters omit `host-configs/` and `config-overlays/`. Host configurations are
always exact-host objects. Config overlays can instead use
`hostScope: "AllHosts"` for installation-wide scope, but the exporters still
omit the whole overlay folder in global mode by policy.
`export-universal-object-root.ps1` and `export-universal-package.ps1` both
enforce this rule, and `export-universal-package.ps1` additionally fails the
build when explicit `-HostConfigurationFile`/`-ConfigOverlayFile` inputs are
passed without a target host profile. The installer GUI package builder applies
the same rule when "No target host" is selected. The Portal and standalone
browser builders refuse to create the package while host configurations or
config overlays are listed without a target host profile. Portal export can
include AllHosts overlays; their scope remains explicit in the object JSON.

## Standard Folders

Use these root folders inside the zip:

```text
module-definitions/
artifacts/
host-configs/
config-overlays/
widgets/
widget-data/
```

Host-specific objects use the same root folders. Put them in a host subfolder
when it makes the package easier to inspect, for example:

```text
host-configs/customer-test/customer-test__host-config__2026.05.25.json
config-overlays/customer-test/customer-test__opendocviewer__2.0.4.json
widgets/customer-test/omp-dashboard-widgets-customer-test.json
```

No extra container folders are needed. The folder tells an operator what the
package was built for; the object JSON is still the source of truth for host key,
overlay key, version, scope, and selectors. Portal writes AllHosts overlays to
`config-overlays/all-hosts/documents/all-hosts__<overlay-key>__overlay__<version>.json`.
The extra path depth prevents a collision with a real host named `all-hosts`.
See [CONFIG_OVERLAYS.md](CONFIG_OVERLAYS.md) for scope and precedence.

Supported item kinds:

| Kind | Folder | File types | Meaning |
| --- | --- | --- | --- |
| `module-definition` | `module-definitions/` | `.json` | Versioned module definition document. |
| `artifact-package` | `artifacts/` | `.zip` | Standard OMP artifact package envelope. |
| `host-configuration` | `host-configs/` | `.json`, `.zip` | Host bootstrap/configuration object. |
| `config-overlay` | `config-overlays/` | `.json`, `.zip` | Exact-host or installation-wide (`AllHosts`) config files applied outside artifact hashes. |
| `dashboard-widget` | `widgets/` | `.json` | Versioned Portal dashboard widget package JSON. |
| `widget-data` | `widget-data/` | `.zip` | Portal shared widget runtime data package containing `widget_data` JSON plus remappable `widget_binary_data` files. |

Dashboard widget packages use the portable `omp.portal.dashboard.widgets` JSON
format. The package should contain a root `packageVersion` and each widget
should contain its own `widgetVersion`. OMP stores the installed widget version
in `omp_portal.widgets.widget_version`; old widget JSON without a version imports
as `0.0.0` for backward compatibility.

Universal package manifest items for dashboard widgets should also include the
same package-level version:

```json
{
  "kind": "dashboard-widget",
  "path": "widgets/acme-invoicer-widgets__0.1.25.json",
  "version": "0.1.25"
}
```

The item `version` lets installer archive imports keep several widget package
versions under `data/global/widgets` without relying on file content checks. The
widget JSON remains the source of truth during Portal and HostAgent import.

The manifest root also carries source provenance: `sourceRepositoryKey`,
`sourceRepositoryVersion`, `sourceCommitSha`, and `sourceDirty`. They record
which source repository, release version, and commit the package was exported
from, and whether the source tree was dirty at export time. Importers treat all
four as optional operator-facing metadata and ignore unknown fields, so older
packages keep working. When a component published in the export compiled
against a sibling repository (`sharedDependencies` in the consumer's
`omp-components.json`, with the component among the dependency's `consumers`),
the manifest also carries an optional `sharedSources` array with one
`{ repositoryKey, commitSha, dirty }` entry per such sibling, and `sourceDirty`
is true when any of those sources was dirty. Siblings behind reused packages or
other components contribute no bytes and are not listed.

Widget import version rules are intentionally the same across Portal and
HostAgent unattended imports:

- newer `widgetVersion` updates the installed widget definition and replaces
  its permission restrictions
- older `widgetVersion` is skipped
- same `widgetVersion` with identical content is skipped
- same `widgetVersion` with different content fails and requires either a new
  `widgetVersion` or an explicit Portal full-import replacement for rollback or
  repair

Widget definitions are normalized when they are imported, by Portal and
HostAgent alike: a `module-fragment` widget's `appKey`, `fragmentPath`,
`defaultWidth`, and `defaultHeight` become the JSON stored in
`omp_portal.widgets.payload`, and an invalid definition fails that widget
item instead of being stored without a payload. See
[Module-owned widgets](ADMIN_CONFIGURATION.md#module-owned-widgets-module-fragment).

`widget-data` objects are zip files inside the universal package. They contain
an `omp-widget-runtime-data.json` manifest and binary entries. Runtime JSON may
refer to media with `binaryDataHash`; `binaryDataId` remains supported for
backward compatibility and is remapped on import. New exporters include both
when possible, and new importers can resolve hash-only references before the
target installation has assigned database ids. When Portal exports widget-data
together with dashboard widgets, the runtime-data manifest and the universal
package item use the same `packageVersion` as the widget package. This keeps the
transport object versioned without giving runtime data an independent database
version lifecycle.

Paths in the manifest must be relative package paths. Absolute paths, drive
letters, `..` segments, and invalid file-name characters are rejected.

Every package item that represents a versioned object should include `version`
in `omp-universal-package.json`. Importers still read the object itself as the
source of truth and remain compatible with older packages that omit the field,
but current exporters write it for module definitions, artifact packages, host
configuration objects, config overlays, dashboard widget packages, and widget
runtime-data packages. The field is primarily used by archive tools, quick
import, and humans comparing packages; it must match the version stored inside
the object.

## Installer Object Archive

The HostAgent-first installer uses the same folder names for its local object
archive. This makes the installer folder a staging area for universal packages,
not a separate format:

```text
installer/
  data/
    global/
      module-definitions/
      artifacts/
      host-configs/
      config-overlays/
      widgets/
      widget-data/
    hosts/
      <host-key>/
        host-configs/
        config-overlays/
        widgets/
        widget-data/
```

The private deployment repository can also keep host profiles beside the
installer, for example `hosts/<host-key>/bootstrap.json` with sibling
`config-overlays/`, `host-configs/`, and `widgets/` folders. The installer GUI
can read those host-specific folders when creating a package for a selected
target host. The bootstrap profile itself is not included automatically, because
it may contain installation paths, environment information, and encrypted
credentials that belong to the installer profile rather than to the portable OMP
object library.

Use the installer action `Refresh object archive` to populate or update
`data/global` from the matched profile's configured source repositories without
starting an installation. The refresh first runs `git fetch --prune` and
`git merge --ff-only` of the single configured upstream for every
configured source repository and stops if any repository needs manual
merge/conflict handling. Each Git command has a two-minute timeout so a stuck network
or credential prompt does not block the installer indefinitely. A developer
installer that contains profiles for multiple target hosts can use
`Prepare all host profiles` to materialize host-specific package objects for
every readable profile, even when a target profile has no source repository
links. Host-specific output is written to
`data/hosts/<host-profile>/host-configs`, `config-overlays`, `widgets`, and
`widget-data`, using profile-local folders and profile-declared object files.
If local source roots are available on the machine running the installer, the
same action also runs repository-owned host-profile hooks when present. It does
not refresh shared objects; run `Refresh object archive` separately for global
module definitions and artifact packages. Profiles are skipped only when their
config cannot be read or parsed. Then use
`Create universal package` to choose:

- the target host profile, or a global-only package
- global module definitions, artifacts, widgets, and widget data (host configs
  and config overlays are only offered when a target host is selected, so a
  global-only package stays host-agnostic)
- host-specific host configs, overlays, widgets, and widget data for the selected profile
- the output zip path

The installer package builder selects only the latest artifact package version
for each module/app/package slot and the latest dashboard widget package version
for each widget package identity by default. Older artifact and widget package
versions can be included deliberately with `Include older artifact/widget
versions`, but that creates a history/library package rather than the standard
current-state package. This matches repository exports and Portal exports, which
produce current portable objects unless an operator explicitly asks for
historical versions.

The generated zip contains `omp-universal-package.json` and only the selected
objects. This is the recommended way to create a customer or host-specific
transport package from a developer machine and then import it through Portal, the
HostAgent import folder, or another installer instance.

The installer can also import a universal package into its own object archive.
`Import universal package` copies package items into `data/global` and maps
host-specific package paths such as `config-overlays/<host-key>/...` or
`widget-data/<host-key>/...` into `data/hosts/<host-key>/...`. This is a staging
operation only: it does not apply module definitions, copy artifacts to a target
ArtifactStore, or change an installed OMP database. It lets an offline installer
receive objects from another installer and later use them for upgrade or export.

Portal import/export is intentionally universal-package-only. Universal imports
can be run in two modes: import all supported items immediately, or preview the
zip and select individual manifest paths before importing. Universal export lets
an administrator choose module definitions, artifacts, host configurations,
config overlays, widgets, and optionally the shared runtime data for selected
widgets from the current OMP installation. Widget runtime data is exported under
`widget-data/` as a zip whose inner manifest remaps source `binaryDataId` values
to the target installation during import.

An export with artifacts fails and names every artifact that is in use or selected
but has no files in the artifact store; import its package again, or export the
modules without artifacts. Historical versions without files are left out and named
in the Portal log. The import/export page also names them the next time it is loaded
after the export; a long list is cut off there.

Portal exposes the package builder as a normal localized admin page at
`/admin/universalpackagebuilder`. The standalone tool at
`tools/universal-package-builder/index.html` creates the same zip format
entirely in the browser for offline use. The import/export page links to the
Portal builder and the Portal builder links to the standalone version. The older
object-specific browser editors are no longer shipped; universal packages are
the single supported operator workflow.

## Repository Export Standard

Each OMP-compatible module repository should have the same exporter path:

```text
scripts/omp/export-universal-package.ps1
```

The exporter is the command-line equivalent of the Portal and standalone
builders for repository-owned objects. It reads `omp-components.json`, builds the
current module definitions and artifact packages, optionally applies host
profile inputs, and writes a universal package zip. Before doing any of that it
requires a clean source tree: building from a dirty tree fails unless the
operator passes `-AllowDirtySource` explicitly for local troubleshooting, and
such a build is stamped `sourceDirty: true` in the package manifest and in
every built artifact manifest. "Clean" is judged on content with the same three
questions the release tooling asks (`git diff --name-only`,
`git diff --cached --name-only`, `git ls-files --others --exclude-standard`),
not on `git status --porcelain`: under `core.autocrlf=true` a file can be listed
as modified although its content is identical, while a byte change git itself
records (for example a CRLF rewrite with no normalization configured) is dirty,
because those are the bytes the build would ship. The same gate applies to the
sibling repositories behind `sharedDependencies` that a component published in
this run compiles against; Check 14 only warns about a dirty sibling, the
package build refuses it. The canonical implementation lives
in `scripts/omp/source-provenance.ps1`.

All generators must produce the same object bytes for the same source inputs.
Repository exporters, the HostAgent-first installer refresh, Portal export, and
the standalone universal builder share the same universal package folder layout
and artifact package manifest envelope. Do not add generator-specific metadata
to artifact packages. Source provenance (`sourceCommitSha`, `sourceDirty`) is
the deliberate exception: it is deterministic — the same source commit always
stamps the same SHA — so it never makes two builds from the same source differ. `moduleDefinition.minVersion` is present only when the
owning component declares `minModuleDefinitionVersion`.

Exact package comparisons require the same object selection. A current-state
package should contain the newest artifact version per artifact identity. A
history package may contain older artifact versions as well, but that package is
not expected to have the same object set as a current-state repository export.

Repository `.NET` artifact builds must use deterministic publish settings so the
same source, component version, and package metadata do not produce different
artifact content when built through different entry points. The standard
`scripts/omp/build-repository-objects.ps1` script and the Bootstrapper
developer-source refresh both pass:

```text
-p:ContinuousIntegrationBuild=true
-p:Deterministic=true
-p:PathMap=<repository-root>=/_/<repository-key>
```

If a repository provides its own artifact build hook, it must preserve the same
principle: same source plus same artifact version must create identical
import-relevant payload bytes.

The outer universal zip can still differ at byte level because zip entry
timestamps, compression method, package key/version, and `createdUtc` are
transport metadata. Import correctness is based on the portable object paths,
normalized JSON object data, and extracted artifact payload content. Use the
repository comparison helper when validating package generators:

```powershell
.\scripts\omp\compare-universal-package-data.ps1 `
  -FirstPackage <installer-package-root>\data\global `
  -SecondPackage .\artifacts\universal-packages\openmoduleplatform__global__0.3.6.zip `
  -CommonOnly
```

`-FirstPackage` and `-SecondPackage` accept either a universal package zip or an
already-unpacked object root such as `installer\data\global`. Omit `-CommonOnly`
when both sides are expected to contain exactly the same object set.

The standalone browser builder can be validated with a real browser through the
Node/Playwright helper:

```powershell
npm exec --package playwright -- node .\scripts\omp\validate-universal-package-builder-html.cjs `
  --module .\OpenModulePlatform.Portal\omp_portal.module-definition.json `
  --artifact <installer-package-root>\data\global\artifacts\omp_portal__omp_portal__web-app__omp-portal__0.3.185.zip `
  --output $env:TEMP\omp-html-builder-validation.zip
```

Compare the generated zip with the source object root using
`compare-universal-package-data.ps1 -CommonOnly`.

Use a global package when the repository only contributes generic module
definitions and binary artifact packages:

```powershell
.\scripts\omp\export-universal-package.ps1 -AllComponents -BuildArtifacts
```

Use a host profile when repository objects need host-specific configuration
files or overlays:

```powershell
.\scripts\omp\export-universal-package.ps1 `
  -AllComponents `
  -BuildArtifacts `
  -HostProfilePath <profiles-folder>\customer-test.package-profile.json
```

Public repositories should not store customer-specific profile files. The
private installer repository can keep those profiles and pass them to the same
exporter so every repository follows the same packaging model.

The host profile must contain `targetHostProfile`, unless you pass
`-TargetHostProfile`; otherwise the export fails. It can also carry
module-specific segments. Top-level file lists apply to the current repository export; `modules.<moduleKey>` applies only when the
repository owns that module key:

```json
{
  "targetHostProfile": "customer-test",
  "modules": {
    "example-service": {
      "settings": {
        "printerListPath": "<shared-printer-list-file>"
      },
      "configOverlayFiles": [
        {
          "destinationName": "customer-test-example-service-appsettings.json",
          "sourcePath": "generated/customer-test/example-service-appsettings.json"
        }
      ]
    },
    "opendocviewer": {
      "artifactConfigurationFiles": [
        {
          "componentKey": "opendocviewer-web",
          "relativePath": "odv.site.config.js",
          "sourcePath": "generated/customer-test/odv.site.config.js"
        }
      ]
    }
  }
}
```

The generic exporter understands the common file-list fields in each module
segment. If a module needs to transform arbitrary settings into generated
overlays, it can add `scripts/omp/build-host-profile-objects.ps1` in its own
repository. That hook receives the full host profile path and writes generated
portable objects under the exporter output root.

## Plugins

Plugins are not a separate universal-package object folder. OMP transports
plugin code as artifact packages, using the package type that matches the
runtime contract:

- `worker` for WorkerManager-loaded worker plugins.
- `worker-host` for the generic WorkerProcessHost runtime.
- `channel-type` for module-private plugin models such as customer-specific
  channel types.
- `service-app` or `web-app` when a module implements extension behavior as a
  normal hosted app.

Plugin metadata belongs to the owning module definition or module-specific
database/configuration. For example, WorkerManager plugin metadata is expressed
through app worker definitions in the module definition, while channel-type
metadata belongs to the owning module. Host-specific plugin configuration
should be emitted as config overlays or artifact configuration files, not
embedded into the binary artifact hash.

## Import Behavior

Importers process universal packages item by item.

- One corrupt object should not stop the rest of the package.
- Objects that are already present with identical identity and content should be
  skipped or reported as already current.
- Module definitions are processed before artifact packages.
- Artifact packages that match a module definition in the same package are
  evaluated against that module definition's compatibility rules.
- For each app slot, the latest compatible artifact in the package is selected
  for immediate desired-state updates. Older compatible artifacts are retained as
  historical packages.
- Desired-state updates should move forward automatically to newer compatible
  versions. Older versions can be imported as library/history objects, but a
  deliberate downgrade should be made explicitly from the Portal installation
  administration pages — and even there it has limits: configuration rows are
  carried only towards a newer artifact
  (`SaveInstanceTemplateAppInstanceAsync` in `OmpAdminRepository.Editor`), and
  the next import moves the pointer forward again unless the newer artifact is
  disabled (see
  [`VERSIONING_AND_IDENTITIES.md`, "Version
  Policy"](VERSIONING_AND_IDENTITIES.md#version-policy)).
- Standalone artifacts are imported independently and may update matching app or
  HostAgent desired state when compatibility allows it.
- Host configuration and config overlay objects are stored in the available
  object library.
- Dashboard widgets are imported by both Portal and HostAgent. HostAgent writes
  the same portable widget format into the Portal widget tables so import-folder
  packages can carry complete common OMP objects. Widget definitions are
  versioned by `widgetVersion` even though OMP stores only the currently
  installed widget row; older package files can still be imported deliberately
  through Portal full import when an operator needs to roll back.
- Widget runtime data is transported as versioned package data when exported
  together with dashboard widgets. The database rows remain current-state rows:
  import remaps binary references and upserts the data for the installed widget
  keys instead of storing a historical runtime-data table.

The result should report imported, skipped, and failed item counts. Failed items
belong to the package item, not to the whole package, unless the zip or manifest
itself is unreadable.

## Retired artifacts

A retired artifact is an artifact in the object archive whose module key, app
key, package type, and target name match no entry in that module's definition
shipped in the same package: the definition has since dropped that app or
target slot, but the built artifact file is still present in the archive.

The global package build leaves every such artifact out of the package and
logs one log line per left-out artifact naming the file and its identity. The
object archive itself is never modified: no files are deleted from
`data/global`, the available library, or any source folder.

The rule is narrow:

- The definition that goes into the same package decides. An artifact is left
  out only when that definition is present and readable and has no matching
  entry.
- A missing or unreadable definition keeps the artifact: present behaviour is
  unchanged.
- An artifact whose version is outside the range the definition allows is a
  different fault and is NOT covered by this rule. It keeps its present
  behaviour and still fails import with its present message.
- When several definitions for one module key ship in the same package, an
  artifact is kept if ANY readable definition has a matching entry. The rule
  is deliberately conservative: it never drops what the host would accept.
  When one definition of a module is readable and another is unreadable, the
  readable one decides.
- The left-out line names the newest readable definition version that was
  actually compared.
- An artifact whose file name the host import itself would reject as
  malformed (not a `.zip` name, an empty part, or a part outside the host
  file-name token rule) is not judged retired: it is kept and no left-out
  line is logged, so its filename fault keeps its own behaviour.

Writer coverage:

- Covered: the installer global package build
  (`RefreshAndStageGlobalPackageCoreAsync`, the single implementation behind
  the installer GUI button, the CLI verb, and scripted builds), and the
  installer GUI "Create universal package" for operator-selected items. The
  global path filters when collecting candidates
  (`CollectGlobalPackageCandidatesAsync`); `CreateUniversalPackageZip`
  applies the same rule again for operator-selected packages. A global
  staging run therefore reaches the builder with an already-filtered set, so
  the second evaluation leaves out nothing and logs nothing: no double
  logging. Both paths leave out retired artifacts and log them through their
  own report channel (the global build logs
  `Left out retired artifact ...`, the operator-selected builder logs the
  same line as a warning).
- Not yet covered: Portal export (`ExportUniversalPackageAsync` and
  the single-module `ExportModulePackageAsync`), the repository exporter
  (`scripts/omp/export-universal-package.ps1`), the object-root exporter
  (`scripts/omp/export-universal-object-root.ps1`), and the standalone browser
  builder (`tools/universal-package-builder/index.html`). These still pack
  whatever archive, database, or user-selected files they are given without a
  definition-entry check. HostAgent and the Installation/Installer projects
  only import packages and do not write them, so the rule does not apply there.

## Common developer workflow

1. Build the repository universal package:

   ```powershell
   .\scripts\omp\build-universal-package.ps1
   ```

2. Open Portal as an administrator and go to **System → Import/export**.

3. Select the generated zip under **Import universal module package**.

4. Leave **Quick import** enabled (default) for normal catch-up. Quick import
   skips objects whose package version is not newer than the version already in
   the database. An equal artifact version is still completed when configuration
   rows from its package are missing, so a packaged row that was deleted on
   purpose is added again; disable the row instead.

5. Disable **Quick import** and turn on the matching replacement option when you
   need to:
   - replace an existing config overlay or host configuration: **Replace existing
     host configs and overlays with same key and version**,
   - roll back a dashboard widget: **Replace existing dashboard widgets for
     rollback or repair**, or
   - repair an artifact whose version did not change but whose content did:
     **Replace existing artifacts with same identity**.

   The replacement options are off by default and have no effect while Quick
   import is enabled.

6. Review the status banner for counts and first failures; expand
   **Import details** for the full row list.

## Repair widget definitions imported before an importer upgrade

Upgrading HostAgent does not replay widget files already imported into the database.
An older importer can therefore leave a `module-fragment` widget with a missing or
invalid payload even after the service upgrade succeeds.

After upgrading HostAgent and Portal, open **System → Maintenance → Dashboard widget
readiness**. This live, read-only check uses the runtime payload parser and lists the
affected widget keys, IDs and versions, including disabled widgets. It checks stored
definitions, not endpoint availability. Invalid widget payloads also produce a Warning
once per widget and stored definition per Portal process: a widget that is repaired and
later breaks again warns again. The payload content is never logged.

To repair listed rows without changing their `widgetVersion`:

1. Use the original universal package, or create one containing the original widget
   files from the package library. Do not export the damaged database rows as the source.
2. In **Import/export**, turn off **Quick import** and turn on **Replace existing
   dashboard widgets for rollback or repair**.
3. Preview the package, select only the affected widget definitions, and review their
   permissions and metadata before importing. Replacement applies the definition's
   metadata and permissions as well as the normalized payload.
4. Refresh Maintenance. Repaired definitions disappear from the list; existing user
   layouts keep referencing the same widget IDs.

Only `portal` and `module-fragment` widget types are supported. An unknown type is
rejected by Portal validation; HostAgent skips that widget with a Warning and continues
with valid siblings. HostAgent also counts every skipped widget in the `dashboard-widget`
item result (`skipped (invalid): N`, with each widget key and reason) and records it as an
open maintenance finding (category `DashboardWidgetImportSkipped`). **Dashboard widget
readiness** lists these skipped widgets with their reason until a later import of the same
widget key succeeds through HostAgent or Portal. Both importers mark open or failed findings
as cleaned; Portal does so in the same transaction that stores the widget. A skipped Portal
write does not resolve a finding, and ignored findings stay ignored.

HostAgent groups skips without a widget key into one finding per package key and relative
file path, preserving all reasons from that file's latest import. A later HostAgent import
of the same source closes that finding only when no widgets are skipped as invalid. Package
versions are excluded from this identity; packages without a `packageKey` use the archive
filename instead, which must remain stable for automatic resolution. The legacy shared
`(missing widgetKey)` finding has no reliable source history and must be reviewed and ignored
manually after re-importing the affected sources. Findings can be ignored from the maintenance
findings list. After upgrading to an importer that supports the type,
explicitly re-import the package. Skipped widgets are not automatically retried. These
checks apply to the upgraded importer; an already running older binary cannot enforce them.

The list of supported widget types lives in one place,
`OpenModulePlatform.Artifacts/DashboardWidgetTypes.cs`, which both importers and the
Portal dashboard read. Adding a widget type requires extending that list together with
its normalization and render path; until then every importer rejects or skips it.

## Migration Policy

Two older object formats can still be uploaded on their own through Portal's
low-level administration pages:

- standalone module definition JSON files (`/admin/moduledefinitionupload`)
- standalone artifact package zips (`/admin/artifactupload`)

Portal and HostAgent import host configurations, config overlays, dashboard
widgets, and widget runtime data only as items inside a universal module package.
Legacy module package zips are not accepted, and the HostAgent import folder
accepts only universal module packages.

New tooling should prefer universal module packages for exchange between
repositories, the HostAgent import folder, Portal import, and installation
package staging. Older formats should only be kept as compatibility inputs.

## Configuration Rule

Runtime configuration files do not belong inside artifact payload hashes. Put
host-specific application settings and similar files in config overlay objects or
in the artifact package `configurationFiles` section so HostAgent can materialize
them separately from the binary artifact content.

The exact set of runtime configuration file names is defined canonically by
`RuntimeConfigurationFiles.IsRuntimeConfigurationFileName` in
`OpenModulePlatform.Artifacts` (currently `appsettings.json`,
`appsettings.*.json`, and `odv.site.config.js`). The rule is enforced twice:

- At import time the HostAgent/Portal validators reject any artifact zip whose
  payload contains such a file.
- At build time the packaging scripts
  (`scripts/omp/runtime-configuration-files.ps1`, dot-sourced by
  `build-repository-objects.ps1`, `export-universal-package.ps1`,
  `export-universal-object-root.ps1`, and
  `scripts/deployment/new-omp-artifact-package.ps1`) strip these files from
  freshly built payload folders and fail the build when any assembled or
  reused artifact zip still contains one — including inside the nested
  `payload/artifact.zip`. A reused pre-built artifact is validated before it
  is bundled, so a stale artifact that predates the strip fails loudly instead
  of being shipped. Run `scripts/omp/test-runtime-configuration-guard.ps1` to
  verify the build-time mirror stays in parity with the canonical C# list;
  the Pester gate runs it through `tests/RuntimeConfigurationGuard.Tests.ps1`.
- At installer GUI export time the Bootstrapper universal package builder
  validates every selected artifact package against the same canonical C# rule
  (including the nested `payload/artifact.zip`) and fails the export instead of
  shipping a payload that the import-time validators would reject.
