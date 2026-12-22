# Pester 6's 'Should -Be/-Not -Be/-Match' parameters are provided by the pinned
# Pester module (6.1.0), not by the inbox Pester 3.4.0 profile the compatibility
# rule measures against; suppress for the whole file, not per assertion.
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Pester 6 dialect: parameters come from the pinned Pester module, not the inbox 3.4.0 profile.')]
param()
<#
.SYNOPSIS
Stub HTTP server helpers for DeploymentDriftWebHealth.Tests.ps1.

.DESCRIPTION
Starts a System.Net.HttpListener on a free 127.0.0.1 port inside a background
job (no admin URLACL is needed for loopback). Each request path is appended to
a log file so tests can prove which URLs the probe did (and did not) request.
Routes, the log and the ready marker travel as plain arguments; the job parses
the routes from JSON because nested hashtables do not survive the job
serialization boundary intact.
#>

function Get-DriftStubFreePort {
    $listener = New-Object System.Net.Sockets.TcpListener([System.Net.IPAddress]::Loopback, 0)
    try {
        $listener.Start()
        $endpoint = $listener.LocalEndpoint -as [System.Net.IPEndPoint]
        return $endpoint.Port
    }
    finally {
        $listener.Stop()
    }
}

function Start-DriftStubServer {
    param(
        [int]$Port,
        [string]$RoutesJson,
        [string]$LogFile,
        [string]$ReadyFile,
        [int]$MaxRequests = 100
    )
    if (Test-Path -LiteralPath $LogFile) { Remove-Item -LiteralPath $LogFile -Force }
    if (Test-Path -LiteralPath $ReadyFile) { Remove-Item -LiteralPath $ReadyFile -Force }
    $job = Start-Job -ScriptBlock {
        param($Port, $RoutesJson, $LogFile, $ReadyFile, $MaxRequests)
        $ErrorActionPreference = 'Stop'
        $routes = $RoutesJson | ConvertFrom-Json
        $listener = New-Object System.Net.HttpListener
        $listener.Prefixes.Add(('http://127.0.0.1:{0}/' -f $Port))
        $listener.Start()
        New-Item -Path $ReadyFile -ItemType File -Force | Out-Null
        $served = 0
        $deadline = (Get-Date).AddSeconds(120)
        try {
            while ($served -lt $MaxRequests -and (Get-Date) -lt $deadline) {
                $task = $listener.GetContextAsync()
                while (-not $task.AsyncWaitHandle.WaitOne(200)) {
                    if ($served -ge $MaxRequests -or (Get-Date) -ge $deadline) { break }
                }
                if (-not $task.IsCompleted) { continue }
                $context = $task.Result
                $served++
                $path = $context.Request.Url.AbsolutePath
                Add-Content -LiteralPath $LogFile -Value $path
                $entry = $null
                foreach ($property in $routes.PSObject.Properties) {
                    if ($property.Name -eq $path -or $property.Name -eq $path.TrimStart('/')) { $entry = $property.Value }
                }
                $status = 404
                $location = ''
                $body = 'stub: no route'
                $hang = $false
                if ($null -ne $entry) {
                    $status = [int]$entry.status
                    if ($null -ne $entry.location) { $location = [string]$entry.location }
                    if ($null -ne $entry.body) { $body = [string]$entry.body }
                    if ($null -ne $entry.hang) { $hang = [bool]$entry.hang }
                }
                if ($hang) {
                    # The request was accepted and logged, but no response bytes
                    # are sent. The timeout test is the last stub-server test;
                    # AfterAll stops this job and closes the listener.
                    Start-Sleep -Seconds 120
                    continue
                }
                $response = $context.Response
                $response.StatusCode = $status
                if ($location -ne '') { $response.Headers.Add('Location', $location) }
                $bytes = [System.Text.Encoding]::UTF8.GetBytes($body)
                $response.ContentLength64 = $bytes.Length
                $response.OutputStream.Write($bytes, 0, $bytes.Length)
                $response.OutputStream.Close()
            }
        }
        finally {
            $listener.Stop()
            $listener.Close()
        }
    } -ArgumentList @($Port, $RoutesJson, $LogFile, $ReadyFile, $MaxRequests)
    return $job
}

function Wait-DriftStubReady {
    param([string]$ReadyFile, [int]$TimeoutSeconds = 20)
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while (-not (Test-Path -LiteralPath $ReadyFile)) {
        if ((Get-Date) -ge $deadline) { throw "stub server did not become ready within $TimeoutSeconds s" }
        Start-Sleep -Milliseconds 100
    }
}

function Stop-DriftStubServer {
    param($Job)
    if ($null -ne $Job -and $Job.State -eq 'Running') {
        Stop-Job -Job $Job | Out-Null
    }
    if ($null -ne $Job) { Remove-Job -Job $Job -Force | Out-Null }
}

function Get-DriftStubLog {
    param([string]$LogFile)
    if (-not (Test-Path -LiteralPath $LogFile)) { return @() }
    return @(Get-Content -LiteralPath $LogFile)
}
