# Pester assertions are supplied by the repository's pinned module.
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Pester 6 assertions are provided by the pinned module.')]
param()

Describe 'set-hostagent-credential-store.ps1: plaintext settings' {
    BeforeAll {
        $scriptPath = Join-Path $PSScriptRoot '..\scripts\deployment\set-hostagent-credential-store.ps1'
        $password = New-Object System.Security.SecureString
        foreach ($character in 'synthetic-value'.ToCharArray()) {
            $password.AppendChar($character)
        }
        $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
        $currentName = $identity.Name
        $identity.Dispose()
    }

    BeforeEach {
        $installPath = Join-Path $TestDrive ([Guid]::NewGuid().ToString('N'))
        $settingsPath = Join-Path $installPath 'appsettings.Production.json'
        $storePath = Join-Path $installPath 'store\hostagent.credentials.json'
        [void](New-Item -ItemType Directory -Path $installPath -Force)
        $selfPlaintext = 'self-test-value'
        $servicePlaintext = 'service-test-value'
        $poolPlaintext = 'pool-test-value'
        $selfUpgrade = [pscustomobject]@{}
        $selfUpgrade | Add-Member -NotePropertyName 'ServiceAccountPassword' -NotePropertyValue $selfPlaintext
        $hostAgentSettings = [pscustomobject]@{ SelfUpgrade = $selfUpgrade }
        $hostAgentSettings | Add-Member -NotePropertyName 'ServiceAppPassword' -NotePropertyValue $servicePlaintext
        $hostAgentSettings | Add-Member -NotePropertyName 'IisAppPoolPassword' -NotePropertyValue $poolPlaintext
        $settings = @{ HostAgent = $hostAgentSettings }
        [System.IO.File]::WriteAllText($settingsPath, ($settings | ConvertTo-Json -Depth 8))
    }

    It 'removes every plaintext password whose credential is migrated' {
        $scriptWarnings = @()
        & $scriptPath -HostAgentInstallPath $installPath -CredentialStorePath $storePath -UserName $currentName -Password $password -AlsoSetDefaultServiceAppCredential -AlsoSetDefaultIisAppPoolCredential -WarningVariable scriptWarnings 3>$null 6>$null

        $result = [System.IO.File]::ReadAllText($settingsPath) | ConvertFrom-Json
        $result.HostAgent.SelfUpgrade.PSObject.Properties['ServiceAccountPassword'] | Should -BeNullOrEmpty
        $result.HostAgent.PSObject.Properties['ServiceAppPassword'] | Should -BeNullOrEmpty
        $result.HostAgent.PSObject.Properties['IisAppPoolPassword'] | Should -BeNullOrEmpty
        @($scriptWarnings).Count | Should -Be 0
    }

    It 'keeps and names unmigrated optional password settings without exposing their values' {
        $scriptWarnings = @()
        & $scriptPath -HostAgentInstallPath $installPath -CredentialStorePath $storePath -UserName $currentName -Password $password -WarningVariable scriptWarnings 3>$null 6>$null

        $result = [System.IO.File]::ReadAllText($settingsPath) | ConvertFrom-Json
        $result.HostAgent.SelfUpgrade.PSObject.Properties['ServiceAccountPassword'] | Should -BeNullOrEmpty
        $result.HostAgent.ServiceAppPassword | Should -Be $servicePlaintext
        $result.HostAgent.IisAppPoolPassword | Should -Be $poolPlaintext
        $warningText = @($scriptWarnings) -join [Environment]::NewLine
        $warningText | Should -Match 'HostAgent:ServiceAppPassword'
        $warningText | Should -Match 'HostAgent:IisAppPoolPassword'
        $warningText | Should -Not -Match $servicePlaintext
        $warningText | Should -Not -Match $poolPlaintext
        $warningText | Should -Not -Match $selfPlaintext
    }
}
