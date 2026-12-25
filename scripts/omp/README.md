# OMP Object Builder

## Convenience Wrappers

OMP-compatible repositories normally expose the same command files in
`scripts\omp`; a repository that does not carry the shared bump and build
scripts may expose only `export-universal-package.cmd`:

```text
bump-version.cmd
build-universal-package.cmd
export-universal-package.cmd
```

The PowerShell scripts in this directory are written to work on both Windows
PowerShell 5.1 and PowerShell 7+.

The `.cmd` files are intended for Windows double-click usage and normal command
prompt usage. They call the matching PowerShell scripts with `-NoProfile` and
without `-ExecutionPolicy Bypass`. `build-universal-package.cmd` and
`bump-version.cmd` pause at the end by default so a double-clicked console
window stays open. For scripted validation, pass `--no-pause` as the first
argument:

```cmd
scripts\omp\build-universal-package.cmd --no-pause
```

All `.cmd` wrappers forward additional arguments to the underlying `.ps1`
script. Examples:

```cmd
scripts\omp\build-universal-package.cmd --no-pause -OutputDirectory E:\Packages
scripts\omp\export-universal-package.cmd -AllComponents -BuildArtifacts -OutputPath E:\Packages\my-package.zip
```

For most manual package builds, use `build-universal-package.cmd`. It defaults
to all components, builds artifact payloads, and writes one complete universal
package. `export-universal-package.cmd` is the lower-level exporter; use it when
you need explicit parameters such as host profiles, selected components, or
extra object files.

`bump-version.ps1` updates the current repository's `omp-components.json`.
It can bump repository, component, module-definition, and dashboard widget
versions. When module definitions are selected it also updates the referenced
module-definition JSON files. When widget files are selected it updates both the
manifest `widgetVersion` and the referenced widget package JSON
`packageVersion`/`widgetVersion` values. Use the `.cmd` launcher for an
interactive double-click flow.

```powershell
.\scripts\omp\bump-version.ps1 -ComponentKey omp-portal-web
.\scripts\omp\bump-version.ps1 -AllComponents -Part minor
.\scripts\omp\bump-version.ps1 -ModuleKey omp_portal -UpdateModuleMinimums
.\scripts\omp\bump-version.ps1 -WidgetFile widgets/acme-invoicer-widgets.json
.\scripts\omp\bump-version.ps1 -AllWidgets
```

The bump script accepts only plain major.minor.patch (X.Y.Z). It refuses
prerelease and build suffixes in explicit or existing versions before writing
any files.

Double-click `bump-version.cmd` for an interactive version bump. The default
interactive choice is all artifact components and patch version bump; module
definition versions are bumped only when selected. This command changes files,
so review `git diff` before building and committing.

When arguments are passed to `bump-version.cmd`, it runs the underlying
PowerShell script non-interactively. This is useful for scripted version bumps:

```cmd
scripts\omp\bump-version.cmd --no-pause -ComponentKey omp-portal-web
scripts\omp\bump-version.cmd --no-pause -AllComponents -Part patch
```

`build-universal-package.ps1` is a friendlier wrapper around
`export-universal-package.ps1`. With no component selection it builds all
components and writes a universal zip named from `repositoryKey` and
`repositoryVersion`.

```powershell
.\scripts\omp\build-universal-package.ps1
.\scripts\omp\build-universal-package.ps1 -OutputDirectory E:\Packages
```

The default output folder is `artifacts\universal-packages`. Set
`OMP_UNIVERSAL_PACKAGE_OUTPUT_DIR` to use a shared package folder without
hardcoding machine-specific paths in repositories.

