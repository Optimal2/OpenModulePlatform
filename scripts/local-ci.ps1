<#
.SYNOPSIS
Runs the same gate as .github/workflows/ci.yml, before pushing instead of after.

.DESCRIPTION
OpenModulePlatform had no local gate while every consumer repository did, so a
change that breaks CI was only discovered after the push - three times on
2026-08-23 alone, each one mailing the operator about a broken build.

The failure was always the same check, and always for the same reason: the
version validator defaults its baseline to origin/main, and once a commit is
pushed origin/main IS that commit, so it compares the change to itself and
passes on everything. This script resolves the baseline the way CI does - the
commit the push will be measured against - so it can actually fail.

A green run stamps gate-cache evidence (scripts/omp/local-ci-gate-cache.ps1)
under <git-common-dir>/local-ci-pass named "<tree>-<baseline>": JSON with the
schema version, run id, UTC start/end, the tree and baseline SHAs, a validator
key, per-step results and per .trx file the SHA-256 and counters. The pre-push
hook accepts the stamp only when that evidence still matches the push; an
empty or legacy stamp is rejected. This stops shortcuts and mistakes, not a
deliberate forger with write access to the .git directory and the results.
Never create, copy or edit files in <git-common-dir>/local-ci-pass by hand: a
gate that outlasts the command limit runs in the background with its output
in a log file that is polled, or is left to host verification.

.PARAMETER BaseCommit
Overrides the auto-detected baseline. Rarely needed; the default matches CI.

.PARAMETER SkipTests
Skips build and tests, keeping only the fast validators. For a quick check while
iterating - never as the gate before a push.

.PARAMETER ContinueOnFailure
Run all selected steps even after a failure. The gate still fails.

.PARAMETER IncludeUi
Also runs the database-free Chromium suites, including Context Guard, and requires
Chromium and every selected test to execute instead of skipping.
#>
[CmdletBinding()]
param(
    [string]$BaseCommit = '',
    [switch]$SkipTests,
    [switch]$IncludeUi,
    [switch]$ContinueOnFailure,
    [string]$Lanes = $(if ($env:OMP_LOCAL_CI_LANES) { $env:OMP_LOCAL_CI_LANES } else { '1' }),
    [ValidateRange(1, 86400)][int]$LaneTimeoutSeconds = 3600,
    [Parameter(DontShow)][string]$LaneDirectory
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($Lanes -notin '1','3') { throw 'Lanes must be 1 (sequential) or 3 (parallel).' }
if ($Lanes -eq '3' -or $LaneDirectory) {
    . (Join-Path $PSScriptRoot 'local-ci-lanes.ps1')
}

$repoRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($repoRoot)) {
    $repoRoot = (Resolve-Path (Join-Path (Get-Location) '..')).Path
}
Push-Location $repoRoot
# --- Inbox Utility pre-import (Windows PowerShell 5.1 only; best-effort) ----
# On a machine whose PSModulePath also lists PowerShell 7 module folders, the
# first use of a Utility *function* command (Get-FileHash,
# Import-PowerShellDataFile, ...) inside a Pester container resolves
# Microsoft.PowerShell.Utility 7.x first; that import fails under 5.1 with no
# fallback, and the 10 inbox function commands stay unrecognized in every
# session state of the process (measured 2026-10-20: Artifact + FreshInstall
# suites and the deterministic-publish step fail exactly this way). Importing
# the inbox copy by full path up front makes every later resolution serve the
# already-loaded module instead of searching the path. Warn-only: a machine
# without the inbox copy must still reach the real gate diagnostics.
if ($PSVersionTable.PSVersion.Major -le 5) {
    try {
        $inboxUtilityManifest = Join-Path $PSHOME 'Modules\Microsoft.PowerShell.Utility\Microsoft.PowerShell.Utility.psd1'
        if (Test-Path -LiteralPath $inboxUtilityManifest -PathType Leaf) {
            Import-Module $inboxUtilityManifest -Force -ErrorAction Stop
        }
        $null = Get-Command Get-FileHash -ErrorAction Stop
    }
    catch {
        Write-Warning "Inbox Utility pre-import failed, continuing without it: $($_.Exception.Message)"
    }
}
# --- Local-ci telemetry (best-effort; never changes the gate's exit code) ----
# One compact JSONL line per run under
# %APPDATA%\@private\ai-orchestrator\local-ci-telemetry\OpenModulePlatform.jsonl.
$localCiTimer = [System.Diagnostics.Stopwatch]::StartNew()
$buildDurationMs = $null
$telemetrySuites = @()
$testsOffloaded = $false
$telemetryTestStatus = 'not-run'
$telemetryTestCount = $null
$telemetrySkipReason = ''
$localCiTrxRoot = Join-Path $repoRoot 'TestResults\local-ci'
$telemetryHelperPath = Join-Path $repoRoot 'scripts\local-ci-telemetry.ps1'
if (Test-Path -LiteralPath $telemetryHelperPath -PathType Leaf) {
    try {
        . $telemetryHelperPath
    }
    catch {
        Write-Warning "Local-ci telemetry helper for OpenModulePlatform could not be loaded: $($_.Exception.Message)"
    }
}
else {
    Write-Warning 'Local-ci telemetry helper not found (scripts\local-ci-telemetry.ps1); this run writes no telemetry.'
}

