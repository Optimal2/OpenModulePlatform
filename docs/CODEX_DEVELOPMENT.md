# Codex Development Guide

This guide is the compact, agent-friendly entry point for development with Codex
from VS Code. Keep it factual and current. Put detailed architecture and product
context in the linked documents, not here.

## Repository Role

OpenModulePlatform is the neutral platform repository. It must not contain
customer-specific consumer-repository behavior, credentials, or deployment
assumptions beyond documented local development defaults.

Use these files as the main map:

- `AGENTS.md` - operational rules for Codex and other coding agents.
- `README.md` - human project overview and quick start.
- `docs/README.md` - documentation index and recommended reading order.
- `docs/TERMINOLOGY.md` - platform, deployment, and operations glossary.
- `docs/ARCHITECTURE.md` - architecture description: components, runtime flows, data, security, deployment and operations.
- `docs/AUTHENTICATION_AND_RBAC.md` - shared OMP authentication, users, role principals, and RBAC.
- `docs/ADMIN_CONFIGURATION.md` - manual Portal administration guidance.
- `docs/VERSIONING_AND_IDENTITIES.md` - artifact versioning and stable identity policy.
- `docs/PORTABLE_DEPLOYMENT_OBJECTS.md` - module-definition and artifact-package object standards.
- `docs/MODULE_DEFINITIONS.md` - versioned module definition documents and SQL ownership.
- `docs/ARTIFACT_PACKAGES.md` - manifest-based artifact package envelope and configuration-file packaging.
- `docs/CONFIG_OVERLAYS.md` - host configuration and host-specific config overlay object standard.
- `docs/UNIVERSAL_MODULE_PACKAGES.md` - universal zip container for OMP portable objects.
- `docs/OMP_COMPONENT_MANIFEST.md` - repository component manifest and version-bump helper usage.
- `docs/HOST_AGENT.md` - HostAgent runtime model, desired-state application, and operational behavior.
- `docs/HOST_AGENT_FIRST_INSTALL.md` - HostAgent-first package and bootstrapper flow.
- `PUBLISH_README.md` - publish helper behavior and local runtime layout.
- `installer/README.md` - public sample HostAgent-first installer layout.
- `scripts/README.md` - current script inventory.
- `sql/README.md` - SQL setup and initialization conventions.

## Reading Order For New Agents

Use the smallest reading set that fits the task:

- Orientation: `AGENTS.md`, `docs/README.md`, `docs/TERMINOLOGY.md`, and
  `docs/ARCHITECTURE.md`.
- Deployment pipeline: add `docs/PORTABLE_DEPLOYMENT_OBJECTS.md`,
  `docs/MODULE_DEFINITIONS.md`, `docs/ARTIFACT_PACKAGES.md`,
  `docs/CONFIG_OVERLAYS.md`, `docs/UNIVERSAL_MODULE_PACKAGES.md`,
  `docs/HOST_AGENT_FIRST_INSTALL.md`, and `docs/HOST_AGENT.md`.
- Repository packaging: add `docs/OMP_COMPONENT_MANIFEST.md`,
  `docs/VERSIONING_AND_IDENTITIES.md`, `installer/README.md`, and
  `scripts/README.md`.
- Local runtime validation: add `PUBLISH_README.md`, `sql/README.md`, and the
  relevant runtime docs such as `docs/HOSTING_WINDOWS_IIS.md` or
  `docs/WORKER_RUNTIME.md`.

## OMP-Compatible Repository Conventions

Module repositories should be easy for both humans and agents to inspect. A
well-formed OMP-compatible repository should normally provide:

- `AGENTS.md` for repository-specific agent rules.
- `omp-components.json` for module definitions and artifact components owned by
  the repository.
- `scripts/omp/export-universal-package.ps1` when the repository can export
  portable objects directly.
- README or docs that explain which module keys, app keys, artifacts, widgets,
  and config overlays the repository owns.

Private consumer repositories may include customer-specific data, but that data
must not leak into this public OpenModulePlatform repository.

## Language and Documentation Policy

