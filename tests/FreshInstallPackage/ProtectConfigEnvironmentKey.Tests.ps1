[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Assertions use the repository-pinned Pester 6.1.0 module.')]
param()

Describe 'Bootstrap protection uses the key the installer resolves' {
    BeforeAll {
        Set-StrictMode -Version Latest
        $script:repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
        $script:protector = Join-Path $script:repoRoot 'scripts/protect-bootstrap-config-secrets.ps1'

        function New-KeyProfile {
            param(
                [Parameter(Mandatory = $true)][string]$Name,
                [string]$SyntheticSecret = '',
                [string]$FileKey = '',
                [string]$VariableName = ''
            )

            $path = Join-Path $TestDrive ($Name + '.json')
            $config = [ordered]@{
                security  = [ordered]@{
                    portableEncryptionKey                    = $FileKey
                    portableEncryptionKeyEnvironmentVariable = $VariableName
                }
                hostAgent = [ordered]@{ serviceAccountPassword = $SyntheticSecret }
            }
            [System.IO.File]::WriteAllText($path, ($config | ConvertTo-Json -Depth 5), (New-Object System.Text.UTF8Encoding($false)))
            return $path
        }

        function Unprotect-FixtureSecret {
            param(
                [Parameter(Mandatory = $true)][string]$Value,
                [Parameter(Mandatory = $true)][byte[]]$Key
            )

            $parts = $Value.Split(':')
            $nonce = [Convert]::FromBase64String($parts[3])
            $cipherText = [Convert]::FromBase64String($parts[4])
            $tag = [Convert]::FromBase64String($parts[5])
            $plainText = New-Object byte[] $cipherText.Length
            $aes = [System.Security.Cryptography.AesGcm]::new($Key, $tag.Length)
            try { $aes.Decrypt($nonce, $cipherText, $tag, $plainText) }
            finally { $aes.Dispose() }
            return [System.Text.Encoding]::UTF8.GetString($plainText)
        }

        # A well-formed envelope; the script never needs to decrypt it.
        $script:envelope = 'enc:aesgcm:v1:' + [Convert]::ToBase64String((New-Object byte[] 12)) + ':' +
            [Convert]::ToBase64String((New-Object byte[] 8)) + ':' +
            [Convert]::ToBase64String((New-Object byte[] 16))
    }

    BeforeEach {
        $script:variableName = 'OMP_TEST_PORTABLE_KEY_' + [Guid]::NewGuid().ToString('N')
    }

    AfterEach {
        [Environment]::SetEnvironmentVariable($script:variableName, $null)
    }

    It 'encrypts with the environment key and keeps the key out of the file' -Skip:($PSVersionTable.PSVersion -lt [version]'7.4') {
        $keyBytes = [byte[]](1..32)
        [Environment]::SetEnvironmentVariable($script:variableName, 'base64:' + [Convert]::ToBase64String($keyBytes))
        $path = New-KeyProfile -Name 'environment-key' -SyntheticSecret 'Fixture password' -VariableName $script:variableName

        & $script:protector -Path $path

        $protected = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
        $protected.security.portableEncryptionKey | Should -Be ''
        Unprotect-FixtureSecret -Value $protected.hostAgent.serviceAccountPassword -Key $keyBytes | Should -Be 'Fixture password'
    }

    It 'prefers the environment key over a key stored in the file' -Skip:($PSVersionTable.PSVersion -lt [version]'7.4') {
        $keyBytes = [byte[]](1..32)
        $fileKey = 'base64:' + [Convert]::ToBase64String([byte[]](33..64))
        [Environment]::SetEnvironmentVariable($script:variableName, 'base64:' + [Convert]::ToBase64String($keyBytes))
        $path = New-KeyProfile -Name 'both-keys' -SyntheticSecret 'Fixture password' -FileKey $fileKey -VariableName $script:variableName

        & $script:protector -Path $path

        $protected = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
        Unprotect-FixtureSecret -Value $protected.hostAgent.serviceAccountPassword -Key $keyBytes | Should -Be 'Fixture password'
    }

    It 'refuses a named but unset environment variable and leaves the file unchanged' {
        $path = New-KeyProfile -Name 'unset-variable' -SyntheticSecret $script:envelope -VariableName $script:variableName
        $before = [System.IO.File]::ReadAllText($path)

        $failure = ''
        try { & $script:protector -Path $path } catch { $failure = $_.Exception.Message }

        $failure | Should -Match $script:variableName
        ([System.IO.File]::ReadAllText($path) -ceq $before) | Should -BeTrue
    }

    It 'refuses to add a new key beside values encrypted with an unknown key' {
        $path = New-KeyProfile -Name 'encrypted-without-key' -SyntheticSecret $script:envelope
        $before = [System.IO.File]::ReadAllText($path)

        $failure = ''
        try { & $script:protector -Path $path } catch { $failure = $_.Exception.Message }

        $failure | Should -Match 'hostAgent\.serviceAccountPassword is already encrypted'
        ([System.IO.File]::ReadAllText($path) -ceq $before) | Should -BeTrue
    }
}
