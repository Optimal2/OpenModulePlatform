# Pester assertions are supplied by the repository's pinned module.
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Pester 6 assertions are provided by the pinned module.')]
param()

Describe 'Component version helpers and git warnings' {
    BeforeAll {
        . (Join-Path (Split-Path -Parent $PSScriptRoot) 'scripts\omp\validate-component-versions.helpers.ps1')

        $root = Join-Path $TestDrive 'repository'
        $null = New-Item -ItemType Directory -Path $root
        foreach ($name in 'first.txt', 'second.txt') {
            [IO.File]::WriteAllText((Join-Path $root $name), "one`ntwo`n")
        }
        foreach ($arguments in @(
                @('init', '--quiet'),
                @('config', 'user.name', 'Fixture'),
                @('config', 'user.email', 'fixture@example.local'),
                @('config', 'commit.gpgsign', 'false'),
                @('config', 'core.autocrlf', 'false'),
                @('config', 'core.safecrlf', 'false'),
                @('add', '--all'),
                @('commit', '--quiet', '-m', 'baseline'),
                @('config', 'core.autocrlf', 'true'),
                @('config', 'core.safecrlf', 'warn'))) {
            $answer = Invoke-GitCapture -Arguments (@('-C', $root) + $arguments)
            if ($answer.ExitCode -ne 0) { throw "git $($arguments -join ' ') failed." }
        }
    }

    BeforeEach {
        foreach ($name in 'first.txt', 'second.txt') {
            [IO.File]::WriteAllText((Join-Path $root $name), "one`ntwo`n")
        }
        $errors = [System.Collections.Generic.List[string]]::new()
    }

    It 'keeps a line-ending warning out of the answer' {
        [IO.File]::WriteAllText((Join-Path $root 'first.txt'), "one`nchanged`n")

        $answer = Invoke-GitCapture -Arguments @('-C', $root, 'diff', '--name-only', 'HEAD')

        $answer.ExitCode | Should -Be 0
        @($answer.Lines) | Should -Be @('first.txt')
        $answer.Text | Should -BeExactly 'first.txt'
        $answer.ErrorText | Should -Match 'first\.txt.*LF'
    }

    It 'lists only files that changed' {
        [IO.File]::WriteAllText((Join-Path $root 'first.txt'), "one`nchanged`n")

        $changed = Get-GitChangedFiles -RepositoryRoot $root -BaseRef 'HEAD' -Path '' -Errors $errors -CheckDescription 'Check'

        $errors.Count | Should -Be 0
        $changed | Should -BeExactly 'first.txt'
    }

    It 'finds no change when git only warns about line endings' {
        # The same text with a newer timestamp: git reads the file again and warns, but nothing changed.
        [IO.File]::SetLastWriteTimeUtc((Join-Path $root 'first.txt'), [DateTime]::UtcNow.AddMinutes(5))

        $changed = Get-GitChangedFiles -RepositoryRoot $root -BaseRef 'HEAD' -Path '' -Errors $errors -CheckDescription 'Check'

        $errors.Count | Should -Be 0
        $changed | Should -BeNullOrEmpty
    }

    It 'still shows what git said when a question fails' {
        $changed = Get-GitChangedFiles -RepositoryRoot $root -BaseRef 'no-such-ref' -Path '' -Errors $errors -CheckDescription 'Check'

        $changed | Should -BeNullOrEmpty
        $errors.Count | Should -Be 1
        $errors[0] | Should -Match 'exited with 128\. fatal: .*no-such-ref'
    }
}
