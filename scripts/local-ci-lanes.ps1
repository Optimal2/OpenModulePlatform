param([string]$Directory)

# Only the -File entry point runs a worker. The parent dot-sources the functions.
if ($Directory) {
    $ErrorActionPreference = 'Stop'
    $env:OMP_LOCAL_CI_LANES = '1'
    $options = Import-Clixml -LiteralPath (Join-Path $Directory 'options.xml')
    $log = Join-Path $Directory 'lane.log'
    & (Join-Path $PSScriptRoot 'local-ci.ps1') @options -LaneDirectory $Directory *> $log
    exit $LASTEXITCODE
}

function Get-LocalCiLaneName {
    param([string]$Name)
    switch ($Name) {
        'Pester script tests' { return 'a' }
        'Build solution' { return 'c' }
        'Tests' { return 'c' }
        'Browser UI tests' { return 'c' }
        default { return 'b' }
    }
}

function Invoke-LocalCiWorker {
    foreach ($step in $longSteps) {
        if ((Get-LocalCiLaneName $step.Name) -ne (Split-Path -Leaf $LaneDirectory)) { continue }
        Invoke-Step @step
        # Publish complete snapshots only. Cancellation can interrupt any write.
        $snapshot = @{
            Steps = $script:localCiStepResults
            Build = $script:buildDurationMs
            Offloaded = $script:testsOffloaded
        }
        $part = Join-Path $LaneDirectory 'progress.tmp'
        $snapshot | Export-Clixml -LiteralPath $part -Depth 5
        [IO.File]::Move($part, (Join-Path $LaneDirectory "$($snapshot.Steps.Count).xml"))
        if ($failures.Count -and -not $ContinueOnFailure) { break }
    }
    if ($failures.Count) {
        Set-LocalCiRunState -Status failed -StepStatus failed -ExitCode 1
        exit 1
    }
    Set-LocalCiRunState -Status passed -StepStatus not-running -ExitCode 0
    exit 0
}

function Receive-LocalCiLane {
    param($Lane)
    $rows = @()
    for ($i = $Lane.Names.Count; $i -gt 0; $i--) {
        $path = Join-Path $Lane.Root "$i.xml"
        if (Test-Path -LiteralPath $path) {
            $snapshot = Import-Clixml -LiteralPath $path
            if ($snapshot.Steps.Count -ne $i) { throw 'Incomplete lane snapshot' }
            foreach ($row in $snapshot.Steps) {
                if ($row.name -cne $Lane.Names[$rows.Count] -or $row.result -notin 'PASS','FAIL') {
                    throw 'Unexpected lane result'
                }
                $rows += $row
            }
            if ($Lane.Id -eq 'c') {
                $script:buildDurationMs = $snapshot.Build
                $script:testsOffloaded = $snapshot.Offloaded
            }
            break
        }
    }
    $Lane.Rows = $rows
    if ($Lane.Error -or $Lane.Cancelled) { return }
    if (@($rows | Where-Object result -EQ FAIL).Count) { $Lane.Error = 'step failed' }
    elseif ($Lane.Code -ne 0 -or $rows.Count -ne $Lane.Names.Count) {
        $Lane.Error = "exit $($Lane.Code), missing or unsuccessful result"
    }
}

function Add-LocalCiLaneFailure {
    # A failure outside the steps gets its own row, so that telemetry names the cause.
    param([string]$Name)
    $script:failures.Add($Name)
    $script:localCiStepResults += [pscustomobject]@{ name = $Name; result = 'FAIL'; duration_ms = $null }
}

