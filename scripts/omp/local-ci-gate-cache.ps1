#Requires -Version 5.1
<#
.SYNOPSIS
    Shared gate-cache writer and verifier for scripts/local-ci.ps1 and
    .githooks/pre-push.ps1.

.DESCRIPTION
    scripts/local-ci.ps1 stamps every green gate run with a JSON file under
    <git-common-dir>/local-ci-pass named "<tree-sha>-<baseline-sha>" (the same
    path and name key as the historical stamp), and .githooks/pre-push.ps1
    accepts the stamp instead of rerunning the identical gate. The stamp
    carries evidence, not just a timestamp: schema version, run id, start and
    end time (ISO 8601 UTC), the tree and baseline SHAs and the validator key,
    the list of steps with name and result (PASS/FAIL/SKIP), and per .trx file
    the repo-relative path, SHA-256 and the ResultSummary/Counters values
    (total/executed/passed/failed).

    The verifier (Test-LocalCiGateStamp) accepts a stamp ONLY if it parses as
    JSON with the expected schema, every required field is present, the
    tree/baseline/key inside match the push, every required step is PASS (the
    shared-file-propagation step may be SKIP when it was not measured), every
    listed .trx file still exists with matching SHA-256 and matching counters
    with failed = 0, and at least one .trx is listed when the run has a passing
    Tests step. Anything else - empty file, missing field, changed hash,
    missing .trx, counter mismatch, FAIL step - fails OPEN to a full gate run
    with one line saying why the stamp was rejected. Old empty stamps written
    before this evidence format are therefore rejected; that is intended.

    This stops shortcuts and mistakes (a hand-made stamp, a stale stamp, a
    stamp left behind by a pruned run), not a deliberate forger with write
    access to the .git directory and the test results: someone who can rewrite
    both the stamp and the .trx files it points at can manufacture evidence.
    The required step list lives here once (Get-LocalCiGateCacheRequiredSteps)
    and is shared by the writer and the verifier so they cannot drift apart.

    Windows PowerShell 5.1 safe and ASCII only: the pre-push hook runs under
    powershell.exe 5.1, and SHA-256 is computed through .NET rather than a
    looked-up cmdlet so no module-path resolution is involved.
#>

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$LocalCiGateCacheSchemaVersion = 1
$LocalCiGateCacheValidatorKey = 'local-ci-v2'

function Get-LocalCiGateCacheRequiredSteps {
    <#
    .SYNOPSIS
        The single definition of the steps a green gate run must have passed.
    .DESCRIPTION
        Step names must match the New-GateStep names in scripts/local-ci.ps1
        exactly. 'Validate shared file propagation' is the only step allowed
        to be SKIP: it reports NOT MEASURED when a consumer checkout could
        not be measured, which is not a failure. 'Browser UI tests' only runs
        with -IncludeUi, so it is not required; when a stamp lists it (or any
        other extra step), the verifier still requires it to be PASS.
    #>
    [CmdletBinding()]
    param()
    return @(
        'Validate module definitions',
        'Validate module SQL ownership',
        'Validate Web.Shared contracts',
        'Validate shared file propagation',
        'Analyze PowerShell scripts',
        'JavaScript tests',
        'Validate component versions',
        'Pester script tests',
        'Cross-shell artifact producer determinism',
        'Deterministic publish and artifact package',
        'Static web assets ordering and content sensitivity',
        'Build solution',
        'Tests'
    )
}

function Get-LocalCiGateCacheTrxCounters {
    <#
    .SYNOPSIS
        Reads ResultSummary/Counters from one .trx file.
    .DESCRIPTION
        Returns a hashtable with total/executed/passed/failed, or $null when
        the file is missing, malformed or unreadable. Missing passed/failed
        counters default to 0; missing total/executed or a non-integer counter
        makes the file malformed. Same anchoring as the telemetry TRX reader
        (exactly one Counters node under ResultSummary at the document root).
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string]$Path
    )
    try {
        if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { return $null }
        $trx = New-Object System.Xml.XmlDocument
        $trx.Load($Path)
        $counters = $trx.SelectSingleNode('/*[local-name()="TestRun"]/*[local-name()="ResultSummary"]/*[local-name()="Counters"]')
        if ($null -eq $counters) { return $null }
        $values = @{}
        foreach ($attribute in @('total', 'executed', 'passed', 'failed')) {
            if (-not $counters.HasAttribute($attribute)) {
                if ($attribute -eq 'total' -or $attribute -eq 'executed') { return $null }
                $values[$attribute] = 0
                continue
            }
            $parsed = 0
            if (-not [int]::TryParse([string]$counters.GetAttribute($attribute), [ref]$parsed)) { return $null }
            $values[$attribute] = $parsed
        }
        return $values
    }
    catch {
        return $null
    }
}

