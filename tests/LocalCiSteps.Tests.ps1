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