Package builds require a clean source tree and stamp source provenance
(repository, commit SHA, dirty flag — see `source-provenance.ps1`) into the
universal package manifest and every built artifact manifest. A dirty tree
fails the build unless `-AllowDirtySource` is passed for local
troubleshooting; such a build is stamped `sourceDirty=true`. "Clean" means the
release tooling's content questions (`git diff --name-only`, `--cached`, and
`git ls-files --others --exclude-standard`) find nothing, in the repository
itself and in every sibling repository behind `sharedDependencies` that a
component published in this build compiles against. In a sibling, the check
covers the shared project folder and what its build reads from elsewhere in that
repository: linked source, referenced projects, and repository-wide MSBuild and
NuGet files such as `Directory.Build.props` and `global.json`.

Use `validate-module-definitions.ps1` before packaging or in CI to catch
manifest/module-definition version drift and stale embedded SQL content. If you
changed a source `.sql` file referenced by a module definition, refresh the
embedded JSON first:

```powershell
.\scripts\dev\embed-module-definition-sql.ps1
.\scripts\omp\validate-module-definitions.ps1
```

If you did not change module-definition source SQL, validation alone is enough:

```powershell
.\scripts\omp\validate-module-definitions.ps1
```

A module repository that caches a green local-CI run must key that cache by the
validators that actually ran, not only by a neighbouring checkout's HEAD. Call
`get-module-sql-validator-identity.ps1` from the same resolved platform checkout
as `validate-module-definitions.ps1` and `Test-ModuleSqlGuards.ps1`:

```powershell
$validatorIdentity = & (Join-Path $PlatformRoot 'scripts\omp\get-module-sql-validator-identity.ps1') | ConvertFrom-Json
# Include this value in the local-CI pass-stamp key:
$validatorIdentity.cacheKey
```

The JSON object contains `platformRoot`, `headCommit`, `contentSha256` and
`cacheKey`. The content hash covers the validator, identity and support scripts,
every source file of `tools/ModuleSqlGuard/` and of the projects it references,
the files those projects include from elsewhere, and the root
`Directory.Build.props`, `Directory.Build.targets`, `Directory.Packages.props`
and `global.json`, including uncommitted and untracked changes. `bin/`, `obj/`
and `artifacts/` directly below a project folder and all dot-folders are
excluded. `cacheKey` also binds the resolved checkout and HEAD. A missing input or unreadable git answer is an
error, never an empty identity.

Use `validate-component-versions.ps1` in CI or before packaging to catch
manifest drift that would produce mismatched or unbuildable artifacts. It
validates the `omp-components.json` manifest and also runs repository checks such
as embedded SQL freshness and line endings; `docs/VALIDATOR_CHECKS.md` has the
full list of checks. It does **not** enforce assembly version because `Directory.Build.props` intentionally pins assembly
version to `0.1.0` for all projects. OMP artifact identity comes from the
manifest component version plus SHA-256 content hash, not from assembly
version.

```powershell
.\scripts\omp\validate-component-versions.ps1
```

`validate-shared-dependencies.ps1` is the canonical implementation of the
consumer-side "Check 14" cross-repository cascade guard. Consumer repositories
(that build shared OMP projects such as `OpenModulePlatform.Web.Shared` from
this sibling repository) declare `sharedDependencies` in their own
`omp-components.json` and call this script from their
`scripts/omp/validate-component-versions.ps1`; the recorded `treeId` is git's tree
object id for the shared project directory and acts as a lockfile. When the
shared tree moves, first bump every listed consumer component and then re-record
the tree id in the same change (`-UpdateSharedDependencies`), or the host rejects
the consumer artifact at import. A tree id that is re-recorded without the bumps
is an error.

```powershell
# CI should pass -Strict so "could not be checked" fails instead of passing silently
.\scripts\omp\validate-shared-dependencies.ps1 -ConsumerRepositoryRoot '..\SomeConsumerRepo' -Strict
```

`validate-shared-scripts.ps1` is the canonical implementation of the consumer-side
"Check 15" shared-file drift guard. It requires the following canonical copies.

- Every consumer running Check 15 carries `scripts/omp/bump-version.ps1`,
  `scripts/omp/validate-component-versions.helpers.ps1` and
  `scripts/omp/resolve-platform-root.ps1` (`$sharedScripts`).
