# Pester 6's 'Should -Be/-Not -Be/-Match' parameters are provided by the pinned
# Pester module (6.1.0), not by the inbox Pester 3.4.0 profile the compatibility
# rule measures against; suppress for the whole file, not per assertion.
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Pester 6 dialect: parameters come from the pinned Pester module, not the inbox 3.4.0 profile.')]
param()
<#
.SYNOPSIS
Pester tests for the web health probe in scripts/diagnostics/Get-OmpDeploymentDrift.ps1.

.DESCRIPTION
The drift script must stop reporting an app as fine when its web app does not
start (a relative image root that fails only outside Development once returned
HTTP 500.30 while the drift check reported every app in sync). These suites
dot-source the shipping script -- its tail runs nothing when dot-sourced -- so
the probe functions are tested without SQL Server, and exercise them against a
local HttpListener stub server. OMP_DRIFT_SCRIPT_PATH may point the suites at
another copy of the drift script (the red/green proof runs them against the
pre-change script); it defaults to the repository copy.
#>

Describe 'drift web health: URL resolution and status classification' {
    BeforeAll {
        $repositoryRoot = Split-Path -Parent $PSScriptRoot
        . (Join-Path $PSScriptRoot 'DeploymentDriftWebHealth.TestHelpers.ps1')
        $script:driftScript = Join-Path $repositoryRoot 'scripts/diagnostics/Get-OmpDeploymentDrift.ps1'
        if ($env:OMP_DRIFT_SCRIPT_PATH -and (Test-Path -LiteralPath $env:OMP_DRIFT_SCRIPT_PATH -PathType Leaf)) {
            $script:driftScript = $env:OMP_DRIFT_SCRIPT_PATH
        }
        . $script:driftScript
    }

    It 'Combines BaseUrl and RoutePath' {
        $resolved = Resolve-WebAppProbeUrl -BaseUrl 'http://127.0.0.1:8088/' -RoutePath 'my-app'
        $resolved.Resolved | Should -Be $true
        $resolved.Url | Should -Be 'http://127.0.0.1:8088/my-app'
    }

    It 'Lets PublicUrl win over BaseUrl and RoutePath' {
        $resolved = Resolve-WebAppProbeUrl -BaseUrl 'http://127.0.0.1:8088' -RoutePath 'my-app' -PublicUrl 'https://127.0.0.1:8443/other'
        $resolved.Resolved | Should -Be $true
        $resolved.Url | Should -Be 'https://127.0.0.1:8443/other'
    }

    It 'Falls back to InstallationName when RoutePath is empty' {
        $resolved = Resolve-WebAppProbeUrl -BaseUrl 'http://127.0.0.1:8088' -InstallationName 'my-app'
        $resolved.Resolved | Should -Be $true
        $resolved.Url | Should -Be 'http://127.0.0.1:8088/my-app'
    }

    It 'Treats the portal installation as the site root' {
        $resolved = Resolve-WebAppProbeUrl -BaseUrl 'http://127.0.0.1:8088' -InstallationName 'portal'
        $resolved.Resolved | Should -Be $true
        $resolved.Url | Should -Be 'http://127.0.0.1:8088/'
    }

    It 'Reports unresolved when no base address and no PublicUrl exist' {
        $resolved = Resolve-WebAppProbeUrl -RoutePath 'my-app'
        $resolved.Resolved | Should -Be $false
        $resolved.Url | Should -Be ''
        $resolved.Reason | Should -Not -BeNullOrEmpty
    }

    It 'Reports unresolved when the base address is not absolute http(s)' {
        $resolved = Resolve-WebAppProbeUrl -BaseUrl 'not-a-url' -RoutePath 'my-app'
        $resolved.Resolved | Should -Be $false
    }

    It 'Lets ProbeBaseUrl override the host base and PublicUrl' {
        $resolved = Resolve-WebAppProbeUrl -BaseUrl 'http://127.0.0.1:8088' -RoutePath 'my-app' `
            -PublicUrl 'https://127.0.0.1:8443/other' -BaseUrlOverride 'http://127.0.0.1:9999'
        $resolved.Resolved | Should -Be $true
        $resolved.Url | Should -Be 'http://127.0.0.1:9999/my-app'
    }

    It 'Classifies <Code> as Started' -TestCases @(
        @{ Code = 200 }, @{ Code = 301 }, @{ Code = 302 }, @{ Code = 401 }, @{ Code = 403 }
    ) {
        param($Code)
        $classification = Get-WebAppHealthClass -StatusCode $Code
        $classification.HealthClass | Should -Be 'Started'
    }

    It 'Classifies <Code> as NotHealthy' -TestCases @(
        @{ Code = 500 }, @{ Code = 503 }
    ) {
        param($Code)
        $classification = Get-WebAppHealthClass -StatusCode $Code
        $classification.HealthClass | Should -Be 'NotHealthy'
    }

    It 'Classifies 404 on the derived base path as NotReached' {
        $classification = Get-WebAppHealthClass -StatusCode 404
        $classification.HealthClass | Should -Be 'NotReached'
        $classification.Unexpected | Should -Be $true
    }

    It 'Classifies <Code> outside the started set as Responded' -TestCases @(
        @{ Code = 303 }, @{ Code = 307 }, @{ Code = 308 }, @{ Code = 400 }, @{ Code = 405 }
    ) {
        param($Code)
        $classification = Get-WebAppHealthClass -StatusCode $Code
        $classification.HealthClass | Should -Be 'Responded'
        $classification.Unexpected | Should -Be $true
    }

    It 'Merges Started as converged' {
        $entries = @(
            [pscustomobject]@{ HostKey = 'stub'; AppInstanceKey = 'a'; HealthClass = 'Started'; HttpStatusCode = 200; Reason = '' }
        )
        $merged = Merge-WebAppHealth -Converged $true -Notes @() -WebHealth $entries
        $merged.Converged | Should -Be $true
    }

    It 'Merges Responded as converged and keeps the exit code at 0' {
        $entries = @(
            [pscustomobject]@{ HostKey = 'stub'; AppInstanceKey = 'a'; HealthClass = 'Responded'; HttpStatusCode = 400; Reason = 'Responded with an unexpected status; the app answered, so it started.' }
        )
        $merged = Merge-WebAppHealth -Converged $true -Notes @() -WebHealth $entries
        $merged.Converged | Should -Be $true
        @($merged.Notes).Count | Should -Be 0
        Get-DriftExitCode -Converged $merged.Converged | Should -Be 0
    }

    It 'Merges NotReached as not converged and records the 404 code' {
        $entries = @(
            [pscustomobject]@{ HostKey = 'stub'; AppInstanceKey = 'a'; HealthClass = 'NotReached'; HttpStatusCode = 404; Reason = 'The derived base path returned 404; the app was not reached.' }
        )
        $merged = Merge-WebAppHealth -Converged $true -Notes @() -WebHealth $entries
        $merged.Converged | Should -Be $false
        $merged.Notes -join "`n" | Should -Match 'HTTP 404'
        $merged.Notes -join "`n" | Should -Match 'not reached'
        Get-DriftExitCode -Converged $merged.Converged | Should -Be 2
    }

    It 'Lists Responded apps with their HTTP code in the human-readable output' {
        $snapshot = [pscustomobject]@{
            Converged = $true
            CheckedUtc = '2026-01-01T00:00:00Z'
            MaxStateAgeSeconds = 300
            Notes = @()
            Hosts = @()
            ArtifactIssues = @()
            RequiredArtifacts = @()
            Workers = @()
            WorkerIssues = @()
            WebHealth = @(
                [pscustomobject]@{ HostKey = 'stub'; AppInstanceKey = 'app-ok'; HealthClass = 'Started'; HttpStatusCode = 200; Reason = '' }
                [pscustomobject]@{ HostKey = 'stub'; AppInstanceKey = 'app-badreq'; HealthClass = 'Responded'; HttpStatusCode = 400; Reason = 'Responded with an unexpected status; the app answered, so it started.' }
            )
        }
        $output = (& { Write-Snapshot -Snapshot $snapshot } 6>&1 | Out-String)
        $output | Should -Match 'Responded apps'
        $output | Should -Match "stub: web app 'app-badreq' responded with HTTP 400"
    }

    It 'Merges NotHealthy as not converged and records the code' {
        $entries = @(
            [pscustomobject]@{ HostKey = 'stub'; AppInstanceKey = 'a'; HealthClass = 'NotHealthy'; HttpStatusCode = 500; Reason = 'Server error.' }
        )
        $merged = Merge-WebAppHealth -Converged $true -Notes @() -WebHealth $entries
        $merged.Converged | Should -Be $false
        $merged.Notes -join "`n" | Should -Match 'HTTP 500'
        Get-DriftExitCode -Converged $merged.Converged | Should -Be 2
    }

    It 'Merges Unmeasured as not converged, never healthy' {
        $entries = @(
            [pscustomobject]@{ HostKey = 'stub'; AppInstanceKey = 'a'; HealthClass = 'Unmeasured'; HttpStatusCode = $null; Reason = 'No response within the probe timeout.' }
        )
        $merged = Merge-WebAppHealth -Converged $true -Notes @('earlier note') -WebHealth $entries
        $merged.Converged | Should -Be $false
        $merged.Notes -join "`n" | Should -Match 'unknown is not healthy'
        $merged.Notes -join "`n" | Should -Match 'earlier note'
        Get-DriftExitCode -Converged $merged.Converged | Should -Be 2
    }
}

