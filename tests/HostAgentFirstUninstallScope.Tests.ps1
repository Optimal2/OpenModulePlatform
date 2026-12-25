# Pester assertions are supplied by the repository's pinned module.
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Pester 6 assertions are provided by the pinned module.')]
param()

# The uninstall script is generated as a here-string and runs on the target host.
# These tests take its text from the generator. They never run the parts that
# touch services, IIS or a real runtime folder.
Describe 'HostAgent-first uninstall: profile selection and shared folders' {
    BeforeAll {
        $sourcePath = Join-Path $PSScriptRoot '..\scripts\deployment\package-hostagent-first.ps1'
        $tokens = $null
        $errors = $null
        $ast = [System.Management.Automation.Language.Parser]::ParseFile($sourcePath, [ref]$tokens, [ref]$errors)
        $errors.Count | Should -Be 0

        $generatedText = @{}
        foreach ($statement in $ast.EndBlock.Statements) {
            if ($statement -is [System.Management.Automation.Language.AssignmentStatementAst] -and
                $statement.Left.Extent.Text -match '^\$(uninstallScript|uninstallCmd|uninstallCleanCmd)$') {
                $generatedText[$Matches[1]] = $statement.Right.Find({ param($node)
                        $node -is [System.Management.Automation.Language.StringConstantExpressionAst]
                    }, $true).Value
            }
        }
        $generatedText.Count | Should -Be 3

        $uninstallAst = [System.Management.Automation.Language.Parser]::ParseInput($generatedText['uninstallScript'], [ref]$tokens, [ref]$errors)
        $errors.Count | Should -Be 0
        $statements = @($uninstallAst.EndBlock.Statements)
        $functionText = @($statements |
                Where-Object { $_ -is [System.Management.Automation.Language.FunctionDefinitionAst] } |
                ForEach-Object { $_.Extent.Text }) -join [Environment]::NewLine
        . ([scriptblock]::Create($functionText))

        # Every statement that depends on -RemoveRuntimeFiles: plan, listing and removal.
        $removalText = @($statements |
                Where-Object {
                    $_ -isnot [System.Management.Automation.Language.FunctionDefinitionAst] -and
                    $_.Extent.Text.Contains('$RemoveRuntimeFiles')
                } | ForEach-Object { $_.Extent.Text }) -join [Environment]::NewLine
        $nothingFoundText = @($statements |
                Where-Object {
                    $_ -is [System.Management.Automation.Language.IfStatementAst] -and
                    $_.Extent.Text.Contains('Nothing was uninstalled')
                } | ForEach-Object { $_.Extent.Text }) -join [Environment]::NewLine

        function Add-HostProfile {
            param([string]$Path, [string]$Json)

            [void](New-Item -ItemType Directory -Path (Split-Path -Parent $Path) -Force)
            [System.IO.File]::WriteAllText($Path, $Json)
        }
    }

    BeforeEach {
        # Three parents above the package are searched, so all of them stay in the fixture.
        $parentRoot = Join-Path $TestDrive ([Guid]::NewGuid().ToString('N') + '\a\b\c')
        $packageRoot = Join-Path $parentRoot 'package'
        [void](New-Item -ItemType Directory -Path $packageRoot -Force)
        Add-HostProfile -Path (Join-Path $packageRoot 'configs\bootstrap.local.sample.json') -Json '{"hostAgent":{"hostKey":"sample-host"}}'
    }

    It 'keeps network folders and removes local ones' {
        Mock Remove-ConfiguredDirectory { }
        $localRoot = Join-Path $TestDrive 'runtime'
        $config = [pscustomobject]@{
            artifactStoreRoot = '\\fileserver.invalid\omp\ArtifactStore'
            hostAgent = [pscustomobject]@{
                portalPhysicalPath = ''
                webAppsRoot = (Join-Path $localRoot 'WebApps')
                localArtifactCacheRoot = ''
                servicesRoot = (Join-Path $localRoot 'Services')
                appSettings = [pscustomobject]@{
                    HostAgent = [pscustomobject]@{
                        WebAppDataProtectionKeyPath = '\\fileserver.invalid\omp\DataProtectionKeys'
                    }
                }
            }
        }
        $hostAgent = $config.hostAgent
        $RemoveRuntimeFiles = $true
        $foundAnything = $false

        $output = @(. ([scriptblock]::Create($removalText)) 6>&1 | ForEach-Object { [string]$_ })

        Should -Invoke Remove-ConfiguredDirectory -Times 0 -Exactly -ParameterFilter { $Path -like '\\fileserver.invalid\*' }
        Should -Invoke Remove-ConfiguredDirectory -Times 1 -Exactly -ParameterFilter { $Path -like '*\runtime\WebApps' }
        Should -Invoke Remove-ConfiguredDirectory -Times 1 -Exactly -ParameterFilter { $Path -like '*\runtime\Services' }
        ($output -join "`n") | Should -BeLike '*WebApps*Shared folder, kept: \\fileserver.invalid\omp\ArtifactStore*'
        $hostAgent.webAppsRoot | Should -Not -BeNullOrEmpty
    }

    It 'does not lock the generated commands to the sample config' {
        $generatedText['uninstallCmd'] | Should -Not -Match 'bootstrap\.local\.sample\.json'
        $generatedText['uninstallCleanCmd'] | Should -Not -Match 'bootstrap\.local\.sample\.json'
        $generatedText['uninstallCleanCmd'] | Should -Match '-RemoveRuntimeFiles'
    }

    It 'selects the profile beside the package that names this computer' {
        $expected = Join-Path $parentRoot 'hosts\web01\bootstrap.json'
        Add-HostProfile -Path $expected -Json '{"profile":{"machineNames":["web01.example.invalid"]}}'
        Add-HostProfile -Path (Join-Path $parentRoot 'hosts\web02\bootstrap.json') -Json '{"hostAgent":{"hostName":"WEB02"}}'

        Resolve-UninstallConfigPath -PackageRoot $packageRoot -ComputerNames @('WEB01') | Should -Be $expected
    }

    It 'finds a profile below the package configs folder' {
        $expected = Join-Path $packageRoot 'configs\hosts\web01\bootstrap.json'
        Add-HostProfile -Path $expected -Json '{"hostAgent":{"hostKey":"WEB01"}}'

        Resolve-UninstallConfigPath -PackageRoot $packageRoot -ComputerNames @('WEB01') | Should -Be $expected
    }

    It 'stops when profiles exist but none names this computer' {
        Add-HostProfile -Path (Join-Path $packageRoot 'configs\web02.json') -Json '{"hostAgent":{"hostKey":"WEB02"}}'

        { Resolve-UninstallConfigPath -PackageRoot $packageRoot -ComputerNames @('WEB01') } |
            Should -Throw '*No host profile matches*WEB01*'
    }

    It 'stops when several profiles name this computer' {
        foreach ($name in @('first', 'second')) {
            Add-HostProfile -Path (Join-Path $packageRoot "configs\$name.json") -Json '{"hostAgent":{"hostKey":"WEB01"}}'
        }

        { Resolve-UninstallConfigPath -PackageRoot $packageRoot -ComputerNames @('WEB01') } |
            Should -Throw '*More than one host profile*'
    }

    It 'uses the package sample when there is no host profile' {
        Resolve-UninstallConfigPath -PackageRoot $packageRoot -ComputerNames @('WEB01') |
            Should -Be (Join-Path $packageRoot 'bootstrap.local.sample.json')
    }

    It 'warns instead of reporting completion when nothing was found' {
        $nothingFoundText | Should -Not -BeNullOrEmpty
        # exit would end the test host.
        $block = [scriptblock]::Create($nothingFoundText.Replace('exit 1', 'return'))
        $ConfigPath = 'sample.json'
        $foundAnything = $false

        $warnings = @(& $block 3>&1)

        $warnings.Count | Should -Be 1
        [string]$warnings[0] | Should -BeLike "Nothing was uninstalled*'$ConfigPath'*"
        $foundAnything = $true
        @(& $block 3>&1).Count | Should -Be 0 -Because "foundAnything is $foundAnything"
    }
}
