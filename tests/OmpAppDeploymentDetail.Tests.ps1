# Pester 6's 'Should -Be/-Not -Match' parameters are provided by the pinned
# Pester module (6.1.0), not by the inbox Pester 3.4.0 profile the compatibility
# rule measures against; suppress for the whole file, not per assertion.
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Pester 6 dialect: parameters come from the pinned Pester module, not the inbox 3.4.0 profile.')]
param()

Describe 'App deployment detail host filtering' {
    BeforeAll {
        $script:detailScript = Join-Path (Split-Path -Parent $PSScriptRoot) 'scripts/diagnostics/Get-OmpAppDeploymentDetail.ps1'
        $script:engine = (Get-Process -Id $PID).Path
        $script:harness = Join-Path $TestDrive 'app-deployment-detail-harness.ps1'
        @'
param(
    [Parameter(Mandatory = $true)][string]$DetailScriptPath,
    [Parameter(Mandatory = $true)][int]$EnabledHostCount
)
$global:OmpTestEnabledHostCount = $EnabledHostCount

function New-Object {
    param(
        [Parameter(Position = 0)][string]$TypeName,
        [Parameter(Position = 1, ValueFromRemainingArguments = $true)][object[]]$ArgumentList
    )

    if ($TypeName -eq 'System.Data.SqlClient.SqlConnection') {
        $command = [pscustomobject]@{ CommandText = ''; CommandTimeout = 0 }
        $command | Add-Member -MemberType ScriptMethod -Name ExecuteScalar -Value {
            if ($this.CommandText -like '*SELECT COUNT(1)*FROM omp.Hosts*') {
                return $global:OmpTestEnabledHostCount
            }
            return 1
        } | Out-Null
        $connection = [pscustomobject]@{ ConnectionString = '' }
        $connection | Add-Member -MemberType ScriptMethod -Name Open -Value { } | Out-Null
        $connection | Add-Member -MemberType ScriptMethod -Name Dispose -Value { } | Out-Null
        $connection | Add-Member -MemberType ScriptMethod -Name CreateCommand -Value {
            return $script:FakeCommand
        } | Out-Null
        $script:FakeCommand = $command
        return $connection
    }

    if ($TypeName -eq 'System.Data.SqlClient.SqlDataAdapter') {
        $adapter = [pscustomobject]@{}
        $adapter | Add-Member -MemberType ScriptMethod -Name Fill -Value {
            param($Table)
            return 0
        } | Out-Null
        return $adapter
    }

    if ($ArgumentList.Count -gt 0) {
        return Microsoft.PowerShell.Utility\New-Object -TypeName $TypeName -ArgumentList $ArgumentList
    }
    return Microsoft.PowerShell.Utility\New-Object -TypeName $TypeName
}

& $DetailScriptPath -HostKey 'missing-host' -PendingOnly
exit $LASTEXITCODE
'@ | Set-Content -LiteralPath $script:harness -Encoding UTF8
    }

    It 'Rejects a host filter with no enabled host in PendingOnly mode' {
        $previousErrorActionPreference = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try {
            $output = & $script:engine -NoProfile -NonInteractive -WindowStyle Hidden `
                -File $script:harness -DetailScriptPath $script:detailScript -EnabledHostCount 0 2>&1 |
                Out-String -Width 4096
            $exitCode = $LASTEXITCODE
        }
        finally {
            $ErrorActionPreference = $previousErrorActionPreference
        }

        $exitCode | Should -Be 1 -Because $output
        $output | Should -Match "No enabled host found for HostKey 'missing-host'"
        $output | Should -Not -Match 'All in sync'
    }

    It 'Keeps an empty PendingOnly result successful for an enabled host' {
        $previousErrorActionPreference = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try {
            $output = & $script:engine -NoProfile -NonInteractive -WindowStyle Hidden `
                -File $script:harness -DetailScriptPath $script:detailScript -EnabledHostCount 1 2>&1 |
                Out-String -Width 4096
            $exitCode = $LASTEXITCODE
        }
        finally {
            $ErrorActionPreference = $previousErrorActionPreference
        }

        $exitCode | Should -Be 0 -Because $output
        $output | Should -Match 'All in sync'
    }
}