# Keep per-run evidence outside $localCiTrxRoot: the Tests step clears that root.
# A process killed from outside leaves the last complete run.json behind, with
# the current step and a null exit code; normal exits replace it with the verdict.
$localCiRunId = [Guid]::NewGuid().ToString('N')
$localCiRunRoot = Join-Path $repoRoot "TestResults\local-ci-runs\$localCiRunId"
$scratch = if ($env:AO_JOB_SCRATCH) { $env:AO_JOB_SCRATCH } else { [IO.Path]::GetTempPath() }
$laneRoot = Join-Path $scratch "omp-ci-$localCiRunId"
$artifactRoot = Join-Path $laneRoot 'b'
if ($LaneDirectory) {
    $localCiRunRoot = $LaneDirectory
    $artifactRoot = $LaneDirectory
    # Lane b builds its probe copies and determinism outputs under TEMP, so it gets a
    # folder of its own. Lanes a and c keep the caller's TEMP on purpose. Under
    # Windows PowerShell 5.1 their Add-Type calls compile there too, without the
    # retry that local-ci-lanes.ps1 has for its own helper.
    if ((Split-Path -Leaf $LaneDirectory) -eq 'b') {
        $env:TEMP = $env:TMP = $LaneDirectory
    }
}
$null = New-Item -ItemType Directory -Path $localCiRunRoot -Force
$localCiCurrentStep = 'initialization'
function Set-LocalCiRunState {
    param(
        [Parameter(Mandatory = $true)][ValidateSet('running', 'passed', 'failed')][string]$Status,
        [Parameter(Mandatory = $true)][ValidateSet('not-running', 'running', 'passed', 'failed', 'not-measured')][string]$StepStatus,
        [Nullable[int]]$ExitCode = $null
    )
    if (-not (Get-Command Write-LocalCiRunMarker -ErrorAction SilentlyContinue)) { return }
    try {
        Write-LocalCiRunMarker -RunDirectory $localCiRunRoot -RunId $localCiRunId -Status $Status -CurrentStep $localCiCurrentStep -StepStatus $StepStatus -ExitCode $ExitCode
    }
    catch {
        Write-Warning "Local-ci run marker could not be written (${Status}): $($_.Exception.Message)"
    }
}
Set-LocalCiRunState -Status 'running' -StepStatus 'running'
Write-Host "Run diagnostics: $localCiRunRoot"

# Reusable MSBuild nodes and compiler servers are shared by every build for the
# same user/toolset, including other repositories and AO jobs. A foreign tree
# kill can otherwise terminate this gate's child with MSB4166. Both the inherited
# environment and explicit command-line properties below keep this run isolated.
$previousMSBuildDisableNodeReuse = $env:MSBUILDDISABLENODEREUSE
$previousUseSharedCompilation = $env:UseSharedCompilation
$previousMSBuildDebugPath = $env:MSBUILDDEBUGPATH
$env:MSBUILDDISABLENODEREUSE = '1'
$env:UseSharedCompilation = 'false'
$env:MSBUILDDEBUGPATH = Join-Path $localCiRunRoot 'msbuild-debug'
$null = New-Item -ItemType Directory -Path $env:MSBUILDDEBUGPATH -Force

# Tests that extract zips write under OMP_TEST_TEMP_ROOT when it is set.
# Under the system %TEMP% antivirus scanning locks freshly extracted files and
# makes those tests flaky, so point them at a repository-local folder (ignored
# through TestResults/). The variable reaches only this process and the test
# processes it starts, the previous value is restored in the finally block, and
# TEMP itself is never changed.
$previousOmpTestTempRoot = $env:OMP_TEST_TEMP_ROOT
if ([string]::IsNullOrWhiteSpace($env:OMP_TEST_TEMP_ROOT)) {
    $env:OMP_TEST_TEMP_ROOT = Join-Path $repoRoot 'TestResults\omp-test-temp'
}
if (-not (Test-Path -LiteralPath $env:OMP_TEST_TEMP_ROOT)) {
    $null = New-Item -ItemType Directory -Path $env:OMP_TEST_TEMP_ROOT
}

$failures = New-Object System.Collections.Generic.List[string]
$notMeasuredSteps = New-Object System.Collections.Generic.List[string]

