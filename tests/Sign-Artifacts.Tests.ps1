#Requires -Version 5.1
# Pester 6's 'Should -Be/-Not -Be/-Match' parameters are provided by the pinned
# Pester module (6.1.0), not by the inbox Pester 3.4.0 profile the compatibility
# rule measures against; suppress for the whole file, not per assertion.
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Pester 6 dialect: parameters come from the pinned Pester module, not the inbox 3.4.0 profile.')]
param()
<#
.SYNOPSIS
    Proves that sign-artifacts.ps1 reports an external overlay whose
    codeSigning.includePatterns section is missing or misspelled.

.DESCRIPTION
    Module binaries built in other repositories are only signed when their name
    patterns come from the gitignored omp-components.external.json overlay. An
    overlay without codeSigning.includePatterns used to contribute no patterns
    without a word, so those binaries shipped unsigned and nothing said so.

    Pester 6 runs every container in a separate session state, so the shared
    harness lives in Sign-Artifacts.TestHelpers.ps1 and is dot-sourced from
    the Describe block's BeforeAll.
#>

Set-StrictMode -Version Latest

Describe 'sign-artifacts: external overlay codeSigning section' {
    BeforeAll {
        . (Join-Path $PSScriptRoot 'Sign-Artifacts.TestHelpers.ps1')
    }

    BeforeEach {
        $script:sandbox = New-SignArtifactsSandbox
    }

    AfterEach {
        Remove-SignArtifactsSandbox -Sandbox $script:sandbox
    }

    It 'Does not warn when the overlay declares codeSigning.includePatterns' {
        [System.IO.File]::WriteAllText($script:sandbox.OverlayPath, '{ "codeSigning": { "includePatterns": [ "ExampleModule.*.dll" ] } }', [System.Text.Encoding]::UTF8)

        $result = Invoke-SignArtifacts -Sandbox $script:sandbox

        $result.ExitCode | Should -Be 0
        $result.Output | Should -Not -Match 'codeSigning'
        $result.Output | Should -Match 'nothing to sign'
    }

    It 'Warns with the expected structure when the overlay has no codeSigning section' {
        [System.IO.File]::WriteAllText($script:sandbox.OverlayPath, '{ "sharedProjects": [] }', [System.Text.Encoding]::UTF8)

        $result = Invoke-SignArtifacts -Sandbox $script:sandbox

        $result.ExitCode | Should -Be 0
        $result.Output | Should -Match 'omp-components\.external\.json'
        $result.Output | Should -Match '"codeSigning": \{ "includePatterns"'
    }

    It 'Warns when includePatterns is misspelled' {
        [System.IO.File]::WriteAllText($script:sandbox.OverlayPath, '{ "codeSigning": { "includePattern": [ "ExampleModule.*.dll" ] } }', [System.Text.Encoding]::UTF8)

        $result = Invoke-SignArtifacts -Sandbox $script:sandbox

        $result.ExitCode | Should -Be 0
        $result.Output | Should -Match 'codeSigning\.includePatterns'
    }

    It 'Warns when includePatterns is an empty list' {
        [System.IO.File]::WriteAllText($script:sandbox.OverlayPath, '{ "codeSigning": { "includePatterns": [] } }', [System.Text.Encoding]::UTF8)

        $result = Invoke-SignArtifacts -Sandbox $script:sandbox

        $result.ExitCode | Should -Be 0
        $result.Output | Should -Match 'codeSigning\.includePatterns'
    }

    It 'Names the overlay file when it is not valid JSON' {
        # A raw ConvertFrom-Json exception says what is wrong but not in which
        # file, and the overlay is a local, gitignored file nobody thinks of first.
        [System.IO.File]::WriteAllText($script:sandbox.OverlayPath, '{ "codeSigning": { "includePatterns": [ ', [System.Text.Encoding]::UTF8)

        { Invoke-SignArtifacts -Sandbox $script:sandbox } | Should -Throw -ExpectedMessage "Could not read the external-consumer overlay '*omp-components.external.json':*"
    }

    It 'Fails with -Strict when the overlay has no codeSigning section' {
        [System.IO.File]::WriteAllText($script:sandbox.OverlayPath, '{ "sharedProjects": [] }', [System.Text.Encoding]::UTF8)

        { Invoke-SignArtifacts -Sandbox $script:sandbox -Strict } | Should -Throw -ExpectedMessage '*codeSigning.includePatterns*'
    }
}

