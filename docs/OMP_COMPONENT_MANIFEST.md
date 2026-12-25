# OMP Component Manifest

This repository uses `omp-components.json` to list deployable components that
can be registered as OMP artifacts.

The manifest separates repository releases from component artifact versions. A
repository can contain one deployable component or many. Each component has its
own `version`, and that value is the version that belongs in
`omp.Artifacts.Version`.

## Fields

- `repositoryKey` identifies the source repository.
- `repositoryVersion` is an optional coordinated release version for the whole
  repository.
- `moduleDefinitions` optionally lists versioned module definition documents
  included in the repository. These are database/metadata contracts, not
  deployable artifact zips. Each path should point at the module root definition
  file, such as `content_webapp.module-definition.json` next to the module
  project or `my_module.module-definition.json` in a standalone module repo.
- `componentKey` is the stable key used by scripts and release tooling.
- `moduleKey`, `appKey`, `packageType`, and `targetName` identify the OMP
  artifact target.
- `registrationMode` may be `bootstrap` only for installer-critical components
  that need special bootstrap handling before HostAgent can manage normal OMP
  artifacts. Omit it for runtime code. A bootstrap component can still be
  emitted as a standard artifact package when it has `moduleKey` and `appKey`;
  Auth uses this so HostAgent can deploy it as the `/auth` web app while the
  installer still treats it as bootstrap-required.
  The independent HostAgent Sentinel omits `moduleKey`/`appKey` deliberately:
  its version is tracked here, but its fixed-name service is installed using
  `Install-HostAgentSentinel.ps1`, not emitted as a managed OMP service artifact.
- `relativePathTemplate` describes the artifact-store path. Replace
  `{version}` with the component version.
- `packageFileTemplate` describes the expected package payload path when a
  package is produced.
- `projectPath` should point at the component project or project folder when the
  component can be published directly with `dotnet publish`. The graphical
  bootstrapper uses this to build only missing .NET artifact packages during
  `Sync package objects`.
- `minModuleDefinitionVersion` is optional and is written into generated
  artifact package manifests as `moduleDefinition.minVersion`. Use it only when
  that component build requires SQL, OMP metadata, or another module contract
  from a newer module definition. Leave it unchanged for normal code-only artifact
  releases. The bumped module definition must still be shipped with the artifact,
  because `compatibleArtifacts.maxVersion` follows the component version and the
  host rejects an artifact above the applied definition's `maxVersion`.
- `minWorkerHostVersion` is optional and valid only for `worker` or
  `worker-plugin` components. Generated packages write it to both the artifact
  envelope and immutable `omp-worker-plugin.json` payload metadata as a
  requirement on the canonical `omp-workerprocesshost` component. HostAgent
  rejects the package when the selected worker host is older, and
  WorkerProcessHost repeats the check before loading the plugin so a later host
  downgrade cannot turn the mismatch into a runtime `MissingMethodException`.
  The error names the required and running versions. Bump this value whenever
  the plugin starts using a newer `OpenModulePlatform.Worker.Abstractions`
  contract than its previous worker-host floor provides.
- `widgetFiles` optionally lists dashboard widget package JSON files owned by
  the repository. Prefer object entries with `path`, optional `moduleKey`,
  and `widgetVersion`. When `destinationName` is omitted, the standard builders
  write the package as `<name>__<widgetVersion>.json` so installer archives can
  keep multiple widget versions side by side. String entries are still accepted
  for compatibility and use `repositoryVersion` as the widget version when the
  package is built.
- `sharedProjects` lists projects that other components compile against, with
  the in-repository `consumers` a change must cascade to. Each entry also
  carries an `externalConsumers` array for components in other repositories;
  the public manifest keeps it empty and fills it from the local overlay below.
  The cascade check (Check 7 in `scripts/omp/validate-component-versions.ps1`)
  compares the shared project folder against the baseline commit. A change
  limited to Markdown files (`*.md`, not below `wwwroot/`) needs no consumer
  bump, because the SDK keeps them as plain `None` items outside the build
  output. The validator withdraws that exemption for a project when any tracked
  `.csproj`, `.props` or `.targets` item names a Markdown file in its folder or a
  wildcard that can match one there, for example
  `<None Update="README.md" CopyToOutputDirectory="PreserveNewest" />`. Any
  other changed file, the project file included, still requires the bump.

## Local external-consumer overlay