- Write code, comments, SQL, scripts, and development documentation in English.
- Use Swedish only in application localization resources, such as `.resx` files.
- Prefer short Markdown sections with stable headings, concrete paths, and runnable commands.
- Keep AI-facing instructions in `AGENTS.md` and this file; avoid duplicating rules across many READMEs.

## Safe Change Workflow

1. Inspect files before editing. Do not infer schema, route, project, or script behavior from names alone.
2. Keep changes scoped to the requested behavior and the owning repository.
3. Update docs when behavior, bootstrap flow, local install steps, or public guidance changes.
4. Run the narrowest useful validation.
5. If the user needs to see the change in IIS, run the matching local install or publish script after building.

## Validation Ladder

Use the narrowest level that gives real confidence:

- C# changes: `dotnet build OpenModulePlatform.slnx`
- Publish script changes: parse the changed `.ps1` file with `System.Management.Automation.Language.Parser`
- Script-logic changes to `scripts/omp/bump-version.ps1`, `scripts/omp/validate-component-versions*.ps1`, `scripts/omp/get-ci-version-matrix.ps1`, or `scripts/omp/assert-tests-executed.ps1`: run `scripts/omp/run-script-tests.ps1` (Pester 6 suites, pinned to Pester 6.1.0; also blocking in pre-push and CI)
- Web.Shared contract changes: run `.\scripts\omp\validate-webshared-contracts.ps1`.
  The local gate (`scripts/local-ci.ps1`, used by the pre-push hook) and CI fail
  on invalid shared project paths or consumer declarations. Razor, startup and
  topbar warnings are informational and do not fail the scan.
- SQL changes: review idempotency, rerun only when the task explicitly requires local data mutation. If the changed SQL is referenced by a module definition `sqlScripts[].path`, run `.\scripts\dev\embed-module-definition-sql.ps1` before `.\scripts\omp\validate-module-definitions.ps1`.
- Formatting hygiene: `git diff --check`
- Local web visibility: publish/update the runtime, then verify the relevant localhost URL

Local CI finishes all quick checks (module definitions, SQL ownership, Web.Shared
contracts, shared file propagation, PowerShell analysis and JavaScript tests).
Any failure stops the gate before component versions. From component versions
onward, the first failure stops the remaining steps. Use `-ContinueOnFailure`
to collect all failures. The exit code stays nonzero and no failed run is stamped.
The JSONL record adds `failed_steps` and ordered `steps` with `name`, `result`
and `duration_ms`. A step blocked by a failure is `NOT RUN` with null duration.
Only unmeasured shared file propagation can count as `SKIP` in a green stamp.

### Optional parallel local CI

`scripts/local-ci.ps1 -Lanes 3` runs the same quick checks sequentially, then
starts three hidden Windows PowerShell or pwsh processes using the current
engine. An explicit argument overrides `OMP_LOCAL_CI_LANES`. The default
`1` runs the long steps sequentially after the quick checks (component
versions, Pester, producer determinism, deterministic publish, static web
assets, build, tests, optional UI). Only 1 and 3 are valid. A two-lane schedule would need
a separate grouping and is rejected. With `-SkipTests`, only versions and
Pester follow the quick checks and the gate cannot stamp.

| Group | Writes and coordination |
| --- | --- |
| Quick checks | The SQL guard builds under the temporary `omp-module-sql-guard/<caller hash>` root before any lane starts. |
| A · Pester | Pester owns its module restore, temporary worker directories, TestDrive and disposable Git fixtures. SafeToClean uses fixture artifacts. IsolatedBuildRoot creates a stray file under the EventPublisher.Abstractions project's excluded `artifacts` folder and queries MSBuild properties/items. SQL guard suites use isolated validator outputs. |
| B · Versions and determinism | Check 11 builds archived Web.Shared sources in temporary directories. Producer, publish and static asset fixtures use separate subdirectories of the external B directory. Both probe builds use absolute `OmpIsolatedBuildRoot` paths, including the producer's HostAgent.Runtime reference. Publish builds use copied sources. Static asset consumer fixtures use temporary sources. These checks run serially with node reuse and shared compilation disabled. |
| C · Solution and tests | The build owns solution `obj` and `bin`. Tests consume those binaries sequentially and own `TestResults/local-ci`, including offload results, plus `OMP_TEST_TEMP_ROOT` (default `TestResults/omp-test-temp`). With `-IncludeUi`, the browser step uses the UiTests output and writes `browser-ui` under the same results root. |