- A consumer with a `*.Tests.ps1` in the runner's `tests/` inventory or a copy of
  either Pester step file carries both `scripts/omp/run-script-tests.ps1` and
  `scripts/omp/pester-bootstrap.ps1` (`$sharedPesterStepFiles`).
- A consumer with a `Microsoft.NET.Sdk.Web` or `Microsoft.NET.Sdk.Razor`
  project carries the three files in `$sharedWebBuildFiles` and imports
  `build/OpenModulePlatform.DeterministicStaticWebAssets.targets` from its root
  `Directory.Build.targets`.

The consumer's `scripts/omp/validate-component-versions.ps1` calls Check 15 from the
OpenModulePlatform checkout. The comparison uses SHA-256 over text with normalized
line endings. A BOM or a missing or extra trailing newline still changes the hash.
The resolver tries `-PlatformRepositoryRoot`, `$env:OMP_PLATFORM_ROOT`,
`$env:OpenModulePlatformRoot`, then the sibling `..\OpenModulePlatform`. Set
`OMP_PLATFORM_ROOT` for a worktree located away from the platform checkout. A
missing sibling produces a `NOT VERIFIED` warning, or exit `1` with `-Strict`.
An invalid explicitly named checkout produces exit `1` regardless of `-Strict`.
Consumer pre-push and local CI gates pass `-Strict` (see `docs/VALIDATOR_CHECKS.md`).

A consumer's `scripts/local-ci.ps1` calls its own canonical
`scripts/omp/resolve-platform-root.ps1 -RepositoryRoot $repoRoot` and uses the returned
absolute path for both MSBuild's `OpenModulePlatformRoot` property and every platform
validator. If `OMP_PLATFORM_ROOT` and `OpenModulePlatformRoot` are both set, they must be
aliases of the same directory; different checkouts fail with both paths in the error.
Case, trailing separators, junctions and 8.3 short names are normalized for that
comparison. Use a fully qualified drive or UNC path, or a path relative to the
consumer repository root. The resolver rejects drive-relative paths such as
`C:folder` and root-relative paths such as `\folder`. Check 15 reports the
resolution error and exits `1`.

```powershell
.\scripts\omp\validate-shared-scripts.ps1 -ConsumerRepositoryRoot '..\SomeConsumerRepo' -Strict
```

After changing a canonical file, run the sync from the platform repository root.
Use `-DryRun` to preview the copies, then run without it to apply them.

```powershell
.\scripts\omp\sync-shared-files.ps1 -DryRun
.\scripts\omp\sync-shared-files.ps1
```

The sync copies the exact canonical bytes over differing files already carried
by the consumer, using the same line-ending normalization to detect drift. It
reports missing files as `not carried` and leaves Git commits and pushes to the
operator. Exit `0` means a successful sync or a dry run without drift. Exit `1`
means an error or an unresolved candidate. Exit `2` means a dry run found drift
without errors or unresolved candidates. A root with no candidates can return
`0` with zero consumers scanned.

Both the sync and the platform gate discover consumers among the immediate
children of the selected roots. A candidate has an `omp-components.json` with a
`repositoryKey` different from the platform's, and its Git top level must
resolve to the candidate directory. Root selection starts with `-ConsumerRoot`,
then `$env:OMP_CONSUMER_ROOT`, then the parent of the main platform checkout
derived from `git rev-parse --git-common-dir`, including from linked worktrees.
The sync accepts one root per invocation. The gate's
`scripts/omp/validate-shared-file-propagation.ps1` accepts a PowerShell array via
`-ConsumerRoot` or semicolon-separated roots via `$env:OMP_CONSUMER_ROOT`. The
gate measures each resolved checkout once, including when reached through
multiple roots or junction aliases.