Describe 'sign-artifacts: the expected signer pins Valid signatures' {
    BeforeAll {
        . (Join-Path $PSScriptRoot 'Sign-Artifacts.TestHelpers.ps1')
        $parsed = [System.Management.Automation.Language.Parser]::ParseFile($script:SignArtifactsPath, [ref]$null, [ref]$null)
        foreach ($wanted in @('Test-FirstPartyBinary', 'Get-EligibleFiles')) {
            $found = $parsed.Find({
                param($node)
                $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
                    $node.Name -eq $wanted
            }, $false)
            Set-Variable -Name ("func_" + ($wanted -replace '-', '')) -Value $found.Extent.Text -Scope Script
        }
    }

    BeforeEach {
        $script:pinned = New-SignArtifactsSandbox
        . ([scriptblock]::Create($script:func_TestFirstPartyBinary))
        . ([scriptblock]::Create($script:func_GetEligibleFiles))
    }

    AfterEach {
        Remove-SignArtifactsSandbox -Sandbox $script:pinned
    }

    It 'Skips a Valid signature whose subject matches the expected signer' {
        Copy-Item -LiteralPath (Join-Path ([Environment]::SystemDirectory) 'kernel32.dll') -Destination (Join-Path $script:pinned.SignRoot 'OpenModulePlatform.System.dll')
        $msSubject = (Get-AuthenticodeSignature -LiteralPath (Join-Path ([Environment]::SystemDirectory) 'kernel32.dll')).SignerCertificate.Subject

        $eligible = @(Get-EligibleFiles -Roots @($script:pinned.SignRoot) -Patterns @('OpenModulePlatform.*.dll') -ExpectedSignerSubject $msSubject)

        $eligible.Count | Should -Be 0
    }

    It 'Refuses a Valid first-party signature from another signer' {
        Copy-Item -LiteralPath (Join-Path ([Environment]::SystemDirectory) 'kernel32.dll') -Destination (Join-Path $script:pinned.SignRoot 'OpenModulePlatform.System.dll')

        $errorMessage = ''
        try {
            Get-EligibleFiles -Roots @($script:pinned.SignRoot) -Patterns @('OpenModulePlatform.*.dll') -ExpectedSignerSubject 'CN=Someone Else' | Out-Null
        }
        catch {
            $errorMessage = $_.Exception.Message
        }

        $errorMessage | Should -Match 'foreign-signed'
        $errorMessage | Should -Match 'OpenModulePlatform\.System\.dll'
        $errorMessage | Should -Match 'Someone Else'
    }

    It 'Returns unsigned first-party binaries even when a subject is pinned' {
        Set-Content -LiteralPath (Join-Path $script:pinned.SignRoot 'OpenModulePlatform.Plain.dll') -Value 'unsigned'

        $eligible = @(Get-EligibleFiles -Roots @($script:pinned.SignRoot) -Patterns @('OpenModulePlatform.*.dll', 'OpenModulePlatform.*.exe') -ExpectedSignerSubject 'CN=Someone Else')

        $eligible.Count | Should -Be 1
    }
}

