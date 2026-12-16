#requires -Version 5.1
# The assertions use the pinned Pester module in both PowerShell hosts.
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Pester 6 assertions are provided by the pinned module.')]
param()

Describe 'Component release signing' {
    BeforeAll {
        . (Join-Path $PSScriptRoot 'Sign-Artifacts.TestHelpers.ps1')
        $deploymentRoot = Split-Path -Parent $script:SignArtifactsPath
        $script:componentSigningHelper = Join-Path $deploymentRoot 'component-release-signing.ps1'
        $packageScript = [System.Management.Automation.Language.Parser]::ParseFile(
            (Join-Path $deploymentRoot 'package-hostagent-first.ps1'), [ref]$null, [ref]$null)
        $copyArtifact = $packageScript.Find({
            param($node)
            $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
                $node.Name -eq 'Copy-AvailableArtifactPackage'
        }, $false)
        . ([scriptblock]::Create($copyArtifact.Extent.Text))
        Add-Type -AssemblyName System.IO.Compression.FileSystem
    }

    BeforeEach {
        $sandbox = New-SignArtifactsSandbox
        $script:ReleaseExpectedSignerSubject = ''
        Copy-Item -LiteralPath $script:componentSigningHelper -Destination $sandbox.Root
        . (Join-Path $sandbox.Root 'component-release-signing.ps1')
    }

    AfterEach {
        Remove-SignArtifactsSandbox $sandbox
    }

    It 'prints one notice and never calls the signer when the switch is off with a config present' {
        $stub = Join-Path $sandbox.Root 'sign-artifacts.ps1'
        Set-Content -LiteralPath $stub -Value 'throw "The signer must never run with the switch off."'

        $output = @(
            Invoke-OmpComponentSigning -Mode ValidateConfiguration -ConfigPath $sandbox.ConfigPath 6>&1
            Invoke-OmpComponentSigning -Mode Sign -Path $sandbox.SignRoot -ConfigPath $sandbox.ConfigPath 6>&1
            Invoke-OmpComponentSigning -Mode Sign -Path $sandbox.SignRoot -ConfigPath $sandbox.ConfigPath 6>&1
        )

        $output.Count | Should -Be 1
        [string]$output[0] | Should -Be 'Component binaries are not signed because release signing was not requested.'
    }

    It 'fails the release when the requested configuration is missing' {
        Copy-Item -LiteralPath $script:SignArtifactsPath -Destination $sandbox.Root
        $missing = Join-Path $sandbox.Root 'missing.json'

        {
            Invoke-OmpComponentSigning -ReleaseSigning -Mode ValidateConfiguration -ConfigPath $missing 2>&1
        } | Should -Throw '*exit code 1*'
    }

    It 'propagates a nonzero exit from the signing step' {
        $stub = Join-Path $sandbox.Root 'sign-artifacts.ps1'
        Set-Content -LiteralPath $stub -Value @'
param([string]$Mode, [string[]]$Path, [string]$ConfigPath, [switch]$SkipIfUnconfigured)
if ($Mode -eq 'ValidateConfiguration' -and (Test-Path -LiteralPath $ConfigPath)) { exit 0 }
if ($Mode -eq 'Sign' -and -not $SkipIfUnconfigured) { exit 23 }
exit 0
'@
        Invoke-OmpComponentSigning -ReleaseSigning -Mode ValidateConfiguration -ConfigPath $sandbox.ConfigPath

        {
            Invoke-OmpComponentSigning -ReleaseSigning -Mode Sign -Path $sandbox.SignRoot -ConfigPath $sandbox.ConfigPath
        } | Should -Throw '*exit code 23*'
    }

    It 'wraps a terminating signer error with mode context instead of trusting a stale exit code' {
        $stub = Join-Path $sandbox.Root 'sign-artifacts.ps1'
        Set-Content -LiteralPath $stub -Value 'throw "boom from the signer"'
        $global:LASTEXITCODE = 0

        {
            Invoke-OmpComponentSigning -ReleaseSigning -Mode Sign -Path $sandbox.SignRoot -ConfigPath $sandbox.ConfigPath
        } | Should -Throw '*failed in Sign mode*boom from the signer*'
    }

    It 'refuses a reused unsigned artifact archive, including binaries named by the overlay' {
        Set-Content -LiteralPath $sandbox.OverlayPath -Value '{ "codeSigning": { "includePatterns": ["ExampleModule.*.dll"] } }'
        # Match the default overlay location relative to the signer in the real checkout.
        $deployment = New-Item -ItemType Directory -Path (Join-Path $sandbox.Root 'scripts\deployment') -Force
        Copy-Item -LiteralPath $script:componentSigningHelper, $script:SignArtifactsPath -Destination $deployment.FullName
        . (Join-Path $deployment.FullName 'component-release-signing.ps1')
        $envelope = New-Item -ItemType Directory -Path (Join-Path $sandbox.Root 'envelope\payload') -Force
        Set-Content -LiteralPath (Join-Path $sandbox.SignRoot 'ExampleModule.Unsigned.dll') -Value 'Unsigned test payload'
        [IO.Compression.ZipFile]::CreateFromDirectory($sandbox.SignRoot, (Join-Path $envelope.FullName 'artifact.zip'))
        Set-Content -LiteralPath (Join-Path $envelope.Parent.FullName 'omp-artifact-package.json') -Value '{"formatVersion":1,"payload":{"type":"zip","path":"payload/artifact.zip"}}'
        $archive = Join-Path $sandbox.Root 'reused.zip'
        [IO.Compression.ZipFile]::CreateFromDirectory($envelope.Parent.FullName, $archive)

        $output = & (Join-Path $deployment.FullName 'sign-artifacts.ps1') -Mode VerifyArchive -Path $archive 6>&1
        $LASTEXITCODE | Should -Be 2
        # Match the information records' message text, not Out-String output:
        # Out-String wraps at the host console width and can split the file
        # name mid-word on narrow consoles ("ExampleModul" / "e.Unsigned.dll").
        $messages = @($output | ForEach-Object {
            if ($_ -is [System.Management.Automation.InformationRecord]) { $_.MessageData }
            else { $_ }
        })
        ($messages -join [Environment]::NewLine) | Should -Match 'ExampleModule\.Unsigned\.dll'
        $ReleaseSigning = $true
        $outputRoot = New-Item -ItemType Directory -Path (Join-Path $sandbox.Root 'output')
        $copied = @{}
        {
            Copy-AvailableArtifactPackage -Source $archive -DestinationRoot $outputRoot.FullName -CopiedFiles $copied
        } | Should -Throw '*exit code 2*'
        Test-Path -LiteralPath (Join-Path $outputRoot.FullName 'reused.zip') | Should -BeFalse
        $copied.Count | Should -Be 0
    }
}

