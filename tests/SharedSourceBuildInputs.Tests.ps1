[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Assertions use the repository-pinned Pester 6.1.0 module.')]
param()

Describe 'Shared source gate covers build inputs outside the project folder' {
    BeforeAll {
        . (Join-Path $PSScriptRoot 'Universal-Package-Provenance.TestHelpers.ps1')
        . $script:SourceProvenanceScript

        $script:template = New-ProvenanceRepo
        $files = [ordered]@{
            'SharedProject/SharedProject.csproj' = '<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><Compile Include="..\linked\Linked.cs" Link="Linked.cs" /><ProjectReference Include="..\Referenced\Referenced.csproj" /></ItemGroup></Project>'
            'SharedProject/Shared.cs' = 'class Shared { }'
            'Referenced/Referenced.csproj' = '<Project Sdk="Microsoft.NET.Sdk" />'
            'Referenced/Referenced.cs' = 'class Referenced { }'
            'linked/Linked.cs' = 'class Linked { }'
            'linked/Unrelated.cs' = 'class Unrelated { }'
            'build/Imported.targets' = '<Project />'
            'Directory.Build.targets' = '<Project><Import Project="$(MSBuildThisFileDirectory)build\Imported.targets" /></Project>'
            'Directory.Packages.props' = '<Project />'
        }
        foreach ($name in $files.Keys) {
            $path = Join-Path $script:template.Root $name
            $null = New-Item -ItemType Directory -Path (Split-Path -Parent $path) -Force
            [System.IO.File]::WriteAllText($path, $files[$name] + "`n")
        }
        $null = Invoke-ProvenanceGit -Root $script:template.Root -Arguments @('add', '-A')
        $null = Invoke-ProvenanceGit -Root $script:template.Root -Arguments @('commit', '-q', '-m', 'build inputs')

        function New-SharedSource {
            param([Parameter(Mandatory = $true)][string]$Root)
            return [pscustomobject]@{
                RepositoryKey = 'provenance-sibling'
                RepositoryRoot = $Root
                ProjectPaths = @('SharedProject')
            }
        }
    }

    BeforeEach {
        $script:repo = Copy-ProvenanceRepo -Template $script:template
    }

    AfterEach {
        Remove-ProvenanceRepo -Repo $script:repo
    }

    AfterAll {
        Remove-ProvenanceTemplate -Template $script:template
    }

    It 'Refuses an uncommitted <State> of <Path>' -ForEach @(
        @{ State = 'edit'; Path = 'SharedProject/Shared.cs' }
        @{ State = 'edit'; Path = 'linked/Linked.cs' }
        @{ State = 'edit'; Path = 'Referenced/Referenced.cs' }
        @{ State = 'edit'; Path = 'Directory.Packages.props' }
        @{ State = 'edit'; Path = 'build/Imported.targets' }
        @{ State = 'addition'; Path = 'Directory.Build.props' }
        @{ State = 'addition'; Path = 'global.json' }
    ) {
        [System.IO.File]::AppendAllText((Join-Path $script:repo.Root $Path), "`n")
        $shared = New-SharedSource -Root $script:repo.Root

        { Assert-OmpSharedSourcesClean -SharedSources @($shared) } | Should -Throw "*dirty source tree*$Path*"

        $allowed = @(Assert-OmpSharedSourcesClean -SharedSources @($shared) -AllowDirtySource)
        $allowed.Count | Should -Be 1
        $allowed[0].Dirty | Should -BeTrue
    }

    It 'Accepts a clean tree' {
        $result = @(Assert-OmpSharedSourcesClean -SharedSources @(New-SharedSource -Root $script:repo.Root))

        $result.Count | Should -Be 1
        $result[0].Dirty | Should -BeFalse
    }

    It 'Accepts uncommitted changes that the project does not build from' {
        [System.IO.File]::AppendAllText((Join-Path $script:repo.Root 'linked/Unrelated.cs'), "`n")
        [System.IO.File]::AppendAllText((Join-Path $script:repo.Root 'notes.txt'), "`n")
        [System.IO.File]::WriteAllText((Join-Path $script:repo.Root 'scratch.txt'), "untracked`n")

        $result = @(Assert-OmpSharedSourcesClean -SharedSources @(New-SharedSource -Root $script:repo.Root))

        $result[0].Dirty | Should -BeFalse
    }
}