Use an external scratch directory (`AO_JOB_SCRATCH` or system temporary
directory). Each parallel worker has a separate `omp-ci-<run id>/<lane>`
directory for its log, run marker, step snapshots and `MSBUILDDEBUGPATH`.
The shared NuGet cache retains its normal locking. Run only one gate per
checkout. The parent merges snapshots in sequential order, writes one JSONL
record with the configured `lanes` count and applies the existing stamp rules.
The cache key and required steps are identical for both schedules.

Each worker starts inside its own Windows Job Object (Windows 10 or later).
Closing the parent's handle terminates that process tree even on parent exit.
`-LaneTimeoutSeconds` sets the per-worker limit (default 3600, range 1–86400).
A timeout, abnormal exit or missing result fails the gate. The parent prints
failed worker logs and stops peers unless `-ContinueOnFailure` was requested.
Interrupted peer steps without a completed snapshot appear as `NOT RUN`.

Outside GitHub Actions, set `LOCAL_CI_OFFLOAD` to a Python adapter path to split the
`scripts/local-ci.ps1` Tests step. The adapter receives the repository root and results
directory. On success it writes `offload/<project>.trx` and an `offload.json` projects
map from project names to remaining local filters. Empty filters mean fully remote,
and omitted projects run locally in full. Only exit 3 permits a full local retry.
Both parts must show executed tests and count toward the same gate and telemetry.

### Pushing a version bump

`repositoryVersion` in `omp-components.json` is the repository's hottest field, and two
machines bumping in parallel take the same number: git merges the identical lines cleanly and
the gate fails afterwards with "changed but not bumped". Use
`scripts/omp/push-with-rebump.ps1` instead of a hand-run fetch/rebase/bump/push loop. It
fetches, rebases when origin moved, re-runs `scripts/omp/bump-version.ps1` for the component
set taken from the commit's own diff, amends, and retries a bounded number of times.

Bump with `scripts/omp/bump-version.ps1`, never by editing `omp-components.json` by hand: the
tool raises `repositoryVersion` for you, and since 2026-09-04
`scripts/omp/validate-component-versions.ps1` fails the build when a component version moved
while `repositoryVersion` stayed put. See `docs/VERSIONING_AND_IDENTITIES.md` for why that
value is the universal package's identity.

### Parallel builds across repositories

**Consumer repositories may build in parallel. Do not serialise them.** This rule was the
opposite until 2026-08-22, and the old text survived here until 2026-09-02 - if you have
read a serialisation rule in this file before, this paragraph replaces it.

The collision the old rule guarded against was real: two sibling repositories building the
same referenced OMP projects wrote to the same `obj`/`bin` folders and hit CS2012 "file
locked by VBCSCompiler". It is now prevented physically rather than by scheduling.
`scripts/local-ci.ps1` in each consumer passes
`-p:OmpIsolatedBuildRoot=<folder inside the consumer repo>`, and
`Directory.Build.props` redirects `BaseIntermediateOutputPath`, `BaseOutputPath` and
`MSBuildProjectExtensionsPath` under that root, so two consumer builds cannot share output
files for Web.Shared, Web.Shared.Analyzers or EventPublisher.*. When the property is unset
the default in-tree layout applies, so OMP's own builds are unaffected.

The AI Orchestrator dropped its global `build:omp-web-shared` lock in the same change; each
repository still takes its own `repo:<toplevel>` lock, so two implementations in the SAME
repository remain serialised. The orchestrator is maintained outside this public repository;
its job-concurrency configuration records the same reasoning.

What still holds:

- Parallel file reads and searches are fine - unchanged.
- Never run two builds in the same repository at the same time.
- If a consumer build is invoked WITHOUT `-p:OmpIsolatedBuildRoot`, the old collision is
  back. Go through `scripts/local-ci.ps1` rather than calling `dotnet build` by hand across
  repositories.
