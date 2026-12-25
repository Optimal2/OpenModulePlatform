<#
.SYNOPSIS
Runs the local CI gate before a push reaches GitHub.

.DESCRIPTION
Every consumer repository already had this; OpenModulePlatform did not, and on
2026-08-23 three pushes in a row broke CI on the same check and mailed the
operator each time. The check itself was never the problem - it was only ever
run after the push, and with the default baseline (origin/main), which after a
push is the pushed commit itself.

scripts/local-ci.ps1 resolves the baseline the way the workflow does, so the
version validator compares against what the push will actually be measured
against.

A green local-ci run stamps JSON evidence (schema version, run id, UTC
start/end, tree and baseline SHAs, validator key, per-step results, per .trx
file SHA-256 and counters; see scripts/omp/local-ci-gate-cache.ps1). This hook
accepts the stamp only when that evidence still matches the push; anything else
(empty or legacy stamp, changed hash, missing .trx, counter mismatch, FAIL step)
runs the full gate and prints one line saying why. This stops shortcuts and
mistakes, not a deliberate forger with write access to the .git directory and
the test results.

Emergency bypass: git push --no-verify
#>
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Read the pushed refs from standard input exactly once, before anything else
# can consume it, and regardless of OMP_GATE_NOCACHE. Git runs the hook with
# one "<local ref> <local sha> <remote ref> <remote sha>" line per ref on
# stdin; the same captured lines feed both the deletion skip below and the
# gate-cache key further down, which must no longer read stdin itself.
$pushRefLines = @()
$pushStdinReadable = $true
try {
    $pushRefLines = @([Console]::In.ReadToEnd() -split "`n" | ForEach-Object { $_.Trim() } | Where-Object { $_ })
}
catch {
    $pushStdinReadable = $false
    $pushRefLines = @()
}

# A push that only deletes remote refs carries no new content, so there is
# nothing for the gate to measure. Skip the gate, printing one line, only
# when there is at least one ref line and EVERY line is a deletion: four
# whitespace-separated fields whose local sha (field 2) is all zeros (40 for
# SHA-1, 64 for SHA-256). Empty or unreadable input, a line that cannot be
# parsed, or any line with a non-zero local sha (a commit or tag push) runs
# the whole gate as today.
$pushDeletesOnly = $false
if ($pushStdinReadable -and $pushRefLines.Count -gt 0) {
    $pushDeletesOnly = $true
    foreach ($line in $pushRefLines) {
        $fields = $line -split '\s+'
        if ($fields.Count -ne 4) { $pushDeletesOnly = $false; break }
        $localPushSha = $fields[1]
        $isZeroSha = (($localPushSha.Length -eq 40 -or $localPushSha.Length -eq 64) -and ($localPushSha -match '^0+$'))
        if (-not $isZeroSha) { $pushDeletesOnly = $false; break }
    }
}
if ($pushDeletesOnly) {
    Write-Host 'pre-push: push deletes remote refs only; skipping the local CI gate.'
    exit 0
}

