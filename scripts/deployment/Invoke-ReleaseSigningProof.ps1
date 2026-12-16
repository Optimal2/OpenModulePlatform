#requires -Version 7.0
<#
.SYNOPSIS
    Opt-in Azure proof for the release signing step. Uses at most three signatures
    (one signer probe plus the two synthetic first-party binaries).
.PARAMETER ConfigPath
    Trusted Signing configuration to use for the proof.
.PARAMETER ScratchRoot
    Directory for synthetic files. Defaults to AO_JOB_SCRATCH or the system temp directory.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$ConfigPath,
    [string]$ScratchRoot = $env:AO_JOB_SCRATCH
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'component-release-signing.ps1')

if (-not $ScratchRoot) {
    $ScratchRoot = [IO.Path]::GetTempPath()
}
$root = Join-Path (Resolve-Path -LiteralPath $ScratchRoot).Path ('omp-release-signing-proof-' + [Guid]::NewGuid().ToString('N'))

try {
    $null = New-Item -ItemType Directory -Path $root
    $project = Join-Path $root 'OpenModulePlatform.SigningProof.csproj'
    $source = Join-Path $root 'Program.cs'
    Set-Content -LiteralPath $project -Encoding ascii -Value @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
  </PropertyGroup>
</Project>
'@
    Set-Content -LiteralPath $source -Encoding ascii -Value 'System.Console.WriteLine("OMP release signing proof");'

    $ordinary = Join-Path $root 'ordinary'
    $release = Join-Path $root 'release'
    $buildOutput = & dotnet publish $project -c Release -o $ordinary --disable-build-servers -p:NuGetAudit=false 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "Synthetic component publish failed: $($buildOutput -join [Environment]::NewLine)"
    }

    $thirdParty = 'kernel32.dll'
    Copy-Item -LiteralPath (Join-Path ([Environment]::SystemDirectory) $thirdParty) -Destination $ordinary
    Copy-Item -LiteralPath $ordinary -Destination $release -Recurse
    $firstParty = @('OpenModulePlatform.SigningProof.dll', 'OpenModulePlatform.SigningProof.exe')
    $releaseDependency = Join-Path $release $thirdParty
    $originalHash = (Get-FileHash -LiteralPath $releaseDependency).Hash
    $originalSignature = Get-AuthenticodeSignature -LiteralPath $releaseDependency
    if ($originalSignature.Status -ne 'Valid' -or $originalSignature.SignerCertificate.Subject -notlike '*Microsoft*') {
        throw 'The Microsoft-signed test dependency must have a Valid signature before the proof.'
    }
    foreach ($name in $firstParty) {
        if ((Get-AuthenticodeSignature -LiteralPath (Join-Path $release $name)).Status -ne 'NotSigned') {
            throw "The synthetic binary '$name' must start unsigned."
        }
    }

    Write-Host 'A. Release signing requested with configuration'
    Invoke-OmpComponentSigning -ReleaseSigning -Mode ValidateConfiguration -ConfigPath $ConfigPath
    $probeOutput = @( & (Join-Path $PSScriptRoot 'sign-artifacts.ps1') -Mode ProbeSignerSubject -ConfigPath $ConfigPath )
    if ($probeOutput.Count -eq 0 -or [string]::IsNullOrWhiteSpace([string]$probeOutput[-1])) {
        throw 'ProbeSignerSubject returned no subject.'
    }
    $expectedSubject = ([string]$probeOutput[-1]).Trim()
    Write-Host "Learned expected signer: $expectedSubject"
    Invoke-OmpComponentSigning -ReleaseSigning -Mode Sign -Path $release -ConfigPath $ConfigPath -ExpectedSignerSubject $expectedSubject
    $archive = Join-Path $root 'release.zip'
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::CreateFromDirectory($release, $archive)
    Invoke-OmpComponentSigning -ReleaseSigning -Mode VerifyArchive -Path $archive -ExpectedSignerSubject $expectedSubject
    foreach ($name in $firstParty) {
        $signature = Get-AuthenticodeSignature -LiteralPath (Join-Path $release $name)
        if ($signature.Status -ne 'Valid') {
            throw "The release binary '$name' failed Authenticode verification."
        }
        Write-Host "$name $($signature.Status) $($signature.SignerCertificate.Subject)"
    }
    $signature = Get-AuthenticodeSignature -LiteralPath $releaseDependency
    if ((Get-FileHash -LiteralPath $releaseDependency).Hash -ne $originalHash -or
        $signature.Status -ne 'Valid' -or $signature.SignerCertificate.Thumbprint -ne $originalSignature.SignerCertificate.Thumbprint) {
        throw 'The Microsoft-signed test dependency changed.'
    }
    Write-Host "$thirdParty Valid, same SHA-256 and signer ($($signature.SignerCertificate.Subject))."

    Write-Host 'B. Release signing switch off with configuration'
    Invoke-OmpComponentSigning -Mode ValidateConfiguration -ConfigPath $ConfigPath
    Invoke-OmpComponentSigning -Mode Sign -Path $ordinary -ConfigPath $ConfigPath
    foreach ($name in $firstParty) {
        $signature = Get-AuthenticodeSignature -LiteralPath (Join-Path $ordinary $name)
        if ($signature.Status -ne 'NotSigned') {
            throw "The ordinary build binary '$name' was expected to be unsigned."
        }
        Write-Host "$name $($signature.Status)"
    }

    Write-Host 'C. Release signing requested with missing configuration'
    $missing = Join-Path $root 'missing.json'
    $output = & (Join-Path $PSScriptRoot 'sign-artifacts.ps1') -Mode ValidateConfiguration -ConfigPath $missing 2>&1
    if ($LASTEXITCODE -ne 1 -or ($output | Out-String) -notmatch 'Trusted Signing config was not found') {
        throw 'The missing configuration did not fail as expected.'
    }
    Write-Host "Missing Trusted Signing configuration rejected with exit code $LASTEXITCODE."
}
finally {
    Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
}

exit 0
