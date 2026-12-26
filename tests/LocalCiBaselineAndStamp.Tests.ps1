# Pester assertions are supplied by the repository's pinned module.
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Pester 6 assertions are provided by the pinned module.')]
param()

# Runs the real scripts/local-ci.ps1 in a throwaway git repository whose gate
# steps are stubs, so only the baseline resolution and the stamping are measured.
Describe 'Local CI baseline and gate stamp' {
    BeforeAll {
        $source = Split-Path -Parent $PSScriptRoot

        # The gate script resolves these before the native executables.
        function python { }
        function dotnet {
            $logger = [Array]::IndexOf($args, '--logger')
            if ($logger -lt 0) { return }
            $trxName = ([string]$args[$logger + 1]).Split('=')[1]
            $resultsDirectory = [string]$args[[Array]::IndexOf($args, '--results-directory') + 1]
            [System.IO.File]::WriteAllText((Join-Path $resultsDirectory $trxName), '<TestRun><ResultSummary><Counters total="1" executed="1" passed="1" failed="0" /></ResultSummary></TestRun>')
        }

        function Invoke-FixtureGit {
            param(
                [Parameter(Mandatory = $true)][string]$Root,
                [Parameter(Mandatory = $true)][string[]]$GitArguments
            )
            $previousErrorActionPreference = $ErrorActionPreference
            $ErrorActionPreference = 'Continue'
            try {
                $output = & git -C $Root @GitArguments 2>$null
                if ($LASTEXITCODE -ne 0) { throw "git $($GitArguments -join ' ') failed." }
            }
            finally {
                $ErrorActionPreference = $previousErrorActionPreference
            }
            return ($output | Out-String).Trim()
        }

        function Add-FixtureCommit {
            param(
                [Parameter(Mandatory = $true)][string]$Root,
                [Parameter(Mandatory = $true)][string]$Content
            )
            [System.IO.File]::WriteAllText((Join-Path $Root 'content.txt'), $Content)
            $null = Invoke-FixtureGit -Root $Root -GitArguments @('add', '-A')
            $null = Invoke-FixtureGit -Root $Root -GitArguments @('commit', '--quiet', '-m', $Content)
            return (Invoke-FixtureGit -Root $Root -GitArguments @('rev-parse', 'HEAD'))
        }

        function New-LocalCiFixture {
            # MidRunScript becomes the body of a gate step, so it executes while
            # the gate is running with the repository as current location.
            param([string]$MidRunScript = '# stub')

            $root = Join-Path $TestDrive ([Guid]::NewGuid().ToString('N'))
            $omp = Join-Path $root 'scripts\omp'
            $null = New-Item -ItemType Directory -Path $omp -Force
            Copy-Item -LiteralPath (Join-Path $source 'scripts\local-ci.ps1') -Destination (Join-Path $root 'scripts\local-ci.ps1')
            Copy-Item -LiteralPath (Join-Path $source 'scripts\omp\local-ci-gate-cache.ps1') -Destination $omp
            [IO.File]::WriteAllText((Join-Path $root 'scripts/test-github-findings-source.ps1'), 'param([string]$Suite)')
            foreach ($name in @(
                'validate-module-definitions', 'Test-ModuleSqlGuards', 'validate-webshared-contracts',
                'validate-shared-file-propagation', 'run-script-analyzer', 'test-deterministic-publish',
                'assert-tests-executed'
            )) {
                [System.IO.File]::WriteAllText((Join-Path $omp "$name.ps1"), '# stub')
            }
            [System.IO.File]::WriteAllText((Join-Path $omp 'validate-component-versions.ps1'), @'
param([string]$BaseCommit)
[System.IO.File]::WriteAllText((Join-Path $PSScriptRoot '..\..\TestResults\baseline.txt'), $BaseCommit)
'@)
            [System.IO.File]::WriteAllText((Join-Path $omp 'run-script-tests.ps1'), $MidRunScript)

            # The gate refuses to run without every project file it lists.
            $gateText = [System.IO.File]::ReadAllText((Join-Path $source 'scripts\local-ci.ps1'))
            foreach ($match in [regex]::Matches($gateText, "'(OpenModulePlatform\.[A-Za-z0-9.]+\.Tests)'")) {
                $project = $match.Groups[1].Value
                $null = New-Item -ItemType File -Path (Join-Path $root "$project\$project.csproj") -Force
            }
            [System.IO.File]::WriteAllText((Join-Path $root '.gitignore'), "TestResults/`n")

            $null = Invoke-FixtureGit -Root $root -GitArguments @('init', '--quiet')
            $null = Invoke-FixtureGit -Root $root -GitArguments @('symbolic-ref', 'HEAD', 'refs/heads/main')
            foreach ($setting in @(
                @('user.email', 'local-ci-test@example.com'), @('user.name', 'Local CI Test'),
                @('commit.gpgsign', 'false'), @('core.autocrlf', 'false')
            )) {
                $null = Invoke-FixtureGit -Root $root -GitArguments @('config', $setting[0], $setting[1])
            }
            $null = Add-FixtureCommit -Root $root -Content 'root'
            return $root
        }

        function Get-FixtureBaseline {
            param([Parameter(Mandatory = $true)][string]$Root)
            & (Join-Path $Root 'scripts\local-ci.ps1') -SkipTests | Out-Null
            $LASTEXITCODE | Should -Be 0
            return [System.IO.File]::ReadAllText((Join-Path $Root 'TestResults\baseline.txt'))
        }

        function Get-FixtureStampCount {
            param([Parameter(Mandatory = $true)][string]$Root)
            & (Join-Path $Root 'scripts\local-ci.ps1') | Out-Null
            $LASTEXITCODE | Should -Be 0
            $stampDirectory = Join-Path $Root '.git\local-ci-pass'
            if (-not (Test-Path -LiteralPath $stampDirectory)) { return 0 }
            return @(Get-ChildItem -LiteralPath $stampDirectory -File).Count
        }
    }

    BeforeEach {
        $savedOffload = $env:LOCAL_CI_OFFLOAD
        $env:LOCAL_CI_OFFLOAD = $null
    }
    AfterEach {
        $env:LOCAL_CI_OFFLOAD = $savedOffload
    }

    Context 'baseline of a branch without a usable upstream' {
        It 'covers every commit since the branch left origin/main' {
            $root = New-LocalCiFixture
            $branchPoint = Add-FixtureCommit -Root $root -Content 'published'
            $null = Invoke-FixtureGit -Root $root -GitArguments @('update-ref', 'refs/remotes/origin/main', $branchPoint)
            $null = Invoke-FixtureGit -Root $root -GitArguments @('checkout', '--quiet', '-b', 'feature')
            foreach ($content in @('one', 'two', 'three')) {
                $null = Add-FixtureCommit -Root $root -Content $content
            }

            Get-FixtureBaseline -Root $root | Should -BeExactly $branchPoint
        }

        It 'uses the branch point when origin/main has moved on' {
            $root = New-LocalCiFixture
            $branchPoint = Add-FixtureCommit -Root $root -Content 'published'
            $null = Invoke-FixtureGit -Root $root -GitArguments @('branch', 'feature')
            $newMain = Add-FixtureCommit -Root $root -Content 'later main'
            $null = Invoke-FixtureGit -Root $root -GitArguments @('update-ref', 'refs/remotes/origin/main', $newMain)
            $null = Invoke-FixtureGit -Root $root -GitArguments @('checkout', '--quiet', 'feature')
            foreach ($content in @('one', 'two')) {
                $null = Add-FixtureCommit -Root $root -Content $content
            }

            Get-FixtureBaseline -Root $root | Should -BeExactly $branchPoint
        }

        It 'uses the branch point when the configured upstream is gone' {
            $root = New-LocalCiFixture
            $branchPoint = Add-FixtureCommit -Root $root -Content 'published'
            $null = Invoke-FixtureGit -Root $root -GitArguments @('update-ref', 'refs/remotes/origin/main', $branchPoint)
            $null = Invoke-FixtureGit -Root $root -GitArguments @('checkout', '--quiet', '-b', 'feature')
            foreach ($setting in @(
                @('remote.origin.url', 'unused'),
                @('remote.origin.fetch', '+refs/heads/*:refs/remotes/origin/*'),
                @('branch.feature.remote', 'origin'),
                @('branch.feature.merge', 'refs/heads/feature')
            )) {
                $null = Invoke-FixtureGit -Root $root -GitArguments @('config', $setting[0], $setting[1])
            }
            foreach ($content in @('one', 'two')) {
                $null = Add-FixtureCommit -Root $root -Content $content
            }

            Get-FixtureBaseline -Root $root | Should -BeExactly $branchPoint
        }

        It 'falls back to the parent of HEAD when HEAD is origin/main' {
            $root = New-LocalCiFixture
            $parent = Invoke-FixtureGit -Root $root -GitArguments @('rev-parse', 'HEAD')
            $published = Add-FixtureCommit -Root $root -Content 'published'
            $null = Invoke-FixtureGit -Root $root -GitArguments @('update-ref', 'refs/remotes/origin/main', $published)

            Get-FixtureBaseline -Root $root | Should -BeExactly $parent
        }

        It 'falls back to the parent of HEAD when there is no origin/main' {
            $root = New-LocalCiFixture
            $parent = Add-FixtureCommit -Root $root -Content 'one'
            $null = Add-FixtureCommit -Root $root -Content 'two'

            Get-FixtureBaseline -Root $root | Should -BeExactly $parent
        }
    }

    Context 'gate stamp' {
        BeforeAll {
            $commitDuringRun = @'
[System.IO.File]::WriteAllText((Join-Path $PSScriptRoot '..\..\content.txt'), 'changed during the run')
git commit --quiet -a -m 'commit during the run'
'@
        }

        It 'stamps a green run of an unchanged clean tree' {
            $root = New-LocalCiFixture
            $null = Add-FixtureCommit -Root $root -Content 'one'

            Get-FixtureStampCount -Root $root | Should -Be 1
        }

        It 'does not stamp when a commit moved HEAD during the run' {
            $root = New-LocalCiFixture -MidRunScript $commitDuringRun
            $before = Add-FixtureCommit -Root $root -Content 'one'

            Get-FixtureStampCount -Root $root | Should -Be 0
            Invoke-FixtureGit -Root $root -GitArguments @('rev-parse', 'HEAD^') | Should -BeExactly $before
        }

        It 'does not stamp when uncommitted edits were committed during the run' {
            $root = New-LocalCiFixture -MidRunScript "git commit --quiet -a -m 'commit during the run'"
            $before = Add-FixtureCommit -Root $root -Content 'one'
            [System.IO.File]::WriteAllText((Join-Path $root 'content.txt'), 'edited before the run')

            Get-FixtureStampCount -Root $root | Should -Be 0
            Invoke-FixtureGit -Root $root -GitArguments @('rev-parse', 'HEAD^') | Should -BeExactly $before
        }
    }
}