- `OmpIsolatedBuildRoot` must be an absolute path outside this repository, normally
  `<consumer repo>\artifacts\omp-isolated-build`. MSBuild resolves a relative value against
  EACH project, so a hand-run `-p:OmpIsolatedBuildRoot=artifacts\omp-isolated-build` once
  wrote `obj`/`bin` into `<OMP project>\artifacts\omp-isolated-build` in this repository, and
  the next build globbed the generated AssemblyInfo files in as sources (CS0579). Since
  2026-09-30 `Directory.Build.props` does not apply such a value and `Directory.Build.targets`
  fails the build with `OMPBUILD001` (relative or drive-relative path such as `C:artifacts`)
  or `OMPBUILD002` (path inside this repository, also when reached through a junction or an
  8.3 short name above the root; a link below an existing folder of the root is not
  detected), and `<project>\artifacts\**` is excluded from the default compile globs so a
  leftover folder is never compiled. Covered by `tests/IsolatedBuildRoot.Tests.ps1`.
- Publishing and package creation write to a shared runtime root (see below) and are not
  covered by build isolation - keep those sequential.

MSBuild worker nodes and the VBCSCompiler/Razor compiler servers are also machine-wide
for the same user and toolset, even when build output roots are isolated. In the WP1b
measurement, a solution build in worktree A reused nodes left by worktree B; killing B's
nodes made A fail with `MSB4166` (child node exited prematurely), while A succeeded with
`-nodeReuse:false -p:UseSharedCompilation=false`. `scripts/local-ci.ps1` therefore sets
`MSBUILDDISABLENODEREUSE=1` and `UseSharedCompilation=false` for every child process and
also passes both options explicitly to its direct `dotnet build/test` calls. The module
SQL validator build uses the same options when invoked outside the gate. Per-run MSBuild
diagnostics and the current-step/final-exit marker are written below
`TestResults/local-ci-runs/<run-id>`; no build-server shutdown or foreign process kill is
part of the cleanup. Do not add a retry around `MSB4166`: remove the shared-node cause.

## Local Runtime Defaults

Default local paths and endpoints:

```text
OpenModulePlatform repo: <workspace>\OpenModulePlatform
Optional consumer repos: <workspace>\<consumer-repo>
Runtime root:            <omp-root>
SQL Server:              localhost
Database:                OpenModulePlatform
Portal URL:              http://localhost:8088/
```

These are local development defaults. Do not hardcode user-specific paths into
reusable scripts unless the task explicitly asks for a local-only script.

## Local Publish Commands

For a full local OpenModulePlatform install or upgrade, use the HostAgent-first
sample installer:

```powershell
.\scripts\deployment\update-installer-runner-only.ps1 -PackageRoot .\installer
.\installer\OpenModulePlatform.Bootstrapper.exe
```

For a publish-only pass:

```powershell
.\publish-all.ps1 -Configuration Release -OutputRoot "<omp-root>\Publish\OMP" -Restore -CleanOutput
```

Use destructive options only when explicitly requested: the bootstrapper's
`--uninstall`, `--remove-runtime-files` and `--remove-database-objects` (the last
two are valid only with `--uninstall`), and `-RemoveRuntimeFiles` on the packaged
`uninstall-hostagent-first.ps1`.

## SQL Bootstrap Notes

The bootstrap principal is environment-specific. Prefer the HostAgent-first
installer because it patches principal values into a temporary SQL file before
invoking SQL bootstrap logic.

Do not pass principal values through `sqlcmd -v`. SQLCMD variables are textual
substitution before T-SQL parsing, so values containing SQL metacharacters cannot
be safely validated inside the SQL script after substitution.

## Cross-Repository Boundary

OpenModulePlatform may reference consumer repositories only as external
consumers in documentation or local runbooks. Platform code, SQL, examples,
and shared web components must stay neutral.

Machine-specific developer packages, customer bootstrap values, credentials,
and protected payloads belong in a private installation repository. Keep this
repository limited to neutral code, sample configuration, and reusable package
generation.
