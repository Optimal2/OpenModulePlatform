# Pester assertions are supplied by the repository's pinned module.
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Pester 6 assertions are provided by the pinned module.')]
param()

# Each case accepts either a refusal (files untouched) or a corrected version; it only rejects a
# result that a host would refuse to import or would order wrongly.
Describe 'bump-version.ps1 with an explicit version' {
    BeforeAll {
        $script:BumpScript = Join-Path (Split-Path -Parent $PSScriptRoot) 'scripts\omp\bump-version.ps1'

        function Invoke-ExplicitBump {
            param(
                [Parameter(Mandatory = $true)][string]$DefinitionVersion,
                [Parameter(Mandatory = $true)][string]$Version
            )

            $root = Join-Path $TestDrive ([Guid]::NewGuid().ToString('N'))
            $null = New-Item -ItemType Directory -Path $root -Force
            $manifestPath = Join-Path $root 'omp-components.json'
            $definitionPath = Join-Path $root 'sample.module-definition.json'
            [System.IO.File]::WriteAllText($manifestPath, (@'
{
  "repositoryKey": "sample",
  "repositoryVersion": "0.1.13",
  "moduleDefinitions": [
    { "moduleKey": "sample", "definitionVersion": "DEFINITION", "path": "sample.module-definition.json" }
  ],
  "components": [
    { "componentKey": "sample-web", "moduleKey": "sample", "appKey": "sample_webapp", "version": "0.1.13" }
  ]
}
'@).Replace('DEFINITION', $DefinitionVersion))
            [System.IO.File]::WriteAllText($definitionPath, (@'
{
  "moduleKey": "sample",
  "definitionVersion": "DEFINITION",
  "compatibleArtifacts": [
    { "appKey": "sample_webapp", "minVersion": "0.1.0", "maxVersion": "0.1.13" }
  ]
}
'@).Replace('DEFINITION', $DefinitionVersion))

            # The script reports a refusal as an error record and an exit code; the files are the result.
            $null = & $script:BumpScript -RepositoryRoot $root -ComponentKey 'sample-web' -Version $Version -SkipRepositoryVersion 2>$null 6>$null

            $manifest = [System.IO.File]::ReadAllText($manifestPath) | ConvertFrom-Json
            $definition = [System.IO.File]::ReadAllText($definitionPath) | ConvertFrom-Json
            return [pscustomobject]@{
                Component = [version]$manifest.components[0].version
                ManifestDefinition = [version]$manifest.moduleDefinitions[0].definitionVersion
                Definition = [version]$definition.definitionVersion
                MaxVersion = [version]$definition.compatibleArtifacts[0].maxVersion
            }
        }
    }

    It 'Never lowers the version of a definition it selected by itself' {
        $result = Invoke-ExplicitBump -DefinitionVersion '0.1.15' -Version '0.1.14'
        ($result.Definition -ge [version]'0.1.15') | Should -BeTrue -Because "definitionVersion went from 0.1.15 to $($result.Definition)"
        $result.ManifestDefinition | Should -Be $result.Definition
    }

    It 'Never changes a definition without raising its version' {
        $result = Invoke-ExplicitBump -DefinitionVersion '0.1.14' -Version '0.1.14'
        $contentUnchanged = $result.MaxVersion -eq [version]'0.1.13'
        ($contentUnchanged -or $result.Definition -gt [version]'0.1.14') |
            Should -BeTrue -Because "maxVersion became $($result.MaxVersion) while definitionVersion stayed $($result.Definition)"
    }

    It 'Gives a definition it selected by itself a patch version, not the component version' {
        $result = Invoke-ExplicitBump -DefinitionVersion '0.1.13' -Version '0.2.0'
        $result.Component | Should -Be ([version]'0.2.0')
        $result.MaxVersion | Should -Be ([version]'0.2.0')
        $result.Definition | Should -Be ([version]'0.1.14')
        $result.ManifestDefinition | Should -Be $result.Definition
    }

    It 'Never lowers a component version' {
        $result = Invoke-ExplicitBump -DefinitionVersion '0.1.13' -Version '0.1.5'
        ($result.Component -ge [version]'0.1.13') | Should -BeTrue -Because "the component went from 0.1.13 to $($result.Component)"
    }
}