Run `scripts/local-ci.ps1` to check the copies before committing them in each
affected consumer as part of the same change. The platform pre-push hook uses
the same local gate, with reuse of a cached pass when available. The
`Validate shared file propagation` step compares only files the consumer
already carries. The consumer's Check 15 decides which missing files are
required. The propagation validator exits `0` when all discovered consumers
were measured and their carried copies match, and `1` on drift or a measurement
error. It reports unresolved consumers, roots with no candidates and checkouts
behind their locally recorded upstream as `NOT MEASURED`, using local Git refs
without a fetch. When there is nothing to measure or coverage is incomplete and
no drift or measurement error is found, it exits `3`. Local CI prints
`NOT MEASURED: Validate shared file propagation` and lists the step in the
summary without failing it.

GitHub Actions checks out only the platform repository and runs the script tests
with fixtures. Consumer propagation is not measured in CI because the workflow
does not run `scripts/local-ci.ps1`.

What `validate-component-versions.ps1` protects against, among other things (the
list below describes that script, not the Check 14 guard above):

- A component `projectPath` that is missing or does not contain a `.csproj`
  file. This catches renamed/moved projects before packaging fails.
- A missing or malformed `repositoryVersion` or component `version`. Both must
  follow a `major.minor` or `major.minor.patch` shape.
- `moduleDefinitions[].definitionVersion` out of sync with the referenced
  `.module-definition.json` file. This is a fast pre-check that overlaps with
  `validate-module-definitions.ps1`.
- A component `moduleKey` that points to a module definition not declared in
  `moduleDefinitions`. This catches stale or misspelled module references.
- A component `minModuleDefinitionVersion` that is greater than the currently
  declared module definition version. This is a **hard error** (Check 6): a
  package built from that state would carry a minimum-version requirement that
  no existing module definition can satisfy, so the import would always fail.
- A change to the `OpenModulePlatform.Web.Shared` binary that is not matched
  by a cascade-bump of its declared consumers (Check 11). The validator builds
  `OpenModulePlatform.Web.Shared.dll` from both the parent commit and HEAD with
  identical settings in the same environment and compares the two SHA-256
  hashes. Because both hashes come from the same runner, the comparison is
  environment-stable and does not rely on a committed absolute baseline. If the
  binary changed and no consumer was bumped, the check fails.

If `validate-component-versions.ps1` fails:

1. Verify that `bump-version.ps1` was run for every changed component and, when
   needed, for the repository version and module definitions.
2. Check that every `projectPath` still exists and contains the expected
   `.csproj` file.
3. Check that module definition files were re-embedded or re-bumped after SQL
   changes, and that their `definitionVersion` matches the manifest entry.

`build-repository-objects.ps1` reads a repository's `omp-components.json` and
creates portable OMP objects:

```text
module-definitions/
artifacts/
host-configs/
config-overlays/
widgets/
widget-data/
```

Runtime configuration files (`appsettings.json`, `appsettings.*.json`,
`odv.site.config.js`) must never ship inside an artifact payload. The shared
helper `runtime-configuration-files.ps1` mirrors the canonical C# rule
(`OpenModulePlatform.Artifacts` `RuntimeConfigurationFiles`) at build time:
fresh payload folders are stripped before zipping, every produced or reused
artifact zip is scanned (including the nested `payload/artifact.zip`), and the
build fails when a runtime configuration file is found. A reused pre-built
artifact that predates the strip therefore fails loudly instead of being
bundled. Run `test-runtime-configuration-guard.ps1` to verify the mirror stays
in parity with the C# list and that the fail-fast guard and exporter wiring
work on both Windows PowerShell 5.1 and PowerShell 7+. The Pester gate
(`run-script-tests.ps1`) runs it through `tests/RuntimeConfigurationGuard.Tests.ps1`.

Use this script when a module repository needs to publish objects for Portal,
HostAgent import folders, or installer package libraries. Runtime or
customer-specific configuration should be supplied through command-line
mappings, not committed to the public repository.

