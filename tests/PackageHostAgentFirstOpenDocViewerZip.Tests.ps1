# Pester assertions are supplied by the repository's pinned module.
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Pester 6 assertions are provided by the pinned module.')]
param()

Describe 'HostAgent-first prebuilt OpenDocViewer package version' {
    BeforeAll {
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $repositoryRoot = Split-Path -Parent $PSScriptRoot
        $sourcePath = Join-Path $repositoryRoot 'scripts\deployment\package-hostagent-first.ps1'
        $tokens = $null
        $errors = $null
        $ast = [System.Management.Automation.Language.Parser]::ParseFile($sourcePath, [ref]$tokens, [ref]$errors)
        $errors.Count | Should -Be 0

        # Load declarations only; the packaging body never runs.
        $functionText = @($ast.EndBlock.Statements |
                Where-Object { $_ -is [System.Management.Automation.Language.FunctionDefinitionAst] } |
                ForEach-Object { $_.Extent.Text }) -join [Environment]::NewLine
        . ([scriptblock]::Create($functionText))

        function New-TestZip {
            param(
                [Parameter(Mandatory = $true)][string]$Path,
                [Parameter(Mandatory = $true)][hashtable]$Entries
            )

            $staging = Join-Path $TestDrive ([Guid]::NewGuid().ToString('N'))
            [void](New-Item -ItemType Directory -Path $staging -Force)
            foreach ($name in $Entries.Keys) {
                $entryPath = Join-Path $staging $name
                [void](New-Item -ItemType Directory -Path (Split-Path -Parent $entryPath) -Force)
                [System.IO.File]::WriteAllText($entryPath, [string]$Entries[$name])
            }
            [System.IO.Compression.ZipFile]::CreateFromDirectory($staging, $Path)
        }
    }

    BeforeEach {
        $zipRoot = Join-Path $TestDrive ([Guid]::NewGuid().ToString('N'))
        [void](New-Item -ItemType Directory -Path $zipRoot -Force)
    }

    It 'rejects a canonical artifact package whose version differs from the resolved version' {
        $zipPath = Join-Path $zipRoot 'opendocviewer__opendocviewer_webapp__web-app__opendocviewer__1.2.0.zip'
        New-TestZip -Path $zipPath -Entries @{ 'omp-artifact-package.json' = '{"formatVersion":1}' }

        { Assert-OpenDocViewerPackageVersion -ZipPath $zipPath -ExpectedVersion '1.3.0' } |
            Should -Throw "*version '1.2.0'*differs*'1.3.0'*"
    }

    It 'accepts a canonical artifact package with the resolved version' {
        $zipPath = Join-Path $zipRoot 'opendocviewer__opendocviewer_webapp__web-app__opendocviewer__1.3.0.zip'
        New-TestZip -Path $zipPath -Entries @{ 'omp-artifact-package.json' = '{"formatVersion":1}' }

        { Assert-OpenDocViewerPackageVersion -ZipPath $zipPath -ExpectedVersion '1.3.0' } |
            Should -Not -Throw
    }

    It 'reads an available package version from the artifact manifest' {
        $zipPath = Join-Path $zipRoot 'prebuilt.zip'
        New-TestZip -Path $zipPath -Entries @{ 'omp-artifact-package.json' = '{"formatVersion":1,"version":"1.2.0"}' }

        { Assert-OpenDocViewerPackageVersion -ZipPath $zipPath -ExpectedVersion '1.3.0' } |
            Should -Throw "*version '1.2.0'*differs*'1.3.0'*"
    }

    It 'continues to accept an unversioned legacy payload for wrapping' {
        $zipPath = Join-Path $zipRoot 'OpenDocViewer-dist.zip'
        New-TestZip -Path $zipPath -Entries @{ 'index.html' = '<html></html>' }

        { Assert-OpenDocViewerPackageVersion -ZipPath $zipPath -ExpectedVersion '1.3.0' } |
            Should -Not -Throw
    }
}
