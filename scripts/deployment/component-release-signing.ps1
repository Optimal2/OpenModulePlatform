#requires -Version 5.1

function Invoke-OmpComponentSigning {
    param(
        [switch]$ReleaseSigning,
        [Parameter(Mandatory = $true)]
        [ValidateSet('ValidateConfiguration', 'Sign', 'VerifyArchive')]
        [string]$Mode,
        [string[]]$Path = @(),
        [string]$ConfigPath = '',
        [string]$ExpectedSignerSubject = ''
    )

    if (-not $ReleaseSigning) {
        if ($Mode -eq 'ValidateConfiguration') {
            Write-Host 'Component binaries are not signed because release signing was not requested.'
        }
        return
    }

    # A terminating error inside sign-artifacts.ps1 (a throw) would otherwise
    # leave $LASTEXITCODE stale from an earlier native call, so the failure
    # check below could read the wrong value. The sentinel makes any path that
    # skips the script's own exit assignment fail loudly, and the catch
    # rethrows with the mode for operators reading the log.
    $global:LASTEXITCODE = 16387
    $signScript = Join-Path $PSScriptRoot 'sign-artifacts.ps1'
    $signArguments = @{
        Mode = $Mode
        Path = $Path
        ConfigPath = $ConfigPath
    }
    if (-not [string]::IsNullOrWhiteSpace($ExpectedSignerSubject)) {
        $signArguments['ExpectedSignerSubject'] = $ExpectedSignerSubject
    }
    try {
        & $signScript @signArguments
    }
    catch {
        throw "Component release signing failed in $Mode mode: $($_.Exception.Message)"
    }
    if ($LASTEXITCODE -ne 0) {
        throw "Component release signing failed in $Mode mode with exit code $LASTEXITCODE."
    }
}