Components in other repositories (for example a private consumer repository
whose module web app references `OpenModulePlatform.Web.Shared` by project) are
not named in this public repository. A checkout that builds alongside such
repositories may add an optional `omp-components.external.json` next to
`omp-components.json`. The file is gitignored and has the same `sharedProjects`
shape, with only `projectPath` and `externalConsumers` required:

```json
{
  "sharedProjects": [
    {
      "projectPath": "OpenModulePlatform.Web.Shared/OpenModulePlatform.Web.Shared.csproj",
      "externalConsumers": [
        {
          "repositoryKey": "example-module",
          "repositoryPathHint": "../ExampleModule",
          "componentKey": "example-module-web"
        }
      ]
    }
  ],
  "codeSigning": {
    "includePatterns": [ "ExampleModule.*.dll", "ExampleModule.*.exe" ]
  }
}
```

- `scripts/omp/validate-component-versions.ps1` merges each entry's
  `externalConsumers` into the matching manifest entry (by `projectPath`) and
  warns, when that shared project changed, that the external component must be
  bumped in its own repository. An unreadable overlay is a validation error; a
  missing one is not. When the file exists, the summary prints
  `overlay: N external consumers from <file>`, so an overlay that merged
  nothing is visible. An overlay without a `sharedProjects` array, an entry
  without `projectPath`, or an entry whose `projectPath` is not a
  `sharedProjects` entry in `omp-components.json` produces a warning naming the
  file and the path; run with `-Strict` to make these errors.
- `scripts/deployment/sign-artifacts.ps1` appends `codeSigning.includePatterns`
  to its own first-party name patterns (see [CODE_SIGNING.md](CODE_SIGNING.md)).

### Code-signing section

The `codeSigning` section is optional in the file as a whole, but
`sign-artifacts.ps1` expects it whenever the overlay exists:

```json
{
  "codeSigning": {
    "includePatterns": [ "ExampleModule.*.dll", "ExampleModule.*.exe" ]
  }
}
```

Each entry is a file-name pattern (`-like` syntax) matched against the `.dll`
and `.exe` files under the paths being signed. If the overlay exists but
`codeSigning.includePatterns` is missing, misspelled, or empty, the script
warns that no module binaries from other repositories will be signed; pass
`-Strict` to make that an error.

The overlay with the real entries is kept with the consumer repositories, not
here.

## Bumping Versions

Use the canonical `scripts/omp/bump-version.ps1` to update manifest versions:

```powershell
.\scripts\omp\bump-version.ps1 -ComponentKey content-webapp
.\scripts\omp\bump-version.ps1 -ComponentKey content-webapp,iframe-webapp
.\scripts\omp\bump-version.ps1 -AllComponents
.\scripts\omp\bump-version.ps1 -ModuleKey content_webapp -UpdateModuleMinimums
.\scripts\omp\bump-version.ps1 -WidgetFile widgets/my-module-widgets.json
.\scripts\omp\bump-version.ps1 -AllWidgets
```

The canonical helper keeps everything in sync in one pass: it bumps
`repositoryVersion`, the selected component versions, referenced
module-definition `definitionVersion` values, referenced dashboard widget
package versions, and each affected `compatibleArtifacts.maxVersion` in the
module definitions. The `maxVersion` sync is not optional: the 2026-08-18
module import failure showed that a stale cap makes the host reject the
produced artifact at import time.

For a double-click workflow, use `scripts/omp/bump-version.cmd`. It launches the
same script in interactive mode so the operator can choose component keys and,
when needed, module-definition keys.

The older `scripts/bump-component-version.ps1` helper is **deprecated** and
kept only for backward compatibility. It throws unless `-AllowDeprecated` is
passed, updates component versions in `omp-components.json` only, and leaves `repositoryVersion`,
module-definition versions, and `compatibleArtifacts.maxVersion` behind —
exactly the drift behind the 2026-08-18 incident class. Do not use it for
routine bumps; use `scripts/omp/bump-version.ps1` instead. Only reach for it
when you explicitly need a component-only bump and will reconcile the other
version fields yourself afterwards.

The HostAgent-first package script consumes the manifest directly when it
prepares ArtifactStore payloads and SQL artifact-version overrides.

When a shared project is included in multiple publish outputs, bump every
component whose artifact package will contain the changed binary. For example,
changes in `OpenModulePlatform.Web.Shared` affect Portal, Auth, Content, iFrame,
Context Guard, the example web applications, and the example service and worker
(the full list is `consumers` under `sharedProjects` in `omp-components.json`),
even if the visible behavior changed in only one of those apps.
`bump-version.ps1 -CascadeFrom <projectPath>` selects every declared consumer.
Changes in shared package/import code should similarly bump
each runtime artifact that publishes that assembly.

