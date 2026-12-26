# Mirror HostDeploymentWarningLocalizer.SplitDiagnostics. SQL supplies the
# status before LastWarning, so informational lines cannot hide other drift.
function Resolve-DeploymentDiagnostic {
    param([string]$Status, [string]$LastWarning)

    $warnings = @()
    $information = @()
    foreach ($line in ($LastWarning -split "\r?\n")) {
        if ($line.Length -eq 0) { continue }
        if ($line.StartsWith('{')) {
            try {
                $item = ConvertFrom-Json -InputObject $line -ErrorAction Stop
                $names = $item.PSObject.Properties.Name
                if ($names -ccontains 'code' -and $item.code -is [string] -and
                    $item.code -ceq 'SqlAccess.Unmeasured' -and
                    $names -ccontains 'params' -and $item.params -is [array] -and
                    @($item.params | Where-Object { $_ -is [string] }).Count -in 1, 2) {
                    $information += $line
                    continue
                }
            }
            catch {
                # Malformed diagnostics remain visible as warnings.
            }
        }
        $warnings += $line
    }
    if ($warnings.Count -and $Status -ne 'Failed') { $Status = 'Warning' }
    [pscustomobject]@{
        Status = $Status
        Warnings = $warnings -join [Environment]::NewLine
        Information = $information
    }
}