function Get-LocalCiGateCacheFileHash {
    <#
    .SYNOPSIS
        Returns the lowercase hex SHA-256 of a file, computed through .NET.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string]$Path
    )
    $algorithm = [System.Security.Cryptography.SHA256]::Create()
    try {
        $stream = [System.IO.File]::OpenRead($Path)
        try {
            $bytes = $algorithm.ComputeHash($stream)
        }
        finally {
            $stream.Dispose()
        }
    }
    finally {
        $algorithm.Dispose()
    }
    return (($bytes | ForEach-Object { $_.ToString('x2') }) -join '')
}

function Write-LocalCiGateStamp {
    <#
    .SYNOPSIS
        Writes an evidence-carrying gate-cache stamp atomically.
    .DESCRIPTION
        Collects every .trx file under the run's results root (top level plus
        the browser-ui subdirectory owned by the optional Browser UI step; the
        offload adapter's originals under offload/ are duplicates of the
        top-level copies and are deliberately not collected), records each
        file's SHA-256 and counters, and writes the stamp as JSON through a
        temp file in the same folder plus a rename, so a half-written stamp
        can never be read. Returns the stamp path. Throws on failure; the
        caller (local-ci.ps1) treats stamping as best-effort.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string]$StampDirectory,

        [Parameter(Mandatory = $true)]
        [string]$StampName,

        [Parameter(Mandatory = $true)]
        [string]$RepositoryRoot,

        [Parameter(Mandatory = $true)]
        [string]$TreeSha,

        [Parameter(Mandatory = $true)]
        [string]$BaselineSha,

        [Parameter(Mandatory = $true)]
        [AllowEmptyCollection()]
        [object[]]$Steps,

        [Parameter(Mandatory = $true)]
        [string]$TrxRoot,

        [Parameter(Mandatory = $true)]
        [string]$RunId,

        [Parameter(Mandatory = $true)]
        [string]$StartedUtc
    )

    $repoRootFull = [System.IO.Path]::GetFullPath($RepositoryRoot).TrimEnd('\', '/')
    $trxEntries = @()
    $candidates = @()
    if (Test-Path -LiteralPath $TrxRoot -PathType Container) {
        $candidates += @(Get-ChildItem -LiteralPath $TrxRoot -Filter '*.trx' -File)
        $browserUiDir = Join-Path $TrxRoot 'browser-ui'
        if (Test-Path -LiteralPath $browserUiDir -PathType Container) {
            $candidates += @(Get-ChildItem -LiteralPath $browserUiDir -Filter '*.trx' -File)
        }
    }
    foreach ($candidate in @($candidates | Sort-Object { $_.FullName })) {
        $relative = $candidate.FullName
        if ($relative.StartsWith($repoRootFull + '\', [System.StringComparison]::OrdinalIgnoreCase)) {
            $relative = $relative.Substring($repoRootFull.Length + 1)
        }
        $counters = Get-LocalCiGateCacheTrxCounters -Path $candidate.FullName
        if ($null -eq $counters) {
            throw "Stamp writer: TRX file '$($candidate.FullName)' is malformed; refusing to stamp evidence that cannot be verified."
        }
        $trxEntries += [ordered]@{
            path     = $relative
            sha256   = Get-LocalCiGateCacheFileHash -Path $candidate.FullName
            total    = $counters['total']
            executed = $counters['executed']
            passed   = $counters['passed']
            failed   = $counters['failed']
        }
    }

    $stepEntries = @()
    foreach ($step in $Steps) {
        $name = [string]$step.name
        if ([string]::IsNullOrWhiteSpace($name) -and $step -is [string]) { $name = $step }
        $stepEntries += [ordered]@{
            name   = $name
            result = [string]$step.result
        }
    }

    $stamp = [ordered]@{
        schema_version = $LocalCiGateCacheSchemaVersion
        run_id         = $RunId
        started_utc    = $StartedUtc
        ended_utc      = [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ss.fffffffZ')
        tree_sha       = $TreeSha
        baseline_sha   = $BaselineSha
        validator_key  = $LocalCiGateCacheValidatorKey
        steps          = @($stepEntries)
        trx_files      = @($trxEntries)
    }
    $json = ConvertTo-Json -InputObject $stamp -Compress -Depth 6

    $null = [System.IO.Directory]::CreateDirectory($StampDirectory)
    $stampPath = Join-Path $StampDirectory $StampName
    $temporaryPath = Join-Path $StampDirectory ("$StampName.$([Guid]::NewGuid().ToString('N')).tmp")
    $backupPath = Join-Path $StampDirectory ("$StampName.$([Guid]::NewGuid().ToString('N')).bak")
    try {
        [System.IO.File]::WriteAllText($temporaryPath, $json + [Environment]::NewLine, (New-Object System.Text.UTF8Encoding($false)))
        if ([System.IO.File]::Exists($stampPath)) {
            [System.IO.File]::Replace($temporaryPath, $stampPath, $backupPath)
        }
        else {
            [System.IO.File]::Move($temporaryPath, $stampPath)
        }
    }
    finally {
        if ([System.IO.File]::Exists($temporaryPath)) { [System.IO.File]::Delete($temporaryPath) }
        if ([System.IO.File]::Exists($backupPath)) { [System.IO.File]::Delete($backupPath) }
    }

    Get-ChildItem -LiteralPath $StampDirectory -File |
        Sort-Object LastWriteTime -Descending |
        Select-Object -Skip 20 |
        Remove-Item -Force -ErrorAction SilentlyContinue

    return $stampPath
}

function Test-LocalCiGateStamp {
    <#
    .SYNOPSIS
        Verifies a gate-cache stamp against the push it claims to cover.
    .DESCRIPTION
        Never throws: every problem becomes a rejection with a Reason naming
        it, and the caller runs the full gate. Returns
        @{ Accepted = [bool]; Reason = [string] }.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string]$StampPath,

        [Parameter(Mandatory = $true)]
        [string]$ExpectedTreeSha,

        [Parameter(Mandatory = $true)]
        [string]$ExpectedBaselineSha,

        [Parameter(Mandatory = $true)]
        [string]$RepositoryRoot,

        [Parameter(Mandatory = $false)]
        [string]$ValidatorKey = $LocalCiGateCacheValidatorKey
    )

    try {
        if (-not (Test-Path -LiteralPath $StampPath -PathType Leaf)) {
            return [pscustomobject]@{ Accepted = $false; Reason = 'no stamp file for this tree and baseline (never stamped, pruned, or the green run used -SkipTests, a dirty tree or -BaseCommit)' }
        }
        $raw = [System.IO.File]::ReadAllText($StampPath)
        if ([string]::IsNullOrWhiteSpace($raw)) {
            return [pscustomobject]@{ Accepted = $false; Reason = 'empty file (hand-made or legacy stamp)' }
        }
        try {
            $stamp = $raw | ConvertFrom-Json
        }
        catch {
            return [pscustomobject]@{ Accepted = $false; Reason = ('not valid JSON (' + $_.Exception.Message + ')') }
        }
        if ($null -eq $stamp.schema_version -or $stamp.schema_version -ne $LocalCiGateCacheSchemaVersion) {
            return [pscustomobject]@{ Accepted = $false; Reason = 'unexpected or missing schema_version (hand-made or legacy stamp)' }
        }
        $missing = @()
        foreach ($field in @('run_id', 'started_utc', 'ended_utc', 'tree_sha', 'baseline_sha', 'validator_key', 'steps', 'trx_files')) {
            if ($null -eq ($stamp.PSObject.Properties[$field])) { $missing += $field }
        }
        if ($missing.Count -gt 0) {
            return [pscustomobject]@{ Accepted = $false; Reason = ('missing required field(s): ' + ($missing -join ', ')) }
        }
        if ([string]$stamp.validator_key -cne $ValidatorKey) {
            return [pscustomobject]@{ Accepted = $false; Reason = ('validator key mismatch (stamp: ' + [string]$stamp.validator_key + ')') }
        }
        if ([string]$stamp.tree_sha -cne $ExpectedTreeSha) {
            return [pscustomobject]@{ Accepted = $false; Reason = 'tree SHA inside the stamp does not match the pushed tree' }
        }
        if ([string]$stamp.baseline_sha -cne $ExpectedBaselineSha) {
            return [pscustomobject]@{ Accepted = $false; Reason = 'baseline SHA inside the stamp does not match the push baseline' }
        }

        $steps = @($stamp.steps)
        if ($steps.Count -eq 0) {
            return [pscustomobject]@{ Accepted = $false; Reason = 'stamp lists no steps' }
        }
        $results = @{}
        foreach ($step in $steps) {
            $name = [string]$step.name
            $result = [string]$step.result
            if ([string]::IsNullOrWhiteSpace($name)) {
                return [pscustomobject]@{ Accepted = $false; Reason = 'stamp lists a step without a name' }
            }
            $results[$name] = $result
        }
        foreach ($required in (Get-LocalCiGateCacheRequiredSteps)) {
            if (-not $results.ContainsKey($required)) {
                return [pscustomobject]@{ Accepted = $false; Reason = ("required step missing from stamp: $required") }
            }
            $result = $results[$required]
            if ($required -eq 'Validate shared file propagation') {
                if ($result -ne 'PASS' -and $result -ne 'SKIP') {
                    return [pscustomobject]@{ Accepted = $false; Reason = ("required step '$required' is $result, not PASS or SKIP") }
                }
            }
            elseif ($result -ne 'PASS') {
                return [pscustomobject]@{ Accepted = $false; Reason = ("required step '$required' is $result, not PASS") }
            }
        }
        foreach ($name in @($results.Keys)) {
            if ($results[$name] -eq 'FAIL') {
                return [pscustomobject]@{ Accepted = $false; Reason = ("step failed in the stamped run: $name") }
            }
            if ($results[$name] -ne 'PASS' -and $results[$name] -ne 'SKIP') {
                return [pscustomobject]@{ Accepted = $false; Reason = ("step '$name' has an unknown result: $($results[$name])") }
            }
            if ($results[$name] -eq 'SKIP' -and $name -ne 'Validate shared file propagation') {
                return [pscustomobject]@{ Accepted = $false; Reason = ("step '$name' is SKIP, which is only allowed for the shared-file-propagation step") }
            }
        }

        $repoRootFull = [System.IO.Path]::GetFullPath($RepositoryRoot).TrimEnd('\', '/')
        $trxFiles = @($stamp.trx_files)
        if ($results.ContainsKey('Tests') -and $results['Tests'] -eq 'PASS' -and $trxFiles.Count -eq 0) {
            return [pscustomobject]@{ Accepted = $false; Reason = 'stamped run passed Tests but lists no .trx evidence' }
        }
        foreach ($entry in $trxFiles) {
            $relative = [string]$entry.path
            if ([string]::IsNullOrWhiteSpace($relative) -or
                [System.IO.Path]::IsPathRooted($relative) -or
                $relative -match '\.\.' -or
                $relative.Contains(':')) {
                return [pscustomobject]@{ Accepted = $false; Reason = ("listed .trx path is not a plain repo-relative path: $relative") }
            }
            $full = Join-Path $repoRootFull $relative
            if (-not (Test-Path -LiteralPath $full -PathType Leaf)) {
                return [pscustomobject]@{ Accepted = $false; Reason = ("listed .trx file is missing: $relative") }
            }
            if ([string]$entry.sha256 -cne (Get-LocalCiGateCacheFileHash -Path $full)) {
                return [pscustomobject]@{ Accepted = $false; Reason = ("listed .trx file changed since the stamped run: $relative") }
            }
            $counters = Get-LocalCiGateCacheTrxCounters -Path $full
            if ($null -eq $counters) {
                return [pscustomobject]@{ Accepted = $false; Reason = ("listed .trx file is unreadable now: $relative") }
            }
            foreach ($counter in @('total', 'executed', 'passed', 'failed')) {
                if ([int]$entry.$counter -ne [int]$counters[$counter]) {
                    return [pscustomobject]@{ Accepted = $false; Reason = ("listed .trx counters no longer match for: $relative") }
                }
            }
            if ([int]$counters['failed'] -ne 0) {
                return [pscustomobject]@{ Accepted = $false; Reason = ("listed .trx file records failures: $relative") }
            }
        }

        return [pscustomobject]@{ Accepted = $true; Reason = 'stamp evidence matches the push' }
    }
    catch {
        return [pscustomobject]@{ Accepted = $false; Reason = ('verifier error (' + $_.Exception.Message + '); failing open to a full gate run') }
    }
}