Describe 'bootstrapper runner-only signing without the switch' {
    BeforeAll {
        . (Join-Path $PSScriptRoot 'Sign-Artifacts.TestHelpers.ps1')
        $deploymentRoot = Split-Path -Parent $script:SignArtifactsPath
        $parsed = [System.Management.Automation.Language.Parser]::ParseFile(
            (Join-Path $deploymentRoot 'package-hostagent-first.ps1'), [ref]$null, [ref]$null)
        $runnerFunction = $parsed.Find({
            param($node)
            $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
                $node.Name -eq 'Invoke-ReleaseCodeSigning'
        }, $false)
        $script:runnerFunctionText = $runnerFunction.Extent.Text
    }

    BeforeEach {
        $script:f1 = New-SignArtifactsSandbox
        $publish = New-Item -ItemType Directory -Path (Join-Path $script:f1.Root 'publish\OpenModulePlatform.Bootstrapper') -Force
        foreach ($name in @('OpenModulePlatform.Bootstrapper.exe', 'OpenModulePlatform.Bootstrapper.dll', 'OpenModulePlatform.Artifacts.dll')) {
            Set-Content -LiteralPath (Join-Path $publish.FullName $name) -Value 'dummy binary content'
        }
        $deployment = New-Item -ItemType Directory -Path (Join-Path $script:f1.Root 'deploy') -Force
        $script:f1Deployment = $deployment.FullName
        $script:f1Publish = $publish.FullName
        $script:SignedPublishRoots = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
        . ([scriptblock]::Create(($script:runnerFunctionText -replace '\$PSScriptRoot', "'$($deployment.FullName)'")))
    }

    AfterEach {
        Remove-SignArtifactsSandbox $script:f1
    }

    It 'signs only the runner executable when the switch is off' {
        $ReleaseSigning = $false
        $CodeSigningConfigPath = $script:f1.ConfigPath
        $stubLines = @(
            'param([string[]]$Path, [string]$ConfigPath, [string[]]$IncludePattern, [switch]$SkipIfUnconfigured)',
            '$records = Join-Path $PSScriptRoot ''signed.txt''',
            '@($Path | ForEach-Object { Get-ChildItem -LiteralPath $_ -File } | Where-Object { $_.Name -like $IncludePattern[0] } | ForEach-Object { $_.FullName }) | Set-Content -LiteralPath $records', 'exit 0'
        )
        Set-Content -LiteralPath (Join-Path $script:f1Deployment 'sign-artifacts.ps1') -Value ($stubLines -join [Environment]::NewLine)
        Invoke-ReleaseCodeSigning -PublishFolder $script:f1Publish

        $signed = @(Get-Content -LiteralPath (Join-Path $script:f1Deployment 'signed.txt'))
        $signed.Count | Should -Be 1
        $signed[0] | Should -Be (Join-Path $script:f1Publish 'OpenModulePlatform.Bootstrapper.exe')
    }

    It 'signs the whole folder and verifies the archive when the switch is on' {
        $ReleaseSigning = $true
        $CodeSigningConfigPath = $script:f1.ConfigPath
        $script:ReleaseExpectedSignerSubject = 'CN=Test Signer'
        $calls = New-Object System.Collections.ArrayList
        function Invoke-OmpComponentSigning {
            param([switch]$ReleaseSigning, $Mode, $Path, $ConfigPath, $ExpectedSignerSubject)
            $null = $calls.Add([pscustomobject]@{ Mode = [string]$Mode; Path = @($Path); Subject = [string]$ExpectedSignerSubject })
        }
        function Compress-FolderToZip {
            param($Source, $Destination)
            New-Item -ItemType File -Path $Destination -Force | Out-Null
        }
        $zip = Join-Path $script:f1.Root 'bootstrapper.zip'
        Invoke-ReleaseCodeSigning -PublishFolder $script:f1Publish -ZipPath $zip

        $signCalls = @($calls | Where-Object { $_.Mode -eq 'Sign' })
        $signCalls.Count | Should -Be 1
        $signCalls[0].Path[0] | Should -Be $script:f1Publish
        $signCalls[0].Subject | Should -Be 'CN=Test Signer'
        @($calls | Where-Object { $_.Mode -eq 'VerifyArchive' }).Count | Should -Be 1
    }

    It 'refuses an unsigned loose runner in release mode' {
        $ReleaseSigning = $true
        $CodeSigningConfigPath = $script:f1.ConfigPath
        $script:ReleaseExpectedSignerSubject = 'CN=Test Signer'
        function Invoke-OmpComponentSigning {
            param([switch]$ReleaseSigning, $Mode, $Path, $ConfigPath, $ExpectedSignerSubject)
        }

        {
            Invoke-ReleaseCodeSigning -PublishFolder $script:f1Publish
        } | Should -Throw '*Release runner verification failed*'
    }
}