# Resolve the work tree being pushed, not the directory holding the hook file:
# with git worktrees the hook always loads from the main checkout's .githooks
# (core.hooksPath is the relative .githooks, resolved against the main
# checkout), so $PSScriptRoot pointed a worktree push at the MAIN checkout's
# tree and local-ci.ps1 -- the gate then measured content that was not being
# pushed. Git runs pre-push with the pushing work tree as cwd.
$repoRoot = (git rev-parse --show-toplevel).Trim().Replace('/', '\')
if ([string]::IsNullOrWhiteSpace($repoRoot)) {
    $repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
}

$localCi = Join-Path $repoRoot 'scripts\local-ci.ps1'

if (-not (Test-Path $localCi)) {
    Write-Host "pre-push: scripts/local-ci.ps1 is missing; refusing to pass silently."
    exit 1
}

# Gate cache: local-ci.ps1 stamps every green gate run (never -SkipTests,
# never a dirty tree) with the key (HEAD tree, resolved baseline). If the
# single ref being pushed carries a valid stamp, the identical rerun is
# skipped. The baseline leg mirrors local-ci's baseline resolution through
# stdin: the remote sha is what origin/main pointed at before the push (what
# local-ci resolved as upstream), and an all-zero remote sha (brand-new ref)
# maps to local-ci's no-upstream baseline: the merge base with origin/main, or
# HEAD^ when there is none. Every case where the two
# resolutions could disagree - a run with an explicit -BaseCommit override
# (local-ci.ps1 never stamps those), a push to a ref that is not the branch
# upstream, any failing git command - deliberately fails OPEN to a miss and
# runs the full gate; a wrong hit is worse than a rerun, so do not "tighten"
# this. Anything unexpected -
# no stdin, several refs, the OMP_GATE_NOCACHE=1 escape hatch -
# falls open the same way (pure deletions never reach this block; they skip
# above). Keep the key computation in sync with
# scripts/local-ci.ps1. The stamp is verified below; any rejection prints one
# line saying why and runs the full gate. A rejection here fails OPEN.
$stampRejection = 'the push carries no single committable ref the gate key can be computed from (no stdin, several refs, deletes, or a failing git command)'
$cacheHit = $false
try {
    if ($env:OMP_GATE_NOCACHE -eq '1') { $stampRejection = 'OMP_GATE_NOCACHE=1 bypasses the gate cache' }
    if ($env:OMP_GATE_NOCACHE -ne '1') {
        $stdinLines = $pushRefLines
        if ($stdinLines.Count -eq 1) {
            $parts = $stdinLines[0].Trim() -split '\s+'
            if ($parts.Count -eq 4 -and $parts[1] -notmatch '^0+$') {
                $localSha = $parts[1]
                $baselineSha = $parts[3]
                if ($baselineSha -match '^0+$') {
                    $baselineSha = (git -C $repoRoot rev-parse "$localSha^" 2>$null)
                    $mainSha = (git -C $repoRoot for-each-ref '--format=%(objectname)' refs/remotes/origin/main | Out-String).Trim()
                    if ($mainSha) {
                        $branchPoint = (git -C $repoRoot merge-base $mainSha $localSha | Out-String).Trim()
                        if ($branchPoint -and $branchPoint -ne $localSha) { $baselineSha = $branchPoint }
                    }
                }
                $treeSha = (git -C $repoRoot rev-parse "$localSha^{tree}" 2>$null)
                $gitCommonDir = (git -C $repoRoot rev-parse --git-common-dir 2>$null)
                if ($treeSha -and $baselineSha -and $gitCommonDir) {
                    if (-not [System.IO.Path]::IsPathRooted($gitCommonDir)) {
                        $gitCommonDir = Join-Path $repoRoot $gitCommonDir
                    }
                    $stamp = Join-Path (Join-Path $gitCommonDir 'local-ci-pass') "$treeSha-$baselineSha"
                    . (Join-Path $repoRoot 'scripts\omp\local-ci-gate-cache.ps1')
                    $stampVerdict = Test-LocalCiGateStamp -StampPath $stamp -ExpectedTreeSha $treeSha -ExpectedBaselineSha $baselineSha -RepositoryRoot $repoRoot
                    if ($stampVerdict.Accepted) { $cacheHit = $true } else { $stampRejection = $stampVerdict.Reason }
                }
            }
        }
    }
}
catch { $cacheHit = $false; $stampRejection = 'gate-cache lookup failed before verification (missing helper or failing git command); failing open to a full gate run' }

if (-not $cacheHit -and -not [string]::IsNullOrWhiteSpace($stampRejection)) {
    Write-Host "local-ci stamp rejected: $stampRejection; running full gate"
}
if ($cacheHit) {
    Write-Host 'GATE CACHE HIT: this exact tree already passed local-ci against the same baseline - skipping the rerun.' -ForegroundColor Green
    Write-Host 'Force a full run with OMP_GATE_NOCACHE=1.' -ForegroundColor DarkGray
    exit 0
}

# Git exports its own location to hooks (GIT_DIR, GIT_INDEX_FILE, ...), and from a linked
# worktree GIT_DIR is an absolute path. Every nested `git -C <tempdir> init/config/commit`
# in the gate's Pester suites then acts on THIS repository instead of the temp repository:
# on 2026-09-05 a push from a G:\wt worktree wrote the test identity
# 'Test User <test@example.com>' into .git/config (commits authored afterwards carry it)
# and stacked four 'Initial commit's on the worktree's HEAD. Drop the inherited variables
# so the gate's child processes discover repositories from their own cwd, as a plain
# shell would. $repoRoot above was resolved before this point and is unaffected.
foreach ($name in 'GIT_DIR', 'GIT_WORK_TREE', 'GIT_INDEX_FILE', 'GIT_COMMON_DIR', 'GIT_OBJECT_DIRECTORY', 'GIT_PREFIX') {
    if (Test-Path "Env:$name") { Remove-Item "Env:$name" }
}

# Optional browser gate for jobs that must prove the post-version tree before
# integration, without making every ordinary push download/run Chromium.
& $localCi -IncludeUi:($env:OMP_LOCAL_CI_INCLUDE_UI -eq '1')
$code = $LASTEXITCODE

if ($code -ne 0) {
    Write-Host ""
    Write-Host "Push blocked: the local CI gate failed (see above)."
    Write-Host "Fix it, or bypass deliberately with: git push --no-verify"
    exit $code
}

exit 0