Describe 'sign-artifacts: renamed first-party binaries in archives' {
    BeforeAll {
        . (Join-Path $PSScriptRoot 'Sign-Artifacts.TestHelpers.ps1')
        Add-Type -AssemblyName System.IO.Compression.FileSystem

        function New-RenamedBinaryArchive {
            param([string]$Destination, [string]$PayloadDirectory)
            $envelope = New-Item -ItemType Directory -Path (Join-Path $Destination 'envelope\payload') -Force
            [IO.Compression.ZipFile]::CreateFromDirectory($PayloadDirectory, (Join-Path $envelope.FullName 'artifact.zip'))
            Set-Content -LiteralPath (Join-Path $envelope.Parent.FullName 'omp-artifact-package.json') -Value '{"formatVersion":1,"payload":{"type":"zip","path":"payload/artifact.zip"}}'
            $archive = Join-Path $Destination 'renamed.zip'
            [IO.Compression.ZipFile]::CreateFromDirectory($envelope.Parent.FullName, $archive)
            return $archive
        }
    }

    BeforeEach {
        $script:renamed = New-SignArtifactsSandbox
        [System.IO.File]::WriteAllText($script:renamed.OverlayPath, '{ "codeSigning": { "includePatterns": [ "ExampleModule.*.dll" ] } }', [System.Text.Encoding]::UTF8)
        $payload = New-Item -ItemType Directory -Path (Join-Path $script:renamed.Root 'payload-src') -Force
        $script:renamedPayload = $payload.FullName
    }

    AfterEach {
        Remove-SignArtifactsSandbox -Sandbox $script:renamed
    }

    It 'Flags a renamed unsigned PE only when a subject is pinned' {
        $probe = New-Object byte[] 64
        $probe[0] = 0x4D
        $probe[1] = 0x5A
        [IO.File]::WriteAllBytes((Join-Path $script:renamedPayload 'OpenModulePlatform.Renamed.dat'), $probe)
        Set-Content -LiteralPath (Join-Path $script:renamedPayload 'OpenModulePlatform.Notes.dat') -Value 'plain text, no MZ magic'
        $archive = New-RenamedBinaryArchive -Destination $script:renamed.Root -PayloadDirectory $script:renamedPayload

        $pinned = & $script:SignArtifactsPath -Mode VerifyArchive -Path $archive -ExpectedSignerSubject 'CN=Someone Else' *>&1 | Out-String -Width 4096
        $LASTEXITCODE | Should -Be 2
        $pinned | Should -Match 'OpenModulePlatform\.Renamed\.dat'
        $pinned | Should -Not -Match 'Notes\.dat'

        $legacy = & $script:SignArtifactsPath -Mode VerifyArchive -Path $archive *>&1 | Out-String -Width 4096
        $LASTEXITCODE | Should -Be 0
    }

    It 'Rejects a renamed Microsoft-signed binary on subject mismatch and accepts it on match' {
        Copy-Item -LiteralPath (Join-Path ([Environment]::SystemDirectory) 'kernel32.dll') -Destination (Join-Path $script:renamedPayload 'OpenModulePlatform.MsRenamed.dat')
        $archive = New-RenamedBinaryArchive -Destination $script:renamed.Root -PayloadDirectory $script:renamedPayload
        $actual = (Get-AuthenticodeSignature -LiteralPath (Join-Path ([Environment]::SystemDirectory) 'kernel32.dll')).SignerCertificate.Subject

        $wrong = & $script:SignArtifactsPath -Mode VerifyArchive -Path $archive -ExpectedSignerSubject 'CN=Someone Else' *>&1 | Out-String -Width 4096
        $LASTEXITCODE | Should -Be 2
        $wrong | Should -Match 'MsRenamed\.dat'
        $wrong | Should -Match 'unexpected signer'

        $right = & $script:SignArtifactsPath -Mode VerifyArchive -Path $archive -ExpectedSignerSubject $actual *>&1 | Out-String -Width 4096
        $LASTEXITCODE | Should -Be 0
    }
}

Describe 'sign-artifacts: IgnoreExternalOverlay disables the overlay' {
    BeforeAll {
        . (Join-Path $PSScriptRoot 'Sign-Artifacts.TestHelpers.ps1')
    }

    BeforeEach {
        $script:overlaySandbox = New-SignArtifactsSandbox
        [System.IO.File]::WriteAllText($script:overlaySandbox.OverlayPath, '{ "sharedProjects": [] }', [System.Text.Encoding]::UTF8)
    }

    AfterEach {
        Remove-SignArtifactsSandbox -Sandbox $script:overlaySandbox
    }

    It 'Warns about the overlay by default but stays silent with -IgnoreExternalOverlay' {
        $without = & $script:SignArtifactsPath -Path @($script:overlaySandbox.SignRoot) -ConfigPath $script:overlaySandbox.ConfigPath -ExternalOverlayPath $script:overlaySandbox.OverlayPath *>&1 | Out-String -Width 4096
        $LASTEXITCODE | Should -Be 0
        $without | Should -Match 'codeSigning\.includePatterns'

        $with = & $script:SignArtifactsPath -Path @($script:overlaySandbox.SignRoot) -ConfigPath $script:overlaySandbox.ConfigPath -ExternalOverlayPath $script:overlaySandbox.OverlayPath -IgnoreExternalOverlay *>&1 | Out-String -Width 4096
        $LASTEXITCODE | Should -Be 0
        $with | Should -Not -Match 'codeSigning\.includePatterns'
        $with | Should -Match 'nothing to sign'
    }

    It 'Ignores even an unreadable overlay with -IgnoreExternalOverlay' {
        [System.IO.File]::WriteAllText($script:overlaySandbox.OverlayPath, '{ "codeSigning": { "includePatterns": [ ', [System.Text.Encoding]::UTF8)

        $with = & $script:SignArtifactsPath -Path @($script:overlaySandbox.SignRoot) -ConfigPath $script:overlaySandbox.ConfigPath -ExternalOverlayPath $script:overlaySandbox.OverlayPath -Strict -IgnoreExternalOverlay *>&1 | Out-String -Width 4096
        $LASTEXITCODE | Should -Be 0
        $with | Should -Match 'nothing to sign'
    }
}
