[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Pester 6 assertions are provided by the pinned module.')]
param()

Describe 'Local CI step policy' {
    BeforeAll {
        $source = Join-Path (Split-Path -Parent $PSScriptRoot) 'scripts'
        $gate = [IO.File]::ReadAllText((Join-Path $source 'local-ci.ps1'))
        # Replace bodies before execution. Only the JavaScript fixture may run
        # a real validator. Simulate a clean checkout with a private stamp sink.
        $gate | Should -Match '(?m)^        & \$Body\s*$'
        $gate = $gate.Replace('        & $Body', @'
        if ($Name -eq 'JavaScript tests') { & $Body }
        elseif ($redSteps -contains $Name) { throw 'fixture failure' }
'@)
        $gate = $gate.Replace('Push-Location $repoRoot', @'
Push-Location $repoRoot
function git {
    $global:LASTEXITCODE = 0
    if ($args -contains 'status') { return }
    if ($args -contains '--git-common-dir') { return $repoRoot }
    if ($args -contains 'rev-list') { return '1' }
    return 'fixture'
}
'@)
        function Invoke-FixtureGate {
            param([string[]]$RedSteps = @(), [switch]$ContinueAll)
            $output = & $fixtureGate -ContinueOnFailure:$ContinueAll *>&1
            $exitCode = $LASTEXITCODE
            $record = Get-Content -Raw -LiteralPath (Join-Path $root '@private/ai-orchestrator/local-ci-telemetry/OpenModulePlatform.jsonl') | ConvertFrom-Json
            return @{ Log = $output -join "`n"; Code = $exitCode; Record = $record }
        }
    }

    BeforeEach {
        $root = Join-Path $TestDrive ([guid]::NewGuid().ToString('N'))
        $originalAppData = $env:APPDATA
        $originalScratch = $env:AO_JOB_SCRATCH
        $originalLanes = $env:OMP_LOCAL_CI_LANES
        $env:OMP_LOCAL_CI_LANES = $null
        $env:APPDATA = $root
        $env:AO_JOB_SCRATCH = $root
        $scripts = Join-Path $root 'scripts'
        $null = New-Item -ItemType Directory -Path (Join-Path $scripts 'omp') -Force
        $null = New-Item -ItemType Directory -Path (Join-Path $root 'tests')
        $fixtureGate = Join-Path $scripts 'local-ci.ps1'
        [IO.File]::WriteAllText($fixtureGate, $gate)
        Copy-Item (Join-Path $source 'local-ci-telemetry.ps1') $scripts
        Copy-Item (Join-Path $source 'test-github-findings-source.ps1') $scripts
        $runner = Join-Path $scripts 'test-github-findings-source.ps1'
        $js = Join-Path $root 'tests/discovered.test.cjs'
        [IO.File]::WriteAllText($js, "require('node:test')('fixture', () => {});")
        Set-Content (Join-Path $scripts 'omp/local-ci-gate-cache.ps1') 'function Write-LocalCiGateStamp { Set-Content (Join-Path $repoRoot "stamped") yes }'
    }
    AfterEach {
        $env:APPDATA = $originalAppData
        $env:AO_JOB_SCRATCH = $originalScratch
        $env:OMP_LOCAL_CI_LANES = $originalLanes
    }

    It 'defaults to one lane in the original sequential order' {
        $run = Invoke-FixtureGate
        $run.Code | Should -Be 0
        $run.Record.lanes | Should -Be 1
        $run.Record.steps[6..12].name | Should -Be @(
            'Validate component versions','Pester script tests','Cross-shell artifact producer determinism',
            'Deterministic publish and artifact package','Static web assets ordering and content sensitivity',
            'Build solution','Tests')
    }

    It 'rejects invalid lanes <_> before initialization' -ForEach @('0','-1','2','banana','4') {
        $value = $_
        { & $fixtureGate -Lanes $value } | Should -Throw '*Lanes must be 1*'
        Test-Path (Join-Path $root 'TestResults') | Should -BeFalse
    }

    Context 'Parallel workers' {
        BeforeEach {
            $env:OMP_LOCAL_CI_LANES = '3'
            foreach ($file in 'local-ci-lanes.ps1','LocalCiLane.cs') { Copy-Item (Join-Path $source $file) $scripts }
            $start = $gate.IndexOf('        if ($Name -eq ''JavaScript tests'')')
            $end = $gate.IndexOf('        if ($null -ne $NotMeasuredExitCode', $start)
            $stub = @'
        if ($LaneDirectory) {
            $id = Split-Path -Leaf $LaneDirectory
            $mode = [IO.File]::ReadAllText((Join-Path $repoRoot 'mode'))
            if ($mode -eq 'green') {
                if ($Name -eq 'Tests') { $script:testsOffloaded = $true }
            }
            elseif ($mode -eq 'continue') {
                if ($id -eq 'b' -and !$script:localCiStepResults.Count) { throw 'continue fixture' }
            }
            else {
                $info = [Diagnostics.ProcessStartInfo]::new((Get-Process -Id $PID).Path)
                $info.UseShellExecute = $false
                $info.CreateNoWindow = $true
                $info.Arguments = '-NoProfile -NonInteractive -File "' + (Join-Path $repoRoot 'sleep.ps1') + '"'
                $child = [Diagnostics.Process]::Start($info)
                [IO.File]::WriteAllText((Join-Path $repoRoot "$id.pid"), "$PID,$($child.Id)")
                $timer = [Diagnostics.Stopwatch]::StartNew()
                while (@(Get-ChildItem $repoRoot -Filter '*.pid').Count -lt 3 -and $timer.Elapsed.TotalSeconds -lt 10) {
                    Start-Sleep -Milliseconds 50
                }
                if ($mode -eq $id) { throw "fixture failed in $id" }
                if ($mode -eq 'crash' -and $id -eq 'b') { [Environment]::Exit(17) }
                if ($mode -eq 'missing' -and $id -eq 'b') { [Environment]::Exit(0) }
                Start-Sleep -Seconds 30
            }
        }

'@
            [IO.File]::WriteAllText($fixtureGate, $gate.Substring(0,$start) + $stub + $gate.Substring($end))
            Set-Content (Join-Path $root 'sleep.ps1') 'Start-Sleep -Seconds 45'
        }

        It 'fails closed and reaps workers and descendants for <_>' -ForEach @('a','b','c','crash','missing','timeout') {
            $mode = $_
            [IO.File]::WriteAllText((Join-Path $root 'mode'), $mode)
            $limit = if ($mode -eq 'timeout') { 10 } else { 25 }
            $output = & $fixtureGate -LaneTimeoutSeconds $limit *>&1
            $LASTEXITCODE | Should -Be 1
            $log = $output -join "`n"
            $files = @(Get-ChildItem $root -Filter '*.pid')
            $files.Count | Should -Be 3 -Because $log
            foreach ($file in $files) {
                foreach ($number in ([IO.File]::ReadAllText($file.FullName) -split ',')) {
                    Get-Process -Id $number -ErrorAction SilentlyContinue | Should -BeNullOrEmpty
                }
            }
            Test-Path (Join-Path $root 'stamped') | Should -BeFalse
            if ($mode -eq 'timeout') { $log | Should -Match 'timed out' }
            elseif ($mode -in 'missing','crash') { $log | Should -Match 'missing or unsuccessful result' }
            else { $log | Should -Match "fixture failed in $mode" }
            if ($mode -eq 'b') {
                $log | Should -Match 'NOT RUN: Pester script tests'
                $log | Should -Match 'NOT RUN: Build solution'
            }
        }

        It 'reaps all lane trees when the gate parent exits abruptly' {
            [IO.File]::WriteAllText((Join-Path $root 'mode'), 'sleep')
            $info = [Diagnostics.ProcessStartInfo]::new((Get-Process -Id $PID).Path)
            $info.UseShellExecute = $false
            $info.CreateNoWindow = $true
            $info.RedirectStandardOutput = $true
            $info.Arguments = '-NoProfile -NonInteractive -File "' + $fixtureGate + '"'
            $parent = [Diagnostics.Process]::Start($info)
            try {
                for ($i = 0; $i -lt 200; $i++) {
                    $files = @(Get-ChildItem $root -Filter '*.pid')
                    if ($files.Count -eq 3 -or $parent.HasExited) { break }
                    Start-Sleep -Milliseconds 100
                }
                $files.Count | Should -Be 3
                $children = foreach ($file in $files) {
                    foreach ($number in ([IO.File]::ReadAllText($file.FullName) -split ',')) {
                        Get-Process -Id $number -ErrorAction Stop
                    }
                }
            }
            finally {
                if (!$parent.HasExited) { $parent.Kill() }
                $parent.WaitForExit(5000) | Should -BeTrue
                $parent.Dispose()
            }
            foreach ($child in $children) { $child.WaitForExit(5000) | Should -BeTrue }
            Test-Path (Join-Path $root 'stamped') | Should -BeFalse
        }

        It 'merges each result once and stamps a complete run' {
            [IO.File]::WriteAllText((Join-Path $root 'mode'), 'green')
            $run = Invoke-FixtureGate
            $run.Code | Should -Be 0 -Because $run.Log
            $run.Record.lanes | Should -Be 3
            $run.Record.steps.Count | Should -Be 13
            @($run.Record.steps.name | Sort-Object -Unique).Count | Should -Be 13
            Test-Path (Join-Path $root 'stamped') | Should -BeTrue
        }

        It 'names a lane orchestration failure in the telemetry' {
            [IO.File]::WriteAllText((Join-Path $root 'mode'), 'green')
            # A file where the lane folders belong stops the orchestration itself.
            $env:AO_JOB_SCRATCH = Join-Path $root 'not-a-folder'
            [IO.File]::WriteAllText($env:AO_JOB_SCRATCH, '')
            $run = Invoke-FixtureGate
            $run.Code | Should -Be 1
            $run.Log | Should -Match 'Lane orchestration failed'
            $run.Record.failed_steps | Should -Be @('Lane orchestration')
            Test-Path (Join-Path $root 'stamped') | Should -BeFalse
        }

        It 'continues all lanes after a version failure on request' {
            [IO.File]::WriteAllText((Join-Path $root 'mode'), 'continue')
            $run = Invoke-FixtureGate -ContinueAll
            $run.Code | Should -Be 1
            $run.Record.failed_steps | Should -Be @('Validate component versions')
            @($run.Record.steps | Where-Object result -EQ PASS).Count | Should -Be 12
        }

        It 'runs only versions and Pester after quick checks with SkipTests' {
            [IO.File]::WriteAllText((Join-Path $root 'mode'), 'green')
            $output = & $fixtureGate -SkipTests *>&1
            $LASTEXITCODE | Should -Be 0 -Because ($output -join "`n")
            ($output -join "`n") | Should -Not -Match 'Starting lane c'
            Test-Path (Join-Path $root 'stamped') | Should -BeFalse
        }
    }

    It 'reports every quick failure and records NOT RUN without stamping or reading stale TRX' {
        $run = Invoke-FixtureGate -RedSteps 'Validate module definitions','Analyze PowerShell scripts'
        $run.Code | Should -Be 1
        $run.Record.failed_steps | Should -Be @('Validate module definitions','Analyze PowerShell scripts')
        $run.Record.steps[5].result | Should -Be 'PASS'
        foreach ($step in $run.Record.steps[6..12]) {
            $step.result | Should -Be 'NOT RUN'
            $step.duration_ms | Should -BeNullOrEmpty
            $run.Log | Should -Match "NOT RUN: $($step.name)"
        }
        $run.Record.test_status | Should -Be 'not-run'
        $run.Record.test_count | Should -BeNullOrEmpty
        $run.Record.build_duration_ms | Should -BeNullOrEmpty
        Test-Path (Join-Path $root 'stamped') | Should -BeFalse
    }

    It 'stops after a red component version check' {
        $run = Invoke-FixtureGate -RedSteps 'Validate component versions'
        $run.Code | Should -Be 1
        $run.Record.steps[6].result | Should -Be 'FAIL'
        @($run.Record.steps | Where-Object result -EQ 'NOT RUN').Count | Should -Be 6
    }

    It 'continues all steps on request and keeps telemetry fields and the red verdict' {
        $run = Invoke-FixtureGate -RedSteps 'Validate module definitions','Validate component versions' -ContinueAll
        $run.Code | Should -Be 1
        $run.Record.status | Should -Be 'fail'
        $run.Record.steps.Count | Should -Be 13
        $run.Record.steps[-1].name | Should -Be 'Tests'
        $run.Record.steps[-1].result | Should -Be 'PASS'
        foreach ($step in $run.Record.steps) {
            $step.duration_ms | Should -BeGreaterOrEqual 0
        }
        foreach ($field in 'schema_version','timestamp_utc','repo','commit_sha','shell_version','duration_ms','build_duration_ms','test_status','test_count','test_skip_reason','suites') {
            $run.Record.PSObject.Properties.Name | Should -Contain $field
        }
    }

    It 'fails the gate for a red discovered JavaScript test' {
        [IO.File]::WriteAllText($js, "require('node:test')('red', () => { throw Error('red'); });")
        $run = Invoke-FixtureGate
        $run.Code | Should -Be 1
        $run.Record.failed_steps | Should -Contain 'JavaScript tests'
        $run.Log | Should -Match 'not ok 1'
    }

    It 'rejects zero discovered files' {
        Remove-Item -LiteralPath $js
        { & $runner -Suite Node } | Should -Throw '*No JavaScript tests found*'
    }

    It 'rejects zero executed tests' {
        [IO.File]::WriteAllText($js, '')
        { & $runner -Suite Node } | Should -Throw '*at least one executed*'
    }

    It 'explains a missing node executable' {
        $savedPath = $env:PATH
        try {
            $env:PATH = $root
            { & $runner -Suite Node } | Should -Throw '*require node on PATH*'
        }
        finally { $env:PATH = $savedPath }
    }
}