Describe 'drift web health: HTTP probe against a stub server' {
    BeforeAll {
        $repositoryRoot = Split-Path -Parent $PSScriptRoot
        . (Join-Path $PSScriptRoot 'DeploymentDriftWebHealth.TestHelpers.ps1')
        $script:driftScript = Join-Path $repositoryRoot 'scripts/diagnostics/Get-OmpDeploymentDrift.ps1'
        if ($env:OMP_DRIFT_SCRIPT_PATH -and (Test-Path -LiteralPath $env:OMP_DRIFT_SCRIPT_PATH -PathType Leaf)) {
            $script:driftScript = $env:OMP_DRIFT_SCRIPT_PATH
        }
        . $script:driftScript
        $script:port = Get-DriftStubFreePort
        $script:base = ('http://127.0.0.1:{0}' -f $script:port)
        $script:logFile = Join-Path $TestDrive 'stub-requests.log'
        $script:readyFile = Join-Path $TestDrive 'stub-ready.txt'
        $routes = @{
            ok        = @{ status = 200; body = 'ok' }
            moved     = @{ status = 301; location = '/ok'; body = 'moved' }
            redir     = @{ status = 302; location = '/boom'; body = 'login redirect' }
            boom      = @{ status = 500; body = 'broken target' }
            denied    = @{ status = 401; body = 'login required' }
            forbidden = @{ status = 403; body = 'forbidden' }
            broken    = @{ status = 500; body = 'broken app' }
            down      = @{ status = 503; body = 'unavailable' }
            badreq    = @{ status = 400; body = 'bad request' }
            missing   = @{ status = 404; body = 'no such page' }
            timeout   = @{ status = 200; body = 'never sent'; hang = $true }
        }
        $script:stubJob = Start-DriftStubServer -Port $script:port `
            -RoutesJson ($routes | ConvertTo-Json -Depth 4 -Compress) `
            -LogFile $script:logFile -ReadyFile $script:readyFile
        Wait-DriftStubReady -ReadyFile $script:readyFile
    }

    AfterAll {
        Stop-DriftStubServer -Job $script:stubJob
    }

    It 'Probes 200 as Started through the row seam' {
        $rows = @(
            [pscustomobject]@{ HostKey = 'stub'; AppInstanceKey = 'app-ok'; BaseUrl = ''; RoutePath = 'ok'; PublicUrl = ''; InstallationName = '' }
        )
        $health = @(Get-WebAppHealth -ProbeRows $rows -TimeoutSeconds 10 -BaseUrlOverride $script:base)
        $health.Count | Should -Be 1
        $health[0].HealthClass | Should -Be 'Started'
        $health[0].HttpStatusCode | Should -Be 200
    }

    It 'Probes <Code> at /<Route> as Started' -TestCases @(
        @{ Code = 301; Route = 'moved' }
        @{ Code = 302; Route = 'redir' }
        @{ Code = 401; Route = 'denied' }
        @{ Code = 403; Route = 'forbidden' }
    ) {
        param($Code, $Route)
        $probe = Invoke-WebAppProbe -Url ('{0}/{1}' -f $script:base, $Route) -TimeoutSeconds 10
        $probe.HttpStatusCode | Should -Be $Code
        $probe.HealthClass | Should -Be 'Started'
    }

    It 'Does not follow a 302 to a target that would return 500' {
        $probe = Invoke-WebAppProbe -Url ('{0}/redir' -f $script:base) -TimeoutSeconds 10
        $probe.HttpStatusCode | Should -Be 302
        $probe.HealthClass | Should -Be 'Started'
        $log = Get-DriftStubLog -LogFile $script:logFile
        $log | Should -Contain '/redir'
        $log | Should -Not -Contain '/boom'
    }

    It 'Probes 500 as NotHealthy and fails convergence with exit 2' {
        $rows = @(
            [pscustomobject]@{ HostKey = 'stub'; AppInstanceKey = 'app-broken'; BaseUrl = ''; RoutePath = 'broken'; PublicUrl = ''; InstallationName = '' }
        )
        $health = @(Get-WebAppHealth -ProbeRows $rows -TimeoutSeconds 10 -BaseUrlOverride $script:base)
        $health[0].HealthClass | Should -Be 'NotHealthy'
        $health[0].HttpStatusCode | Should -Be 500
        $merged = Merge-WebAppHealth -Converged $true -Notes @() -WebHealth $health
        $merged.Converged | Should -Be $false
        $merged.Notes -join "`n" | Should -Match 'HTTP 500'
        Get-DriftExitCode -Converged $merged.Converged | Should -Be 2
    }

    It 'Probes 503 as NotHealthy' {
        $probe = Invoke-WebAppProbe -Url ('{0}/down' -f $script:base) -TimeoutSeconds 10
        $probe.HealthClass | Should -Be 'NotHealthy'
        $probe.HttpStatusCode | Should -Be 503
    }

    It 'Probes 404 on the derived base path as NotReached and blocks convergence (exit 2)' {
        $rows = @(
            [pscustomobject]@{ HostKey = 'stub'; AppInstanceKey = 'app-missing'; BaseUrl = ''; RoutePath = 'missing'; PublicUrl = ''; InstallationName = '' }
        )
        $health = @(Get-WebAppHealth -ProbeRows $rows -TimeoutSeconds 10 -BaseUrlOverride $script:base)
        $health.Count | Should -Be 1
        $health[0].HealthClass | Should -Be 'NotReached'
        $health[0].HttpStatusCode | Should -Be 404
        $health[0].Reason | Should -Match 'not reached'
        $merged = Merge-WebAppHealth -Converged $true -Notes @() -WebHealth $health
        $merged.Converged | Should -Be $false
        $merged.Notes -join "`n" | Should -Match 'HTTP 404'
        Get-DriftExitCode -Converged $merged.Converged | Should -Be 2
    }

    It 'Probes 400 as Responded and keeps the run converged (exit 0)' {
        $rows = @(
            [pscustomobject]@{ HostKey = 'stub'; AppInstanceKey = 'app-badreq'; BaseUrl = ''; RoutePath = 'badreq'; PublicUrl = ''; InstallationName = '' }
        )
        $health = @(Get-WebAppHealth -ProbeRows $rows -TimeoutSeconds 10 -BaseUrlOverride $script:base)
        $health.Count | Should -Be 1
        $health[0].HealthClass | Should -Be 'Responded'
        $health[0].HttpStatusCode | Should -Be 400
        $health[0].Reason | Should -Match 'Responded with an unexpected status'
        $merged = Merge-WebAppHealth -Converged $true -Notes @() -WebHealth $health
        $merged.Converged | Should -Be $true
        @($merged.Notes).Count | Should -Be 0
        Get-DriftExitCode -Converged $merged.Converged | Should -Be 0
    }

    It 'Records an unexpected status as Responded with a fixed reason' {
        $probe = Invoke-WebAppProbe -Url ('{0}/badreq' -f $script:base) -TimeoutSeconds 10
        $probe.HealthClass | Should -Be 'Responded'
        $probe.HttpStatusCode | Should -Be 400
        $probe.Reason | Should -Be 'Responded with an unexpected status; the app answered, so it started.'
    }

    It 'Probes a closed port as Unmeasured and not healthy' {
        $closedPort = Get-DriftStubFreePort
        $rows = @(
            [pscustomobject]@{ HostKey = 'stub'; AppInstanceKey = 'app-gone'; BaseUrl = ''; RoutePath = 'ok'; PublicUrl = ''; InstallationName = '' }
        )
        $health = @(Get-WebAppHealth -ProbeRows $rows -TimeoutSeconds 10 -BaseUrlOverride ('http://127.0.0.1:{0}' -f $closedPort))
        $health[0].HealthClass | Should -Be 'Unmeasured'
        $health[0].HttpStatusCode | Should -BeNullOrEmpty
        $merged = Merge-WebAppHealth -Converged $true -Notes @() -WebHealth $health
        $merged.Converged | Should -Be $false
        Get-DriftExitCode -Converged $merged.Converged | Should -Be 2
    }

    It 'Times out a listener that accepts but never answers as Unmeasured, never healthy' {
        $rows = @(
            [pscustomobject]@{ HostKey = 'stub'; AppInstanceKey = 'app-timeout'; BaseUrl = ''; RoutePath = 'timeout'; PublicUrl = ''; InstallationName = '' }
        )
        $health = @(Get-WebAppHealth -ProbeRows $rows -TimeoutSeconds 1 -BaseUrlOverride $script:base)
        $health.Count | Should -Be 1
        $health[0].HealthClass | Should -Be 'Unmeasured'
        $health[0].HttpStatusCode | Should -BeNullOrEmpty
        $health[0].Reason | Should -Be 'No response within the probe timeout.'
        Get-DriftStubLog -LogFile $script:logFile | Should -Contain '/timeout'
        $merged = Merge-WebAppHealth -Converged $true -Notes @() -WebHealth $health
        $merged.Converged | Should -Be $false
        $merged.Notes -join "`n" | Should -Match 'unknown is not healthy'
        Get-DriftExitCode -Converged $merged.Converged | Should -Be 2
    }
}
