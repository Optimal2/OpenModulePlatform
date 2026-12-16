# Pester assertions are supplied by the repository's pinned module.
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Pester 6 assertions are provided by the pinned module.')]
param()

Describe 'Local CI build isolation and termination evidence' {
    BeforeAll {
        $repositoryRoot = Split-Path -Parent $PSScriptRoot
        $localCi = [IO.File]::ReadAllText((Join-Path $repositoryRoot 'scripts/local-ci.ps1'))
        $moduleSqlGuard = [IO.File]::ReadAllText((Join-Path $repositoryRoot 'scripts/omp/Test-ModuleSqlGuards.ps1'))
    }

    It 'sets and restores node-reuse, shared-compilation and per-run diagnostics variables' {
        foreach ($assignment in @(
            "`$env:MSBUILDDISABLENODEREUSE = '1'",
            "`$env:UseSharedCompilation = 'false'",
            "`$env:MSBUILDDEBUGPATH = Join-Path `$localCiRunRoot 'msbuild-debug'"
        )) {
            $localCi.Contains($assignment) | Should -BeTrue
        }
        $finallyText = $localCi.Substring($localCi.LastIndexOf('finally {'))
        foreach ($restoration in @(
            "`$env:MSBUILDDISABLENODEREUSE = `$previousMSBuildDisableNodeReuse",
            "`$env:UseSharedCompilation = `$previousUseSharedCompilation",
            "`$env:MSBUILDDEBUGPATH = `$previousMSBuildDebugPath"
        )) {
            $finallyText.Contains($restoration) | Should -BeTrue
        }
        $localCi.Contains('MSBuild diagnostics:') | Should -BeTrue
    }

    It 'passes explicit isolation flags to every direct local-ci dotnet build or test' {
        $commands = @($localCi -split "\r?\n" | Where-Object { $_ -match '\bdotnet (build|test)\b' })
        $commands.Count | Should -Be 3
        foreach ($command in $commands) {
            $command.Contains('-nodeReuse:false') | Should -BeTrue
            $command.Contains('-p:UseSharedCompilation=false') | Should -BeTrue
        }
    }

    It 'passes explicit isolation flags to the standalone module SQL validator build' {
        $command = @($moduleSqlGuard -split "\r?\n" | Where-Object { $_ -match '& dotnet build\b' })
        $command.Count | Should -Be 1
        $command[0].Contains('-nodeReuse:false') | Should -BeTrue
        $command[0].Contains('-p:UseSharedCompilation=false') | Should -BeTrue
    }

    It 'persists the currently running step in a per-run marker' {
        . (Join-Path $repositoryRoot 'scripts/local-ci-telemetry.ps1')
        $runRoot = Join-Path $TestDrive 'running'
        Write-LocalCiRunMarker -RunDirectory $runRoot -RunId 'run-1' -Status 'running' -CurrentStep 'Build solution' -StepStatus 'running'
        $marker = Get-Content -LiteralPath (Join-Path $runRoot 'run.json') -Raw | ConvertFrom-Json
        $marker.run_id | Should -BeExactly 'run-1'
        $marker.status | Should -BeExactly 'running'
        $marker.current_step | Should -BeExactly 'Build solution'
        $marker.step_status | Should -BeExactly 'running'
        $null -eq $marker.exit_code | Should -BeTrue
        $localCi.Contains('Set-LocalCiRunState -Status ''running'' -StepStatus ''running''') | Should -BeTrue
        $localCi.Contains('$script:localCiCurrentStep = $Name') | Should -BeTrue
    }

    It 'atomically records the gate final exit code after a running marker' {
        . (Join-Path $repositoryRoot 'scripts/local-ci-telemetry.ps1')
        $runRoot = Join-Path $TestDrive 'completed'
        Write-LocalCiRunMarker -RunDirectory $runRoot -RunId 'run-2' -Status 'running' -CurrentStep 'Tests' -StepStatus 'running'
        Write-LocalCiRunMarker -RunDirectory $runRoot -RunId 'run-2' -Status 'failed' -CurrentStep 'Tests' -StepStatus 'failed' -ExitCode 1
        $markerPath = Join-Path $runRoot 'run.json'
        $marker = Get-Content -LiteralPath $markerPath -Raw | ConvertFrom-Json
        $marker.status | Should -BeExactly 'failed'
        $marker.current_step | Should -BeExactly 'Tests'
        $marker.step_status | Should -BeExactly 'failed'
        $marker.exit_code | Should -Be 1
        @([IO.Directory]::GetFiles($runRoot, '*.tmp')).Count | Should -Be 0
        $localCi.Contains('Set-LocalCiRunState -Status ''passed'' -StepStatus ''not-running'' -ExitCode 0') | Should -BeTrue
        $localCi.Contains('Set-LocalCiRunState -Status ''failed'' -StepStatus ''not-running'' -ExitCode 1') | Should -BeTrue
    }
}