Always bump from the current post-rebase manifest values. If another branch has
already created the version number you expected to use, increment again before
building packages. Normal release packages must not reuse an existing
`moduleKey`/`appKey`/`packageType`/`targetName`/`version` identity with different
artifact content.

Components with a complete artifact identity (`moduleKey`, `appKey`,
`packageType`, `targetName`, and `version`) are packaged as manifest-based OMP
artifact package objects. HostAgent is the only runtime component that also has
a direct installer payload, because the first HostAgent service installation
must work before artifact deployment exists. WorkerManager and WorkerProcessHost
are normal `omp_core` artifacts.

## Generating Current Objects

Module definitions and artifact packages are generated from this manifest rather
than from one script per module or artifact. Keeping generation manifest-driven
avoids a second list of component names that can drift from the actual OMP
identity fields. The HostAgent-first package builder consumes
`omp-components.json`, embeds current SQL into module-definition JSON, publishes
component projects, and emits standard artifact package zips.

The graphical bootstrapper exposes the same workflow for development machines.
It reads all bootstrap JSON profiles from the package-local `hosts\<profile>`
and `configs` folders so one installer package can be reused across local and
private environments, but it locks onto the single profile whose machine names
match the local computer; there is no profile picker.
`Check source objects` compares the matched profile's package and
database with the source manifests. `Create updated installer package` starts a
detached refresh process that rebuilds the HostAgent-first package from the
manifest, replaces the current package after the GUI exits, and restarts the
updated installer. `Sync package objects` is narrower: it copies updated
module-definition JSON and standard artifact package zips into the current
installer package, and when a missing artifact has a resolvable .NET
`projectPath`, it publishes only that component and stores the generated
artifact package in `RuntimeRoot\ArtifactArchive`.

Repositories can also build their own portable objects without a full installer
refresh:

```powershell
.\scripts\omp\build-repository-objects.ps1 -OutputRoot <omp-root>\ObjectBuild -AllComponents
.\scripts\omp\build-repository-objects.ps1 -OutputRoot <omp-root>\ObjectBuild -ComponentKey content-webapp -BuildArtifacts
.\scripts\omp\build-repository-objects.ps1 `
  -OutputRoot <omp-root>\ObjectBuild `
  -ComponentKey opendocviewer-web `
  -BuildArtifacts `
  -ArtifactConfigurationFile 'opendocviewer-web:odv.site.config.js=<secure-folder>\odv.site.config.js'
```

Components can list artifact-owned configuration files when the same file is
valid in every environment. The build scripts package these files into the
artifact envelope as `configurationFiles` entries:

```json
{
  "componentKey": "content-webapp",
  "moduleKey": "content_webapp",
  "appKey": "content_webapp_webapp",
  "packageType": "web-app",
  "targetName": "content-webapp",
  "version": "0.3.52",
  "projectPath": "OpenModulePlatform.Web.ContentWebAppModule",
  "artifactConfigurationFiles": [
    {
      "relativePath": "appsettings.json",
      "sourcePath": "OpenModulePlatform.Web.ContentWebAppModule/Packaging/appsettings.json",
      "packageSourcePath": "configuration/appsettings.json"
    }
  ]
}
```

Keep customer, host, server, URL, account, or secret values out of public
component manifests. Put those values in private host profiles, artifact
configuration mappings, host configurations, or config overlays instead.

Every OMP-compatible module repository should expose a root wrapper with the
same command shape:

```text
build-omp-objects.ps1
```

The wrapper should delegate to the canonical OpenModulePlatform
`scripts/omp/build-repository-objects.ps1` implementation and support the
shared object parameters:

- `-ArtifactConfigurationFile`
- `-HostConfigurationFile`
- `-ConfigOverlayFile`
- `-WidgetFile`
- `-WidgetDataFile`

Sibling repositories should also accept `-OmpRepositoryRoot` and the
`OMP_REPOSITORY_ROOT` environment variable so CI and non-sibling checkouts can
locate the canonical OMP scripts without hardcoded local paths.

The output shape is always:

```text
module-definitions/
artifacts/
host-configs/
config-overlays/
widgets/
widget-data/
```

Dashboard widget packages are versioned portable objects. The repository object
builder stamps root `packageVersion` and each widget's `widgetVersion` from the
manifest `widgetVersion` value, falling back to `repositoryVersion` only for
older manifests. Do not reuse a widget package/version combination with
different widget content; bump `widgetVersion` instead.