Describe 'probe signer subject marker parsing' {
    BeforeAll {
        . (Join-Path $PSScriptRoot 'Sign-Artifacts.TestHelpers.ps1')
        . (Join-Path (Split-Path -Parent $script:SignArtifactsPath) 'component-release-signing.ps1')
    }

    It 'Takes the marker line after leading download lines' {
        $subject = Resolve-ProbeSignerSubject -ProbeOutput @(
            'Downloading Microsoft.Trusted.Signing.Client 1.0.60 from nuget.org...',
            'Downloading Microsoft.Windows.SDK.BuildTools 10.0.26100.4948 from nuget.org...',
            'EXPECTED_SIGNER_SUBJECT=CN=Test Signer, O=Example'
        )

        $subject | Should -Be 'CN=Test Signer, O=Example'
    }

    It 'Fails when the marker is absent' {
        {
            Resolve-ProbeSignerSubject -ProbeOutput @(
                'Downloading Microsoft.Trusted.Signing.Client 1.0.60 from nuget.org...',
                'CN=Someone Else'
            )
        } | Should -Throw '*exactly one*'
    }

    It 'Fails when the marker is duplicated' {
        {
            Resolve-ProbeSignerSubject -ProbeOutput @(
                'EXPECTED_SIGNER_SUBJECT=CN=Test Signer',
                'EXPECTED_SIGNER_SUBJECT=CN=Test Signer'
            )
        } | Should -Throw '*exactly one*'
    }

    It 'Fails when the marker value is empty' {
        { Resolve-ProbeSignerSubject -ProbeOutput @('EXPECTED_SIGNER_SUBJECT=   ') } | Should -Throw '*exactly one*'
    }
}