For .NET components, this script publishes with deterministic MSBuild settings
and a stable `PathMap`. The same source and artifact version should therefore
produce identical import-relevant artifact payload bytes whether the package is
built from a repository script or by the Bootstrapper developer-source refresh.

Use `-WidgetFile` for dashboard widget JSON objects that should be copied into
the same output shape as the other portable OMP objects. Repository manifest
`widgetFiles` entries should normally be objects with `path` and
`widgetVersion`. The builder stamps the widget package root `packageVersion` and
each widget's `widgetVersion`, and writes default destinations as
`<name>__<widgetVersion>.json` so installer archives can keep several widget
versions side by side.

Use `-WidgetDataFile` for widget runtime-data zips that contain shared
`widget_data` JSON and referenced `widget_binary_data` rows. Portal can export
these objects from the universal package form for database-backed widget media
such as music-player tracks and custom blank-widget images. When Portal exports
runtime data together with dashboard widgets, the runtime-data package uses the
same `packageVersion` as the widget package so the universal manifest can track
the object version.

When `-ComponentKey` is used, the builder exports only those component artifact
packages and the module definition files whose `moduleKey` belongs to the
selected components. Use `-AllComponents` for a full repository package.

`export-universal-package.ps1` is the standard command that every
OMP-compatible module repository should expose at the same path. It uses the
object builder and then creates one universal zip with
`omp-universal-package.json` at the root. `export-universal-package.cmd` is the
matching double-click wrapper.

Examples:

```powershell
.\scripts\omp\export-universal-package.ps1 -AllComponents -BuildArtifacts

.\scripts\omp\export-universal-package.ps1 `
  -AllComponents `
  -BuildArtifacts `
  -TargetHostProfile customer-test `
  -ArtifactConfigurationFile 'opendocviewer-web:odv.site.config.js=E:\Secure\odv.site.config.js'

.\scripts\omp\export-universal-package.ps1 `
  -AllComponents `
  -BuildArtifacts `
  -HostProfilePath E:\Private\profiles\customer-test.package-profile.json `
  -OutputPath E:\Packages\opendocviewer__customer-test__20260525.zip
```

The component key in `-ArtifactConfigurationFile` must exist in the manifest;
otherwise the build fails. Configuration for a component that is not selected in
the run gives a warning and is not used. Configuration cannot be added to an
artifact package that is reused, so pass `-BuildArtifacts` when the package already
exists.

The optional host profile is JSON and can provide `targetHostProfile`,
`artifactConfigurationFiles`, `hostConfigurationFiles`, `configOverlayFiles`,
`widgetFiles`, `widgetDataFiles`, and `modules`. `targetHostProfile` is required
unless you pass `-TargetHostProfile`.

Use `modules.<moduleKey>` when one shared host profile contains values for many
modules. The exporter applies only the segments that match module keys owned by
the current repository.

Repositories that need to turn module-private settings into generated portable
objects can add an optional hook at
`scripts/omp/build-host-profile-objects.ps1`. The hook receives
`-RepositoryRoot`, `-OutputRoot`, `-HostProfilePath`, `-TargetHostProfile`,
`-ModuleKey`, and `-Configuration`, and should write generated host configs,
config overlays, widgets, or widget runtime-data zips below `OutputRoot`.

Keep private host profiles in the private installer or the maintainers'
companion repository, not in public module repositories.

## Script Test Gates