When `-ComponentKey` is used, the generated object set is scoped to the selected
components. Artifact packages are emitted only for those components, and module
definition files are emitted only for the matching component module keys. This
keeps a HostAgent-only or single web-app package from importing unrelated module
definitions and accidentally repairing or changing desired state for unrelated
apps. Use `-AllComponents` when the package is meant to refresh the full
repository.

Point `OutputRoot` at an installer package's `data/global` folder to refresh the
shared package library directly. Customer or host-specific configuration is
passed as arguments and must not be committed to source repositories; the
maintainers' companion repository is the appropriate place to keep private
profile files and the commands that pass those files into object generation.

## Repository Universal Package Export

Every OMP-compatible module repository should expose this command path:

```text
scripts/omp/export-universal-package.ps1
```

The command reads `omp-components.json`, builds the repository's current
portable objects, and emits one universal package zip with
`omp-universal-package.json` plus the standard object folders.

Global package:

```powershell
.\scripts\omp\export-universal-package.ps1 -AllComponents -BuildArtifacts
```

For the standard full-repository package workflow, repositories also expose:

```powershell
.\scripts\omp\build-universal-package.ps1
```

This wrapper defaults to `-AllComponents -BuildArtifacts`, uses
`repositoryVersion` as the package version, and writes to
`artifacts\universal-packages` unless `OMP_UNIVERSAL_PACKAGE_OUTPUT_DIR` is set.
For a double-click flow, use `scripts/omp/build-universal-package.cmd`.

Host-specific package:

```powershell
.\scripts\omp\export-universal-package.ps1 `
  -AllComponents `
  -BuildArtifacts `
  -HostProfilePath <profiles-folder>\customer-test.package-profile.json `
  -OutputPath <packages-folder>\openmoduleplatform__customer-test__20260525.zip
```

The optional host profile is JSON. It may contain:

```json
{
  "targetHostProfile": "customer-test",
  "modules": {
    "opendocviewer": {
      "artifactConfigurationFiles": [
        {
          "componentKey": "opendocviewer-web",
          "relativePath": "odv.site.config.js",
          "sourcePath": "overlays/customer-test/odv.site.config.js"
        }
      ]
    }
  },
  "hostConfigurationFiles": [],
  "configOverlayFiles": [],
  "widgetFiles": []
}
```

Paths inside the profile are resolved relative to the profile file unless they
are absolute. This lets the maintainers' private companion repository keep
sensitive or customer-specific inputs while public module repositories keep only
generic code, module definitions, and component metadata.

Top-level file lists apply to the current repository export. Values under
`modules.<moduleKey>` apply only when the repository owns that module key in
`omp-components.json`. This lets one shared host profile contain data for
multiple consumer modules while each repository consumes only its own segment.

If a repository needs to generate portable host-specific objects from arbitrary
module-private settings, it can add this optional hook:

```text
scripts/omp/build-host-profile-objects.ps1
```

The exporter calls the hook after the generic object build and before the
universal zip is created. The hook receives `-RepositoryRoot`, `-OutputRoot`,
`-HostProfilePath`, `-TargetHostProfile`, `-ModuleKey`, and `-Configuration`.
It should write generated `host-configs`, `config-overlays`, or `widgets` under
`OutputRoot`. The hook is owned by the module repository, so the module decides
how to interpret its `modules.<moduleKey>` settings.

## Repository Conformance Checklist

A well-formed OMP-compatible module repository should normally provide:

- `AGENTS.md` with repository-specific agent and safety rules.
- `README.md` or equivalent development documentation.
- `omp-components.json` for module definitions and artifact components owned by
  the repository.
- `build-omp-objects.ps1` as the root portable-object build wrapper.
- `scripts/omp/bump-version.ps1` and `scripts/omp/bump-version.cmd` as the
  standard version bump helpers.
- `scripts/omp/build-repository-objects.ps1` as the standard portable-object
  object-root builder used by export and package scripts.
- `scripts/omp/build-universal-package.ps1` and
  `scripts/omp/build-universal-package.cmd` as the standard package build
  helpers.
- `scripts/omp/export-universal-package.ps1` and
  `scripts/omp/export-universal-package.cmd` as the universal package export
  wrappers.
- `scripts/omp/README.md` or equivalent notes when repository-local OMP scripts
  exist.

The root wrapper and export wrapper should stay thin. Keep the canonical
implementation in OpenModulePlatform so parameter behavior, host-profile
handling, and object folder layout stay consistent across module repositories.