Describe 'bootstrapper runner-only signing ignores the external overlay' {
    BeforeAll {
        . (Join-Path $PSScriptRoot 'Sign-Artifacts.TestHelpers.ps1')
        $deploymentRoot = Split-Path -Parent $script:SignArtifactsPath
        $parsed = [System.Management.Automation.Language.Parser]::ParseFile(
            (Join-Path $deploymentRoot 'package-hostagent-first.ps1'), [ref]$null, [ref]$null)
        $runnerFunction = $parsed.Find({
            param($node)
            $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
                $node.Name -eq 'Invoke-ReleaseCodeSigning'
        }, $false)
        $script:overlayRunnerFunctionText = $runnerFunction.Extent.Text
    }

    BeforeEach {
        $script:f2 = New-SignArtifactsSandbox
        $publish = New-Item -ItemType Directory -Path (Join-Path $script:f2.Root 'publish\OpenModulePlatform.Bootstrapper') -Force
        foreach ($name in @('OpenModulePlatform.Bootstrapper.exe', 'OpenModulePlatform.Bootstrapper.dll', 'OpenModulePlatform.Artifacts.dll')) {
            Set-Content -LiteralPath (Join-Path $publish.FullName $name) -Value 'dummy binary content'
        }
        $deployment = New-Item -ItemType Directory -Path (Join-Path $script:f2.Root 'deploy') -Force
        $script:f2Deployment = $deployment.FullName
        $script:f2Publish = $publish.FullName
        $script:SignedPublishRoots = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
        . ([scriptblock]::Create(($script:overlayRunnerFunctionText -replace '\$PSScriptRoot', "'$($deployment.FullName)'")))
    }

    AfterEach {
        Remove-SignArtifactsSandbox $script:f2
    }

    It 'Passes -IgnoreExternalOverlay when signing only the runner executable' {
        $ReleaseSigning = $false
        $CodeSigningConfigPath = $script:f2.ConfigPath
        $stubLines = @(
            'param([string[]]$Path, [string]$ConfigPath, [string[]]$IncludePattern, [switch]$SkipIfUnconfigured, [switch]$IgnoreExternalOverlay)',
            '$records = Join-Path $PSScriptRoot ''switch.txt''',
            '@($IgnoreExternalOverlay) | Set-Content -LiteralPath $records',
            'exit 0'
        )
        Set-Content -LiteralPath (Join-Path $script:f2Deployment 'sign-artifacts.ps1') -Value ($stubLines -join [Environment]::NewLine)
        Invoke-ReleaseCodeSigning -PublishFolder $script:f2Publish

        Get-Content -LiteralPath (Join-Path $script:f2Deployment 'switch.txt') | Should -Be 'True'
    }

    It 'Signs only the runner executable when an overlay names folder binaries' {
        $ReleaseSigning = $false
        $CodeSigningConfigPath = $script:f2.ConfigPath
        Set-Content -LiteralPath (Join-Path $script:f2.Root 'omp-components.external.json') -Value '{ "codeSigning": { "includePatterns": ["OpenModulePlatform.Bootstrapper.*.dll", "OpenModulePlatform.Artifacts.*.dll"] } }'
        $stubLines = @(
            'param([string[]]$Path, [string]$ConfigPath, [string[]]$IncludePattern, [switch]$SkipIfUnconfigured, [switch]$IgnoreExternalOverlay)',
            'if (-not $IgnoreExternalOverlay) { throw "the runner-only call must disable the external overlay" }',
            '$records = Join-Path $PSScriptRoot ''signed.txt''',
            '@($Path | ForEach-Object { Get-ChildItem -LiteralPath $_ -File } | Where-Object { $_.Name -like $IncludePattern[0] } | ForEach-Object { $_.FullName }) | Set-Content -LiteralPath $records',
            'exit 0'
        )
        Set-Content -LiteralPath (Join-Path $script:f2Deployment 'sign-artifacts.ps1') -Value ($stubLines -join [Environment]::NewLine)
        Invoke-ReleaseCodeSigning -PublishFolder $script:f2Publish

        $signed = @(Get-Content -LiteralPath (Join-Path $script:f2Deployment 'signed.txt'))
        $signed.Count | Should -Be 1
        $signed[0] | Should -Be (Join-Path $script:f2Publish 'OpenModulePlatform.Bootstrapper.exe')
    }
}