`run-script-tests.ps1` is the canonical entry point for the Pester script test
suites (`tests/*.Tests.ps1`), wired as a blocking step in the pre-push hook
(via `scripts/local-ci.ps1`) and in `ci.yml`. The suites use the **Pester 6**
dialect and the runner pins **Pester 6.1.0**. The pin is satisfied from the
repository-local module cache `<repoRoot>/.psmodules` (gitignored):
`pester-bootstrap.ps1` restores the exact version from PSGallery when the
cache is empty and prepends the cache to the current process's `PSModulePath`
only — a machine without any global Pester, or with a divergent one (Windows
carries 3.4.0 inbox), runs the suites identically. The runner can be invoked
with `powershell.exe` or `pwsh`, and its child processes run under the same engine
as the caller; the pin concerns the Pester module, not the engine. Shared per-suite harness code lives in
`tests/*.TestHelpers.ps1` and is dot-sourced from each `Describe` block's
`BeforeAll` (Pester 6 runs containers in a separate session state, so
file-scope functions and variables are not visible inside `It` blocks). Exit
contract: exit 1 when any test fails, exit 0 otherwise — `Invoke-Pester` never
sets `$LASTEXITCODE`, so the explicit exit in the runner IS the contract.
`FailedCount` alone is not sufficient, so the runner also exits 1 when the
overall Pester result is not `Passed` (covers suites that die at discovery
time) or when zero tests passed, and it guards the suite inventory:

- a `Pester.dll` of another version already loaded in the process is refused
  up front with an instruction to start a new process (a loaded .NET assembly
  cannot be unloaded, so 6.1.0 cannot be imported there);
- the loaded module is verified by `ModuleBase` and by the loaded `Pester.dll`
  version, never by "the first Pester that loaded";
- the inventory is recursive, like Pester's discovery, so a `*.Tests.ps1` in a
  subdirectory runs and is counted;
- the inventory holds only files that belong to the repository: inside a git work
  tree what `git ls-files --cached --others --exclude-standard` lists, outside one a
  walk of the directory; either way `bin/`, `obj/` and `node_modules/` are skipped
  (a .NET test project writes generated scripts such as `playwright.ps1` into
  `bin/`) and hidden files are included. Pester is handed exactly the inventoried
  suites, so a `*.Tests.ps1` copied into build output never runs;
- every `*.ps1` in the inventory must be a suite (`*.Tests.ps1`) or a helper
  (`*.TestHelpers.ps1`); anything else, typically a suite renamed away from the
  glob, fails the run instead of silently no longer running;
- the containers that ran must be exactly the suite files found, and each must
  run at least one test (an emptied `Describe` is reported as NotRun and would
  otherwise pass next to green suites);
- each container must also PASS at least one test: a suite whose every test is
  skipped fails the run however green the other suites are. A suite that
  legitimately skips everything in some environment declares it in its own file,
  with a reason, on a line of its own -- `# omp-pester: allow-all-skipped <reason>`
  -- and is then reported as a warning instead.

`run-script-tests.ps1` and `pester-bootstrap.ps1` are the fleet's canonical
Pester step: a repository that runs Pester suites copies both verbatim, and
Check 15 (`validate-shared-scripts.ps1`) holds the copies identical.

By default the runner partitions the inventoried suites longest-first across
3 hidden, non-interactive child processes under the same engine (`-MaxParallel 3`)
and applies every guard above over the combined result; the module-cache
restore happens once in the parent before fan-out. A crashed or killed child
fails the gate: a missing result is never treated as zero failures. Each child
also gets a per-child wall-clock limit (`-ChildTimeoutSeconds`, default 1800 s,
about 2.6x the slowest measured child): a child still running when its own
limit expires fails the gate immediately, naming its assigned suites.
The parent snapshots descendants before running hidden `taskkill /T /F`
and checks for survivors using the captured process handles. Cleanup and
capture errors are reported without interrupting the other children.
The parent continuously copies stdout (including Pester output) and stderr
to `child-<i>.log` and `child-<i>.err.log` in the temporary run directory.
Each pipe read goes directly to disk without waiting for child exit.
Open live logs with read/write sharing. When a child
fails, the parent prints the last 300 lines of that child log into its own
output (labelled with the child number and its suites), so the reason survives on
CI where the TEMP logs are gone. The parent prints per-suite seconds and the
wall-clock total, so later runs give before/after numbers per suite.
`-MaxParallel 1` runs every suite sequentially in the current process (no child
process, so the time limit does not apply there), which is the historical
behavior and stays useful for bisecting a failure. The child mode is a hidden
parameter of `run-script-tests.ps1` itself,
so no new shared file was needed and the runner stays repository-agnostic.

