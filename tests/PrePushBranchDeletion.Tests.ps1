# Pester assertions are supplied by the repository's pinned module.
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Pester 6 assertions are provided by the pinned module.')]
param()

Describe 'Pre-push hook skips pure branch deletions' {
    BeforeAll {
        $script:HookPath = (Join-Path $PSScriptRoot '..\.githooks\pre-push.ps1')
        $script:GateCacheSource = (Join-Path $PSScriptRoot '..\scripts\omp\local-ci-gate-cache.ps1')
        $script:Zero40 = ('0' * 40)
        $script:Zero64 = ('0' * 64)

        function New-PrePushFixture {
            <#
            .SYNOPSIS
            Builds a throwaway git repository whose scripts/local-ci.ps1 is a
            stub that records that it ran and exits with a chosen code. The
            real hook file is executed with this repository as cwd, so the
            hook resolves it as the pushed work tree. Nothing here pushes to
            a real remote or removes a real remote branch: git is only used
            to init, configure, commit and rev-parse the fixture.
            #>
            param([Parameter(Mandatory = $true)][string]$Base)

            $root = Join-Path $Base ([Guid]::NewGuid().ToString('N'))
            $null = New-Item -ItemType Directory -Path (Join-Path $root 'scripts\omp') -Force

            $stub = @'
param([switch]$IncludeUi)
$marker = $env:OMP_TEST_PREPUSH_GATE_MARKER
if (-not [string]::IsNullOrEmpty($marker)) {
    [System.IO.File]::WriteAllText($marker, 'gate ran')
}
$code = 0
$raw = $env:OMP_TEST_PREPUSH_GATE_EXIT
if (-not [string]::IsNullOrEmpty($raw)) {
    $parsed = 0
    if ([int]::TryParse($raw, [ref]$parsed)) { $code = $parsed }
}
exit $code
'@
            [System.IO.File]::WriteAllText((Join-Path $root 'scripts\local-ci.ps1'), $stub)
            Copy-Item -LiteralPath $script:GateCacheSource -Destination (Join-Path $root 'scripts\omp\local-ci-gate-cache.ps1')

            $previousErrorActionPreference = $ErrorActionPreference
            $ErrorActionPreference = 'Continue'
            try {
                & git -C $root init --quiet 2>$null
                if ($LASTEXITCODE -ne 0) { throw 'git init failed.' }
                & git -C $root config user.email 'pre-push-test@example.com' 2>$null
                if ($LASTEXITCODE -ne 0) { throw 'git config user.email failed.' }
                & git -C $root config user.name 'Pre-Push Test' 2>$null
                if ($LASTEXITCODE -ne 0) { throw 'git config user.name failed.' }
                & git -C $root config commit.gpgsign false 2>$null
                [System.IO.File]::WriteAllText((Join-Path $root 'fixture.txt'), 'fixture')
                & git -C $root add -A 2>$null
                if ($LASTEXITCODE -ne 0) { throw 'git add failed.' }
                & git -C $root commit --quiet -m fixture 2>$null
                if ($LASTEXITCODE -ne 0) { throw 'git commit failed.' }
                $sha = ((& git -C $root rev-parse HEAD 2>$null | Out-String).Trim())
                if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($sha)) { throw 'git rev-parse HEAD failed.' }
            }
            finally {
                $ErrorActionPreference = $previousErrorActionPreference
            }

            return [pscustomobject]@{ Root = $root; CommitSha = $sha }
        }

        function Invoke-PrePushHook {
            <#
            .SYNOPSIS
            Runs the real pre-push hook in a child powershell.exe process --
            the runtime the .githooks/pre-push wrapper uses -- with the given
            ref lines on the child's standard input, and returns exit code
            plus combined output. Standard input is always redirected, so an
            empty line list reaches the hook as empty input instead of
            blocking on a console.
            #>
            param(
                [Parameter(Mandatory = $true)][string]$FixtureRoot,
                [string[]]$RefLines = @()
            )

            $psi = New-Object System.Diagnostics.ProcessStartInfo
            $psi.FileName = 'powershell.exe'
            $psi.Arguments = '-NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File "' + $script:HookPath + '"'
            $psi.WorkingDirectory = $FixtureRoot
            $psi.UseShellExecute = $false
            $psi.RedirectStandardInput = $true
            $psi.RedirectStandardOutput = $true
            $psi.RedirectStandardError = $true
            $psi.CreateNoWindow = $true
            $proc = [System.Diagnostics.Process]::Start($psi)
            try {
                $stdinText = ($RefLines -join "`r`n")
                if ($RefLines.Count -gt 0) { $stdinText += "`r`n" }
                $proc.StandardInput.Write($stdinText)
                $proc.StandardInput.Close()
                $stdout = $proc.StandardOutput.ReadToEnd()
                $stderr = $proc.StandardError.ReadToEnd()
                if (-not $proc.WaitForExit(120000)) { throw 'The pre-push hook did not exit within 120 seconds.' }
                $exitCode = $proc.ExitCode
                $output = ($stdout + $stderr)
            }
            finally {
                if (-not $proc.HasExited) { $proc.Kill() }
                $proc.Dispose()
            }

            return [pscustomobject]@{ ExitCode = $exitCode; Output = $output }
        }

        function New-PrePushMarker {
            param([Parameter(Mandatory = $true)][string]$Base)

            $path = Join-Path $Base ('gate-marker-' + [Guid]::NewGuid().ToString('N') + '.txt')
            if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Force }

            return $path
        }
    }

    AfterEach {
        foreach ($name in @('OMP_TEST_PREPUSH_GATE_MARKER', 'OMP_TEST_PREPUSH_GATE_EXIT', 'OMP_GATE_NOCACHE')) {
            if (Test-Path "Env:$name") { Remove-Item "Env:$name" }
        }
    }

    It 'skips the gate for a push that only deletes one branch' {
        $fixture = New-PrePushFixture -Base $TestDrive
        $env:OMP_TEST_PREPUSH_GATE_MARKER = New-PrePushMarker -Base $TestDrive
        $env:OMP_TEST_PREPUSH_GATE_EXIT = '0'

        $result = Invoke-PrePushHook -FixtureRoot $fixture.Root -RefLines @("refs/heads/old-feature $script:Zero40 refs/heads/old-feature $($fixture.CommitSha)")

        $result.ExitCode | Should -Be 0
        $result.Output | Should -Match 'deletes remote refs only'
        Test-Path -LiteralPath $env:OMP_TEST_PREPUSH_GATE_MARKER | Should -BeFalse
    }

    It 'skips the gate for a push that deletes several branches at once' {
        $fixture = New-PrePushFixture -Base $TestDrive
        $env:OMP_TEST_PREPUSH_GATE_MARKER = New-PrePushMarker -Base $TestDrive
        $env:OMP_TEST_PREPUSH_GATE_EXIT = '0'

        $result = Invoke-PrePushHook -FixtureRoot $fixture.Root -RefLines @(
            "refs/heads/old-one $script:Zero40 refs/heads/old-one $($fixture.CommitSha)",
            "refs/heads/old-two $script:Zero40 refs/heads/old-two $($fixture.CommitSha)"
        )

        $result.ExitCode | Should -Be 0
        $result.Output | Should -Match 'deletes remote refs only'
        Test-Path -LiteralPath $env:OMP_TEST_PREPUSH_GATE_MARKER | Should -BeFalse
    }

    It 'skips the gate for a 64-character zero-sha deletion' {
        $fixture = New-PrePushFixture -Base $TestDrive
        $env:OMP_TEST_PREPUSH_GATE_MARKER = New-PrePushMarker -Base $TestDrive
        $env:OMP_TEST_PREPUSH_GATE_EXIT = '0'

        $result = Invoke-PrePushHook -FixtureRoot $fixture.Root -RefLines @("refs/heads/old-feature $script:Zero64 refs/heads/old-feature $($fixture.CommitSha)")

        $result.ExitCode | Should -Be 0
        $result.Output | Should -Match 'deletes remote refs only'
        Test-Path -LiteralPath $env:OMP_TEST_PREPUSH_GATE_MARKER | Should -BeFalse
    }

    It 'still skips deletions when OMP_GATE_NOCACHE=1' {
        $fixture = New-PrePushFixture -Base $TestDrive
        $env:OMP_TEST_PREPUSH_GATE_MARKER = New-PrePushMarker -Base $TestDrive
        $env:OMP_TEST_PREPUSH_GATE_EXIT = '0'
        $env:OMP_GATE_NOCACHE = '1'

        $result = Invoke-PrePushHook -FixtureRoot $fixture.Root -RefLines @("refs/heads/old-feature $script:Zero40 refs/heads/old-feature $($fixture.CommitSha)")

        $result.ExitCode | Should -Be 0
        $result.Output | Should -Match 'deletes remote refs only'
        Test-Path -LiteralPath $env:OMP_TEST_PREPUSH_GATE_MARKER | Should -BeFalse
    }

    It 'runs the gate when a deletion rides along with a commit' {
        $fixture = New-PrePushFixture -Base $TestDrive
        $env:OMP_TEST_PREPUSH_GATE_MARKER = New-PrePushMarker -Base $TestDrive
        $env:OMP_TEST_PREPUSH_GATE_EXIT = '0'

        $result = Invoke-PrePushHook -FixtureRoot $fixture.Root -RefLines @(
            "refs/heads/old-feature $script:Zero40 refs/heads/old-feature $($fixture.CommitSha)",
            "refs/heads/feature $($fixture.CommitSha) refs/heads/feature $script:Zero40"
        )

        $result.ExitCode | Should -Be 0
        Test-Path -LiteralPath $env:OMP_TEST_PREPUSH_GATE_MARKER | Should -BeTrue
    }

    It 'runs the gate for a commit push' {
        $fixture = New-PrePushFixture -Base $TestDrive
        $env:OMP_TEST_PREPUSH_GATE_MARKER = New-PrePushMarker -Base $TestDrive
        $env:OMP_TEST_PREPUSH_GATE_EXIT = '0'

        $result = Invoke-PrePushHook -FixtureRoot $fixture.Root -RefLines @("refs/heads/feature $($fixture.CommitSha) refs/heads/feature $script:Zero40")

        $result.ExitCode | Should -Be 0
        Test-Path -LiteralPath $env:OMP_TEST_PREPUSH_GATE_MARKER | Should -BeTrue
    }

    It 'runs the gate for a tag push' {
        $fixture = New-PrePushFixture -Base $TestDrive
        $env:OMP_TEST_PREPUSH_GATE_MARKER = New-PrePushMarker -Base $TestDrive
        $env:OMP_TEST_PREPUSH_GATE_EXIT = '0'

        $result = Invoke-PrePushHook -FixtureRoot $fixture.Root -RefLines @("refs/tags/v1.0.0 $($fixture.CommitSha) refs/tags/v1.0.0 $script:Zero40")

        $result.ExitCode | Should -Be 0
        Test-Path -LiteralPath $env:OMP_TEST_PREPUSH_GATE_MARKER | Should -BeTrue
    }

    It 'runs the gate on empty input' {
        $fixture = New-PrePushFixture -Base $TestDrive
        $env:OMP_TEST_PREPUSH_GATE_MARKER = New-PrePushMarker -Base $TestDrive
        $env:OMP_TEST_PREPUSH_GATE_EXIT = '0'

        $result = Invoke-PrePushHook -FixtureRoot $fixture.Root -RefLines @()

        $result.ExitCode | Should -Be 0
        Test-Path -LiteralPath $env:OMP_TEST_PREPUSH_GATE_MARKER | Should -BeTrue
    }

    It 'runs the gate on a malformed line' {
        $fixture = New-PrePushFixture -Base $TestDrive
        $env:OMP_TEST_PREPUSH_GATE_MARKER = New-PrePushMarker -Base $TestDrive
        $env:OMP_TEST_PREPUSH_GATE_EXIT = '0'

        $result = Invoke-PrePushHook -FixtureRoot $fixture.Root -RefLines @('this is not a ref line at all')

        $result.ExitCode | Should -Be 0
        Test-Path -LiteralPath $env:OMP_TEST_PREPUSH_GATE_MARKER | Should -BeTrue
    }

    It 'blocks the push when the gate fails' {
        $fixture = New-PrePushFixture -Base $TestDrive
        $env:OMP_TEST_PREPUSH_GATE_MARKER = New-PrePushMarker -Base $TestDrive
        $env:OMP_TEST_PREPUSH_GATE_EXIT = '1'

        $result = Invoke-PrePushHook -FixtureRoot $fixture.Root -RefLines @("refs/heads/feature $($fixture.CommitSha) refs/heads/feature $script:Zero40")

        $result.ExitCode | Should -Not -Be 0
        $result.Output | Should -Match 'Push blocked'
        Test-Path -LiteralPath $env:OMP_TEST_PREPUSH_GATE_MARKER | Should -BeTrue
    }
}
