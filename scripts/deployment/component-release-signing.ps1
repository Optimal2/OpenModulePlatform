#requires -Version 5.1

function Invoke-OmpComponentSigning {
    param(
        [switch]$ReleaseSigning,
        [Parameter(Mandatory = $true)]
        [ValidateSet('ValidateConfiguration', 'Sign', 'VerifyArchive')]
        [string]$Mode,
        [string[]]$Path = @(),
        [string]$ConfigPath = ''
    )

    if (-not $ReleaseSigning) {
        if ($Mode -eq 'ValidateConfiguration') {
            Write-Host 'Component binaries are not signed because release signing was not requested.'
        }
        return
    }

    $signScript = Join-Path $PSScriptRoot 'sign-artifacts.ps1'
    & $signScript -Mode $Mode -Path $Path -ConfigPath $ConfigPath
    if ($LASTEXITCODE -ne 0) {
        throw "Component release signing failed in $Mode mode with exit code $LASTEXITCODE."
    }
}
