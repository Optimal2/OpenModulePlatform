# Pester assertions are supplied by the repository's pinned module.
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Pester 6 assertions are provided by the pinned module.')]
param()

Describe 'set-hostagent-credential-store.ps1: store access' {
    BeforeAll {
        $scriptPath = Join-Path $PSScriptRoot '..\scripts\deployment\set-hostagent-credential-store.ps1'
        $password = New-Object System.Security.SecureString
        foreach ($character in 'synthetic-value'.ToCharArray()) {
            $password.AppendChar($character)
        }
        $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
        $currentName = $identity.Name
        $currentSid = $identity.User.Value
        $identity.Dispose()
        $isLocalAccount = $currentName.StartsWith([Environment]::MachineName + '\', [StringComparison]::OrdinalIgnoreCase)
    }

    BeforeEach {
        $installPath = Join-Path $TestDrive ([Guid]::NewGuid().ToString('N'))
        $settingsPath = Join-Path $installPath 'appsettings.Production.json'
        $storePath = Join-Path $installPath 'store\hostagent.credentials.json'
        [void](New-Item -ItemType Directory -Path $installPath -Force)
        [System.IO.File]::WriteAllText($settingsPath, '{"HostAgent":{}}')
    }

    It 'restricts the store for a local account written as .\name and drops earlier grants' {
        # The current account keeps the fixture removable without elevation.
        if (-not $isLocalAccount) {
            Set-ItResult -Skipped -Because 'the current account is not a local account'
            return
        }
        [void](New-Item -ItemType Directory -Path (Split-Path -Parent $storePath) -Force)
        [System.IO.File]::WriteAllText($storePath, '{"formatVersion":1,"updatedUtc":"","credentials":{}}')
        $everyone = New-Object System.Security.Principal.SecurityIdentifier 'S-1-1-0'
        $acl = Get-Acl -LiteralPath $storePath
        $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($everyone, 'Read', 'Allow')))
        Set-Acl -LiteralPath $storePath -AclObject $acl

        & $scriptPath -HostAgentInstallPath $installPath -CredentialStorePath $storePath -UserName ('.\' + $currentName.Split('\')[1]) -Password $password 3>$null 6>$null

        $result = Get-Acl -LiteralPath $storePath
        $result.AreAccessRulesProtected | Should -BeTrue
        $granted = @($result.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier]) |
                ForEach-Object { $_.IdentityReference.Value } | Sort-Object -Unique)
        $expected = @(@('S-1-5-18', 'S-1-5-32-544', $currentSid) | Sort-Object -Unique)
        $granted -join ',' | Should -Be ($expected -join ',')
        $store = [System.IO.File]::ReadAllText($storePath) | ConvertFrom-Json
        $store.credentials.'hostagent:self-upgrade'.encryptedPassword | Should -Not -BeNullOrEmpty
    }

    It 'keeps inherited access on an existing store parent directory' {
        $storeDirectory = Split-Path -Parent $storePath
        [void](New-Item -ItemType Directory -Path $storeDirectory -Force)
        $before = Get-Acl -LiteralPath $storeDirectory
        $before.AreAccessRulesProtected | Should -BeFalse
        $inheritedBefore = @($before.GetAccessRules($false, $true, [Security.Principal.SecurityIdentifier]) |
                ForEach-Object { $_.IdentityReference.Value } | Sort-Object -Unique)

        & $scriptPath -HostAgentInstallPath $installPath -CredentialStorePath $storePath -UserName $currentName -Password $password 3>$null 6>$null

        $result = Get-Acl -LiteralPath $storeDirectory
        $result.AreAccessRulesProtected | Should -BeFalse
        $inheritedAfter = @($result.GetAccessRules($false, $true, [Security.Principal.SecurityIdentifier]) |
                ForEach-Object { $_.IdentityReference.Value } | Sort-Object -Unique)
        $inheritedAfter -join ',' | Should -Be ($inheritedBefore -join ',')
    }

    It 'restricts a store parent directory created by the script' {
        $storeDirectory = Split-Path -Parent $storePath
        Test-Path -LiteralPath $storeDirectory | Should -BeFalse

        & $scriptPath -HostAgentInstallPath $installPath -CredentialStorePath $storePath -UserName $currentName -Password $password 3>$null 6>$null

        $result = Get-Acl -LiteralPath $storeDirectory
        $result.AreAccessRulesProtected | Should -BeTrue
        $granted = @($result.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier]) |
                ForEach-Object { $_.IdentityReference.Value } | Sort-Object -Unique)
        $expected = @(@('S-1-5-18', 'S-1-5-32-544', $currentSid) | Sort-Object -Unique)
        $granted -join ',' | Should -Be ($expected -join ',')
    }

    It 'writes nothing when the service account cannot be resolved' {
        $missingAccount = '.\omp-missing-' + [Guid]::NewGuid().ToString('N').Substring(0, 6)

        { & $scriptPath -HostAgentInstallPath $installPath -CredentialStorePath $storePath -UserName $missingAccount -Password $password 3>$null 6>$null } |
            Should -Throw '*could not be resolved*'

        Test-Path -LiteralPath $storePath | Should -BeFalse
        [System.IO.File]::ReadAllText($settingsPath) | Should -Be '{"HostAgent":{}}'
    }
}
