[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Assertions use the repository-pinned Pester 6.1.0 module.')]
param()

Describe 'Version bump checks follow single files linked from outside the project' {
    BeforeAll {
        . (Join-Path $PSScriptRoot 'Validate-ComponentVersions.TestHelpers.ps1')
        $script:baseTemplate = New-ValidatorBaseTemplate
        $script:cascadeTemplate = New-ValidatorCascadeTemplate -SharedProjectItems "  <ItemGroup>`r`n    <Compile Include=`"..\linked\Linked.cs`" Link=`"Linked.cs`" />`r`n  </ItemGroup>`r`n"

        function New-ProjectText {
            param([Parameter(Mandatory = $true)][string]$Item)
            return "<Project Sdk=`"Microsoft.NET.Sdk`">`r`n  <ItemGroup>`r`n    $Item`r`n  </ItemGroup>`r`n</Project>`r`n"
        }

        function Get-HeadCommit {
            param([Parameter(Mandatory = $true)][string]$RootPath)
            return (& git -C $RootPath rev-parse HEAD).Trim()
        }
    }

    BeforeEach {
        $script:repoRoot = Join-Path ([System.IO.Path]::GetTempPath()) ([Guid]::NewGuid().ToString('N'))
        $script:linkedPath = Join-Path $script:repoRoot 'linked\Linked.cs'
    }

    AfterEach {
        Remove-TemporaryTestRepository -RootPath $script:repoRoot
    }

    AfterAll {
        Remove-ValidatorTemplate -Template $script:baseTemplate
        Remove-ValidatorTemplate -Template $script:cascadeTemplate
    }

    It 'Requires a bump of the component that links the changed file: <Include>' -ForEach @(
        @{ Include = '..\linked\Linked.cs' }
        @{ Include = '..\linked\Link*.cs' }
    ) {
        $validatorPath = Copy-ValidatorBaseRepo -Template $script:baseTemplate -RootPath $script:repoRoot
        [System.IO.File]::WriteAllText(
            (Join-Path $script:repoRoot 'TestApp\TestApp.csproj'),
            (New-ProjectText -Item "<Compile Include=`"$Include`" Link=`"Linked.cs`" />"))
        Write-AndCommitTestFile -RootPath $script:repoRoot -Path $script:linkedPath -Content 'class Linked { }'
        $baseCommit = Get-HeadCommit -RootPath $script:repoRoot

        $unchanged = Invoke-ValidatorWithOutput -ValidatorPath $validatorPath -BaseCommit $baseCommit
        $unchanged.ExitCode | Should -Be 0

        Write-AndCommitTestFile -RootPath $script:repoRoot -Path $script:linkedPath -Content 'class Linked { int x; }'
        $result = Invoke-ValidatorWithOutput -ValidatorPath $validatorPath -BaseCommit $baseCommit

        $result.ExitCode | Should -Not -Be 0
        $result.Output | Should -Match "Component 'test_app' project files changed since .* were not bumped \(LOCKSTEP\)"
    }

    It 'Requires a bump for linked Markdown but not for Markdown in the project folder' {
        $validatorPath = Copy-ValidatorBaseRepo -Template $script:baseTemplate -RootPath $script:repoRoot
        $guidePath = Join-Path $script:repoRoot 'linked\Guide.md'
        [System.IO.File]::WriteAllText(
            (Join-Path $script:repoRoot 'TestApp\TestApp.csproj'),
            (New-ProjectText -Item '<Content Include="..\linked\Guide.md" Link="wwwroot\Guide.md" />'))
        Write-AndCommitTestFile -RootPath $script:repoRoot -Path $guidePath -Content 'Guide'
        $baseCommit = Get-HeadCommit -RootPath $script:repoRoot

        Write-AndCommitTestFile -RootPath $script:repoRoot -Path (Join-Path $script:repoRoot 'TestApp\README.md') -Content 'Notes'
        (Invoke-ValidatorWithOutput -ValidatorPath $validatorPath -BaseCommit $baseCommit).ExitCode | Should -Be 0

        Write-AndCommitTestFile -RootPath $script:repoRoot -Path $guidePath -Content 'Changed guide'
        $result = Invoke-ValidatorWithOutput -ValidatorPath $validatorPath -BaseCommit $baseCommit

        $result.ExitCode | Should -Not -Be 0
        $result.Output | Should -Match "Component 'test_app' project files changed since .* were not bumped \(LOCKSTEP\)"
    }

    It 'Requires no bump when a file next to the linked one changed' {
        $validatorPath = Copy-ValidatorBaseRepo -Template $script:baseTemplate -RootPath $script:repoRoot
        [System.IO.File]::WriteAllText(
            (Join-Path $script:repoRoot 'TestApp\TestApp.csproj'),
            (New-ProjectText -Item '<Compile Include="..\linked\Linked.cs" Link="Linked.cs" />'))
        Write-AndCommitTestFile -RootPath $script:repoRoot -Path $script:linkedPath -Content 'class Linked { }'
        $baseCommit = Get-HeadCommit -RootPath $script:repoRoot
        Write-AndCommitTestFile -RootPath $script:repoRoot -Path (Join-Path $script:repoRoot 'linked\Other.cs') -Content 'class Other { }'

        $result = Invoke-ValidatorWithOutput -ValidatorPath $validatorPath -BaseCommit $baseCommit

        $result.ExitCode | Should -Be 0
    }

    It 'Requires a consumer bump when a file linked by a shared project changed' {
        $repo = Copy-ValidatorCascadeRepo -Template $script:cascadeTemplate -RootPath $script:repoRoot
        Write-AndCommitTestFile -RootPath $script:repoRoot -Path $script:linkedPath -Content 'class Linked { }'
        $baseCommit = Get-HeadCommit -RootPath $script:repoRoot
        Write-AndCommitTestFile -RootPath $script:repoRoot -Path $script:linkedPath -Content 'class Linked { int x; }'

        $result = Invoke-ValidatorWithOutput -ValidatorPath $repo.ValidatorPath -BaseCommit $baseCommit

        $result.ExitCode | Should -Not -Be 0
        $result.Output | Should -Match "'SharedLib/SharedLib\.csproj' changed but the following consumers were not bumped: test_app"
    }

    It 'Requires a bump when a file linked by a referenced project changed' {
        $validatorPath = Copy-ValidatorBaseRepo -Template $script:baseTemplate -RootPath $script:repoRoot
        $null = New-Item -ItemType Directory -Path (Join-Path $script:repoRoot 'Library') -Force
        [System.IO.File]::WriteAllText(
            (Join-Path $script:repoRoot 'Library\Library.csproj'),
            (New-ProjectText -Item '<Compile Include="..\linked\Linked.cs" Link="Linked.cs" />'))
        [System.IO.File]::WriteAllText(
            (Join-Path $script:repoRoot 'TestApp\TestApp.csproj'),
            (New-ProjectText -Item '<ProjectReference Include="..\Library\Library.csproj" />'))
        Write-AndCommitTestFile -RootPath $script:repoRoot -Path $script:linkedPath -Content 'class Linked { }'
        $baseCommit = Get-HeadCommit -RootPath $script:repoRoot
        Write-AndCommitTestFile -RootPath $script:repoRoot -Path $script:linkedPath -Content 'class Linked { int x; }'

        $result = Invoke-ValidatorWithOutput -ValidatorPath $validatorPath -BaseCommit $baseCommit

        $result.ExitCode | Should -Not -Be 0
        $result.Output | Should -Match "Component 'test_app' references changed project\(s\) \(Library\)"
    }
}

