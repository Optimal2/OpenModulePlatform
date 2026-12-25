# Pester assertions are supplied by the repository's pinned module.
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Pester 6 assertions are provided by the pinned module.')]
param()

# Runs the whole installer against temporary folders. Only the administrator check
# and the calls that reach the Windows service manager are replaced.
Describe 'Manual HostAgent recovery installation' {
    BeforeAll {
        Add-Type -AssemblyName System.IO.Compression.FileSystem

        $sourcePath = Join-Path $PSScriptRoot '..\scripts\deployment\install-hostagent-manual.ps1'
        $tokens = $null
        $errors = $null
        $ast = [System.Management.Automation.Language.Parser]::ParseFile($sourcePath, [ref]$tokens, [ref]$errors)
        $errors.Count | Should -Be 0

        # The functions are loaded separately, so that mocks of them take effect.
        $functions = @($ast.EndBlock.Statements |
            Where-Object { $_ -is [System.Management.Automation.Language.FunctionDefinitionAst] } |
            Sort-Object { $_.Extent.StartOffset } -Descending)
        $script:functionText = @($functions | ForEach-Object { $_.Extent.Text }) -join [Environment]::NewLine
        $body = $ast.Extent.Text
        foreach ($function in $functions) {
            $body = $body.Remove(
                $function.Extent.StartOffset - $ast.Extent.StartOffset,
                $function.Extent.EndOffset - $function.Extent.StartOffset)
        }
        $script:installer = [scriptblock]::Create($body)

        $script:executableName = 'OpenModulePlatform.HostAgent.WindowsService.exe'

        function New-PayloadZip {
            param([string]$ZipPath, [string]$FileName, [string]$Content)

            $folder = Join-Path $TestDrive ([Guid]::NewGuid().ToString('N'))
            New-Item -ItemType Directory -Path $folder, (Split-Path -Parent $ZipPath) -Force | Out-Null
            [IO.File]::WriteAllText((Join-Path $folder $FileName), $Content)
            [IO.Compression.ZipFile]::CreateFromDirectory($folder, $ZipPath)
        }

        function New-InstalledHostAgent {
            param([string]$FolderName, [string]$HostKey)

            $folder = Join-Path $script:root $FolderName
            New-Item -ItemType Directory -Path $folder -Force | Out-Null
            [IO.File]::WriteAllText((Join-Path $folder $script:executableName), "installed $HostKey")
            $settings = @{
                HostAgent = @{
                    ServiceName = 'old'
                    Version = 'old'
                    HostKey = $HostKey
                    RuntimeMode = 'Normal'
                    TakeoverFromServiceName = ''
                    SelfUpgrade = @{
                        IsEnabled = $true
                        ServiceNamePrefix = ''
                        InstallRoot = ''
                        ServiceAccountName = ''
                    }
                    CredentialStore = @{ FilePath = '' }
                }
            }
            [IO.File]::WriteAllText(
                (Join-Path $folder 'appsettings.Production.json'),
                ($settings | ConvertTo-Json -Depth 10))
            return $folder
        }

        function Add-FakeService {
            param([string]$Version, [string]$State)

            $name = "OMP.HostAgent.$Version"
            $executable = Join-Path (Join-Path $script:root "HostAgent-$Version") $script:executableName
            $script:services[$name] = [pscustomobject]@{
                Name = $name
                State = $State
                StartMode = 'auto'
                StartName = 'LocalSystem'
                PathName = '"' + $executable + '" --service-name=' + $name
            }
        }

        function Get-InstalledSettings {
            param([string]$Version)

            $path = Join-Path (Join-Path $script:root "HostAgent-$Version") 'appsettings.Production.json'
            return (Get-Content -LiteralPath $path -Raw -Encoding UTF8 | ConvertFrom-Json).HostAgent
        }
    }

    BeforeEach {
        . ([scriptblock]::Create($script:functionText))

        $script:root = Join-Path $TestDrive ([Guid]::NewGuid().ToString('N'))
        $script:package = Join-Path $TestDrive ([Guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $script:root, $script:package -Force | Out-Null
        $script:services = @{}
        $script:failingService = ''
        $script:events = New-Object System.Collections.Generic.List[string]
        $script:parameters = @{
            SourcePath = $script:package
            Version = '0.3.361'
            InstallRoot = $script:root
            ServiceAccountName = 'LocalSystem'
        }

        Mock Test-IsAdministrator { $true }
        Mock Write-Host {}
        Mock Write-Warning {}
        Mock Get-CimInstance {
            $serviceFilter = $PesterBoundParameters['Filter']
            foreach ($service in @($script:services.Values)) {
                if (-not $serviceFilter -or $serviceFilter -eq "Name='$($service.Name)'") { $service }
            }
        }
        Mock Test-ServiceExists { $script:services.ContainsKey($Name) }
        Mock Invoke-ScChecked {
            $serviceName = $Arguments[1]
            if ($Arguments[0] -eq 'create') {
                $script:services[$serviceName] = [pscustomobject]@{
                    Name = $serviceName; State = 'Stopped'; StartMode = ''; StartName = 'LocalSystem'; PathName = ''
                }
            }

            for ($i = 2; $i -lt $Arguments.Count - 1; $i++) {
                if ($Arguments[$i] -eq 'start=') {
                    $script:services[$serviceName].StartMode = $Arguments[$i + 1]
                    $script:events.Add("$serviceName=$($Arguments[$i + 1])")
                }
            }
        }
        Mock Stop-ServiceIfRunning {
            if ($script:services.ContainsKey($Name)) { $script:services[$Name].State = 'Stopped' }
        }
        Mock Start-Service {
            foreach ($serviceName in $Name) {
                if ($serviceName -eq $script:failingService) { throw 'synthetic logon failure' }
                $script:services[$serviceName].State = 'Running'
                $script:events.Add("$serviceName started")
            }
        }
        Mock Wait-ServiceRunning {
            if ($script:services[$Name].State -ne 'Running') { throw 'synthetic start timeout' }
        }
    }

    Context 'payload selection' {
        BeforeEach {
            New-InstalledHostAgent -FolderName 'HostAgent-0.3.350' -HostKey 'previous' | Out-Null
        }

        It 'rejects a folder that only holds another HostAgent version' {
            New-PayloadZip -ZipPath (Join-Path $script:package 'omp_core__omp_hostagent__host-agent__omp-hostagent__0.3.362.zip') `
                -FileName $script:executableName -Content 'other version'

            { & $script:installer @script:parameters } | Should -Throw '*0.3.361*0.3.362*'

            $script:services.Count | Should -Be 0
            Test-Path -LiteralPath (Join-Path $script:root 'HostAgent-0.3.361') | Should -BeFalse
        }

        It 'rejects an artifact package file of another version' {
            $zip = Join-Path $script:package 'omp_core__omp_hostagent__host-agent__omp-hostagent__0.3.362.zip'
            New-PayloadZip -ZipPath $zip -FileName $script:executableName -Content 'other version'
            $script:parameters.SourcePath = $zip

            { & $script:installer @script:parameters } | Should -Throw '*0.3.362*0.3.361*'

            $script:services.Count | Should -Be 0
        }

        It 'installs the requested version when several versions are present' {
            foreach ($version in @('0.3.360', '0.3.361', '0.3.362')) {
                New-PayloadZip -ZipPath (Join-Path $script:package "omp_core__omp_hostagent__host-agent__omp-hostagent__$version.zip") `
                    -FileName $script:executableName -Content $version
            }

            & $script:installer @script:parameters

            Get-Content -LiteralPath (Join-Path $script:root "HostAgent-0.3.361\$($script:executableName)") -Raw |
                Should -BeExactly '0.3.361'
        }

        It 'does not take the Sentinel payload for HostAgent' {
            New-PayloadZip -ZipPath (Join-Path $script:package 'OpenModulePlatform.HostAgent.Sentinel.zip') `
                -FileName 'OpenModulePlatform.HostAgent.Sentinel.exe' -Content 'sentinel'
            New-PayloadZip -ZipPath (Join-Path $script:package 'OpenModulePlatform.HostAgent.WindowsService.zip') `
                -FileName $script:executableName -Content 'service'

            & $script:installer @script:parameters

            Get-Content -LiteralPath (Join-Path $script:root "HostAgent-0.3.361\$($script:executableName)") -Raw |
                Should -BeExactly 'service'
        }
    }

    Context 'settings and service switch' {
        BeforeEach {
            [IO.File]::WriteAllText((Join-Path $script:package $script:executableName), 'new')
        }

        It 'keeps the settings of the version being repaired' {
            $current = New-InstalledHostAgent -FolderName 'HostAgent-0.3.361' -HostKey 'current'
            $older = New-InstalledHostAgent -FolderName 'HostAgent-0.3.350' -HostKey 'older'
            $backup = New-InstalledHostAgent -FolderName 'HostAgent-0.3.361.backup-20260101000000' -HostKey 'backup'
            (Get-Item -LiteralPath $current).LastWriteTimeUtc = [DateTime]::UtcNow.AddDays(-3)
            (Get-Item -LiteralPath $older).LastWriteTimeUtc = [DateTime]::UtcNow.AddDays(-2)
            (Get-Item -LiteralPath $backup).LastWriteTimeUtc = [DateTime]::UtcNow.AddDays(-1)

            & $script:installer @script:parameters

            (Get-InstalledSettings -Version '0.3.361').HostKey | Should -BeExactly 'current'
        }

        It 'uses the settings of the running service for a new version' {
            $running = New-InstalledHostAgent -FolderName 'HostAgent-0.3.360' -HostKey 'running'
            New-InstalledHostAgent -FolderName 'HostAgent-0.3.350' -HostKey 'stopped' | Out-Null
            (Get-Item -LiteralPath $running).LastWriteTimeUtc = [DateTime]::UtcNow.AddDays(-3)
            Add-FakeService -Version '0.3.360' -State 'Running'
            Add-FakeService -Version '0.3.350' -State 'Stopped'

            & $script:installer @script:parameters

            (Get-InstalledSettings -Version '0.3.361').HostKey | Should -BeExactly 'running'
        }

        It 'ignores backup folders when a single version folder remains' {
            New-InstalledHostAgent -FolderName 'HostAgent-0.3.350' -HostKey 'version' | Out-Null
            New-InstalledHostAgent -FolderName 'HostAgent-0.3.350.backup-20260101000000' -HostKey 'backup' | Out-Null
            (Get-Item -LiteralPath (Join-Path $script:root 'HostAgent-0.3.350')).LastWriteTimeUtc = [DateTime]::UtcNow.AddDays(-3)

            & $script:installer @script:parameters

            (Get-InstalledSettings -Version '0.3.361').HostKey | Should -BeExactly 'version'
        }

        It 'requires an explicit settings source when the current folder is unknown' {
            New-InstalledHostAgent -FolderName 'HostAgent-0.3.350' -HostKey 'first' | Out-Null
            New-InstalledHostAgent -FolderName 'HostAgent-0.3.360' -HostKey 'second' | Out-Null

            { & $script:installer @script:parameters } | Should -Throw '*-SettingsSourcePath*'

            $script:services.Count | Should -Be 0
        }

        It 'adds settings that the first installation never wrote' {
            $folder = Join-Path $script:root 'HostAgent-0.3.350'
            New-Item -ItemType Directory -Path $folder -Force | Out-Null
            [IO.File]::WriteAllText(
                (Join-Path $folder 'appsettings.Production.json'),
                '{"HostAgent":{"ServiceName":"OMP.HostAgent.0.3.350","Version":"0.3.350","SelfUpgrade":{"InstallRoot":"C:\\OMP"}}}')

            & $script:installer @script:parameters

            $settings = Get-InstalledSettings -Version '0.3.361'
            $settings.Version | Should -BeExactly '0.3.361'
            $settings.RuntimeMode | Should -BeExactly 'Normal'
            $settings.TakeoverFromServiceName | Should -BeExactly ''
            $settings.SelfUpgrade.IsEnabled | Should -BeFalse
            $settings.SelfUpgrade.InstallRoot | Should -BeExactly $script:root
        }

        It 'protects the copied credential store from other local accounts' {
            $folder = New-InstalledHostAgent -FolderName 'HostAgent-0.3.350' -HostKey 'previous'
            [IO.File]::WriteAllText((Join-Path $folder 'hostagent.credentials.json'), '{"credentials":{}}')

            & $script:installer @script:parameters

            $acl = Get-Acl -LiteralPath (Join-Path $script:root 'HostAgent-0.3.361\hostagent.credentials.json')
            $acl.AreAccessRulesProtected | Should -BeTrue
            $rules = @($acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier]))
            @($rules | ForEach-Object { $_.IdentityReference.Value } | Sort-Object -Unique) |
                Should -Be @('S-1-5-18', 'S-1-5-32-544')
        }

        It 'resolves service account <AccountName> to <Sid>' -ForEach @(
            @{ AccountName = '.\LocalSystem'; Sid = 'S-1-5-18' },
            @{ AccountName = 'NT AUTHORITY\SYSTEM'; Sid = 'S-1-5-18' },
            @{ AccountName = 'LOCAL SERVICE'; Sid = 'S-1-5-19' },
            @{ AccountName = 'NT AUTHORITY\NetworkService'; Sid = 'S-1-5-20' },
            @{ AccountName = 'NT SERVICE\TrustedInstaller'; Sid = 'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464' }
        ) {
            (Resolve-AccountSid -AccountName $AccountName).Value | Should -BeExactly $Sid
        }

        It 'resolves the virtual account of a service that is not created yet' {
            (Resolve-AccountSid -AccountName 'NT SERVICE\OMP.HostAgent.0.0.0-not-installed').Value |
                Should -Match '^S-1-5-80(?:-\d+){5}$'
        }

        It 'restores the running service when the new one does not start' {
            New-InstalledHostAgent -FolderName 'HostAgent-0.3.350' -HostKey 'previous' | Out-Null
            Add-FakeService -Version '0.3.350' -State 'Running'
            $script:failingService = 'OMP.HostAgent.0.3.361'

            { & $script:installer @script:parameters -DisableOtherHostAgentServices -StartService } |
                Should -Throw '*synthetic logon failure*'

            $script:services['OMP.HostAgent.0.3.350'].State | Should -BeExactly 'Running'
            $script:services['OMP.HostAgent.0.3.350'].StartMode | Should -BeExactly 'auto'
            $script:services['OMP.HostAgent.0.3.361'].StartMode | Should -BeExactly 'disabled'
        }

        It 'restores the previous folder when a repaired version does not start' {
            New-InstalledHostAgent -FolderName 'HostAgent-0.3.361' -HostKey 'current' | Out-Null
            Add-FakeService -Version '0.3.361' -State 'Stopped'
            $script:failingService = 'OMP.HostAgent.0.3.361'

            { & $script:installer @script:parameters -SettingsSourcePath (Join-Path $script:root 'HostAgent-0.3.361') -StartService } |
                Should -Throw '*synthetic logon failure*'

            Get-Content -LiteralPath (Join-Path $script:root "HostAgent-0.3.361\$($script:executableName)") -Raw |
                Should -BeExactly 'installed current'
            @(Get-ChildItem -LiteralPath $script:root -Directory).Count | Should -Be 1
        }

        It 'disables the other services only after the new one runs' {
            New-InstalledHostAgent -FolderName 'HostAgent-0.3.350' -HostKey 'previous' | Out-Null
            Add-FakeService -Version '0.3.350' -State 'Running'

            & $script:installer @script:parameters -DisableOtherHostAgentServices -StartService

            $started = $script:events.IndexOf('OMP.HostAgent.0.3.361 started')
            $disabled = $script:events.IndexOf('OMP.HostAgent.0.3.350=disabled')
            $started | Should -BeGreaterOrEqual 0
            $disabled | Should -BeGreaterThan $started
            $script:services['OMP.HostAgent.0.3.350'].State | Should -BeExactly 'Stopped'
        }

        It 'changes nothing and does not fail with -WhatIf' {
            New-InstalledHostAgent -FolderName 'HostAgent-0.3.350' -HostKey 'previous' | Out-Null

            { & $script:installer @script:parameters -WhatIf } | Should -Not -Throw

            $script:services.Count | Should -Be 0
            @(Get-ChildItem -LiteralPath $script:root).Name | Should -Be @('HostAgent-0.3.350')
        }
    }
}
