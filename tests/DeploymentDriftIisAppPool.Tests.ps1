[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'The repository pins Pester 6 for Should assertions.')]
param()

Describe 'Deployment drift IIS pool lookup' {
    BeforeAll {
        $path = Join-Path $PSScriptRoot '../scripts/diagnostics/Get-OmpDeploymentDrift.ps1'
        if ($env:OMP_DRIFT_SCRIPT_PATH) { $path = $env:OMP_DRIFT_SCRIPT_PATH }
        . $path
        function Get-IisPoolIdentity {
            param($PoolName, $Source)
            $script:attempts += $Source
            if ($Source -eq $script:available) {
                return @{ Found = $true; IdentityType = 'ApplicationPoolIdentity'; UserName = ''; Reason = '' }
            }
            throw 'Provider unavailable'
        }
        function Import-Module { throw 'No local provider' }
    }

    It 'Reads pools in order with <available> available' -ForEach @(
        @{ available = 'ServerManager'; expected = 'ServerManager' }
        @{ available = 'WebAdministration'; expected = 'ServerManager,WebAdministration' }
        @{ available = 'neither'; expected = 'ServerManager,WebAdministration' }
    ) {
        $script:available = $available
        $script:attempts = @()
        $result = Get-IisAppPoolRunningAccount -PoolName 'ExampleApp'
        $script:attempts -join ',' | Should -Be $expected
        $result.Found | Should -Be ($available -ne 'neither')
        if ($available -eq 'neither') { $result.Reason | Should -Match 'could not be read' }
        else { $result.IdentityType | Should -Be 'ApplicationPoolIdentity' }
    }
}
