#Requires -Version 5.1
<#
.SYNOPSIS
Installs the independent, fixed-name HostAgent alarm service on this machine.
.DESCRIPTION
Run on the host after upgrading HostAgent to a version that excludes Sentinel
from superseded-service cleanup. No remote service or database operations are performed.
An installed Sentinel keeps its current settings until this installer is run again.
On reinstall, an omitted service-name prefix is preserved and the two start-attempt
settings are updated. Remove the service and event source with -Uninstall; files and recovery state are
retained for inspection.

.PARAMETER ServiceNamePrefix
HostAgent service-name prefix, without the version suffix. Must match
HostAgent:SelfUpgrade:ServiceNamePrefix. An omitted prefix preserves the installed
value, or defaults to OMP.HostAgent when no installed value exists.

.PARAMETER StartHostAgentAfterFailedStart
Whether Sentinel attempts to start the stopped HostAgent after SCM records a
failed start. Accepts true or false. Defaults to true.

.PARAMETER StartAttempts
Number of start attempts, spaced by FaultRecheckSeconds. Defaults to 3.
#>
[CmdletBinding()]
param(
    [switch]$Uninstall,
    [string]$SourceDir = '',
    [string]$InstallDir = '',
    [string]$OmpRoot = '',
    [ValidateScript({ -not [string]::IsNullOrWhiteSpace($_) })]
    [string]$ServiceNamePrefix = 'OMP.HostAgent',
    [ValidateSet('true', 'false')]
    [string]$StartHostAgentAfterFailedStart = 'true',
    [ValidateRange(1, [int]::MaxValue)]
    [int]$StartAttempts = 3
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$serviceName = 'OMP.HostAgent.Sentinel'
$exeName = 'OpenModulePlatform.HostAgent.Sentinel.exe'
$ServiceNamePrefix = $ServiceNamePrefix.Trim()
$agentNamePattern = '^' + [regex]::Escape($ServiceNamePrefix) + '\.(\d+\.\d+\.\d+)$'

function Resolve-SentinelServiceNamePrefix {
    param(
        [string]$ConfigPath,
        [string]$ServiceNamePrefix,
        [switch]$PreserveExisting
    )

    if (-not $PreserveExisting) {
        return $ServiceNamePrefix.Trim()
    }
    if (Test-Path -LiteralPath $ConfigPath -PathType Leaf) {
        $config = New-Object System.Xml.XmlDocument
        $config.Load($ConfigPath)
        $setting = $config.SelectNodes('/configuration/appSettings/add') |
            Where-Object { $_.GetAttribute('key') -eq 'ServiceNamePrefix' } |
            Select-Object -First 1
        if ($null -ne $setting) {
            $installedPrefix = $setting.GetAttribute('value')
            if (-not [string]::IsNullOrWhiteSpace($installedPrefix)) {
                return $installedPrefix.Trim()
            }
        }
    }
    return 'OMP.HostAgent'
}

function Set-SentinelStartSettings {
    param(
        [string]$ConfigPath,
        [string]$StartHostAgentAfterFailedStart,
        [int]$StartAttempts,
        [string]$ServiceNamePrefix = ''
    )

    $config = New-Object System.Xml.XmlDocument
    $config.Load($ConfigPath)
    $appSettings = $config.SelectSingleNode('/configuration/appSettings')
    if ($null -eq $appSettings) {
        $appSettings = $config.DocumentElement.AppendChild($config.CreateElement('appSettings'))
    }

    $values = [ordered]@{
        StartHostAgentAfterFailedStart = $StartHostAgentAfterFailedStart.ToLowerInvariant()
        StartAttempts = $StartAttempts.ToString([Globalization.CultureInfo]::InvariantCulture)
    }
    if (-not [string]::IsNullOrWhiteSpace($ServiceNamePrefix)) {
        $values['ServiceNamePrefix'] = $ServiceNamePrefix.Trim()
    }
    foreach ($key in $values.Keys) {
        $setting = $appSettings.SelectNodes('add') |
            Where-Object { $_.GetAttribute('key') -eq $key } |
            Select-Object -First 1
        if ($null -eq $setting) {
            $setting = $appSettings.AppendChild($config.CreateElement('add'))
        }
        $setting.SetAttribute('key', $key)
        $setting.SetAttribute('value', $values[$key])
    }
    $config.Save($ConfigPath)
}

# Resolve defaults before elevation so the child does not depend on its working directory.
if ([string]::IsNullOrWhiteSpace($OmpRoot)) { $OmpRoot = $env:OMP_ROOT }
if ([string]::IsNullOrWhiteSpace($OmpRoot) -and [string]::IsNullOrWhiteSpace($InstallDir)) {
    $agents = @(Get-CimInstance Win32_Service | Where-Object { $_.Name -match $agentNamePattern })
    if ($agents.Count -ne 1 -or $agents[0].PathName -notmatch '^"([^"]+)"') {
        throw 'Cannot infer OMP root from exactly one HostAgent. Pass -OmpRoot or -InstallDir.'
    }
    $agentDirectory = Split-Path -Parent $Matches[1]
    $OmpRoot = Split-Path -Parent (Split-Path -Parent $agentDirectory)
}
if ([string]::IsNullOrWhiteSpace($InstallDir)) { $InstallDir = Join-Path $OmpRoot 'Services\HostAgentSentinel' }
$InstallDir = [IO.Path]::GetFullPath($InstallDir)
if ($InstallDir.TrimEnd('\') -eq [IO.Path]::GetPathRoot($InstallDir).TrimEnd('\')) {
    throw 'InstallDir must be a dedicated service directory, not a drive root.'
}
if (-not $Uninstall) {
    $preserveServiceNamePrefix = -not $PSBoundParameters.ContainsKey('ServiceNamePrefix')
    $ServiceNamePrefix = Resolve-SentinelServiceNamePrefix -ConfigPath (Join-Path $InstallDir "$exeName.config") `
        -ServiceNamePrefix $ServiceNamePrefix -PreserveExisting:$preserveServiceNamePrefix
    $agentNamePattern = '^' + [regex]::Escape($ServiceNamePrefix) + '\.(\d+\.\d+\.\d+)$'
    if ([string]::IsNullOrWhiteSpace($SourceDir)) {
        $SourceDir = Join-Path $PSScriptRoot '..\..\OpenModulePlatform.HostAgent.Sentinel\bin\Release\net48'
    }
    $SourceDir = [IO.Path]::GetFullPath($SourceDir)
    foreach ($file in @($exeName, "$exeName.config")) {
        if (-not (Test-Path -LiteralPath (Join-Path $SourceDir $file) -PathType Leaf)) {
            throw "Missing payload file: $file. Build Sentinel in Release or pass -SourceDir."
        }
    }
}

$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    # UAC relaunch in the same edition, never an encoded command or execution-policy bypass.
    $shellPath = (Get-Process -Id $PID).Path
    $arguments = @('-NoProfile', '-File', ('"{0}"' -f $PSCommandPath), '-InstallDir', ('"{0}"' -f $InstallDir))
    if ($Uninstall) { $arguments += '-Uninstall' }
    else {
        $arguments += @(
            '-SourceDir', ('"{0}"' -f $SourceDir)
            '-ServiceNamePrefix', ('"{0}"' -f $ServiceNamePrefix)
            '-StartHostAgentAfterFailedStart', $StartHostAgentAfterFailedStart
            '-StartAttempts', $StartAttempts.ToString([Globalization.CultureInfo]::InvariantCulture)
        )
    }
    $child = Start-Process -FilePath $shellPath -ArgumentList $arguments -Verb RunAs -WindowStyle Hidden -Wait -PassThru
    exit $child.ExitCode
}

function Invoke-ServiceControl {
    param([string[]]$Arguments)
    & sc.exe @Arguments
    if ($LASTEXITCODE -ne 0) { throw "sc.exe failed ($LASTEXITCODE): $($Arguments[0])" }
}

$binaryPath = '"{0}"' -f (Join-Path $InstallDir $exeName)
$registered = Get-CimInstance Win32_Service -Filter "Name='OMP.HostAgent.Sentinel'"
if (-not $Uninstall) {
    $incompatible = @(Get-CimInstance Win32_Service | Where-Object {
        $_.Name -match $agentNamePattern -and [version]$Matches[1] -lt [version]'0.3.263'
    })
    if ($incompatible.Count -gt 0) {
        throw 'Upgrade HostAgent to 0.3.263 or later first. Older cleanup can delete the Sentinel service.'
    }
    if ($null -ne $registered -and ($registered.PathName -ne $binaryPath -or $registered.StartName -ne 'LocalSystem')) {
        throw 'Existing Sentinel path/account differs. Uninstall explicitly before changing identity or location.'
    }
    if (Test-Path -LiteralPath $InstallDir) {
        $directoryInfo = Get-Item -LiteralPath $InstallDir
        if (($directoryInfo.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw 'InstallDir itself must not be a reparse point.'
        }
        $unexpected = @(Get-ChildItem -LiteralPath $InstallDir -Force | Where-Object { $_.Name -notin @($exeName, "$exeName.config") })
        if ($unexpected.Count -gt 0) { throw 'InstallDir contains unrelated files. Use a dedicated Sentinel directory.' }
    }
}
$existing = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
if ($null -ne $existing) {
    if ($existing.Status -ne 'Stopped') {
        Stop-Service -Name $serviceName
        $existing.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
    }
    $existing.Dispose()
}
if ($Uninstall) {
    if ($null -ne $existing) { Invoke-ServiceControl -Arguments @('delete', $serviceName) }
    if ([Diagnostics.EventLog]::SourceExists($serviceName)) { Remove-EventLog -Source $serviceName }
    Write-Host 'Sentinel service and event source removed; payload/configuration/state files retained.'
    exit 0
}

# LocalSystem needs no new credentials and can inspect SCM, WMI and process lifetime.
# The directory must not allow unprivileged users to replace a LocalSystem executable.
$null = New-Item -ItemType Directory -Path $InstallDir -Force
$stateDir = Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'OMP\HostAgentSentinel'
$null = New-Item -ItemType Directory -Path $stateDir -Force
foreach ($directory in @($InstallDir, $stateDir)) {
    $acl = New-Object Security.AccessControl.DirectorySecurity
    $acl.SetAccessRuleProtection($true, $false)
    foreach ($sid in @('S-1-5-18', 'S-1-5-32-544')) {
        $identity = New-Object Security.Principal.SecurityIdentifier($sid)
        $rule = New-Object Security.AccessControl.FileSystemAccessRule($identity, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow')
        $acl.AddAccessRule($rule)
    }
    Set-Acl -LiteralPath $directory -AclObject $acl
}
$destinationExe = Join-Path $InstallDir $exeName
if ($SourceDir.TrimEnd('\') -ne $InstallDir.TrimEnd('\')) {
    Copy-Item -LiteralPath (Join-Path $SourceDir $exeName) -Destination $destinationExe -Force
    if (-not (Test-Path -LiteralPath "$destinationExe.config")) {
        Copy-Item -LiteralPath (Join-Path $SourceDir "$exeName.config") -Destination "$destinationExe.config"
    }
}
Set-SentinelStartSettings -ConfigPath "$destinationExe.config" `
    -StartHostAgentAfterFailedStart $StartHostAgentAfterFailedStart -StartAttempts $StartAttempts `
    -ServiceNamePrefix $ServiceNamePrefix

if (-not [Diagnostics.EventLog]::SourceExists($serviceName)) {
    New-EventLog -LogName Application -Source $serviceName
}
elseif ([Diagnostics.EventLog]::LogNameFromSourceName($serviceName, '.') -ne 'Application') {
    throw 'The Sentinel source is registered in a different log. Correct the source registration before installing.'
}
if ($null -eq $existing) {
    New-Service -Name $serviceName -DisplayName 'OMP HostAgent Sentinel' -BinaryPathName $binaryPath -StartupType Automatic | Out-Null
}
else {
    Set-Service -Name $serviceName -StartupType Automatic
}
Invoke-ServiceControl -Arguments @('description', $serviceName, 'Fixed alarm point for the local versioned OMP HostAgent.')
Invoke-ServiceControl -Arguments @('failure', $serviceName, 'reset=', '86400', 'actions=', 'restart/300000/restart/300000/restart/300000')
Invoke-ServiceControl -Arguments @('failureflag', $serviceName, '1')
$startedAt = Get-Date
Start-Service -Name $serviceName
for ($attempt = 0; $attempt -lt 60; $attempt++) {
    $heartbeat = Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = $serviceName; Id = 10; StartTime = $startedAt } -MaxEvents 1 -ErrorAction SilentlyContinue
    if ($null -ne $heartbeat -and (Get-Service -Name $serviceName).Status -eq 'Running') {
        Write-Host "Sentinel Running; first OK event: $($heartbeat.TimeCreated.ToString('o'))"
        exit 0
    }
    Start-Sleep -Seconds 2
}
throw 'No OK event 10 with Sentinel Running within two minutes. Inspect Application events 100-103/110/111/200 and SCM; do not rename or relocate binaries to bypass security software.'
