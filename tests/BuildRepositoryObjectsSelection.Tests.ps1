# Pester 6's 'Should -Be/-Throw' parameters are provided by the pinned Pester
# module (6.1.0), not by the inbox Pester 3.4.0 profile the compatibility rule
# measures against; suppress for the whole file, not per assertion.
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Pester 6 dialect: parameters come from the pinned Pester module, not the inbox 3.4.0 profile.')]
param()

Describe 'build-repository-objects.ps1 component selection and package reuse' {
    BeforeAll {
        $repositoryRoot = Split-Path -Parent $PSScriptRoot
        $builderScript = Join-Path $repositoryRoot 'scripts\omp\build-repository-objects.ps1'
        $webPackage = 'fake_module__fake_app__web-app__fake-target__9.9.9.zip'
        $otherPackage = 'fake_module__other_app__web-app__other-target__9.9.9.zip'

        function New-FakeArtifactPackage {
            param([Parameter(Mandatory = $true)][string]$ZipPath)

            $packageRoot = Join-Path $TestDrive ('package-' + [Guid]::NewGuid().ToString('N'))
            $null = New-Item -ItemType Directory -Path $packageRoot -Force
            $null = New-Item -ItemType Directory -Path (Split-Path -Parent $ZipPath) -Force
            [System.IO.File]::WriteAllText((Join-Path $packageRoot 'omp-artifact-package.json'), '{"formatVersion":1}')
            Compress-Archive -Path (Join-Path $packageRoot '*') -DestinationPath $ZipPath -Force
        }
    }

    BeforeEach {
        $workRoot = Join-Path $TestDrive ([Guid]::NewGuid().ToString('N'))
        $repo = Join-Path $workRoot 'repo'
        $output = Join-Path $workRoot 'out'
        $null = New-Item -ItemType Directory -Path $repo -Force
        [System.IO.File]::WriteAllText((Join-Path $repo 'omp-components.json'), @'
{
  "manifestVersion": 1,
  "repositoryKey": "fakerepo",
  "repositoryVersion": "1.0.0",
  "moduleDefinitions": [],
  "components": [
    {
      "componentKey": "fake-web",
      "moduleKey": "fake_module",
      "appKey": "fake_app",
      "packageType": "web-app",
      "targetName": "fake-target",
      "version": "9.9.9"
    },
    {
      "componentKey": "other-web",
      "moduleKey": "fake_module",
      "appKey": "other_app",
      "packageType": "web-app",
      "targetName": "other-target",
      "version": "9.9.9"
    }
  ]
}
'@)
        $siteConfig = Join-Path $workRoot 'odv.site.config.js'
        [System.IO.File]::WriteAllText($siteConfig, 'window.synthetic = {};')
    }

    It 'Refuses a component key that matches no artifact component: <Keys>' -TestCases @(
        @{ Keys = @('fake-web', 'misspelled-web'); Expected = 'misspelled-web' }
        @{ Keys = @('fake-web,other-web'); Expected = 'fake-web,other-web' }
    ) {
        param($Keys, $Expected)
        New-FakeArtifactPackage -ZipPath (Join-Path $repo "artifacts\$webPackage")

        {
            & $builderScript -RepositoryRoot $repo -OmpRepositoryRoot $repositoryRoot -OutputRoot $output `
                -ComponentKey $Keys 3>$null
        } | Should -Throw -ExpectedMessage "*componentKey '$Expected'*"

        Test-Path -LiteralPath (Join-Path $output "artifacts\$webPackage") | Should -BeFalse
    }

    It 'Accepts the first dashboard widget file' {
        New-FakeArtifactPackage -ZipPath (Join-Path $repo "artifacts\$webPackage")
        $widgetPath = Join-Path $workRoot 'sample.omp-dashboard-widget.json'
        [System.IO.File]::WriteAllText($widgetPath, '{"packageVersion":"1.0.0","widgets":[]}')

        & $builderScript -RepositoryRoot $repo -OmpRepositoryRoot $repositoryRoot -OutputRoot $output `
            -ComponentKey 'fake-web' -WidgetFile $widgetPath 3>$null | Out-Null

        @(Get-ChildItem -LiteralPath (Join-Path $output 'widgets') -File).Count | Should -Be 1
    }

    It 'Selects a component key regardless of case' {
        New-FakeArtifactPackage -ZipPath (Join-Path $repo "artifacts\$webPackage")

        & $builderScript -RepositoryRoot $repo -OmpRepositoryRoot $repositoryRoot -OutputRoot $output `
            -ComponentKey 'FAKE-WEB' 3>$null | Out-Null

        Test-Path -LiteralPath (Join-Path $output "artifacts\$webPackage") -PathType Leaf | Should -BeTrue
    }

    It 'Refuses to reuse a package without the configuration supplied for it' {
        New-FakeArtifactPackage -ZipPath (Join-Path $repo "artifacts\$webPackage")

        {
            & $builderScript -RepositoryRoot $repo -OmpRepositoryRoot $repositoryRoot -OutputRoot $output `
                -ComponentKey 'fake-web' -ArtifactConfigurationFile "fake-web:odv.site.config.js=$siteConfig" 3>$null
        } | Should -Throw -ExpectedMessage "*component 'fake-web'*reused unchanged*"

        Test-Path -LiteralPath (Join-Path $output "artifacts\$webPackage") | Should -BeFalse
    }

    It 'Refuses the same reuse when -BuildArtifacts finds nothing to build' {
        New-FakeArtifactPackage -ZipPath (Join-Path $repo "artifacts\$webPackage")

        {
            & $builderScript -RepositoryRoot $repo -OmpRepositoryRoot $repositoryRoot -OutputRoot $output `
                -ComponentKey 'fake-web' -BuildArtifacts `
                -ArtifactConfigurationFile "fake-web:odv.site.config.js=$siteConfig" 3>$null
        } | Should -Throw -ExpectedMessage "*component 'fake-web'*reused unchanged*"
    }

    It 'Refuses configuration for a component the manifest does not have' {
        New-FakeArtifactPackage -ZipPath (Join-Path $repo "artifacts\$webPackage")

        {
            & $builderScript -RepositoryRoot $repo -OmpRepositoryRoot $repositoryRoot -OutputRoot $output `
                -ComponentKey 'fake-web' -ArtifactConfigurationFile "misspelled-web:odv.site.config.js=$siteConfig" 3>$null
        } | Should -Throw -ExpectedMessage "*component 'misspelled-web'*"
    }

    It 'Warns about configuration for a component that is not selected' {
        New-FakeArtifactPackage -ZipPath (Join-Path $repo "artifacts\$otherPackage")

        $streams = & $builderScript -RepositoryRoot $repo -OmpRepositoryRoot $repositoryRoot -OutputRoot $output `
            -ComponentKey 'other-web' -ArtifactConfigurationFile "fake-web:odv.site.config.js=$siteConfig" 3>&1
        $warnings = @($streams | Where-Object { $_ -is [System.Management.Automation.WarningRecord] } | ForEach-Object { $_.Message })

        @($warnings | Where-Object { $_ -like "*component 'fake-web' is not used*" }).Count | Should -Be 1
        Test-Path -LiteralPath (Join-Path $output "artifacts\$otherPackage") -PathType Leaf | Should -BeTrue
    }

    It 'Runs again against an output folder that already holds the package' {
        $existing = Join-Path $output "artifacts\$webPackage"
        New-FakeArtifactPackage -ZipPath $existing
        $before = (Get-FileHash -LiteralPath $existing -Algorithm SHA256).Hash
        $hostConfig = Join-Path $workRoot 'host.json'
        [System.IO.File]::WriteAllText($hostConfig, '{ "hostKey": "test-host.example.com" }')

        & $builderScript -RepositoryRoot $repo -OmpRepositoryRoot $repositoryRoot -OutputRoot $output `
            -ComponentKey 'fake-web' -HostConfigurationFile $hostConfig 3>$null | Out-Null

        (Get-FileHash -LiteralPath $existing -Algorithm SHA256).Hash | Should -Be $before
        Test-Path -LiteralPath (Join-Path $output 'host-configs\host.json') -PathType Leaf | Should -BeTrue
    }
}