function Invoke-LocalCiLanes {
    $workers = @()
    $results = @{}
    try {
        # Windows PowerShell 5.1 compiles through CodeDom into TEMP and now and then
        # loads a partly written assembly ('... bytes loaded from System ...',
        # incorrect format). A fresh compile succeeds, so retry a few times before
        # the lane orchestration fails the gate.
        for ($attempt = 1; -not ('LocalCiLane' -as [type]); $attempt++) {
            try { Add-Type -Path (Join-Path $PSScriptRoot 'LocalCiLane.cs') }
            catch {
                if ($attempt -ge 3) { throw }
                Write-Host "Lane helper compile attempt $attempt failed: $($_.Exception.Message)"
                Start-Sleep -Milliseconds 500
            }
        }
        $shell = if ($PSVersionTable.PSVersion.Major -le 5) { 'powershell.exe' } else { 'pwsh.exe' }
        foreach ($id in 'a','b','c') {
            $names = @($longSteps | Where-Object { (Get-LocalCiLaneName $_.Name) -eq $id } | ForEach-Object { $_.Name })
            if (!$names.Count) { continue }
            $root = Join-Path $laneRoot $id
            [void][IO.Directory]::CreateDirectory($root)
            $options = @{ BaseCommit = $BaseCommit }
            if ($SkipTests) { $options.SkipTests = $true }
            if ($IncludeUi) { $options.IncludeUi = $true }
            if ($ContinueOnFailure) { $options.ContinueOnFailure = $true }
            $options | Export-Clixml -LiteralPath (Join-Path $root 'options.xml')
            $lane = @{
                Id = $id; Names = $names; Root = $root; Job = [LocalCiLane]::new()
                Timer = [Diagnostics.Stopwatch]::StartNew(); Code = $null; Error = ''
                Done = $false; Cancelled = $false; Rows = @()
            }
            $workers += $lane
            Write-Host "Starting lane $id ($root)"
            $lane.Job.Start((Join-Path $PSHOME $shell), (Join-Path $PSScriptRoot 'local-ci-lanes.ps1'), $root)
        }
        $stop = $false
        while (@($workers | Where-Object { !$_.Done }).Count) {
            foreach ($lane in $workers) {
                if ($lane.Done) { continue }
                $lane.Code = $lane.Job.Poll()
                if ($null -eq $lane.Code) {
                    if ($stop) { $lane.Cancelled = $true }
                    elseif ($lane.Timer.Elapsed.TotalSeconds -ge $LaneTimeoutSeconds) {
                        $lane.Error = "timed out after $LaneTimeoutSeconds seconds"
                    }
                    else { continue }
                }
                $lane.Job.Dispose()
                $lane.Done = $true
                try { Receive-LocalCiLane $lane }
                catch { $lane.Error = $_.Exception.Message }
                if ($lane.Error -and !$ContinueOnFailure) { $stop = $true }
            }
            if (!$stop) { Start-Sleep -Milliseconds 100 }
        }
    }
    catch {
        Write-Host "Lane orchestration failed: $_"
        Add-LocalCiLaneFailure 'Lane orchestration'
    }
    finally {
        foreach ($lane in $workers) { $lane.Job.Dispose() }
    }
    foreach ($lane in $workers) {
        foreach ($row in $lane.Rows) { $results[$row.name] = $row }
        if ($lane.Error) {
            Write-Host "Lane $($lane.Id) failed: $($lane.Error)"
            $log = Join-Path $lane.Root 'lane.log'
            if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log | ForEach-Object { Write-Host $_ } }
            if (!@($lane.Rows | Where-Object result -EQ FAIL).Count) {
                if ($lane.Rows.Count -lt $lane.Names.Count) {
                    $name = $lane.Names[$lane.Rows.Count]
                    $results[$name] = [pscustomobject]@{ name = $name; result = 'FAIL'; duration_ms = $null }
                }
                else { Add-LocalCiLaneFailure "Lane $($lane.Id)" }
            }
        }
    }
    foreach ($step in $longSteps) {
        $row = $results[$step.Name]
        if (!$row) { $row = [pscustomobject]@{ name = $step.Name; result = 'NOT RUN'; duration_ms = $null } }
        if ($row.result -eq 'FAIL') { $script:failures.Add($row.name) }
        $script:localCiStepResults += $row
        Write-Host "$($row.result): $($row.name)"
    }
}
