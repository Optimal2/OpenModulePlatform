# Pester assertions are supplied by the repository's pinned Pester 6 module.
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Pester 6 assertions are provided by the pinned module.')]
param()

Describe 'build-repository-objects.ps1 platform root publishing' {
    BeforeAll {
        $repositoryRoot = Split-Path -Parent $PSScriptRoot
        $builderScript = Join-Path $repositoryRoot 'scripts\omp\build-repository-objects.ps1'

        . (Join-Path $repositoryRoot 'scripts\omp\validate-component-versions.helpers.ps1')

        function Get-ExpectedCanonicalPlatformRoot {
            param([Parameter(Mandatory = $true)][string]$Path)

            return (Get-OmpCanonicalDirectoryPath -Path $Path).TrimEnd('\', '/')
        }

        function dotnet {
            $dotnetArguments = @($args | ForEach-Object { [string]$_ })
            [System.IO.File]::WriteAllLines($env:OMP_TEST_DOTNET_ARGUMENTS, $dotnetArguments)
            $outputIndex = [Array]::IndexOf($dotnetArguments, '-o')
            if ($outputIndex -ge 0) {
                $payloadPath = $dotnetArguments[$outputIndex + 1]
                $null = New-Item -ItemType Directory -Path $payloadPath -Force
                [System.IO.File]::WriteAllText((Join-Path $payloadPath 'payload.txt'), 'fake payload')
            }
            $global:LASTEXITCODE = 0
        }

        function New-PublishFixture {
            param([Parameter(Mandatory = $true)][string]$Root)

            $null = New-Item -ItemType Directory -Path (Join-Path $Root 'Consumer') -Force
            $null = New-Item -ItemType Directory -Path (Join-Path $Root 'scripts\deployment') -Force
            [System.IO.File]::WriteAllText((Join-Path $Root 'Consumer\Consumer.csproj'), '<Project Sdk="Microsoft.NET.Sdk" />')
            [System.IO.File]::WriteAllText((Join-Path $Root 'omp-components.json'), @'
{
  "manifestVersion": 1,
  "repositoryKey": "consumer",
  "repositoryVersion": "1.0.0",
  "moduleDefinitions": [],
  "components": [
    {
      "componentKey": "fake-worker",
      "moduleKey": "fake_module",
      "appKey": "fake_app",
      "packageType": "worker",
      "targetName": "fake-target",
      "version": "1.0.0",
      "projectPath": "Consumer/Consumer.csproj"
    }
  ]
}
'@)
            [System.IO.File]::WriteAllText((Join-Path $Root 'scripts\deployment\new-omp-artifact-package.ps1'), @'
param(
    [string]$ModuleKey,
    [string]$AppKey,
    [string]$PackageType,
    [string]$TargetName,
    [string]$Version,
    [string]$PayloadPath,
    [string]$OutputPath,
    [string[]]$ConfigurationFile,
    [string]$SourceRepositoryKey,
    [string]$SourceCommitSha,
    [switch]$SourceDirty
)
$packageRoot = Join-Path $OutputPath ('staging-' + [Guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $packageRoot -Force
try {
    [System.IO.File]::WriteAllText((Join-Path $packageRoot 'omp-artifact-package.json'), '{"formatVersion":1}')
    $packageName = '{0}__{1}__{2}__{3}__{4}.zip' -f $ModuleKey, $AppKey, $PackageType, $TargetName, $Version
    Compress-Archive -Path (Join-Path $packageRoot 'omp-artifact-package.json') -DestinationPath (Join-Path $OutputPath $packageName) -Force
}
finally {
    Remove-Item -LiteralPath $packageRoot -Recurse -Force
}
'@)
        }

        function Invoke-PublishFixture {
            param(
                [Parameter(Mandatory = $true)][string]$Repository,
                [Parameter(Mandatory = $true)][string]$Platform,
                [Parameter(Mandatory = $true)][string]$Output
            )

            & $builderScript -RepositoryRoot $Repository -OmpRepositoryRoot $Platform `
                -OutputRoot $Output -ComponentKey 'fake-worker' -BuildArtifacts `
                -SourceCommitSha '0000000000000000000000000000000000000000' 3>$null | Out-Null
        }
    }

    BeforeEach {
        $workRoot = Join-Path $TestDrive ([Guid]::NewGuid().ToString('N'))
        $consumer = Join-Path $workRoot 'consumer'
        $platform = Join-Path $workRoot 'platform'
        $output = Join-Path $workRoot 'output'
        New-PublishFixture -Root $consumer
        New-PublishFixture -Root $platform
        # Only a platform checkout carries the packaging script.
        Remove-Item -LiteralPath (Join-Path $consumer 'scripts') -Recurse -Force
        $previousDotnetArgumentsPath = $env:OMP_TEST_DOTNET_ARGUMENTS
        $env:OMP_TEST_DOTNET_ARGUMENTS = Join-Path $workRoot 'dotnet-arguments.txt'
        $previousOmpPlatformRoot = $env:OMP_PLATFORM_ROOT
        $previousBuildPlatformRoot = $env:OpenModulePlatformRoot
    }

    AfterEach {
        $env:OMP_TEST_DOTNET_ARGUMENTS = $previousDotnetArgumentsPath
        $env:OMP_PLATFORM_ROOT = $previousOmpPlatformRoot
        $env:OpenModulePlatformRoot = $previousBuildPlatformRoot
        # Remove a dangling junction before Pester cleans up its test drive.
        $danglingRoot = Join-Path $workRoot 'dangling'
        if ([System.IO.Directory]::Exists($danglingRoot) -or
            (Get-ChildItem -LiteralPath $workRoot -Force | Where-Object { $_.Name -eq 'dangling' })) {
            [System.IO.Directory]::Delete($danglingRoot)
        }
    }

    It 'passes the configured platform root to a consumer dotnet publish' {
        $configuredRoot = $platform + [System.IO.Path]::DirectorySeparatorChar
        $expectedRoot = Get-ExpectedCanonicalPlatformRoot -Path $platform

        Invoke-PublishFixture -Repository $consumer -Platform $configuredRoot -Output $output

        $dotnetArguments = @(Get-Content -LiteralPath $env:OMP_TEST_DOTNET_ARGUMENTS)
        $dotnetArguments[0] | Should -Be 'publish'
        $dotnetArguments | Should -Contain ('-p:OpenModulePlatformRoot={0}' -f $expectedRoot)
    }

    It 'does not add the platform root when publishing the platform itself' {
        New-PublishFixture -Root $consumer
        $platformAlias = Join-Path $workRoot 'platform-alias'
        $null = New-Item -ItemType Junction -Path $platformAlias -Target $consumer
        $configuredRoot = $platformAlias + [System.IO.Path]::DirectorySeparatorChar

        Invoke-PublishFixture -Repository $consumer -Platform $configuredRoot -Output $output

        $dotnetArguments = @(Get-Content -LiteralPath $env:OMP_TEST_DOTNET_ARGUMENTS)
        $dotnetArguments[0] | Should -Be 'publish'
        @($dotnetArguments | Where-Object { $_ -like '-p:OpenModulePlatformRoot=*' }).Count | Should -Be 0
    }

    It 'uses OMP_PLATFORM_ROOT when no explicit platform root is passed' {
        $env:OMP_PLATFORM_ROOT = $platform + [System.IO.Path]::DirectorySeparatorChar
        $env:OpenModulePlatformRoot = $null
        $expectedRoot = Get-ExpectedCanonicalPlatformRoot -Path $platform

        & $builderScript -RepositoryRoot $consumer `
            -OutputRoot $output -ComponentKey 'fake-worker' -BuildArtifacts `
            -SourceCommitSha '0000000000000000000000000000000000000000' 3>$null | Out-Null

        $dotnetArguments = @(Get-Content -LiteralPath $env:OMP_TEST_DOTNET_ARGUMENTS)
        $dotnetArguments[0] | Should -Be 'publish'
        $dotnetArguments | Should -Contain ('-p:OpenModulePlatformRoot={0}' -f $expectedRoot)
    }

    It 'matches the script canonicalization through a directory junction' {
        $platformAlias = Join-Path $workRoot 'platform-alias-root'
        $null = New-Item -ItemType Junction -Path $platformAlias -Target $platform
        $configuredRoot = $platformAlias + [System.IO.Path]::DirectorySeparatorChar
        $expectedRoot = Get-ExpectedCanonicalPlatformRoot -Path $platform

        Invoke-PublishFixture -Repository $consumer -Platform $configuredRoot -Output $output

        $dotnetArguments = @(Get-Content -LiteralPath $env:OMP_TEST_DOTNET_ARGUMENTS)
        $dotnetArguments[0] | Should -Be 'publish'
        $dotnetArguments | Should -Contain ('-p:OpenModulePlatformRoot={0}' -f $expectedRoot)
    }

    It 'builds the platform with its own packaging script, whatever OMP_PLATFORM_ROOT names' {
        $worktree = Join-Path $workRoot 'platform-worktree'
        New-PublishFixture -Root $worktree
        $env:OMP_PLATFORM_ROOT = $platform
        $env:OpenModulePlatformRoot = $null

        & $builderScript -RepositoryRoot $worktree `
            -OutputRoot $output -ComponentKey 'fake-worker' -BuildArtifacts `
            -SourceCommitSha '0000000000000000000000000000000000000000' 3>$null | Out-Null

        $dotnetArguments = @(Get-Content -LiteralPath $env:OMP_TEST_DOTNET_ARGUMENTS)
        @($dotnetArguments | Where-Object { $_ -like '-p:OpenModulePlatformRoot=*' }).Count | Should -Be 0
    }

    It 'builds a platform that is named explicitly, also when the environment variables disagree' {
        # build-omp-objects.ps1 passes its own repository as -OmpRepositoryRoot.
        $worktree = Join-Path $workRoot 'platform-worktree'
        New-PublishFixture -Root $worktree
        $env:OMP_PLATFORM_ROOT = $platform
        $env:OpenModulePlatformRoot = $consumer

        { Invoke-PublishFixture -Repository $worktree -Platform $worktree -Output $output } | Should -Not -Throw

        $alias = Join-Path $workRoot 'worktree-alias'
        $null = New-Item -ItemType Junction -Path $alias -Target $worktree
        { Invoke-PublishFixture -Repository $worktree -Platform $alias -Output $output } | Should -Not -Throw
    }

    It 'refuses two environment variables that name different checkouts' {
        $other = Join-Path $workRoot 'other-platform'
        New-PublishFixture -Root $other
        $env:OMP_PLATFORM_ROOT = $platform
        $env:OpenModulePlatformRoot = $other

        { & $builderScript -RepositoryRoot $consumer -OutputRoot $output -ComponentKey 'fake-worker' -BuildArtifacts 3>$null } |
            Should -Throw '*OMP_PLATFORM_ROOT and OpenModulePlatformRoot name different platform checkouts*'
    }

    It 'accepts two environment variables that name the same checkout in different ways' {
        $platformAlias = Join-Path $workRoot 'platform-alias-same'
        $null = New-Item -ItemType Junction -Path $platformAlias -Target $platform
        $env:OMP_PLATFORM_ROOT = $platform
        $env:OpenModulePlatformRoot = $platformAlias + '\'

        & $builderScript -RepositoryRoot $consumer `
            -OutputRoot $output -ComponentKey 'fake-worker' -BuildArtifacts `
            -SourceCommitSha '0000000000000000000000000000000000000000' 3>$null | Out-Null

        $expectedRoot = Get-ExpectedCanonicalPlatformRoot -Path $platform
        @(Get-Content -LiteralPath $env:OMP_TEST_DOTNET_ARGUMENTS) |
            Should -Contain ('-p:OpenModulePlatformRoot={0}' -f $expectedRoot)
    }

    It 'refuses a root named by <Source> that is not a platform checkout' -ForEach @(
        @{ Source = 'OMP_PLATFORM_ROOT' }
        @{ Source = 'OpenModulePlatformRoot' }
        @{ Source = '-OmpRepositoryRoot' }
    ) {
        # The sibling is a valid checkout. It must not replace the root that was named.
        New-PublishFixture -Root (Join-Path $workRoot 'OpenModulePlatform')
        $named = Join-Path $workRoot 'not-a-platform'
        $null = New-Item -ItemType Directory -Path $named
        $env:OMP_PLATFORM_ROOT = $null
        $env:OpenModulePlatformRoot = $null
        $arguments = @{ RepositoryRoot = $consumer; OutputRoot = $output; ComponentKey = 'fake-worker'; BuildArtifacts = $true }
        if ($Source -eq '-OmpRepositoryRoot') {
            $arguments.OmpRepositoryRoot = $named
        }
        else {
            [Environment]::SetEnvironmentVariable($Source, $named)
        }

        { & $builderScript @arguments 3>$null } | Should -Throw "*root named by $Source*not-a-platform*"
    }

    It 'names the link when <Case> is a junction whose target is missing' -ForEach @(
        @{ Case = 'OMP_PLATFORM_ROOT'; First = $true; Second = $false; Explicit = $false }
        @{ Case = 'OpenModulePlatformRoot'; First = $false; Second = $true; Explicit = $false }
        @{ Case = '-OmpRepositoryRoot'; First = $false; Second = $false; Explicit = $true }
        @{ Case = 'one of two environment roots'; First = $null; Second = $true; Explicit = $false }
    ) {
        $target = Join-Path $workRoot 'removed-target'
        $null = New-Item -ItemType Directory -Path $target
        $dangling = Join-Path $workRoot 'dangling'
        $null = New-Item -ItemType Junction -Path $dangling -Target $target
        [System.IO.Directory]::Delete($target)
        $env:OMP_PLATFORM_ROOT = if ($null -eq $First) { $platform } elseif ($First) { $dangling } else { $null }
        $env:OpenModulePlatformRoot = if ($Second) { $dangling } else { $null }
        $arguments = @{ RepositoryRoot = $consumer; OutputRoot = $output; ComponentKey = 'fake-worker'; BuildArtifacts = $true }
        if ($Explicit) { $arguments.OmpRepositoryRoot = $dangling }

        { & $builderScript @arguments 3>$null } |
            Should -Throw "*dangling*links to*removed-target*does not exist*"
    }
}