# Gate-cache evidence: every Invoke-Step below records its name and result
# (PASS, SKIP for NOT MEASURED, FAIL) so a green run can stamp the evidence
# the pre-push hook verifies. Invoke-Step appends in script scope.
$localCiStartedUtc = [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ss.fffffffZ')
$script:localCiStepResults = @()

function New-GateStep {
    param([string]$Name, [scriptblock]$Body, [Nullable[int]]$NotMeasuredExitCode)
    return @{ Name = $Name; Body = $Body; NotMeasuredExitCode = $NotMeasuredExitCode }
}

function Invoke-Step {
    param(
        [Parameter(Mandatory = $true)][string]$Name,
        [Parameter(Mandatory = $true)][scriptblock]$Body,
        [Nullable[int]]$NotMeasuredExitCode = $null
    )
    $timer = [System.Diagnostics.Stopwatch]::StartNew()
    Write-Host ""
    Write-Host "--- $Name"
    $script:localCiCurrentStep = $Name
    Set-LocalCiRunState -Status 'running' -StepStatus 'running'
    try {
        # A step that never launches an external process leaves $LASTEXITCODE
        # unset, and Set-StrictMode turns reading it into a failure - which
        # reported a passing validator as broken on the first run.
        # The reset is deliberately $global:, not $script:. $LASTEXITCODE is the
        # GLOBAL automatic variable that native commands populate: a child
        # script that never calls exit leaves its exit code at GLOBAL scope, not
        # at this script's own scope (verified 2026-10-02). Both the reset here
        # and the check below read $global:LASTEXITCODE, so they must address the
        # same variable - a $script:-scoped reset would clear a shadow the native
        # command never writes, leaving a stale non-zero value to be read as a
        # false failure. The "whole-session" side effect is harmless: this script
        # runs as a top-level gate and nothing else depends on $LASTEXITCODE.
        $global:LASTEXITCODE = 0
        & $Body
        if ($null -ne $NotMeasuredExitCode -and (Test-Path 'variable:global:LASTEXITCODE') -and $global:LASTEXITCODE -eq $NotMeasuredExitCode) {
            Write-Host "NOT MEASURED: $Name"
            $script:notMeasuredSteps.Add($Name)
            $script:localCiStepResults += [pscustomobject]@{ name = $Name; result = 'SKIP'; duration_ms = $timer.ElapsedMilliseconds }
            Set-LocalCiRunState -Status 'running' -StepStatus 'not-measured'
            return
        }
        if ((Test-Path 'variable:global:LASTEXITCODE') -and $global:LASTEXITCODE -ne 0) {
            throw "exit code $global:LASTEXITCODE"
        }
        $script:localCiStepResults += [pscustomobject]@{ name = $Name; result = 'PASS'; duration_ms = $timer.ElapsedMilliseconds }
        Set-LocalCiRunState -Status 'running' -StepStatus 'passed'
        Write-Host "PASS: $Name"
    }
    catch {
        Set-LocalCiRunState -Status 'running' -StepStatus 'failed'
        Write-Host "FAIL: $Name -- $($_.Exception.Message)"
        Write-Host "MSBuild diagnostics: $env:MSBUILDDEBUGPATH"
        $script:localCiStepResults += [pscustomobject]@{ name = $Name; result = 'FAIL'; duration_ms = $timer.ElapsedMilliseconds }
        $script:failures.Add($Name)
    }
    finally {
        if ($Name -eq 'Build solution') { $script:buildDurationMs = $timer.ElapsedMilliseconds }
        if ($Name -eq 'Tests' -and $env:LOCAL_CI_OFFLOAD -and -not (Test-Path Env:GITHUB_ACTIONS)) {
            Write-Host "Tests duration: $($timer.Elapsed)"
        }
    }
}

try {
    # The baseline is the whole point. CI uses github.event.before on a push:
    # what origin/main pointed at BEFORE the push. Locally that is the upstream
    # ref while commits are still unpushed. A branch without a usable upstream
    # is measured from where it left origin/main, so every commit of its first
    # push is covered. With nothing to push, or no origin/main to compare with,
    # fall back to the parent of HEAD so the script still measures something
    # real rather than comparing HEAD to itself.
    $explicitBaseCommit = -not [string]::IsNullOrWhiteSpace($BaseCommit)
    if (-not $explicitBaseCommit) {
        # Resolve the upstream WITHOUT the '@{u}' revision syntax: on a branch
        # with no upstream (every first push of a new branch) git dies with
        # "fatal: no upstream configured" on stderr - even under
        # "rev-parse --verify --quiet" - and Windows PowerShell 5.1 with
        # ErrorActionPreference=Stop promotes redirected native stderr into a
        # terminating error, so the gate aborted here instead of reaching its
        # own fallback. for-each-ref reports a missing upstream as empty output
        # and exit code 0, never via stderr.
        $currentBranch = (git rev-parse --abbrev-ref HEAD).Trim()
        $upstreamRef = (git for-each-ref --format='%(upstream:short)' "refs/heads/$currentBranch" | Out-String).Trim()
        $hasUpstream = -not [string]::IsNullOrWhiteSpace($upstreamRef)
        # An upstream ref that vanished after a remote prune makes rev-list write
        # to stderr, which ErrorActionPreference=Stop would turn into a
        # terminating error, so ask for-each-ref about it first to keep the
        # fallbacks below reachable.
        $upstreamTrack = (git for-each-ref --format='%(upstream:track)' "refs/heads/$currentBranch" | Out-String).Trim()
        $unpushed = ''
        if ($hasUpstream -and $upstreamTrack -ne '[gone]') {
            $unpushed = (git rev-list --count "$upstreamRef..HEAD" 2>$null)
            if ($LASTEXITCODE -ne 0) { $unpushed = '' }
        }
        $branchPoint = ''
        if (-not $unpushed) {
            # for-each-ref and merge-base report a missing ref or an unrelated
            # history as empty output, not on stderr.
            $mainSha = (git for-each-ref --format='%(objectname)' refs/remotes/origin/main | Out-String).Trim()
            if ($mainSha) {
                $branchPoint = (git merge-base $mainSha HEAD | Out-String).Trim()
                if ($branchPoint -eq (git rev-parse HEAD).Trim()) { $branchPoint = '' }
            }
        }
        if ($hasUpstream -and $unpushed -and [int]$unpushed -gt 0) {
            $BaseCommit = (git rev-parse $upstreamRef).Trim()
            $reason = "$unpushed unpushed commit(s); baseline is upstream"
        }
        elseif ($branchPoint) {
            $BaseCommit = $branchPoint
            $reason = 'no usable upstream; baseline is the merge base with origin/main'
        }
        else {
            $BaseCommit = (git rev-parse 'HEAD^').Trim()
            $reason = if ($hasUpstream) { 'nothing to push; baseline is the parent of HEAD' } else { 'no upstream configured; baseline is the parent of HEAD' }
        }
    }
    else {
        $reason = 'explicit -BaseCommit'
    }

    Write-Host "OpenModulePlatform Local CI"
    Write-Host ("Baseline: {0}  ({1})" -f $BaseCommit.Substring(0, [Math]::Min(12, $BaseCommit.Length)), $reason)

    # The gate runs for many minutes and HEAD can move meanwhile. Only the tree
    # recorded here, before the first step, may be stamped as tested.
    $treeShaAtStart = ''
    try {
        if (!$LaneDirectory -and -not (git -C $repoRoot status --porcelain 2>$null)) {
            $treeShaAtStart = (git -C $repoRoot rev-parse 'HEAD^{tree}' 2>$null)
        }
    }
    catch { $treeShaAtStart = '' }

    $quickSteps = @(
        New-GateStep 'Validate module definitions' {
            & (Join-Path $repoRoot 'scripts\omp\validate-module-definitions.ps1')
        }

        New-GateStep 'Validate module SQL ownership' {
            & (Join-Path $repoRoot 'scripts\omp\Test-ModuleSqlGuards.ps1')
        }

        New-GateStep 'Validate Web.Shared contracts' {
            & (Join-Path $repoRoot 'scripts\omp\validate-webshared-contracts.ps1')
        }

        # Exit 3 means no measured drift, but at least one consumer could not be measured
        # (for example, no checkout or one behind its recorded upstream). A checkout
        # without an upstream, including detached HEAD, is measured: stale carried
        # files there are DRIFT and exit 1. Exit 3 stays visible in the summary
        # without making a single-checkout CI a platform-gate failure.
        New-GateStep 'Validate shared file propagation' -NotMeasuredExitCode 3 {
            & (Join-Path $repoRoot 'scripts\omp\validate-shared-file-propagation.ps1')
        }

        New-GateStep 'Analyze PowerShell scripts' {
            & (Join-Path $repoRoot 'scripts\omp\run-script-analyzer.ps1')
        }

        New-GateStep 'JavaScript tests' {
            & (Join-Path $repoRoot 'scripts\test-github-findings-source.ps1') -Suite Node
        }
    )

    $longSteps = @(
        New-GateStep 'Validate component versions' {
            & (Join-Path $repoRoot 'scripts\omp\validate-component-versions.ps1') -BaseCommit $BaseCommit
        }

        New-GateStep 'Pester script tests' {
            # Use the current shell; the pinned runner supports Windows PowerShell and pwsh.
            & (Join-Path $repoRoot 'scripts\omp\run-script-tests.ps1')
        }

        if (-not $SkipTests) {
            New-GateStep 'Cross-shell artifact producer determinism' {
                python (Join-Path $repoRoot 'scripts/omp/test-artifact-producers.py') --output (Join-Path $artifactRoot 'producer')
            }
            New-GateStep 'Deterministic publish and artifact package' {
                & (Join-Path $repoRoot 'scripts\omp\test-deterministic-publish.ps1') -OutputRoot (Join-Path $artifactRoot 'publish')
            }
            New-GateStep 'Static web assets ordering and content sensitivity' {
                python (Join-Path $repoRoot 'scripts/omp/test-static-web-assets.py') --output (Join-Path $artifactRoot 'assets')
            }
            New-GateStep 'Build solution' {
                dotnet build (Join-Path $repoRoot 'OpenModulePlatform.slnx') --configuration Release --nologo -v q -nodeReuse:false -p:UseSharedCompilation=false
            }

            New-GateStep 'Tests' {
                $projects = @(
                    'OpenModulePlatform.HostAgent.Runtime.Tests',
                    'OpenModulePlatform.Portal.Tests',
                    'OpenModulePlatform.Bootstrapper.Tests',
                    'OpenModulePlatform.Installation.Tests',
                    'OpenModulePlatform.Installer.Tests',
                    'OpenModulePlatform.Worker.Abstractions.Tests',
                    'OpenModulePlatform.Worker.ExampleWorkerAppModule.Tests',
                    'OpenModulePlatform.WorkerProcessHost.Tests',
                    'OpenModulePlatform.WorkerManager.WindowsService.Tests',
                    # The analyzer suite used to run only in CI (through the solution
                    # filter); an analyzer regression therefore first showed up after
                    # the push, which is exactly what this gate exists to prevent.
                    'OpenModulePlatform.Web.Shared.Analyzers.Tests',
                    'OpenModulePlatform.Web.ContextGuardModule.Tests'
                )
                # Remove stale TRX files so the zero-execution gate below only sees
                # the current run; old files would mask a run that produced nothing.
                # Deterministic TRX location owned by local-ci: telemetry reads
                # Counters from exactly this run; nothing else lives here.
                $testResultsDirectory = $localCiTrxRoot
                if (Test-Path -LiteralPath $testResultsDirectory) {
                    Remove-Item -LiteralPath $testResultsDirectory -Recurse -Force
                }
                $null = New-Item -ItemType Directory -Path $testResultsDirectory
                $filters = @{}
                $minimumTrxFiles = $projects.Count
                if ($env:LOCAL_CI_OFFLOAD -and -not (Test-Path Env:GITHUB_ACTIONS)) {
                    python $env:LOCAL_CI_OFFLOAD $repoRoot $testResultsDirectory
                    if ($LASTEXITCODE -eq 3) {
                        Write-Host 'No remote tests started. Running all projects locally.'
                    }
                    elseif ($LASTEXITCODE -ne 0) {
                        throw "Test offload failed (exit $LASTEXITCODE)."
                    }
                    else {
                        $manifest = Join-Path $testResultsDirectory 'offload.json'
                        # The pre-push hook runs Windows PowerShell 5.1, which has no System.Text.Json.
                        $document = [IO.File]::ReadAllText($manifest) | ConvertFrom-Json
                        $maps = @(if ($document -is [Management.Automation.PSCustomObject]) {
                            $document.PSObject.Properties | Where-Object { $_.Name -ceq 'projects' }
                        })
                        if ($maps.Count -ne 1 -or $maps[0].Value -isnot [Management.Automation.PSCustomObject]) {
                            throw 'Expected a projects object in offload.json.'
                        }
                        foreach ($entry in $maps[0].Value.PSObject.Properties) {
                            if ($projects -cnotcontains $entry.Name) { throw "Unknown offload project: $($entry.Name)" }
                            if ($entry.Value -isnot [string]) { throw "Invalid filter for $($entry.Name)" }
                            $filters.Add($entry.Name, $entry.Value)
                        }

                        # Both TRX readers scan only the top level. Preserve the adapter's
                        # originals and count exactly one copy per declared project.
                        $script:testsOffloaded = $filters.Count -gt 0
                        if ($testsOffloaded) {
                            $remoteFiles = @(Get-ChildItem -LiteralPath (Join-Path $testResultsDirectory 'offload') -Recurse -File -Filter '*.trx')
                            foreach ($name in $filters.Keys) {
                                $files = @($remoteFiles | Where-Object Name -CEQ "$name.trx")
                                if ($files.Count -ne 1) { throw "Expected one remote TRX for $name." }
                                Copy-Item -LiteralPath $files[0].FullName -Destination (Join-Path $testResultsDirectory "$name.remote.trx")
                                if ($filters[$name]) { $minimumTrxFiles++ }
                            }
                        }
                    }
                }
                # A skipped project used to read as a passing one: the loop simply
                # never ran it. A missing csproj means a renamed/moved project, and
                # that is a hard failure, not a warning: the remaining projects
                # would still satisfy the zero-execution gate, and the green run
                # would even stamp the gate cache, silently dropping the project's
                # coverage from then on.
                foreach ($project in $projects) {
                    $path = Join-Path $repoRoot ("{0}\{0}.csproj" -f $project)
                    if (-not (Test-Path $path)) {
                        throw "SKIPPED PROJECT: $project -- no project file at $path. A renamed/moved test project must update this list, not hide."
                    }
                    $filterArgs = @()
                    $logName = "$project.trx"
                    if ($filters.ContainsKey($project)) {
                        if ($filters[$project] -eq '') { continue }
                        # Splat directly to the native executable. A 25k filter fits
                        # CreateProcess but exceeds the command interpreter's limit.
                        $filterArgs = @('--filter', $filters[$project])
                        $logName = "$project.local.trx"
                    }
                    # LogFileName names each trx after its project: the default
                    # machine/user/timestamp name lets two projects finishing in
                    # the same second overwrite each other, and named files make
                    # the gate's per-file output readable.
                    dotnet test $path --configuration Release --nologo -v q --no-build -nodeReuse:false -p:UseSharedCompilation=false @filterArgs --logger "trx;LogFileName=$logName" --results-directory $testResultsDirectory
                    if ($LASTEXITCODE -ne 0) { throw "$project failed" }
                    if ($testsOffloaded -and -not (Test-Path -LiteralPath (Join-Path $testResultsDirectory $logName) -PathType Leaf)) {
                        throw "Missing local result: $logName"
                    }
                }
                # Zero-execution gate: VSTest exits 0 even when nothing ran, so a
                # green step does not prove anything executed. -RequirePerFile is
                # correct here: every listed project is a non-UI suite that must
                # run at least one test (the UiTests project is deliberately not
                # in the list). -MinimumTrxFiles catches a results file that never
                # got written at all, which the per-file check cannot see.
                & (Join-Path $repoRoot 'scripts\omp\assert-tests-executed.ps1') -ResultsDirectory $testResultsDirectory -SuiteName 'local tests' -ShowSkipReasons -RequirePerFile -MinimumTrxFiles $minimumTrxFiles
                if ($LASTEXITCODE -ne 0) { throw "zero-execution gate failed ($LASTEXITCODE)" }
            }

            if ($IncludeUi) {
                New-GateStep 'Browser UI tests' {
                    $previousUiRequired = $env:OMP_UITESTS_REQUIRED
                    $env:OMP_UITESTS_REQUIRED = '1'
                    try {
                        $uiProject = Join-Path $repoRoot 'OpenModulePlatform.UiTests\OpenModulePlatform.UiTests.csproj'
                        $uiOutput = Join-Path $repoRoot 'OpenModulePlatform.UiTests\bin\Release\net10.0'
                        & (Join-Path $uiOutput 'playwright.ps1') install chromium
                        if ($LASTEXITCODE -ne 0) { throw "Chromium installation failed ($LASTEXITCODE)" }
                        $uiResults = Join-Path $localCiTrxRoot 'browser-ui'
                        if (Test-Path -LiteralPath $uiResults) {
                            Remove-Item -LiteralPath $uiResults -Recurse -Force
                        }
                        $uiFilter = 'FullyQualifiedName~ModuleFragmentAuthorizationTests|FullyQualifiedName~ContentEditorRoundTripTests|FullyQualifiedName~ContextGuardModuleTests|FullyQualifiedName~RangePickerToTodayTests|FullyQualifiedName~ArtifactUploadFileChoiceTests|FullyQualifiedName~DateTimeSegmentEntryTests|FullyQualifiedName~ExampleServiceAppInstanceEditValidationTests'
                        dotnet test $uiProject --configuration Release --nologo -v q --no-build -nodeReuse:false -p:UseSharedCompilation=false --filter $uiFilter --logger 'trx;LogFileName=BrowserUi.trx' --results-directory $uiResults
                        if ($LASTEXITCODE -ne 0) { throw "Browser UI tests failed ($LASTEXITCODE)" }
                        & (Join-Path $repoRoot 'scripts\omp\assert-tests-executed.ps1') -ResultsDirectory $uiResults -SuiteName 'Browser UI' -ShowSkipReasons -RequirePerFile -MinimumTrxFiles 1 -RequireTestClassPrefix 'OpenModulePlatform.UiTests.ContextGuardModuleTests' -MinimumClassExecuted 17
                        if ($LASTEXITCODE -ne 0) { throw "Browser UI zero-execution gate failed ($LASTEXITCODE)" }
                    }
                    finally {
                        $env:OMP_UITESTS_REQUIRED = $previousUiRequired
                    }
                }
            }
        }
    )

    if ($LaneDirectory) { Invoke-LocalCiWorker; throw 'Worker returned without a verdict' }
    foreach ($step in $quickSteps) { Invoke-Step @step }
    if ($Lanes -eq '3' -and (!$failures.Count -or $ContinueOnFailure)) {
        $localCiCurrentStep = 'Parallel lanes'
        Set-LocalCiRunState -Status running -StepStatus running
        Invoke-LocalCiLanes
    }
    else {
        foreach ($step in $longSteps) {
            if ($failures.Count -gt 0 -and -not $ContinueOnFailure) {
                $script:localCiStepResults += [pscustomobject]@{
                    name = $step.Name; result = 'NOT RUN'; duration_ms = $null
                }
                continue
            }
            Invoke-Step @step
        }
    }

    # --- Telemetry: one compact JSONL line per run. Written AFTER the gate
    # result is decided, in its own try/catch: a failure here is a visible
    # Write-Warning and can never change the exit code. ---
    $localCiTimer.Stop()
    if ($SkipTests) {
        Write-Host "SKIPPED: build and tests (-SkipTests). Not a substitute for the gate."
        $telemetryTestStatus = 'skipped'
        $telemetrySkipReason = '-SkipTests: build and tests not run'
    }
    elseif ($localCiStepResults.Where({ $_.name -eq 'Tests' -and $_.result -eq 'NOT RUN' }).Count) {
        $telemetrySkipReason = 'Stopped after an earlier failure'
    }
    else {
        $telemetryTestStatus = if ($failures -contains 'Tests') { 'failed' } else { 'passed' }
        # test_count is null, never zero, whenever it was not measured: the
        # helper failed, a TRX file was malformed/unreadable, or no TRX file
        # exists. Zero is only ever what a readable TRX file actually reports.
        $unreadableTrxReason = ''
        if (Get-Command Get-LocalCiTrxCounters -ErrorAction SilentlyContinue) {
            try {
                $suite = Get-LocalCiTrxCounters -ResultsDirectory $localCiTrxRoot -SuiteName 'unit tests'
                if ($null -ne $suite) {
                    $suite['offloaded'] = $testsOffloaded
                    $telemetrySuites += $suite
                }
            }
            catch {
                $unreadableTrxReason = "TRX counters could not be parsed: $($_.Exception.Message)"
                Write-Warning $unreadableTrxReason
            }
        }
        $malformedTrxFiles = 0
        $seenTrxFiles = 0
        foreach ($suiteRow in $telemetrySuites) {
            $malformedTrxFiles += [int]$suiteRow.malformed_files
            $seenTrxFiles += [int]$suiteRow.trx_files
        }
        if ($malformedTrxFiles -gt 0 -and [string]::IsNullOrEmpty($unreadableTrxReason)) {
            $unreadableTrxReason = "$malformedTrxFiles of $seenTrxFiles TRX file(s) malformed or unreadable"
        }
        if (-not [string]::IsNullOrEmpty($unreadableTrxReason)) {
            $telemetryTestStatus = 'unreadable-trx'
            $telemetryTestCount = $null
            $telemetrySkipReason = $unreadableTrxReason
        }
        elseif ($telemetrySuites.Count -gt 0) {
            $executedSum = 0
            foreach ($suiteRow in $telemetrySuites) { $executedSum += [int]$suiteRow.executed }
            $telemetryTestCount = $executedSum
        }
        else {
            $telemetrySkipReason = 'no TRX file was written; test_count is unmeasured'
        }
    }
    $telemetryStatus = if ($failures.Count -eq 0) { 'pass' } else { 'fail' }
    try {
        if (Get-Command Write-LocalCiTelemetry -ErrorAction SilentlyContinue) {
            Write-LocalCiTelemetry -Repo 'OpenModulePlatform' -RepositoryRoot $repoRoot -Status $telemetryStatus -DurationMs $localCiTimer.ElapsedMilliseconds -BuildDurationMs $buildDurationMs -TestStatus $telemetryTestStatus -TestCount $telemetryTestCount -TestSkipReason $telemetrySkipReason -Suites $telemetrySuites -Steps $localCiStepResults -Lanes $Lanes
        }
    }
    catch {
        $telemetryTarget = '(unknown: APPDATA not set)'
        if (-not [string]::IsNullOrWhiteSpace($env:APPDATA)) {
            $telemetryTarget = Join-Path $env:APPDATA '@private\ai-orchestrator\local-ci-telemetry\OpenModulePlatform.jsonl'
        }
        Write-Warning "Local-ci telemetry failed for OpenModulePlatform (target: $telemetryTarget): $($_.Exception.Message)"
    }

    Write-Host ""
    Write-Host "========================================"
    if ($notMeasuredSteps.Count -gt 0) {
        Write-Host "NOT MEASURED steps (not failures):"
        foreach ($step in $notMeasuredSteps) { Write-Host "  - NOT MEASURED: $step" }
    }
    if ($failures.Count -eq 0) {
        Write-Host "LOCAL CI PASSED"

        # Consumer stamps must include get-module-sql-validator-identity.ps1's
        # cacheKey from the checkout whose validators actually ran: a neighbour
        # HEAD alone misses uncommitted guard edits and an explicitly selected
        # checkout. OMP IS the neighbour here, its own HEAD tree is already the
        # first key leg, and a dirty tree never writes a stamp, so this gate's
        # existing key does not have that consumer-side gap.
        # Gate cache: stamp this green run with JSON evidence (schema version,
        # run id, UTC start/end, tree/baseline SHAs, validator key, per-step
        # PASS/FAIL/SKIP results, and per .trx file the SHA-256 and counters)
        # so the pre-push hook can verify the identical rerun instead of
        # trusting a timestamp. An empty or legacy stamp is rejected, which
        # is intended. This stops shortcuts and mistakes, not a deliberate
        # forger with write access to the .git directory and the test results.
        # (The hook verifies the stamp; see scripts/omp/local-ci-gate-cache.ps1.)
        # Key: (HEAD tree, resolved baseline). Never for
        # -SkipTests ("never as the gate"), never from a tree that was dirty at
        # the start or end or that changed during the run, and never for an
        # explicit -BaseCommit override: the hook can only reproduce the
        # auto-resolved baseline leg from the push's stdin, so an explicitly
        # overridden run must fail OPEN to a cache miss there (a wrong hit is
        # worse than a rerun - do not "tighten" this). The script has no
        # -Configuration parameter - build/test hardcode Release - so no
        # configuration guard is possible or needed. Best-effort.
        try {
            $treeClean = -not (git -C $repoRoot status --porcelain 2>$null)
            if (-not $SkipTests -and $treeClean -and -not $explicitBaseCommit -and -not [string]::IsNullOrWhiteSpace($BaseCommit)) {
                $treeSha = (git -C $repoRoot rev-parse 'HEAD^{tree}' 2>$null)
                $gitCommonDir = (git -C $repoRoot rev-parse --git-common-dir 2>$null)
                if ($treeSha -cne $treeShaAtStart) {
                    Write-Host 'Gate cache: not stamped - the work tree was dirty at the start or HEAD changed during the run.'
                }
                elseif ($treeSha -and $gitCommonDir) {
                    if (-not [System.IO.Path]::IsPathRooted($gitCommonDir)) {
                        $gitCommonDir = Join-Path $repoRoot $gitCommonDir
                    }
                    $stampDir = Join-Path $gitCommonDir 'local-ci-pass'
                    . (Join-Path $repoRoot 'scripts\omp\local-ci-gate-cache.ps1')
                    $stampName = "$treeSha-$BaseCommit"
                    $stampPath = Write-LocalCiGateStamp -StampDirectory $stampDir -StampName $stampName -RepositoryRoot $repoRoot -TreeSha $treeSha -BaselineSha $BaseCommit -Steps $script:localCiStepResults -TrxRoot $localCiTrxRoot -RunId $localCiRunId -StartedUtc $localCiStartedUtc
                    Write-Host "Gate cache: stamped green run ($($stampName.Substring(0, 12))...) with step and TRX evidence: $stampPath" -ForegroundColor DarkGray
                    # Retention pruning (keep newest 20) lives in Write-LocalCiGateStamp.
                }
            }
        }
        catch { <# best-effort; a failed stamp only costs a rerun #> }

        Set-LocalCiRunState -Status 'passed' -StepStatus 'not-running' -ExitCode 0
        exit 0
    }

    foreach ($row in $localCiStepResults) {
        if ($row.result -eq 'NOT RUN') { Write-Host "  - NOT RUN: $($row.name)" }
    }
    Write-Host "LOCAL CI FAILED"
    foreach ($failure in $failures) { Write-Host "  - $failure" }
    Set-LocalCiRunState -Status 'failed' -StepStatus 'not-running' -ExitCode 1
    exit 1
}
catch {
    Set-LocalCiRunState -Status 'failed' -StepStatus 'failed' -ExitCode 1
    throw
}
finally {
    $env:MSBUILDDISABLENODEREUSE = $previousMSBuildDisableNodeReuse
    $env:UseSharedCompilation = $previousUseSharedCompilation
    $env:MSBUILDDEBUGPATH = $previousMSBuildDebugPath
    $env:OMP_TEST_TEMP_ROOT = $previousOmpTestTempRoot
    Pop-Location
}
