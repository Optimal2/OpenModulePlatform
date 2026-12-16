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
