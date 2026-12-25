# Pester assertions are supplied by the repository's pinned module.
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Pester 6 assertions are provided by the pinned module.')]
param()

Describe 'CMD wrapper input guards' {
    BeforeAll {
        $sourcePath = Join-Path $PSScriptRoot '..\scripts\omp\test-cmd-wrappers.ps1'
        $tokens = $null
        $errors = $null
        $ast = [System.Management.Automation.Language.Parser]::ParseFile($sourcePath, [ref]$tokens, [ref]$errors)
        $errors.Count | Should -Be 0
        # Import declarations only; never run repository discovery or packaging.
        $neededVariables = @(
            'AsciiControlMaximum', 'AsciiDeleteCodePoint', 'CmdArgumentNeedsQuotingPattern',
            'ControlCharacterPattern', 'ControlCharacterReplacement', 'LineBreakPattern',
            'MaximumDiagnosticTextLength', 'TruncationIndicator'
        )
        foreach ($statement in $ast.EndBlock.Statements) {
            if ($statement -is [System.Management.Automation.Language.FunctionDefinitionAst]) {
                . ([scriptblock]::Create($statement.Extent.Text))
            }
            elseif ($statement -is [System.Management.Automation.Language.AssignmentStatementAst] -and
                $statement.Left.Extent.Text -match ('^\$(' + ($neededVariables -join '|') + ')$')) {
                . ([scriptblock]::Create($statement.Extent.Text))
            }
        }
        $script:isWindowsOS = [System.Runtime.InteropServices.RuntimeInformation]::IsOSPlatform(
            [System.Runtime.InteropServices.OSPlatform]::Windows)
    }

    It 'does not shadow the automatic $Matches variable when extracting a JSON parse location' {
        if (-not $script:isWindowsOS) {
            Set-ItResult -Skipped -Because 'the guard targets the Windows cmd.exe validation path'
            return
        }
        # The extraction must not assign to a variable named $matches, which
        # would hide the automatic $Matches populated by the -match operator.
        $shadowWrites = @($ast.FindAll({ param($node)
            $node -is [System.Management.Automation.Language.AssignmentStatementAst] -and
                $node.Left.Extent.Text -eq '$matches'
        }, $true))
        $shadowWrites.Count | Should -Be 0

        # The caller's $Matches survives the call and the location is extracted.
        'alpha-7' -match 'alpha-(?<digit>\d)' | Out-Null
        $before = @($Matches['digit'])
        $diagnostic = Get-JsonParseLocationDiagnostic -Exception (
            [System.Exception]::new('Unexpected token at line 12 position 5.'))
        $diagnostic | Should -Be 'Parser location: line: 12, position: 5.'
        @($Matches['digit']) | Should -Be $before
    }

    It 'rejects repository names that are not plain folder names' {
        if (-not $script:isWindowsOS) {
            Set-ItResult -Skipped -Because 'Windows folder-name rules are enforced'
            return
        }
        # The guard must exist: without it these calls fail as unknown commands.
        $guard = Get-Command Assert-SafeRepositoryName -CommandType Function -ErrorAction SilentlyContinue
        ($null -ne $guard) | Should -BeTrue

        { Assert-SafeRepositoryName -Name '..' } | Should -Throw '*traversal*'
        { Assert-SafeRepositoryName -Name '../other' } | Should -Throw '*traversal*'
        { Assert-SafeRepositoryName -Name 'a/b' } | Should -Throw '*separator*'
        { Assert-SafeRepositoryName -Name 'a\b' } | Should -Throw '*separator*'
        { Assert-SafeRepositoryName -Name 'C:repo' } | Should -Throw '*drive*'
        { Assert-SafeRepositoryName -Name '' } | Should -Throw '*empty*'
        { Assert-SafeRepositoryName -Name ' ' } | Should -Throw '*empty*'
        { Assert-SafeRepositoryName -Name '.' } | Should -Throw '*traversal*'
        { Assert-SafeRepositoryName -Name 'a|b' } | Should -Throw '*not allowed*'
        { Assert-SafeRepositoryName -Name 'OpenModulePlatform' } | Should -Not -Throw

        # The named-repository path must actually call the guard.
        $guardCalls = @($ast.FindAll({ param($node)
            $node -is [System.Management.Automation.Language.CommandAst] -and
                $node.GetCommandName() -eq 'Assert-SafeRepositoryName'
        }, $true))
        $guardCalls.Count | Should -Be 1
    }

    It 'rejects carets in text that becomes part of the cmd.exe command line' {
        if (-not $script:isWindowsOS) {
            Set-ItResult -Skipped -Because 'cmd.exe quoting rules are enforced'
            return
        }
        # Command-line text rejects carets; plain argument text (log paths)
        # still allows them.
        { Assert-SafeCmdCommandLineText -Name 'probe' -Value 'C:\out^dir' } | Should -Throw '*caret*'
        { Assert-SafeCmdArgumentText -Name 'probe' -Value 'C:\logs^ci' } | Should -Not -Throw

        # No caret escaping: the value is rejected, not rewritten.
        { ConvertTo-CmdArgument -Value 'a^b' } | Should -Throw '*caret*'
        ConvertTo-CmdArgument -Value 'plain' | Should -Be 'plain'
        ConvertTo-CmdArgument -Value 'a b' | Should -Be '"a b"'

        # OutputRoot and the wrapper path use the command-line check.
        $commandLineChecks = @($ast.FindAll({ param($node)
            $node -is [System.Management.Automation.Language.CommandAst] -and
                $node.GetCommandName() -eq 'Assert-SafeCmdCommandLineText'
        }, $true) | ForEach-Object { $_.Extent.Text })
        $commandLineChecks.Count | Should -Be 3
        (@($commandLineChecks | Where-Object { $_ -like "*'OutputRoot'*" })).Count | Should -Be 1
        (@($commandLineChecks | Where-Object { $_ -like "*'Command wrapper path'*" })).Count | Should -Be 1
        (@($commandLineChecks | Where-Object { $_ -like "*'cmd wrapper argument'*" })).Count | Should -Be 1

        # LogRoot stays on the argument check: log paths only reach redirection.
        $argumentChecks = @($ast.FindAll({ param($node)
            $node -is [System.Management.Automation.Language.CommandAst] -and
                $node.GetCommandName() -eq 'Assert-SafeCmdArgumentText'
        }, $true) | ForEach-Object { $_.Extent.Text })
        (@($argumentChecks | Where-Object { $_ -like "*'LogRoot'*" })).Count | Should -Be 1
    }
}