Describe 'Check 16 reports embedded SQL without usable content' {
    BeforeAll {
        . (Join-Path $PSScriptRoot 'Validate-ComponentVersions.TestHelpers.ps1')
        $script:baseTemplate = New-ValidatorBaseTemplate
    }

    AfterAll {
        Remove-ValidatorTemplate -Template $script:baseTemplate
    }

    It 'Calls <Case> content stale instead of stopping the validation' -ForEach @(
        @{ Case = 'empty'; Content = '' }
        @{ Case = 'undecodable'; Content = 'not base64!' }
    ) {
        $repoRoot = Join-Path ([System.IO.Path]::GetTempPath()) ([Guid]::NewGuid().ToString('N'))
        try {
            $validatorPath = Copy-ValidatorBaseRepo -Template $script:baseTemplate -RootPath $repoRoot
            $definitionPath = Join-Path $repoRoot 'TestModule\test.module-definition.json'
            $definition = [System.IO.File]::ReadAllText($definitionPath) | ConvertFrom-Json
            $definition.sqlScripts = @(
                [pscustomobject]@{
                    key = 'init'
                    path = 'TestModule/sql/init.sql'
                    contentEncoding = 'base64-utf8'
                    content = $Content
                    sha256 = ''
                }
            )
            [System.IO.File]::WriteAllText($definitionPath, ($definition | ConvertTo-Json -Depth 10))

            $result = Invoke-ValidatorWithOutput -ValidatorPath $validatorPath

            $result.ExitCode | Should -Not -Be 0
            $result.Output | Should -Match "Embedded SQL for script 'init' .* is stale"
        }
        finally {
            Remove-TemporaryTestRepository -RootPath $repoRoot
        }
    }
}