`assert-tests-executed.ps1` is the zero-execution gate for VSTest TRX results.
VSTest exits 0 even when a `--filter` matches nothing, so a green test step
does not prove anything ran. The gate parses every `*.trx` file in a results
directory with namespace-agnostic XPath (`local-name()`), sums
`ResultSummary/Counters` `total`/`executed`, and exits 1 when the directory is
missing, when no `.trx` file exists, or when `executed == 0`. A `.trx` file
without a `ResultSummary/Counters` node (truncated, corrupt, or a logger
stub) always exits 1 and is named — it is not a legitimate zero run and must
never blend silently into the directory sum.

```powershell
.\scripts\omp\assert-tests-executed.ps1 -ResultsDirectory TestResults -SuiteName 'fast gate (Category!=Ui)'
```

Parameters:

- `-ResultsDirectory` (mandatory): directory with the `.trx` files (searched
  non-recursively).
- `-SuiteName`: label used in log output.
- `-ShowSkipReasons`: also print every `NotExecuted` test with its recorded
  skip reason, so intentional skips stay readable instead of hiding as green.
- `-RequirePerFile`: require `executed > 0` in EVERY individual `.trx` file.
  The default sums `executed` across all files, so a test project whose filter
  matched nothing is masked by a sibling project in the same step. Use it when
  every project that produced a `.trx` is expected to run tests (for example
  `scripts/local-ci.ps1`'s named non-UI test projects); do NOT use it for a
  solution-wide run whose filter legitimately zeroes out a whole project (for
  example the `Category=Ui`-only `UiTests` project under a `Category!=Ui`
  fast-gate filter).
- `-MinimumTrxFiles <int>`: fail when the directory contains FEWER `.trx`
  files than this. Per-file checks can only inspect files that exist, so a
  caller that tests a known list of projects should pass that list's count —
  `scripts/local-ci.ps1` passes its project count. Default 0 disables the
  check.

Consumer repositories (and any future consumer with TRX-producing test steps)
call THIS copy — from a sibling checkout locally and from the
`OpenModulePlatform` checkout in CI — instead of keeping their own, so the
gate cannot drift per repo.

The gate is covered by `tests/Assert-TestsExecuted.Tests.ps1`, which runs it
as a child process against generated TRX fixtures and asserts the exit codes.

## Validating Command Wrappers

Use `test-cmd-wrappers.ps1` to verify that repository `.cmd` package builders
can run without hanging. The validation always calls
`build-universal-package.cmd --no-pause`, redirects stdout/stderr to per-repo
log files, and terminates the whole command process tree if one repository
exceeds the configured timeout.

```powershell
.\scripts\omp\test-cmd-wrappers.ps1 -RepositoryName OpenModulePlatform -PerRepositoryTimeoutSeconds 1200

.\scripts\omp\test-cmd-wrappers.ps1 `
  -WorkspaceRoot "C:\src" `
  -RepositoryName ExampleConsumerA,ExampleConsumerB,ExampleConsumerC `
  -OutputRoot "$env:TEMP\omp-cmd-wrapper-validation\packages" `
  -LogRoot "$env:TEMP\omp-cmd-wrapper-validation\logs" `
  -PerRepositoryTimeoutSeconds 1800
```

With no `-RepositoryName`, the validator scans the workspace for sibling
repositories that contain both `omp-components.json` and
`scripts\omp\build-universal-package.cmd`. The default output and log folders
are below the current user's temp directory.

## Comparing Package Generation Paths

Universal package validation should compare the import-relevant portable object
data, not the outer zip bytes. Zip timestamps, compression metadata, and the
package manifest `createdUtc` value may differ without changing what Portal or
HostAgent imports.

Use these helpers when validating that repository scripts, the Bootstrapper
developer-source refresh, and installer exports produce the same objects:

```powershell
.\scripts\omp\merge-universal-package-objects.ps1 `
  -PackageRoot "$env:TEMP\omp-cmd-wrapper-validation\packages" `
  -OutputRoot "$env:TEMP\omp-cmd-wrapper-validation\aggregate-objects"

.\scripts\omp\compare-universal-package-data.ps1 `
  -FirstPackage "$env:TEMP\omp-cmd-wrapper-validation\aggregate-objects" `
  -SecondPackage "E:\DevInstaller\OpenModulePlatform\Universal\installer\data\global"

.\scripts\omp\compare-universal-package-data.ps1 `
  -FirstPackage "E:\DevInstaller\OpenModulePlatform\Universal\installer\exports\omp-universal__global__20260606.zip" `
  -SecondPackage "E:\DevInstaller\OpenModulePlatform\Universal\installer\data\global"
```

`merge-universal-package-objects.ps1` extracts many repository-level universal
packages into one object root and fails if two packages contain the same object
path with different content. `compare-universal-package-data.ps1` normalizes
universal object comparison and expands artifact packages before comparing
their payloads. `compare-artifact-payload-files.ps1` is available for a focused
artifact-to-artifact comparison when a single artifact identity is suspected.

`merge-universal-package-objects.ps1`, `publish-all.ps1 -CleanOutput`,
`scripts/dev/test-deterministic-web-publish.ps1`,
`scripts/deployment/build-fresh-install-package.ps1` and
`scripts/deployment/package-hostagent-first.ps1` delete their output folder and
create it again. Before the delete they call `Assert-SafeToClean.ps1`, which
refuses a drive root, a git repository root, a folder containing this
repository, a folder with git-tracked files, a folder of another repository
that is not ignored there, a folder that is itself a junction or symbolic link,
and a folder that holds a `.git` folder or file or any junction or symbolic
link (Windows PowerShell 5.1 `Remove-Item -Recurse` deletes what a junction
points at). It asks git about the folder from inside it, so the verdict is the
same whether the folder is named directly, through a junction or by an 8.3
short name. Point them at `%TEMP%` or an ignored output folder such as
`artifacts\publish`.

The Bootstrapper installer refresh may keep local `*.zip.source-stamp.json`
files next to artifact packages in its object archive. Those files are cache
metadata only: universal package export includes `artifacts/*.zip`, not the
stamp files, and importers ignore them.

To create a universal package from an already validated object root, use:

```powershell
.\scripts\omp\export-universal-object-root.ps1 `
  -ObjectRoot ".\artifacts\universal-object-root" `
  -OutputPath ".\artifacts\universal-packages\omp-universal__global__verified.zip"
```

Like `export-universal-package.ps1`, the helper refuses an output file that
already exists instead of replacing it.

Pass `-LatestOnly` to keep only the highest version per artifact identity
(`module__app__type__target`) and per dashboard widget identity, matching the
installer GUI export when "include historical artifacts" is unchecked. Without
the switch every version is included. That helper is intended for validation
and developer packaging. Normal repository builds should still use
`build-universal-package.cmd` or `export-universal-package.ps1`.

Host scoping: `export-universal-object-root.ps1` without `-TargetHostProfile`, and
`export-universal-package.ps1` with neither `-TargetHostProfile` nor
`-HostProfilePath`, produce a GLOBAL, host-agnostic package and exclude
`host-configs/` and `config-overlays/` by policy. Host configurations are
exact-host objects; config overlays can be exact-host or installation-wide
(`AllHosts`), but global exporter mode omits both scopes.
`export-universal-package.ps1` also fails the build when
`-HostConfigurationFile`/`-ConfigOverlayFile` is passed with neither of those
parameters. To build a host-specific package that includes that host's objects,
pass `-TargetHostProfile` to either exporter, or `-HostProfilePath` to
`export-universal-package.ps1`.
