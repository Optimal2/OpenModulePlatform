# Reads the same deployment-drift picture as the Portal's Host deployments page
# (HostDrift summary/details) plus artifact provisioning and worker runtime
# state, directly from the database. Built for scripted deploy verification:
#
#   Get-OmpDeploymentDrift.ps1                  # human-readable status
#   Get-OmpDeploymentDrift.ps1 -Json            # machine-readable snapshot
#   Get-OmpDeploymentDrift.ps1 -Wait -TimeoutSeconds 300
#                                               # poll until converged (exit 0),
#                                               # timeout (exit 2) or error (1)
#
# Converged means, for every enabled host that matched:
#   * every desired app instance is classified InSync -- DesiredApps == InSync,
#     not "no app landed in a problem bucket" (R12-F6/INV3),
#   * the HostAgent runs its desired version, has a desired version at all, and
#     has reported within -MaxStateAgeSeconds (R12-F3),
#   * app deployment state was last checked within -MaxStateAgeSeconds (R12-F3),
#   * no artifact requirement is unprovisioned, failed or unreported, and no host
#     is required to run two different builds of the same package at once (R12-F8),
#   * every desired worker and worker-host package is provisioned on the host and
#     every worker instance REPORTS running the desired artifact, with a fresh
#     heartbeat (R12-F2, R12-F7, R12-D1).
#
# How the running worker version is established (R12-F2). WorkerManager records
# the artifact it actually started each worker process from, and the worker host
# build it launched it with, in omp.WorkerInstanceRuntimeStates.RuntimeArtifactId /
# RuntimeArtifactVersion / RuntimeHostArtifactId / RuntimeHostArtifactVersion. The
# columns are written only while a process is alive and are cleared when a state
# goes stale, so a version in them always belongs to a process someone is currently
# observing. This script compares them against the desired artifact.
#
# Where that evidence is missing -- a WorkerManager older than this witness, a
# database the migration has not reached, a manually created runtime app instance --
# the row is reported as UNVERIFIABLE and counts against convergence. It is not
# treated as healthy: a gate that cannot see a version must not certify one. The
# older ordering heuristic (a process that started before its desired artifact
# existed cannot be running it) is kept as the fallback for exactly those rows.
# Web health probe. After the version picture above has been read, the script
# requests each desired WEB app instance's base path with a GET (plus one more
# to '<base path>/health/ready' when the base path answers 404) and classifies
# the HTTP status:
#   200, 301, 302, 401, 403 -> Started. A 3xx here is the login redirect or a
#     canonical-path redirect, and 401/403 means the pipeline is alive and
#     demanding authentication: the app started.
#   404                     -> one more GET goes to '<base path>/health/ready'.
#     Only some OMP web apps map that anonymous endpoint: the auth app maps
#     it through MapOmpHealthEndpoints in OpenModulePlatform.Web.Shared and
#     the Portal maps it directly, while the module web apps map no health
#     endpoint (docs/ARCHITECTURE.md). 200 there is Started: the auth app has
#     no page at its root, so a healthy app can answer 404 at '/'. 500-599
#     there is NotHealthy (the status
#     code that decided the class is recorded). Anything else there -- another
#     status, a redirect, or no response at all -- keeps NotReached with the
#     404 code: an app with neither a root page nor that endpoint stays
#     NotReached. The row records that the health path decided the class with a
#     fixed sentence in Reason; no URL is ever echoed. NotReached blocks
#     convergence and the run exits non-zero.
#   500-599                 -> NotHealthy (the status code is recorded).
#   any other HTTP status (other 1xx/3xx/4xx, for example 303, 307, 308, 400,
#     405) -> Responded (the status code is recorded). The app answered, so it
#     started; the status is simply outside the started set (an auth app with
#     no root route can answer 400). Responded does not block convergence and
#     does not change the exit code; the human-readable output still lists
#     these apps with their code.
#   no response (connection refused, DNS failure, timeout, TLS failure) or no
#     resolvable URL -> Unmeasured. Unknown is not healthy: like every other
#     UNVERIFIABLE row in this script it counts against convergence, and the
#     run exits non-zero. A gate that cannot reach an app must not certify it.
# Both requests follow NO redirects and send no credentials and keep no
# cookies, so neither redirect target is ever requested: a 302 from the base
# path is Started, while a 302 from the health path keeps NotReached with the
# 404 code -- a site-root app redirects unknown paths to its login page. The
# URL is derived from the OMP data model the HostAgent itself
# deploys from: omp.AppInstances.PublicUrl wins when set, otherwise
# omp.Hosts.BaseUrl plus the instance route (RoutePath, falling back to
# InstallationName unless it is the site-root 'portal', mirroring
# WebAppDeploymentService.ResolveRelativeIisAppPath). -ProbeBaseUrl overrides
# the host base address for every probe (and PublicUrl with it) so tests can
# point at a stub server; production never sets it.
# In -Wait mode the version picture is polled, but the web probe runs only once
# the picture has converged -- not on every poll -- and its verdict governs the
# exit code. When the picture never converges the run reports without web
# health and says so.
# SQL access for web app runtime accounts. For every enabled web app the script
# resolves the Windows account the app runs as -- the IIS application pool
# identity (SpecificUser -> that account, ApplicationPoolIdentity ->
# 'IIS APPPOOL\<pool>', a built-in identity -> noted but not resolved) --
# reusing what OMP already knows: HostAppDeploymentStates.RuntimeName carries
# the pool name, ActualRuntimeIdentity carries a HostAgent-reported account,
# when one was recorded (DesiredRuntimeIdentity is the fallback when the pool
# cannot be read on this machine). Distinct accounts are checked ONCE against
# the OMP database's SQL Server (apps sharing one identity are reported once,
# listing the apps). Check the login when visible and resolve the user by SID.
# dbo, db_owner, sysadmin or both reader and writer suffice. A missing login or a missing
# database user is DRIFT, with the administrator SQL to print
# (CREATE LOGIN [x] FROM WINDOWS; CREATE USER [x] FOR LOGIN [x];
# ALTER ROLE ... ADD MEMBER [x];). This check only READS: it never executes
# CREATE LOGIN, CREATE USER, ALTER ROLE or GRANT. A check that cannot be made
# -- for example, neither server nor database principals are visible --
# is UNMEASURED and displayed for information only.
[CmdletBinding()]
param(
    [string]$Server = 'localhost',
    [string]$Database = 'OpenModulePlatform',
    [string]$HostKey,
    [switch]$Json,
    [switch]$Wait,
    [int]$TimeoutSeconds = 300,
    [int]$PollSeconds = 10,
    # R12-F3. How old a reported state may be and still count as evidence. The
    # HostAgent cycle is ~30 s and the WorkerManager refresh is 15 s deployed, so
    # 300 s is roughly ten missed cycles: long enough never to trip on a slow
    # cycle, short enough that a dead agent cannot pass a deploy gate. This is the
    # one knob a site may genuinely need to move (a host polling on a long
    # interval), and it lives here only -- both the HostAgent check and the worker
    # check read this same value.
    [int]$MaxStateAgeSeconds = 300,
    # Per-request web-probe timeout in seconds. Local IIS answers in
    # milliseconds; the default only needs to cover a loaded host, never to
    # wait out an outage (a hanging app reports Unmeasured after this long).
    [int]$ProbeTimeoutSeconds = 10,
    # Overrides the host base address for every web probe. Test seam: points
    # the probes at a stub server. Never set in production.
    [string]$ProbeBaseUrl = ''
)

$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/DeploymentDiagnostics.ps1"

function Open-Connection {
    $conn = New-Object System.Data.SqlClient.SqlConnection
    $conn.ConnectionString = "Server=$Server;Database=$Database;Integrated Security=True;Encrypt=False"
    $conn.Open()
    return $conn
}

function Invoke-Query {
    param($Connection, [string]$Sql)
    $cmd = $Connection.CreateCommand()
    $cmd.CommandText = $Sql
    $cmd.CommandTimeout = 60
    $table = New-Object System.Data.DataTable
    $adapter = New-Object System.Data.SqlClient.SqlDataAdapter $cmd
    [void]$adapter.Fill($table)
    # -NoEnumerate: returning a DataTable through the pipeline would unroll it
    # into DataRows, which breaks .Rows-based checks at the call sites.
    Write-Output $table -NoEnumerate
}

# Scalar twin of Invoke-Query for parameterized read-only checks. Values ride as
# SqlParameters, never as interpolated text, so account names cannot break out
# of the query.
function Invoke-SqlScalar {
    param($Connection, [string]$Sql, [hashtable]$Parameters)
    $cmd = $Connection.CreateCommand()
    $cmd.CommandText = $Sql
    $cmd.CommandTimeout = 60
    if ($null -ne $Parameters) {
        foreach ($key in $Parameters.Keys) {
            $value = $Parameters[$key]
            if ($null -eq $value) {
                $value = [System.DBNull]::Value
            }
            [void]$cmd.Parameters.AddWithValue([string]$key, $value)
        }
    }
    return $cmd.ExecuteScalar()
}

# Wraps the connection so the column probes below run through Invoke-SqlScalar.
# Pester suites override Invoke-SqlScalar to answer without a live database;
# the probe statements themselves stay exactly as written.
function New-DriftScalarProbe {
    param($Connection)
    $state = [pscustomobject]@{ Connection = $Connection; CommandText = '' }
    Add-Member -InputObject $state -MemberType ScriptMethod -Name ExecuteScalar -Value {
        Invoke-SqlScalar -Connection $this.Connection -Sql $this.CommandText
    } | Out-Null
    return $state
}

# A SQL NULL arrives from a DataTable as [DBNull]::Value, which PowerShell treats
# as truthy and [int] casts to 0. Both are wrong for an age: "never reported" must
# read as infinitely stale, not as zero seconds old.
function Get-NullableInt {
    param($Value)
    if ($null -eq $Value -or $Value -is [System.DBNull]) {
        return $null
    }
    return [int]$Value
}

function Test-StateAgeIsFresh {
    param($AgeSeconds, [int]$MaxAgeSeconds)
    $age = Get-NullableInt $AgeSeconds
    if ($null -eq $age) {
        return $false
    }
    return $age -le $MaxAgeSeconds
}

function Format-AgeSeconds {
    param($AgeSeconds)
    $age = Get-NullableInt $AgeSeconds
    if ($null -eq $age) {
        return 'never'
    }
    return "$age s ago"
}

# A SQL NULL arrives as [DBNull]::Value, which stringifies to 'System.DBNull';
# probe inputs must read it as "not set".
function Get-ProbeString {
    param($Value)
    if ($null -eq $Value -or $Value -is [System.DBNull]) {
        return ''
    }
    return ([string]$Value).Trim()
}

# Derives the probe URL for one desired web app instance from the OMP data
# model the HostAgent deploys from (omp.AppInstances route columns plus
# omp.Hosts.BaseUrl). Returns @{ Resolved; Url; Reason }: Reason is set only
# when Resolved is $false, and every Reason is a fixed sentence -- setting
# values (host names, URLs) are never echoed back, so the snapshot stays
# report-safe.
function Resolve-WebAppProbeUrl {
    param(
        [string]$BaseUrl = '',
        [string]$RoutePath = '',
        [string]$PublicUrl = '',
        [string]$InstallationName = '',
        [string]$BaseUrlOverride = ''
    )

    $publicUrl = Get-ProbeString $PublicUrl
    $override = Get-ProbeString $BaseUrlOverride
    if (-not [string]::IsNullOrWhiteSpace($override)) {
        # Test seam: every probe goes to the stub server, PublicUrl included.
        $candidate = Join-WebAppProbeUrl -BaseUrl $override -RoutePath $RoutePath -InstallationName $InstallationName
        if ([string]::IsNullOrWhiteSpace($candidate)) {
            return [pscustomobject]@{ Resolved = $false; Url = ''; Reason = 'The probe base address override is not an absolute http(s) URL.' }
        }
        return [pscustomobject]@{ Resolved = $true; Url = $candidate; Reason = '' }
    }

    if (-not [string]::IsNullOrWhiteSpace($publicUrl)) {
        $uri = $null
        if ([System.Uri]::TryCreate($publicUrl, [System.UriKind]::Absolute, [ref]$uri) -and
            ($uri.Scheme -eq 'http' -or $uri.Scheme -eq 'https')) {
            return [pscustomobject]@{ Resolved = $true; Url = $uri.AbsoluteUri; Reason = '' }
        }
        return [pscustomobject]@{ Resolved = $false; Url = ''; Reason = 'The instance PublicUrl is not an absolute http(s) URL, and no probe was sent.' }
    }

    $candidate = Join-WebAppProbeUrl -BaseUrl $BaseUrl -RoutePath $RoutePath -InstallationName $InstallationName
    if ([string]::IsNullOrWhiteSpace($candidate)) {
        return [pscustomobject]@{ Resolved = $false; Url = ''; Reason = 'No base address: omp.Hosts.BaseUrl and the instance PublicUrl are both empty, and no probe was sent.' }
    }
    return [pscustomobject]@{ Resolved = $true; Url = $candidate; Reason = '' }
}

# Combines a host base address with the instance route. The route mirrors
# WebAppDeploymentService.ResolveRelativeIisAppPath: RoutePath wins, then
# InstallationName unless it is the site-root 'portal', else the site root.
# Returns '' when the base is not an absolute http(s) URL.
function Join-WebAppProbeUrl {
    param(
        [string]$BaseUrl = '',
        [string]$RoutePath = '',
        [string]$InstallationName = ''
    )
    $base = Get-ProbeString $BaseUrl
    $baseUri = $null
    if (-not ([System.Uri]::TryCreate($base, [System.UriKind]::Absolute, [ref]$baseUri) -and
        ($baseUri.Scheme -eq 'http' -or $baseUri.Scheme -eq 'https'))) {
        return ''
    }
    $route = (Get-ProbeString $RoutePath).Trim('/').Trim('\').Replace('\', '/')
    if ([string]::IsNullOrWhiteSpace($route)) {
        $installation = Get-ProbeString $InstallationName
        if (-not [string]::IsNullOrWhiteSpace($installation) -and
            -not $installation.Equals('portal', [System.StringComparison]::OrdinalIgnoreCase)) {
            $route = $installation.Trim('/').Trim('\').Replace('\', '/')
        }
    }
    $prefix = $base.TrimEnd('/')
    if ([string]::IsNullOrWhiteSpace($route)) {
        return $prefix + '/'
    }
    return $prefix + '/' + $route
}

# Classifies one HTTP status code. Returns @{ HealthClass; Unexpected }: a 404
# at the derived base path is NotReached because the server can answer without
# the request reaching the app. Other codes outside the started set and outside
# 500-599 (other 1xx/3xx/4xx) are classed Responded with Unexpected = $true: the
# app answered, so it started, and the unexpected status is recorded without
# blocking convergence.
function Get-WebAppHealthClass {
    param([int]$StatusCode)
    if ($StatusCode -in @(200, 301, 302, 401, 403)) {
        return [pscustomobject]@{ HealthClass = 'Started'; Unexpected = $false }
    }
    if ($StatusCode -eq 404) {
        return [pscustomobject]@{ HealthClass = 'NotReached'; Unexpected = $true }
    }
    if ($StatusCode -ge 500 -and $StatusCode -le 599) {
        return [pscustomobject]@{ HealthClass = 'NotHealthy'; Unexpected = $false }
    }
    return [pscustomobject]@{ HealthClass = 'Responded'; Unexpected = $true }
}

# Requests one URL with a single GET: no redirects followed, no credentials
# sent, no cookies kept, no proxy. Returns @{ HttpStatusCode; HealthClass;
# Reason }: HttpStatusCode is $null when nothing answered, and Reason is a
# fixed sentence (exception TYPE only, never the message or the URL) so the
# snapshot stays report-safe.
function Invoke-WebAppProbe {
    param(
        [string]$Url,
        [int]$TimeoutSeconds
    )
    # System.Net.Http is not in the default Windows PowerShell 5.1 type set.
    Add-Type -AssemblyName System.Net.Http
    $handler = New-Object System.Net.Http.HttpClientHandler
    $handler.AllowAutoRedirect = $false
    $handler.UseCookies = $false
    $handler.UseDefaultCredentials = $false
    $handler.UseProxy = $false
    $client = New-Object System.Net.Http.HttpClient($handler)
    $client.Timeout = [System.TimeSpan]::FromSeconds([System.Math]::Max(1, $TimeoutSeconds))
    try {
        $response = $client.GetAsync($Url).GetAwaiter().GetResult()
        try {
            $code = [int]$response.StatusCode
            $classification = Get-WebAppHealthClass -StatusCode $code
            $reason = if ($classification.HealthClass -eq 'Started') { '' }
                elseif ($classification.HealthClass -eq 'Responded') { 'Responded with an unexpected status; the app answered, so it started.' }
                elseif ($classification.HealthClass -eq 'NotReached') { 'The derived base path returned 404; the app was not reached.' }
                else { 'Server error.' }
            return [pscustomobject]@{
                HttpStatusCode = $code
                HealthClass    = $classification.HealthClass
                Reason         = $reason
            }
        }
        finally {
            $response.Dispose()
        }
    }
    catch [System.OperationCanceledException] {
        return [pscustomobject]@{
            HttpStatusCode = $null
            HealthClass    = 'Unmeasured'
            Reason         = 'No response within the probe timeout.'
        }
    }
    catch {
        return [pscustomobject]@{
            HttpStatusCode = $null
            HealthClass    = 'Unmeasured'
            Reason         = ('No response (' + $_.Exception.GetType().Name + ').')
        }
    }
    finally {
        $client.Dispose()
        $handler.Dispose()
    }
}

# Derives the anonymous health URL for one already-resolved probe URL: the path
# of the resolved URL plus '/health/ready'. The path is used -- not the raw URL
# text -- so a trailing slash, query or fragment in a PublicUrl cannot corrupt
# the health path (no double slashes, no '?...' or '#...' leaking into it).
# Returns '' when the URL is not absolute http(s).
function Get-WebAppHealthUrl {
    param([string]$Url = '')
    $uri = $null
    if (-not ([System.Uri]::TryCreate($Url, [System.UriKind]::Absolute, [ref]$uri) -and
        ($uri.Scheme -eq 'http' -or $uri.Scheme -eq 'https'))) {
        return ''
    }
    $path = $uri.AbsolutePath.TrimEnd('/')
    return $uri.Scheme + '://' + $uri.Authority + $path + '/health/ready'
}

# Probes every desired web app row and returns one flat record per app:
# @{ HostKey; AppInstanceKey; HealthClass; HttpStatusCode; Reason }. Only the
# key and the code are recorded -- never the URL or a setting value. A base
# path that answers 404 gets exactly one more GET at '<base path>/health/ready'
# with the same client rules; the health status then decides the class (200 is
# Started, 500-599 is NotHealthy, anything else keeps NotReached with the 404
# code), and Reason records that the health path decided with a fixed sentence.
function Get-WebAppHealth {
    param(
        $ProbeRows,
        [int]$TimeoutSeconds,
        [string]$BaseUrlOverride = ''
    )
    $results = @()
    foreach ($row in @($ProbeRows)) {
        $hostKey = Get-ProbeString $row.HostKey
        $appInstanceKey = Get-ProbeString $row.AppInstanceKey
        $resolution = Resolve-WebAppProbeUrl `
            -BaseUrl (Get-ProbeString $row.BaseUrl) `
            -RoutePath (Get-ProbeString $row.RoutePath) `
            -PublicUrl (Get-ProbeString $row.PublicUrl) `
            -InstallationName (Get-ProbeString $row.InstallationName) `
            -BaseUrlOverride $BaseUrlOverride
        if (-not $resolution.Resolved) {
            $results += [pscustomobject]@{
                HostKey        = $hostKey
                AppInstanceKey = $appInstanceKey
                HealthClass    = 'Unmeasured'
                HttpStatusCode = $null
                Reason         = $resolution.Reason
            }
            continue
        }
        $probe = Invoke-WebAppProbe -Url $resolution.Url -TimeoutSeconds $TimeoutSeconds
        if ($probe.HttpStatusCode -eq 404 -and $probe.HealthClass -eq 'NotReached') {
            $healthUrl = Get-WebAppHealthUrl -Url $resolution.Url
            if (-not [string]::IsNullOrWhiteSpace($healthUrl)) {
                $healthProbe = Invoke-WebAppProbe -Url $healthUrl -TimeoutSeconds $TimeoutSeconds
                $healthCode = $healthProbe.HttpStatusCode
                if ($healthCode -eq 200) {
                    $probe = [pscustomobject]@{
                        HttpStatusCode = $healthProbe.HttpStatusCode
                        HealthClass    = 'Started'
                        Reason         = 'The base path returned 404, so the health endpoint was checked and the app is started.'
                    }
                }
                elseif ($healthCode -ge 500 -and $healthCode -le 599) {
                    $probe = [pscustomobject]@{
                        HttpStatusCode = $healthProbe.HttpStatusCode
                        HealthClass    = 'NotHealthy'
                        Reason         = 'The base path returned 404; the health endpoint reports a server error.'
                    }
                }
                else {
                    $probe = [pscustomobject]@{
                        HttpStatusCode = 404
                        HealthClass    = 'NotReached'
                        Reason         = 'The base path returned 404 and the health endpoint did not report a healthy app; the app was not reached.'
                    }
                }
            }
        }
        $results += [pscustomobject]@{
            HostKey        = $hostKey
            AppInstanceKey = $appInstanceKey
            HealthClass    = $probe.HealthClass
            HttpStatusCode = $probe.HttpStatusCode
            Reason         = $probe.Reason
        }
    }
    return $results
}

# Exit-code contract: 0 converged, 2 not converged. (1 is reserved for "could
# not answer" -- a failed query -- which surfaces as an unhandled error under
# $ErrorActionPreference = 'Stop'.)
function Get-DriftExitCode {
    param([bool]$Converged)
    if ($Converged) {
        return 0
    }
    return 2
}

# Folds web health into the convergence verdict. Started and Responded change
# nothing (the app answered; Responded only means the status is outside the
# started set and is still listed in the output); NotReached fails with the 404
# code because the derived base path did not prove that the app was reached;
# NotHealthy fails with the recorded code; Unmeasured fails as unknown
# (UNVERIFIABLE philosophy: a gate that cannot reach an app must not pass it).
# Returns @{ Converged; Notes }.
function Merge-WebAppHealth {
    param(
        [bool]$Converged,
        [string[]]$Notes,
        $WebHealth
    )
    $merged = $Converged
    $mergedNotes = @($Notes)
    foreach ($entry in @($WebHealth)) {
        if ($entry.HealthClass -eq 'Started' -or $entry.HealthClass -eq 'Responded') {
            continue
        }
        $merged = $false
        if ($entry.HealthClass -eq 'NotReached') {
            # Rows the health path decided carry a Reason that names the health
            # endpoint (fixed sentences in Get-WebAppHealth); only their note
            # says the health path was checked, so the note never claims a
            # check that did not run. The same note text flows to the console
            # output and to the JSON Notes.
            $healthNote = ("{0}: web app '{1}' was not reached at its derived base path (HTTP {2}) -- the response does not prove that the app started." -f `
                $entry.HostKey, $entry.AppInstanceKey, $entry.HttpStatusCode)
            if ($entry.Reason -match 'health endpoint') {
                $healthNote = ("{0}: web app '{1}' was not reached at its derived base path (HTTP {2}); the health path was also checked -- the response does not prove that the app started." -f `
                    $entry.HostKey, $entry.AppInstanceKey, $entry.HttpStatusCode)
            }
            $mergedNotes += $healthNote
        }
        elseif ($entry.HealthClass -eq 'NotHealthy') {
            $suffix = if ($entry.Reason) { ' ' + $entry.Reason } else { '' }
            $mergedNotes += ("{0}: web app '{1}' is not healthy (HTTP {2}.{3})" -f `
                $entry.HostKey, $entry.AppInstanceKey, $entry.HttpStatusCode, $suffix)
        }
        else {
            $mergedNotes += ("{0}: web app '{1}' health is unknown ({2}) -- unknown is not healthy." -f `
                $entry.HostKey, $entry.AppInstanceKey, $entry.Reason)
        }
    }
    return [pscustomobject]@{ Converged = $merged; Notes = $mergedNotes }
}

# Bracket-quotes one T-SQL identifier: 'a]b' becomes '[a]]b'.
function Format-TSqlBracketName {
    param([string]$Name = '')
    return '[' + ((Get-ProbeString $Name).Replace(']', ']]')) + ']'
}

# Builds the administrator remediation for one runtime account. The caller
# runs none of it: creating a login is a security decision for the
# environment's operator, so this script only prints the statements.
function Get-SqlAccessRemediationSql {
    param(
        [string]$AccountName = '',
        [bool]$LoginMissing = $false,
        [bool]$UserMissing = $false,
        [bool]$ReaderMissing = $false,
        [bool]$WriterMissing = $false,
        [string]$DatabaseUser = $AccountName
    )
    $quoted = Format-TSqlBracketName $AccountName
    $statements = @()
    if ($LoginMissing) {
        $statements += "CREATE LOGIN $quoted FROM WINDOWS;"
    }
    if ($UserMissing) {
        $statements += "CREATE USER $quoted FOR LOGIN $quoted;"
    }
    $member = Format-TSqlBracketName $DatabaseUser
    if ($ReaderMissing -and $DatabaseUser -ne 'dbo') {
        $statements += "ALTER ROLE [db_datareader] ADD MEMBER $member;"
    }
    if ($WriterMissing -and $DatabaseUser -ne 'dbo') {
        $statements += "ALTER ROLE [db_datawriter] ADD MEMBER $member;"
    }
    return $statements
}

# Maps pool identity (as IIS reports it) to the Windows account the app
# authenticates with. Returns @{ Account; Kind; Reason }: Kind is SpecificUser,
# AppPoolIdentity, BuiltIn or Unknown. An empty identity type means IIS never
# recorded one, which HostAgent only leaves behind ApplicationPoolIdentity.
function Resolve-WebAppRuntimeAccount {
    param([string]$PoolName = '', [string]$IdentityType = '', [string]$UserName = '')
    $user = Get-ProbeString $UserName
    if (-not [string]::IsNullOrWhiteSpace($user)) {
        return [pscustomobject]@{ Account = $user; Kind = 'SpecificUser'; Reason = '' }
    }
    $identityType = Get-ProbeString $IdentityType
    $pool = Get-ProbeString $PoolName
    if ([string]::IsNullOrWhiteSpace($identityType) -or ($identityType -eq 'ApplicationPoolIdentity')) {
        if ([string]::IsNullOrWhiteSpace($pool)) {
            return [pscustomobject]@{ Account = ''; Kind = 'Unknown'; Reason = 'The app pool name is not recorded in OMP deployment state, so the runtime account cannot be resolved.' }
        }
        return [pscustomobject]@{ Account = 'IIS APPPOOL\' + $pool; Kind = 'AppPoolIdentity'; Reason = '' }
    }
    if (($identityType -eq 'NetworkService') -or ($identityType -eq 'LocalSystem') -or ($identityType -eq 'LocalService')) {
        return [pscustomobject]@{ Account = ''; Kind = 'BuiltIn'; Reason = ("The app pool runs as the built-in identity '{0}'; to a remote SQL Server this authenticates as the web host machine account, which this read-only check does not resolve, so SQL access is unverified." -f $identityType) }
    }
    return [pscustomobject]@{ Account = ''; Kind = 'Unknown'; Reason = ("The app pool identity type '{0}' is not a recognized IIS identity, so the runtime account cannot be resolved." -f $identityType) }
}

# WinPSCompat proxies commands but does not mount IIS: in PowerShell 7.
# Copy only the identity fields while the native manager is alive.
function Get-IisPoolIdentity {
    param([string]$PoolName, [string]$Source)
    $manager = $null
    try {
        if ($Source -eq 'ServerManager') {
            Add-Type -Path "$env:windir\System32\inetsrv\Microsoft.Web.Administration.dll" -ErrorAction Stop
            $manager = [Microsoft.Web.Administration.ServerManager]::new()
            $pool = $manager.ApplicationPools[$PoolName]
        }
        else {
            Import-Module WebAdministration -ErrorAction Stop
            $pool = Get-Item -LiteralPath ("IIS:\AppPools\" + $PoolName) -ErrorAction Stop
        }
        if ($null -ne $pool -and $null -ne $pool.ProcessModel.IdentityType) {
            return [pscustomobject]@{
                Found = $true
                IdentityType = Get-ProbeString $pool.ProcessModel.IdentityType
                UserName = Get-ProbeString $pool.ProcessModel.UserName
                Reason = ''
            }
        }
    }
    finally {
        if ($null -ne $manager) { $manager.Dispose() }
    }
}

# Reads one IIS application pool's configured identity on THIS machine.
# Returns @{ Found; IdentityType; UserName; Reason }. A drift run on a machine
# without IIS (or without the pool) cannot resolve the account: Found is
# $false and the account stays UNMEASURED, never assumed.
function Get-IisAppPoolRunningAccount {
    param([string]$PoolName = '')
    $pool = Get-ProbeString $PoolName
    if ([string]::IsNullOrWhiteSpace($pool)) {
        return [pscustomobject]@{ Found = $false; IdentityType = ''; UserName = ''; Reason = 'The app pool name is not recorded in OMP deployment state, so the runtime account cannot be resolved.' }
    }
    foreach ($source in 'ServerManager', 'WebAdministration') {
        try {
            $identity = Get-IisPoolIdentity -PoolName $pool -Source $source
            if ($null -ne $identity) { return $identity }
        }
        catch {
            continue
        }
    }
    return [pscustomobject]@{ Found = $false; IdentityType = ''; UserName = ''; Reason = 'The IIS application pool could not be read on this machine, so the runtime account cannot be resolved.' }
}

# The identity-check columns are newer than some databases; mirror the Portal's
# dynamic column probe so the summary works on both schema generations.
$identityProbeSql = "SELECT CASE WHEN COL_LENGTH('omp.HostAppDeploymentStates','IdentityCheckStatus') IS NULL THEN 0 ELSE 1 END"
$lastWarningProbeSql = "SELECT CASE WHEN COL_LENGTH('omp.HostAppDeploymentStates','LastWarning') IS NULL THEN 0 ELSE 1 END"
$workerStateProbeSql = "SELECT CASE WHEN OBJECT_ID('omp.WorkerInstanceRuntimeStates','U') IS NULL THEN 0 ELSE 1 END"
# R12-F2. Probed on every table the worker query reads, so the answer describes the
# columns this run will select. Implicit default workers are always read from
# omp.AppInstanceRuntimeStates, also when the per-instance table exists.
$workerVersionProbeSqlPerInstance = "SELECT CASE WHEN COL_LENGTH('omp.WorkerInstanceRuntimeStates','RuntimeArtifactId') IS NULL OR COL_LENGTH('omp.WorkerInstanceRuntimeStates','RuntimeHostArtifactId') IS NULL OR COL_LENGTH('omp.AppInstanceRuntimeStates','RuntimeArtifactId') IS NULL OR COL_LENGTH('omp.AppInstanceRuntimeStates','RuntimeHostArtifactId') IS NULL THEN 0 ELSE 1 END"
$workerVersionProbeSqlSummary = "SELECT CASE WHEN COL_LENGTH('omp.AppInstanceRuntimeStates','RuntimeArtifactId') IS NULL OR COL_LENGTH('omp.AppInstanceRuntimeStates','RuntimeHostArtifactId') IS NULL THEN 0 ELSE 1 END"

# SUSER_ID / sys.server_principals return NULL (or no row) both for a missing
# login AND for a login the caller may not see. Establish visibility first:
# without VIEW ANY DEFINITION (or sysadmin/securityadmin) the login check
# cannot answer and must report UNMEASURED instead of missing.
$principalVisibilitySql = "SELECT CASE WHEN HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW ANY DEFINITION') = 1 OR IS_SRVROLEMEMBER(N'sysadmin') = 1 OR IS_SRVROLEMEMBER(N'securityadmin') = 1 THEN 1 ELSE 0 END"
$databasePrincipalVisibilitySql = "SELECT CASE WHEN HAS_PERMS_BY_NAME(NULL, 'DATABASE', 'VIEW DEFINITION') = 1 OR IS_ROLEMEMBER(N'db_owner') = 1 THEN 1 ELSE 0 END"

# Whether the caller can see all server principals. Only the visibility
# answer travels through here so Pester suites can mock one seam.
function Test-SqlServerPrincipalVisibility {
    param($Connection)
    $raw = Invoke-SqlScalar -Connection $Connection -Sql $principalVisibilitySql
    $value = Get-NullableInt $raw
    return ($null -ne $value) -and ($value -eq 1)
}

# sys.database_principals and IS_ROLEMEMBER also hide principals from callers
# without database-level visibility. Keep this as one mockable seam, matching
# the server-principal gate and the installer/HostAgent read-only probes.
function Test-SqlDatabasePrincipalVisibility {
    param($Connection)
    $raw = Invoke-SqlScalar -Connection $Connection -Sql $databasePrincipalVisibilitySql
    $value = Get-NullableInt $raw
    return ($null -ne $value) -and ($value -eq 1)
}

# Checks one runtime account against the OMP database's SQL Server. Read-only:
# Resolve by SID because the database user can be dbo or an alias. Returns @{ Account;
# Access; LoginPresent; UserPresent; IsReader; IsWriter; RemediationSql;
# Reason }: Access is Ok, LoginMissing, UserMissing, RoleIncomplete or
# Unmeasured. Hidden server metadata leaves LoginPresent null even when
# the database alone provides enough evidence to classify access.
function Get-SqlAccountAccess {
    param($Connection, [string]$AccountName = '', [bool]$CanSeeServerPrincipals = $false)
    $account = Get-ProbeString $AccountName
    if ([string]::IsNullOrWhiteSpace($account)) {
        return [pscustomobject]@{
            Account = ''; Access = 'Unmeasured'
            LoginPresent = $null; UserPresent = $null; IsReader = $null; IsWriter = $null
            RemediationSql = @()
            Reason = 'No runtime account could be resolved, so there is no login to check.'
        }
    }
    $loginPresent = $null
    $userPresent = $null
    $isReader = $null
    $isWriter = $null
    $sysadmin = $false
    $owner = $false
    $user = $account
    $parameters = @{ '@account' = $account }
    if ($CanSeeServerPrincipals) {
        $loginRaw = Invoke-SqlScalar $Connection 'SELECT SUSER_ID(@account)' $parameters
        $loginPresent = $null -ne $loginRaw -and $loginRaw -isnot [DBNull]
        if ($loginPresent) {
            $sysadmin = Get-NullableInt (Invoke-SqlScalar $Connection "SELECT IS_SRVROLEMEMBER(N'sysadmin', @account)" $parameters)
        }
    }

    if (Test-SqlDatabasePrincipalVisibility -Connection $Connection) {
        $raw = Invoke-SqlScalar $Connection 'SELECT name FROM sys.database_principals WHERE sid = SUSER_SID(@account)' $parameters
        $userPresent = $null -ne $raw -and $raw -isnot [DBNull]
        if ($userPresent) {
            $user = [string]$raw
            if ($user -eq 'dbo') {
                $owner = $true
            }
            elseif ($sysadmin -ne 1) {
                $member = @{ '@user' = $user }
                $owner = Get-NullableInt (Invoke-SqlScalar $Connection "SELECT IS_ROLEMEMBER(N'db_owner', @user)" $member)
                $isReader = Get-NullableInt (Invoke-SqlScalar $Connection "SELECT IS_ROLEMEMBER(N'db_datareader', @user)" $member)
                $isWriter = Get-NullableInt (Invoke-SqlScalar $Connection "SELECT IS_ROLEMEMBER(N'db_datawriter', @user)" $member)
            }
        }
    }

    $access = 'Ok'
    $reason = ''
    $hasAccess = $sysadmin -eq 1 -or $owner -eq 1 -or ($isReader -eq 1 -and $isWriter -eq 1)
    if ($loginPresent -eq $false) {
        $access = 'LoginMissing'
        $reason = ("Account '{0}' has no SQL Server login; the app cannot authenticate." -f $account)
    }
    elseif (-not $hasAccess) {
        if ($null -eq $userPresent -or $null -eq $sysadmin) {
            $access = 'Unmeasured'
            $reason = 'Cannot verify database principals (VIEW DEFINITION or db_owner) or server membership (VIEW ANY DEFINITION).'
        }
        elseif (-not $userPresent) {
            $access = 'UserMissing'
            $reason = ("Account '{0}' has no user in the OMP database." -f $account)
        }
        elseif ($null -eq $owner -or $null -eq $isReader -or $null -eq $isWriter) {
            $access = 'Unmeasured'
            $reason = 'Database role membership could not be verified.'
        }
        else {
            $access = 'RoleIncomplete'
            $missing = @()
            if (-not $isReader) { $missing += 'db_datareader' }
            if (-not $isWriter) { $missing += 'db_datawriter' }
            $reason = ("Account '{0}' is missing database role membership ({1})." -f $account, ($missing -join ', '))
        }
    }
    $remediation = @()
    if ($access -in 'LoginMissing', 'UserMissing', 'RoleIncomplete') {
        $createUser = $userPresent -eq $false
        $remediation = @(Get-SqlAccessRemediationSql -AccountName $account -DatabaseUser $user `
            -LoginMissing ($loginPresent -eq $false) -UserMissing $createUser `
            -ReaderMissing ($createUser -or (-not $hasAccess -and $isReader -eq 0)) `
            -WriterMissing ($createUser -or (-not $hasAccess -and $isWriter -eq 0)))
    }
    if ($null -ne $isReader) { $isReader = [bool]$isReader }
    if ($null -ne $isWriter) { $isWriter = [bool]$isWriter }
    return [pscustomobject]@{
        Account = $account; Access = $access
        LoginPresent = $loginPresent; UserPresent = $userPresent; IsReader = $isReader; IsWriter = $isWriter
        RemediationSql = $remediation
        Reason = $reason
    }
}

# Resolves every enabled web app row to its runtime account and checks each
# distinct account ONCE. Rows whose account cannot be resolved (no pool name,
# pool unreadable here, built-in identity) become Unmeasured records grouped
# per pool -- distinct unknowns never merge into one claim. Returns one record
# per account (or per unresolvable pool) with the apps that use it.
function Get-WebAppSqlAccess {
    param($Connection, $IdentityRows)
    $canSee = Test-SqlServerPrincipalVisibility -Connection $Connection
    $resolved = @()
    foreach ($row in @($IdentityRows)) {
        $hostKey = Get-ProbeString $row.HostKey
        $appInstanceKey = Get-ProbeString $row.AppInstanceKey
        $pool = Get-ProbeString $row.PoolName
        $reported = Get-ProbeString $row.ActualRuntimeIdentity
        $desired = Get-ProbeString $row.DesiredRuntimeIdentity
        if (-not [string]::IsNullOrWhiteSpace($reported)) {
            $account = $reported
            $kind = 'Reported'
            $reason = ''
        }
        else {
            $poolIdentity = Get-IisAppPoolRunningAccount -PoolName $pool
            if (-not $poolIdentity.Found) {
                $account = ''
                $kind = 'Unknown'
                $reason = $poolIdentity.Reason
            }
            else {
                $resolvedAccount = Resolve-WebAppRuntimeAccount -PoolName $pool `
                    -IdentityType $poolIdentity.IdentityType -UserName $poolIdentity.UserName
                $account = $resolvedAccount.Account
                $kind = $resolvedAccount.Kind
                $reason = $resolvedAccount.Reason
            }
        }
        # OMP-recorded knowledge before live IIS: when the pool could not be
        # read here but HostAgent recorded the configured account, check that
        # instead of giving up. Live IIS (Found or BuiltIn) always wins.
        if (($kind -eq 'Unknown') -and (-not [string]::IsNullOrWhiteSpace($desired))) {
            $account = $desired
            $kind = 'Desired'
            $reason = ''
        }
        $resolved += [pscustomobject]@{
            HostKey = $hostKey; AppInstanceKey = $appInstanceKey; PoolName = $pool
            Account = $account; Kind = $kind; Reason = $reason
        }
    }
    $groups = @($resolved | Group-Object -Property {
        if ([string]::IsNullOrWhiteSpace($_.Account)) {
            'POOL:' + $_.PoolName
        }
        else {
            'ACCOUNT:' + $_.Account.ToUpperInvariant()
        }
    })
    $records = @()
    foreach ($group in $groups) {
        $members = @($group.Group)
        $first = $members[0]
        $hostKeys = @($members | Select-Object -ExpandProperty HostKey)
        $appKeys = @($members | Select-Object -ExpandProperty AppInstanceKey)
        $pools = @($members | Select-Object -ExpandProperty PoolName | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -Unique)
        if ([string]::IsNullOrWhiteSpace($first.Account)) {
            $records += [pscustomobject]@{
                Account = ''; Kind = $first.Kind; Access = 'Unmeasured'
                HostKeys = $hostKeys; AppInstanceKeys = $appKeys; PoolNames = $pools
                LoginPresent = $null; UserPresent = $null; IsReader = $null; IsWriter = $null
                RemediationSql = @()
                Reason = $first.Reason
            }
            continue
        }
        try {
            $check = Get-SqlAccountAccess -Connection $Connection -AccountName $first.Account -CanSeeServerPrincipals $canSee
        }
        catch {
            # ExecuteScalar wraps SqlException. Never expose the provider message.
            $exception = $_.Exception
            $reason = 'SQL access check failed.'
            while ($exception) {
                if ($exception.PSObject.Properties['Number'] -and $exception.Number -is [int]) {
                    $reason = "SQL access check failed (SQL error $($exception.Number))."
                    break
                }
                $exception = $exception.InnerException
            }
            $check = [pscustomobject]@{
                Account = $first.Account; Access = 'Unmeasured'; Reason = $reason
                LoginPresent = $null; UserPresent = $null; IsReader = $null; IsWriter = $null
                RemediationSql = @()
            }
        }
        $records += [pscustomobject]@{
            Account = $check.Account; Kind = $first.Kind; Access = $check.Access
            HostKeys = $hostKeys; AppInstanceKeys = $appKeys; PoolNames = $pools
            LoginPresent = $check.LoginPresent; UserPresent = $check.UserPresent
            IsReader = $check.IsReader; IsWriter = $check.IsWriter
            RemediationSql = @($check.RemediationSql)
            Reason = $check.Reason
        }
    }
    return @($records | Sort-Object Account)
}

# Only measured deficiencies affect convergence. The SQL access table
# retains unmeasured accounts and their reasons.
function Merge-SqlAccess {
    param(
        [bool]$Converged,
        [string[]]$Notes,
        $SqlAccess
    )
    $merged = $Converged
    $mergedNotes = @($Notes)
    foreach ($entry in @($SqlAccess)) {
        if ($entry.Access -in 'Ok', 'Unmeasured') {
            continue
        }
        $merged = $false
        $apps = @($entry.AppInstanceKeys) -join ', '
        if ($entry.Access -eq 'LoginMissing') {
            $mergedNotes += ("SQL access: account '{0}' (apps: {1}) has no SQL Server login; the apps cannot authenticate. The remediation SQL is listed with the SQL access table." -f $entry.Account, $apps)
        }
        elseif ($entry.Access -eq 'UserMissing') {
            $mergedNotes += ("SQL access: account '{0}' (apps: {1}) has no user in the OMP database. The remediation SQL is listed with the SQL access table." -f $entry.Account, $apps)
        }
        elseif ($entry.Access -eq 'RoleIncomplete') {
            $mergedNotes += ("SQL access: account '{0}' (apps: {1}) is missing database role membership. The remediation SQL is listed with the SQL access table." -f $entry.Account, $apps)
        }
        else {
            $accountName = $entry.Account
            if ([string]::IsNullOrWhiteSpace($accountName)) {
                $accountName = '(unknown account)'
            }
            $mergedNotes += ("SQL access for account '{0}' (apps: {1}) could not be verified ({2}) -- unknown is not healthy." -f $accountName, $apps, $entry.Reason)
        }
    }
    return [pscustomobject]@{ Converged = $merged; Notes = $mergedNotes }
}

function Merge-DeploymentDiagnostics {
    param($Row)
    if (-not $Row.AppDiagnostics -or $Row.AppDiagnostics -is [DBNull]) { return }
    $buckets = 'Failed', 'Warnings', 'Pending', 'InSync', 'Unclassified'
    foreach ($app in (ConvertFrom-Json -InputObject $Row.AppDiagnostics)) {
        $bucket = $buckets[$app.Rank]
        $diagnostic = Resolve-DeploymentDiagnostic $bucket $app.LastWarning
        if ($diagnostic.Status -eq 'Warning' -and $bucket -ne 'Warnings') {
            $Row.$bucket--
            $Row.Warnings++
        }
        foreach ($line in $diagnostic.Information) {
            '{0} / {1}: {2}' -f $Row.HostKey, $app.AppInstanceKey, $line
        }
    }
}

function Get-DriftSnapshot {
    param(
        [switch]$IncludeWebHealth,
        [int]$ProbeTimeoutSeconds = 10,
        [string]$ProbeBaseUrl = ''
    )
    $conn = Open-Connection
    try {
        $probe = New-DriftScalarProbe $conn
        $probe.CommandText = $identityProbeSql
        $hasIdentity = [int]$probe.ExecuteScalar() -eq 1
        $probe.CommandText = $lastWarningProbeSql
        $hasLastWarning = [int]$probe.ExecuteScalar() -eq 1
        $probe.CommandText = $workerStateProbeSql
        $hasWorkerInstanceStates = [int]$probe.ExecuteScalar() -eq 1
        $probe.CommandText = if ($hasWorkerInstanceStates) { $workerVersionProbeSqlPerInstance } else { $workerVersionProbeSqlSummary }
        $hasWorkerVersionColumns = [int]$probe.ExecuteScalar() -eq 1
        $probe.CommandText = "SELECT CASE WHEN COL_LENGTH('omp.Hosts','BaseUrl') IS NULL THEN 0 ELSE 1 END"
        $hasHostBaseUrl = [int]$probe.ExecuteScalar() -eq 1
        $probe.CommandText = "SELECT CASE WHEN COL_LENGTH('omp.AppInstances','RoutePath') IS NULL THEN 0 ELSE 1 END"
        $hasRoutePath = [int]$probe.ExecuteScalar() -eq 1
        $probe.CommandText = "SELECT CASE WHEN COL_LENGTH('omp.AppInstances','PublicUrl') IS NULL THEN 0 ELSE 1 END"
        $hasPublicUrl = [int]$probe.ExecuteScalar() -eq 1
        $probe.CommandText = "SELECT CASE WHEN COL_LENGTH('omp.AppInstances','InstallationName') IS NULL THEN 0 ELSE 1 END"
        $hasInstallationName = [int]$probe.ExecuteScalar() -eq 1
        $probe.CommandText = "SELECT CASE WHEN COL_LENGTH('omp.HostAppDeploymentStates','RuntimeName') IS NULL THEN 0 ELSE 1 END"
        $hasRuntimeName = [int]$probe.ExecuteScalar() -eq 1
        $probe.CommandText = "SELECT CASE WHEN COL_LENGTH('omp.HostAppDeploymentStates','DesiredRuntimeIdentity') IS NULL THEN 0 ELSE 1 END"
        $hasDesiredIdentity = [int]$probe.ExecuteScalar() -eq 1
        $probe.CommandText = "SELECT CASE WHEN COL_LENGTH('omp.HostAppDeploymentStates','ActualRuntimeIdentity') IS NULL THEN 0 ELSE 1 END"
        $hasActualIdentity = [int]$probe.ExecuteScalar() -eq 1

        $identityWarning = if ($hasIdentity) { "state.IdentityCheckStatus IN (N'ManualActionRequired', N'WaitingForPortalAdminApproval')" } else { '1 = 0' }
        # R12-F5. The HostAgent writes non-blocking deployment warnings (an OmpAuth
        # configuration set that disagrees across apps is the documented case) to
        # LastWarning. The Portal shows them; no script read them, so an inconsistent
        # artifact set was invisible to a scripted deploy and to the gate it exits on.
        # It joins the Warning bucket, which the identity warning already used -- a
        # warning that cannot fail the gate is a warning nobody acts on.
        $lastWarningColumn = if ($hasLastWarning) { 'state.LastWarning' } else { 'CAST(NULL AS nvarchar(4000))' }
        $hostFilter = if ($HostKey) { "AND h.HostKey = N'$($HostKey.Replace("'", "''"))'" } else { '' }

        $summarySql = @"
WITH DesiredTemplateApps AS
(
    SELECT h.HostId, h.HostKey, mi.ModuleInstanceId, tai.AppId, tai.AppInstanceKey,
           tai.DesiredArtifactId, desiredArtifact.PackageType AS DesiredPackageType,
           tai.InstanceTemplateHostId, tai.TargetHostTemplateId
    FROM omp.Hosts h
    INNER JOIN omp.Instances i ON i.InstanceId = h.InstanceId
    INNER JOIN omp.InstanceTemplates it ON it.InstanceTemplateId = i.InstanceTemplateId
    INNER JOIN omp.InstanceTemplateModuleInstances tmi
        ON tmi.InstanceTemplateId = it.InstanceTemplateId AND tmi.IsEnabled = 1
    INNER JOIN omp.ModuleInstances mi
        ON mi.InstanceId = i.InstanceId AND mi.ModuleInstanceKey = tmi.ModuleInstanceKey AND mi.IsEnabled = 1
    INNER JOIN omp.InstanceTemplateAppInstances tai
        ON tai.InstanceTemplateModuleInstanceId = tmi.InstanceTemplateModuleInstanceId
       AND tai.IsEnabled = 1 AND tai.IsAllowed = 1 AND tai.DesiredState = 1
    INNER JOIN omp.Apps app ON app.AppId = tai.AppId AND app.IsEnabled = 1
    INNER JOIN omp.Artifacts desiredArtifact
        ON desiredArtifact.ArtifactId = tai.DesiredArtifactId
       AND desiredArtifact.IsEnabled = 1
       AND desiredArtifact.PackageType IN (N'web-app', N'service-app')
    LEFT JOIN omp.InstanceTemplateHosts pinnedHost
        ON pinnedHost.InstanceTemplateHostId = tai.InstanceTemplateHostId AND pinnedHost.IsEnabled = 1
    WHERE h.IsEnabled = 1 AND i.IsEnabled = 1 AND it.IsEnabled = 1
      $hostFilter
      AND
      (
          (tai.InstanceTemplateHostId IS NOT NULL AND pinnedHost.HostKey = h.HostKey
           AND EXISTS (SELECT 1 FROM omp.HostDeploymentAssignments assignment
                       WHERE assignment.HostId = h.HostId AND assignment.HostTemplateId = pinnedHost.HostTemplateId AND assignment.IsActive = 1))
          OR (tai.InstanceTemplateHostId IS NULL AND tai.TargetHostTemplateId IS NULL AND desiredArtifact.PackageType = N'web-app')
          OR (tai.InstanceTemplateHostId IS NULL AND tai.TargetHostTemplateId IS NOT NULL
              AND EXISTS (SELECT 1 FROM omp.HostDeploymentAssignments assignment
                          WHERE assignment.HostId = h.HostId AND assignment.HostTemplateId = tai.TargetHostTemplateId AND assignment.IsActive = 1))
      )
),
ResolvedApps AS
(
    SELECT desired.HostId, desired.AppInstanceKey, desired.DesiredArtifactId, desired.DesiredPackageType,
           appInstance.AppInstanceId, appInstance.ArtifactId AS MaterializedArtifactId,
           state.ArtifactId AS RuntimeArtifactId, state.DeploymentState,
           state.LastCheckedUtc, state.LastAppliedUtc, state.LastError,
           $lastWarningColumn AS LastWarning,
           desiredArtifactState.ProvisioningState AS DesiredProvisioningState,
           CAST(CASE WHEN $identityWarning THEN 1 ELSE 0 END AS bit) AS HasIdentityWarning
    FROM DesiredTemplateApps desired
    LEFT JOIN omp.AppInstances appInstance
        ON appInstance.ModuleInstanceId = desired.ModuleInstanceId
       AND appInstance.AppId = desired.AppId AND appInstance.AppInstanceKey = desired.AppInstanceKey
       AND appInstance.IsEnabled = 1 AND appInstance.IsAllowed = 1 AND appInstance.DesiredState = 1
       AND ((desired.InstanceTemplateHostId IS NOT NULL AND appInstance.HostId = desired.HostId)
            OR (desired.InstanceTemplateHostId IS NULL AND appInstance.HostId IS NULL
                AND ISNULL(appInstance.TargetHostTemplateId, -1) = ISNULL(desired.TargetHostTemplateId, -1)))
    LEFT JOIN omp.HostAppDeploymentStates state
        ON state.HostId = desired.HostId AND state.AppInstanceId = appInstance.AppInstanceId
    LEFT JOIN omp.HostArtifactStates desiredArtifactState
        ON desiredArtifactState.HostId = desired.HostId AND desiredArtifactState.ArtifactId = desired.DesiredArtifactId
),
-- R12-F6/INV3. This used to be four independent SUM(CASE) buckets, which neither
-- partitioned nor covered the desired set: DeploymentState = 1 (Deploying) with a
-- matching artifact fell into no bucket at all and was counted as healthy, and
-- $converged was derived from the ABSENCE of problems instead of from the presence
-- of agreement. Verified against the live database by running the old CTE verbatim
-- (21/21) and again with DeploymentState injected as 1 for one app: DesiredApps 21,
-- InSync 20, Pending 0, Failed 0, Warnings 0 -- and "Converged: True".
-- One CASE now assigns exactly one rank to every row, the ELSE catches whatever the
-- named ranks do not, and convergence is DesiredApps == InSync (see below). The
-- ladder is identical to Get-OmpAppDeploymentDetail.ps1's Classified CTE by design:
-- the two scripts must classify the same row the same way.
Classified AS
(
    SELECT HostId, AppInstanceKey, LastWarning, LastCheckedUtc, LastAppliedUtc,
           CASE
               WHEN DeploymentState = 3 OR LastError IS NOT NULL OR DesiredProvisioningState = 3 THEN 0
               WHEN DeploymentState = 4 OR HasIdentityWarning = 1 OR DesiredProvisioningState = 4 THEN 1
               WHEN AppInstanceId IS NULL
                    OR (DesiredPackageType IN (N'web-app', N'service-app') AND RuntimeArtifactId IS NULL)
                    OR DeploymentState = 0
                    OR ISNULL(RuntimeArtifactId, -1) <> ISNULL(DesiredArtifactId, -1) THEN 2
               WHEN DeploymentState = 2 AND LastError IS NULL THEN 3
               ELSE 4
           END AS Rank
    FROM ResolvedApps
),
Aggregated AS
(
    SELECT HostId,
           COUNT(1) AS DesiredAppCount,
           SUM(CASE WHEN Rank = 3 THEN 1 ELSE 0 END) AS InSyncAppCount,
           SUM(CASE WHEN Rank = 2 THEN 1 ELSE 0 END) AS PendingAppCount,
           SUM(CASE WHEN Rank = 0 THEN 1 ELSE 0 END) AS FailedAppCount,
           SUM(CASE WHEN Rank = 1 THEN 1 ELSE 0 END) AS WarningAppCount,
           SUM(CASE WHEN Rank = 4 THEN 1 ELSE 0 END) AS UnclassifiedAppCount,
           MAX(LastCheckedUtc) AS LastCheckedUtc,
           -- The OLDEST check is the one that decides freshness. MAX would let a
           -- single app the agent still visits vouch for every app it has stopped
           -- visiting -- the same masking that made a live channel hide dead ones.
           MIN(LastCheckedUtc) AS OldestLastCheckedUtc,
           MAX(LastAppliedUtc) AS LastAppliedUtc
    FROM Classified
    GROUP BY HostId
)
SELECT h.HostKey,
       -- Keep the base rank so PowerShell can move only real warnings
       -- between buckets without losing failures or changing the total.
       (SELECT c.AppInstanceKey, c.Rank, c.LastWarning FROM Classified c
        WHERE c.HostId = h.HostId AND c.LastWarning IS NOT NULL FOR JSON PATH) AS AppDiagnostics,
       ISNULL(aggregated.DesiredAppCount, 0) AS DesiredApps,
       ISNULL(aggregated.InSyncAppCount, 0) AS InSync,
       ISNULL(aggregated.PendingAppCount, 0) AS Pending,
       ISNULL(aggregated.FailedAppCount, 0) AS Failed,
       ISNULL(aggregated.WarningAppCount, 0) AS Warnings,
       ISNULL(aggregated.UnclassifiedAppCount, 0) AS Unclassified,
       aggregated.LastCheckedUtc,
       DATEDIFF(second, aggregated.OldestLastCheckedUtc, SYSUTCDATETIME()) AS OldestAppStateAgeSeconds,
       desiredArtifact.Version AS HostAgentDesired,
       runtimeState.Version AS HostAgentCurrent,
       runtimeState.LastSeenUtc AS HostAgentLastSeenUtc,
       DATEDIFF(second, runtimeState.LastSeenUtc, SYSUTCDATETIME()) AS HostAgentAgeSeconds,
       CAST(CASE WHEN desiredArtifact.Version IS NOT NULL
                      AND ISNULL(runtimeState.Version, N'') <> desiredArtifact.Version THEN 1 ELSE 0 END AS bit) AS HostAgentUpgradePending,
       -- R12-F3. HostAgentUpgradePending is 0 when there is no desired HostAgent
       -- artifact at all, so a host nobody had assigned an agent version to passed
       -- the gate as healthy. "No desired version" is not agreement, it is an
       -- unanswered question, and it gets its own column so the note can say so.
       CAST(CASE WHEN desiredArtifact.Version IS NULL THEN 1 ELSE 0 END AS bit) AS HostAgentDesiredMissing
FROM omp.Hosts h
LEFT JOIN Aggregated aggregated ON aggregated.HostId = h.HostId
LEFT JOIN omp.HostAgentDesiredStates desiredState ON desiredState.HostId = h.HostId
LEFT JOIN omp.Artifacts desiredArtifact ON desiredArtifact.ArtifactId = desiredState.ArtifactId
OUTER APPLY
(
    SELECT TOP (1) runtime.*
    FROM omp.HostAgentRuntimeStates runtime
    WHERE runtime.HostId = h.HostId
    ORDER BY runtime.IsActive DESC,
             COALESCE(runtime.LastSeenUtc, runtime.UpdatedUtc, runtime.CreatedUtc) DESC,
             runtime.ServiceName
) runtimeState
WHERE h.IsEnabled = 1 $hostFilter
ORDER BY h.HostKey;
"@

        # Artifact provisioning state for every ENABLED REQUIREMENT ROW on each host.
        #
        # R12-F8: the comment here used to claim this covered worker and channel-type
        # packages. Measured, it does not: omp.HostArtifactRequirements on a development host
        # holds 7 channel-type rows and 1 service-app row and NO worker or worker-host
        # row at all, because a worker's artifact is provisioned on demand through the
        # HostAgent EnsureArtifact RPC rather than declared as a requirement. So this
        # query covers exactly what a module declared as a host requirement -- mostly
        # channel-type packages -- and nothing else. Worker and worker-host packages are
        # covered by the worker query below instead, which is where their truth lives.
        #
        # What "covered" means for a channel type, stated because the finding asked and
        # the answer is not obvious: which channel-type BUILD a host is supposed to run
        # is decided by the module's own channel configuration, and the module expresses
        # that decision by writing one enabled requirement row per channel (measured:
        # 6 rows keyed acme_invoicer.channeltype:<ChannelId> plus one legacy
        # channel-type:file-drop:<version> row, all 7 pointing at 0.3.109, with 20
        # superseded rows disabled). This query therefore sees exactly what the module
        # declared. What it still cannot see is a channel the module never declared a
        # requirement for at all -- that lives in the module's own database, not in omp,
        # and nothing here can observe it.
        #
        # Driven FROM the requirements, not from the states. The query used to start at
        # omp.HostArtifactStates, which only has a row once the HostAgent has reported on
        # the artifact -- so a requirement the agent had not yet acknowledged produced no
        # row, no issue, and a clean "Converged" in exactly the window a deployment gate
        # exists to catch (R7-G12). A missing state is now the strongest signal there is,
        # not the absence of one.
        $artifactSql = @"
SELECT h.HostKey, a.PackageType, a.TargetName, a.Version,
       CAST(has.ProvisioningState AS int) AS ProvisioningState,
       CASE WHEN has.HostId IS NULL
            THEN N'No HostAgent report for this required artifact yet.'
            ELSE has.LastError END AS LastError,
       has.UpdatedUtc
FROM omp.HostArtifactRequirements r
INNER JOIN omp.Hosts h ON h.HostId = r.HostId
INNER JOIN omp.Artifacts a ON a.ArtifactId = r.ArtifactId
LEFT JOIN omp.HostArtifactStates has
    ON has.HostId = r.HostId
   AND has.ArtifactId = r.ArtifactId
WHERE h.IsEnabled = 1 $hostFilter
  AND r.IsEnabled = 1
  AND (has.HostId IS NULL OR has.ProvisioningState NOT IN (2) OR has.LastError IS NOT NULL)
ORDER BY h.HostKey, a.PackageType, a.TargetName, a.Version;
"@

        # R12-F8. Coverage the query above cannot express, because it only returns rows
        # that are already in trouble: a host required to run TWO different builds of the
        # same package target at the same time is silent there -- both rows can be
        # provisioned and error-free. That is exactly what a half-applied channel rollout
        # looks like (the module updated five channels' requirement rows and not the
        # sixth), and it is the one channel-type version question omp can answer on its
        # own. Every package type is included rather than only channel-type: the same
        # split is possible wherever requirement rows are written per instance.
        #
        # It also doubles as the coverage report. The counts are emitted whether or not
        # anything is wrong, so a reader can see WHICH package types this gate actually
        # checked instead of inferring coverage from silence.
        $requirementCoverageSql = @"
SELECT h.HostKey, a.PackageType, a.TargetName,
       COUNT(1) AS RequiredRows,
       COUNT(DISTINCT a.ArtifactId) AS DistinctArtifacts,
       MIN(a.Version) AS SampleVersion,
       SUM(CASE WHEN has.HostId IS NOT NULL AND has.ProvisioningState = 2 AND has.LastError IS NULL THEN 1 ELSE 0 END) AS ProvisionedRows
FROM omp.HostArtifactRequirements r
INNER JOIN omp.Hosts h ON h.HostId = r.HostId
INNER JOIN omp.Artifacts a ON a.ArtifactId = r.ArtifactId
LEFT JOIN omp.HostArtifactStates has
    ON has.HostId = r.HostId
   AND has.ArtifactId = r.ArtifactId
WHERE h.IsEnabled = 1 $hostFilter
  AND r.IsEnabled = 1
GROUP BY h.HostKey, a.PackageType, a.TargetName
ORDER BY h.HostKey, a.PackageType, a.TargetName;
"@

        # R12-D1. Per-instance state, not the app-instance summary. PublishObservationAsync
        # writes omp.AppInstanceRuntimeStates keyed on AppInstanceId alone while the
        # per-instance truth goes to omp.WorkerInstanceRuntimeStates -- measured on
        # a development host: 7 rows in the per-instance table against 2 in the summary one, for
        # 6 worker instances under acme_invoicer_worker. Reading the summary meant one
        # worker stuck in Failed(5) was invisible for as long as any sibling reported
        # Running. The summary is now a real aggregation (worst state wins) as well, but
        # the gate reads the per-instance rows because that is where the siblings are.
        $workerRuntimeJoin = if ($hasWorkerInstanceStates) {
            'LEFT JOIN omp.WorkerInstanceRuntimeStates wrs ON wrs.WorkerInstanceId = wi.WorkerInstanceId'
        } else {
            'LEFT JOIN omp.AppInstanceRuntimeStates wrs ON wrs.AppInstanceId = wi.AppInstanceId'
        }

        # R12-F2. Selected as literal NULLs on a database that predates the witness, so the
        # rest of the query is written once and the "cannot be verified" branch below is the
        # single place that decides what a missing version means.
        $workerRuntimeVersionColumns = if ($hasWorkerVersionColumns) {
            'wrs.RuntimeArtifactId, wrs.RuntimeArtifactVersion, wrs.RuntimeHostArtifactId, wrs.RuntimeHostArtifactVersion'
        } else {
            'CAST(NULL AS int) AS RuntimeArtifactId, CAST(NULL AS nvarchar(50)) AS RuntimeArtifactVersion, CAST(NULL AS int) AS RuntimeHostArtifactId, CAST(NULL AS nvarchar(50)) AS RuntimeHostArtifactVersion'
        }

        # R12-F2 + R12-F7 + R12-F11/D10/D11. The old worker query INNER JOINed
        # omp.AppWorkerDefinitions, compared no artifact and no version, ignored -HostKey
        # entirely and never checked h.IsEnabled -- and omp_workerprocesshost (worker-host)
        # has no AppWorkerDefinitions row, so it was covered by nothing at all. Measured
        # before the change: 16 web-app + 5 service-app instances were visible to the
        # scripts, 2 worker + 1 worker-host were not -- 3 of 24 desired app instances that
        # no check could see, one of them a module worker.
        #
        # DesiredWorkerApps answers where the app's own artifact belongs: a direct HostId
        # pin, an active HostDeploymentAssignment for the target host template, or no
        # placement at all (which means every enabled host). It drives the worker-host
        # rows and the implicit default workers.
        #
        # Worker instances are resolved one by one, as OmpDatabaseWorkerInstanceCatalog
        # does: WorkerInstances.HostId wins over the app instance's placement, and
        # WorkerInstances.ArtifactId wins over the app instance's artifact. An instance
        # with no placement at all is started by nobody, so it stays listed on every
        # enabled host, where its missing runtime state fails the gate.
        #
        # A placed worker app without any WorkerInstances row runs one implicit default
        # worker whose state exists only in omp.AppInstanceRuntimeStates.
        $workerSql = @"
WITH EnabledHosts AS
(
    SELECT h.HostId, h.HostKey
    FROM omp.Hosts h
    WHERE h.IsEnabled = 1 $hostFilter
),
HostRoles AS
(
    SELECT eh.HostId, eh.HostKey, hda.HostTemplateId
    FROM EnabledHosts eh
    INNER JOIN omp.HostDeploymentAssignments hda
        ON hda.HostId = eh.HostId AND hda.IsActive = 1
),
DesiredWorkerApps AS
(
    SELECT eh.HostId, eh.HostKey, app.AppKey, ai.AppInstanceId, ai.AppInstanceKey,
           art.ArtifactId AS DesiredArtifactId, art.PackageType, art.Version AS DesiredVersion,
           art.CreatedUtc AS DesiredArtifactCreatedUtc,
           CAST(1 AS bit) AS IsPlaced
    FROM omp.AppInstances ai
    INNER JOIN omp.Apps app ON app.AppId = ai.AppId AND app.IsEnabled = 1
    INNER JOIN omp.Artifacts art
        ON art.ArtifactId = ai.ArtifactId AND art.IsEnabled = 1
       AND art.PackageType IN (N'worker', N'worker-host')
    INNER JOIN EnabledHosts eh ON eh.HostId = ai.HostId
    WHERE ai.IsEnabled = 1 AND ai.IsAllowed = 1 AND ai.DesiredState = 1

    UNION

    SELECT hr.HostId, hr.HostKey, app.AppKey, ai.AppInstanceId, ai.AppInstanceKey,
           art.ArtifactId, art.PackageType, art.Version, art.CreatedUtc, CAST(1 AS bit)
    FROM omp.AppInstances ai
    INNER JOIN omp.Apps app ON app.AppId = ai.AppId AND app.IsEnabled = 1
    INNER JOIN omp.Artifacts art
        ON art.ArtifactId = ai.ArtifactId AND art.IsEnabled = 1
       AND art.PackageType IN (N'worker', N'worker-host')
    INNER JOIN HostRoles hr ON hr.HostTemplateId = ai.TargetHostTemplateId
    WHERE ai.HostId IS NULL AND ai.IsEnabled = 1 AND ai.IsAllowed = 1 AND ai.DesiredState = 1

    UNION

    SELECT eh.HostId, eh.HostKey, app.AppKey, ai.AppInstanceId, ai.AppInstanceKey,
           art.ArtifactId, art.PackageType, art.Version, art.CreatedUtc, CAST(0 AS bit)
    FROM omp.AppInstances ai
    INNER JOIN omp.Apps app ON app.AppId = ai.AppId AND app.IsEnabled = 1
    INNER JOIN omp.Artifacts art
        ON art.ArtifactId = ai.ArtifactId AND art.IsEnabled = 1
       AND art.PackageType IN (N'worker', N'worker-host')
    CROSS JOIN EnabledHosts eh
    WHERE ai.HostId IS NULL AND ai.TargetHostTemplateId IS NULL
      AND ai.IsEnabled = 1 AND ai.IsAllowed = 1 AND ai.DesiredState = 1
),
WorkerInstanceRows AS
(
    SELECT eh.HostId, eh.HostKey, art.PackageType, app.AppKey, ai.AppInstanceId, ai.AppInstanceKey,
           wi.WorkerInstanceKey, art.ArtifactId AS DesiredArtifactId, art.Version AS DesiredVersion,
           art.CreatedUtc AS DesiredArtifactCreatedUtc,
           wrs.ObservedState, wrs.LastSeenUtc, wrs.StartedUtc, wrs.LastExitCode, wrs.StatusMessage,
           $workerRuntimeVersionColumns
    FROM omp.WorkerInstances wi
    INNER JOIN omp.AppInstances ai
        ON ai.AppInstanceId = wi.AppInstanceId
       AND ai.IsEnabled = 1 AND ai.IsAllowed = 1 AND ai.DesiredState = 1
    INNER JOIN omp.Apps app ON app.AppId = ai.AppId AND app.IsEnabled = 1
    INNER JOIN omp.Artifacts art
        ON art.ArtifactId = COALESCE(wi.ArtifactId, ai.ArtifactId)
       AND art.PackageType = N'worker'
       -- WorkerManager does not start a worker whose own artifact is disabled. Such a
       -- worker must stay listed as not running instead of vanishing from the picture.
       AND (art.IsEnabled = 1 OR wi.ArtifactId IS NOT NULL)
    INNER JOIN EnabledHosts eh
        ON eh.HostId = COALESCE(wi.HostId, ai.HostId)
        OR (wi.HostId IS NULL AND ai.HostId IS NULL
            AND (ai.TargetHostTemplateId IS NULL
                 OR EXISTS (SELECT 1 FROM HostRoles hr
                            WHERE hr.HostId = eh.HostId AND hr.HostTemplateId = ai.TargetHostTemplateId)))
    $workerRuntimeJoin
    WHERE wi.IsEnabled = 1 AND wi.IsAllowed = 1 AND wi.DesiredState = 1

    UNION ALL

    -- Implicit default workers. The key stays NULL: there is no worker instance to name.
    SELECT d.HostId, d.HostKey, d.PackageType, d.AppKey, d.AppInstanceId, d.AppInstanceKey,
           CAST(NULL AS nvarchar(150)), d.DesiredArtifactId, d.DesiredVersion,
           d.DesiredArtifactCreatedUtc,
           wrs.ObservedState, wrs.LastSeenUtc, wrs.StartedUtc, wrs.LastExitCode, wrs.StatusMessage,
           $workerRuntimeVersionColumns
    FROM DesiredWorkerApps d
    LEFT JOIN omp.AppInstanceRuntimeStates wrs ON wrs.AppInstanceId = d.AppInstanceId
    WHERE d.PackageType = N'worker' AND d.IsPlaced = 1
      AND NOT EXISTS (SELECT 1 FROM omp.WorkerInstances wi WHERE wi.AppInstanceId = d.AppInstanceId)
),
DesiredArtifactOnHost AS
(
    SELECT d.HostId, d.DesiredArtifactId,
           has.ProvisioningState, has.LastError AS ArtifactLastError
    FROM (SELECT HostId, DesiredArtifactId FROM DesiredWorkerApps
          UNION
          SELECT HostId, DesiredArtifactId FROM WorkerInstanceRows) d
    LEFT JOIN omp.HostArtifactStates has
        ON has.HostId = d.HostId AND has.ArtifactId = d.DesiredArtifactId
),
-- An upgrade in the Portal moves only the template row. Until a HostAgent cycle has
-- materialized it, omp.AppInstances still names the old artifact, and a worker that
-- runs the old build agrees with that row without being up to date.
PendingTemplateApps AS
(
    SELECT ai.AppInstanceId, art.Version AS TemplateVersion
    FROM omp.AppInstances ai
    INNER JOIN omp.ModuleInstances mi ON mi.ModuleInstanceId = ai.ModuleInstanceId
    INNER JOIN omp.Instances i ON i.InstanceId = mi.InstanceId AND i.IsEnabled = 1
    INNER JOIN omp.InstanceTemplates it
        ON it.InstanceTemplateId = i.InstanceTemplateId AND it.IsEnabled = 1
    INNER JOIN omp.InstanceTemplateModuleInstances tmi
        ON tmi.InstanceTemplateId = it.InstanceTemplateId
       AND tmi.ModuleInstanceKey = mi.ModuleInstanceKey AND tmi.IsEnabled = 1
    INNER JOIN omp.InstanceTemplateAppInstances tai
        ON tai.InstanceTemplateModuleInstanceId = tmi.InstanceTemplateModuleInstanceId
       AND tai.AppInstanceKey = ai.AppInstanceKey
       AND tai.IsEnabled = 1 AND tai.IsAllowed = 1 AND tai.DesiredState = 1
    INNER JOIN omp.Artifacts art ON art.ArtifactId = tai.DesiredArtifactId
    WHERE ai.ArtifactId IS NULL OR ai.ArtifactId <> tai.DesiredArtifactId
),
-- A worker-host package is not a process of its own: it is the executable every
-- worker process on the host runs. R12-F2 gave it a real witness -- each running
-- worker reports the worker host build it was launched with -- so the evidence is
-- now what those processes report, and the oldest worker start is only the fallback
-- for processes that report nothing.
HostWorkerStarts AS
(
    SELECT HostId,
           MIN(StartedUtc) AS OldestWorkerStartUtc,
           COUNT(1) AS RunningWorkerCount,
           COUNT(DISTINCT RuntimeHostArtifactId) AS DistinctHostArtifactCount,
           SUM(CASE WHEN RuntimeHostArtifactId IS NULL THEN 1 ELSE 0 END) AS UnreportedHostArtifactCount,
           -- Only read when DistinctHostArtifactCount = 1, where MIN is the single value.
           MIN(RuntimeHostArtifactId) AS ReportedHostArtifactId,
           MIN(RuntimeHostArtifactVersion) AS ReportedHostArtifactVersion
    FROM WorkerInstanceRows
    WHERE ObservedState = 2
    GROUP BY HostId
),
AllRows AS
(
    SELECT w.HostKey, w.PackageType, w.AppKey, w.AppInstanceKey, w.WorkerInstanceKey,
           w.DesiredVersion,
           -- R12-F2. What the process ITSELF is reported to be running, or the stated
           -- unknown. Never the desired version by default: that was the whole defect.
           CASE WHEN w.ObservedState = 2 AND w.RuntimeArtifactId IS NOT NULL
                THEN ISNULL(w.RuntimeArtifactVersion, N'?')
                ELSE N'unknown' END AS RuntimeVersion,
           CAST(a.ProvisioningState AS int) AS ProvisioningState,
           CAST(w.ObservedState AS int) AS ObservedState,
           DATEDIFF(second, w.LastSeenUtc, SYSUTCDATETIME()) AS StateAgeSeconds,
           w.StartedUtc, w.LastExitCode, w.StatusMessage,
           CASE
               WHEN a.ProvisioningState IS NULL
                   THEN N'Desired artifact has no HostAgent provisioning report on this host.'
               WHEN a.ProvisioningState <> 2 OR a.ArtifactLastError IS NOT NULL
                   THEN N'Desired artifact is not provisioned on this host (state '
                        + CAST(CAST(a.ProvisioningState AS int) AS nvarchar(10)) + N').'
               WHEN w.ObservedState IS NULL
                   THEN N'No runtime state has ever been reported for this worker instance.'
               WHEN w.ObservedState <> 2
                   THEN N'Worker is not running (observed state ' + CAST(CAST(w.ObservedState AS int) AS nvarchar(10)) + N').'
               WHEN w.LastSeenUtc IS NULL
                    OR DATEDIFF(second, w.LastSeenUtc, SYSUTCDATETIME()) > $MaxStateAgeSeconds
                   THEN N'Worker state is stale; nothing has refreshed it within $MaxStateAgeSeconds s.'
               -- R12-F2, the answer this gate previously could not give at all.
               WHEN w.RuntimeArtifactId IS NOT NULL AND w.RuntimeArtifactId <> w.DesiredArtifactId
                   THEN N'Worker runs artifact version ' + ISNULL(w.RuntimeArtifactVersion, N'?')
                        + N' but ' + ISNULL(w.DesiredVersion, N'?') + N' is desired.'
               -- No witness: fall back to the ordering evidence, which can still convict
               -- but can never acquit, and say so when it does not convict.
               WHEN w.RuntimeArtifactId IS NULL AND w.StartedUtc IS NOT NULL
                    AND w.StartedUtc < w.DesiredArtifactCreatedUtc
                   THEN N'Worker started before its desired artifact existed, so it is running an older build.'
               WHEN w.RuntimeArtifactId IS NULL
                   THEN N'No running artifact version was reported for this worker, so the running build cannot be verified. '
                        + N'The WorkerManager on this host predates the runtime version witness, or the omp_core migration has not been applied.'
               WHEN p.AppInstanceId IS NOT NULL
                   THEN N'The instance template desires artifact version ' + ISNULL(p.TemplateVersion, N'?')
                        + N', which the HostAgent has not materialized to this app instance yet.'
               ELSE NULL
           END AS Issue
    FROM WorkerInstanceRows w
    INNER JOIN DesiredArtifactOnHost a
        ON a.HostId = w.HostId AND a.DesiredArtifactId = w.DesiredArtifactId
    LEFT JOIN PendingTemplateApps p ON p.AppInstanceId = w.AppInstanceId

    UNION ALL

    SELECT d.HostKey, d.PackageType, d.AppKey, d.AppInstanceKey, NULL,
           d.DesiredVersion,
           -- R12-F2. For a worker-host row the running build is what the live worker
           -- processes report they were launched with, and only when they all agree.
           CASE WHEN d.PackageType = N'worker-host' AND ISNULL(s.RunningWorkerCount, 0) > 0
                     AND s.UnreportedHostArtifactCount = 0 AND s.DistinctHostArtifactCount = 1
                THEN ISNULL(s.ReportedHostArtifactVersion, N'?')
                WHEN a.ProvisioningState = 2
                     AND (d.PackageType = N'worker' OR ISNULL(s.RunningWorkerCount, 0) = 0)
                THEN N'provisioned, not loaded'
                ELSE N'unknown' END AS RuntimeVersion,
           CAST(a.ProvisioningState AS int),
           NULL,
           NULL,
           CASE WHEN d.PackageType = N'worker-host' THEN s.OldestWorkerStartUtc END,
           NULL,
           CASE WHEN d.PackageType = N'worker'
                THEN N'no active worker instance'
                WHEN ISNULL(s.RunningWorkerCount, 0) = 0
                THEN N'no worker process running on this host'
                ELSE CAST(s.RunningWorkerCount AS nvarchar(10)) + N' worker process(es) on this host' END,
           CASE
               WHEN a.ProvisioningState IS NULL
                   THEN N'Desired artifact has no HostAgent provisioning report on this host.'
               WHEN a.ProvisioningState <> 2 OR a.ArtifactLastError IS NOT NULL
                   THEN N'Desired artifact is not provisioned on this host (state '
                        + CAST(CAST(a.ProvisioningState AS int) AS nvarchar(10)) + N').'
               WHEN p.AppInstanceId IS NOT NULL
                   THEN N'The instance template desires artifact version ' + ISNULL(p.TemplateVersion, N'?')
                        + N', which the HostAgent has not materialized to this app instance yet.'
               -- A worker host build nothing loads is provisioned and idle, not wrong. The
               -- same holds for a worker app that has nothing to start on this host.
               WHEN d.PackageType = N'worker' OR ISNULL(s.RunningWorkerCount, 0) = 0
                   THEN NULL
               WHEN d.PackageType = N'worker-host' AND s.UnreportedHostArtifactCount = 0
                    AND s.DistinctHostArtifactCount > 1
                   THEN N'Worker processes on this host are running more than one worker host build.'
               WHEN d.PackageType = N'worker-host' AND s.UnreportedHostArtifactCount = 0
                    AND s.ReportedHostArtifactId <> d.DesiredArtifactId
                   THEN N'Worker processes run worker host build ' + ISNULL(s.ReportedHostArtifactVersion, N'?')
                        + N' but ' + ISNULL(d.DesiredVersion, N'?') + N' is desired.'
               WHEN d.PackageType = N'worker-host' AND s.UnreportedHostArtifactCount = 0
                   THEN NULL
               -- Fallback for processes that report no worker host build at all.
               WHEN s.OldestWorkerStartUtc IS NULL
                   THEN N'Worker start times are unknown, so the running worker host build cannot be established.'
               WHEN s.OldestWorkerStartUtc < d.DesiredArtifactCreatedUtc
                   THEN N'A worker process started before this worker host build existed, so it is running an older one.'
               WHEN d.PackageType = N'worker-host'
                   THEN N'No running worker host build was reported by the worker processes on this host, so it cannot be verified. '
                        + N'The WorkerManager on this host predates the runtime version witness, or the omp_core migration has not been applied.'
               ELSE NULL
           END AS Issue
    FROM DesiredWorkerApps d
    INNER JOIN DesiredArtifactOnHost a
        ON a.HostId = d.HostId AND a.DesiredArtifactId = d.DesiredArtifactId
    LEFT JOIN HostWorkerStarts s ON s.HostId = d.HostId
    LEFT JOIN PendingTemplateApps p ON p.AppInstanceId = d.AppInstanceId
    -- A worker app is listed here only when it has nothing to start: every worker instance
    -- is turned off, or it has neither instances nor a placement.
    WHERE d.PackageType = N'worker-host'
       OR (NOT EXISTS (SELECT 1 FROM omp.WorkerInstances wi
                       WHERE wi.AppInstanceId = d.AppInstanceId
                         AND wi.IsEnabled = 1 AND wi.IsAllowed = 1 AND wi.DesiredState = 1)
           AND (d.IsPlaced = 0
                OR EXISTS (SELECT 1 FROM omp.WorkerInstances wi WHERE wi.AppInstanceId = d.AppInstanceId)))
)
SELECT HostKey, PackageType, AppKey, AppInstanceKey, WorkerInstanceKey, DesiredVersion,
       RuntimeVersion, ProvisioningState, ObservedState, StateAgeSeconds, StartedUtc,
       LastExitCode, StatusMessage, Issue
FROM AllRows
ORDER BY CASE WHEN Issue IS NULL THEN 1 ELSE 0 END, HostKey, PackageType, AppKey, WorkerInstanceKey;
"@

        # Web health probe set. The DesiredTemplateApps CTE is the same
        # placement the version picture in $summarySql uses (copied so the probe
        # set equals the version set): only materialized web-app rows are
        # probed, because the route lives on the omp.AppInstances row. A
        # desired app with no materialized row has no route yet; its Pending
        # state already fails convergence, so the probe skips it instead of
        # double-counting.
        $baseUrlColumn = if ($hasHostBaseUrl) { 'h.BaseUrl' } else { 'CAST(NULL AS nvarchar(300))' }
        $routePathColumn = if ($hasRoutePath) { 'appInstance.RoutePath' } else { 'CAST(NULL AS nvarchar(256))' }
        $publicUrlColumn = if ($hasPublicUrl) { 'appInstance.PublicUrl' } else { 'CAST(NULL AS nvarchar(500))' }
        $installationNameColumn = if ($hasInstallationName) { 'appInstance.InstallationName' } else { 'CAST(NULL AS nvarchar(150))' }
        $runtimeNameColumn = if ($hasRuntimeName) { 'state.RuntimeName' } else { 'CAST(NULL AS nvarchar(200))' }
        $actualIdentityColumn = if ($hasActualIdentity) { 'state.ActualRuntimeIdentity' } else { 'CAST(NULL AS nvarchar(256))' }
        $desiredIdentityColumn = if ($hasDesiredIdentity) { 'state.DesiredRuntimeIdentity' } else { 'CAST(NULL AS nvarchar(256))' }
        # Pool and HostAgent-reported identity for every materialized web app.
        # The DesiredTemplateApps CTE is the same placement the version picture
        # uses (copied so the access set equals the version set): only enabled
        # web-app rows with a materialized app instance are checked.
        $webIdentitySql = @"
WITH DesiredTemplateApps AS
(
    SELECT h.HostId, h.HostKey, mi.ModuleInstanceId, tai.AppId, tai.AppInstanceKey,
           tai.DesiredArtifactId, desiredArtifact.PackageType AS DesiredPackageType,
           tai.InstanceTemplateHostId, tai.TargetHostTemplateId
    FROM omp.Hosts h
    INNER JOIN omp.Instances i ON i.InstanceId = h.InstanceId
    INNER JOIN omp.InstanceTemplates it ON it.InstanceTemplateId = i.InstanceTemplateId
    INNER JOIN omp.InstanceTemplateModuleInstances tmi
        ON tmi.InstanceTemplateId = it.InstanceTemplateId AND tmi.IsEnabled = 1
    INNER JOIN omp.ModuleInstances mi
        ON mi.InstanceId = i.InstanceId AND mi.ModuleInstanceKey = tmi.ModuleInstanceKey AND mi.IsEnabled = 1
    INNER JOIN omp.InstanceTemplateAppInstances tai
        ON tai.InstanceTemplateModuleInstanceId = tmi.InstanceTemplateModuleInstanceId
       AND tai.IsEnabled = 1 AND tai.IsAllowed = 1 AND tai.DesiredState = 1
    INNER JOIN omp.Apps app ON app.AppId = tai.AppId AND app.IsEnabled = 1
    INNER JOIN omp.Artifacts desiredArtifact
        ON desiredArtifact.ArtifactId = tai.DesiredArtifactId
       AND desiredArtifact.IsEnabled = 1
       AND desiredArtifact.PackageType IN (N'web-app', N'service-app')
    LEFT JOIN omp.InstanceTemplateHosts pinnedHost
        ON pinnedHost.InstanceTemplateHostId = tai.InstanceTemplateHostId AND pinnedHost.IsEnabled = 1
    WHERE h.IsEnabled = 1 AND i.IsEnabled = 1 AND it.IsEnabled = 1
      $hostFilter
      AND
      (
          (tai.InstanceTemplateHostId IS NOT NULL AND pinnedHost.HostKey = h.HostKey
           AND EXISTS (SELECT 1 FROM omp.HostDeploymentAssignments assignment
                       WHERE assignment.HostId = h.HostId AND assignment.HostTemplateId = pinnedHost.HostTemplateId AND assignment.IsActive = 1))
          OR (tai.InstanceTemplateHostId IS NULL AND tai.TargetHostTemplateId IS NULL AND desiredArtifact.PackageType = N'web-app')
          OR (tai.InstanceTemplateHostId IS NULL AND tai.TargetHostTemplateId IS NOT NULL
              AND EXISTS (SELECT 1 FROM omp.HostDeploymentAssignments assignment
                          WHERE assignment.HostId = h.HostId AND assignment.HostTemplateId = tai.TargetHostTemplateId AND assignment.IsActive = 1))
      )
),
MaterializedWebIdentities AS
(
    SELECT h.HostKey, appInstance.AppInstanceKey,
           $runtimeNameColumn AS PoolName,
           $actualIdentityColumn AS ActualRuntimeIdentity,
           $desiredIdentityColumn AS DesiredRuntimeIdentity
    FROM DesiredTemplateApps desired
    INNER JOIN omp.Hosts h ON h.HostId = desired.HostId
    INNER JOIN omp.AppInstances appInstance
        ON appInstance.ModuleInstanceId = desired.ModuleInstanceId
       AND appInstance.AppId = desired.AppId AND appInstance.AppInstanceKey = desired.AppInstanceKey
       AND appInstance.IsEnabled = 1 AND appInstance.IsAllowed = 1 AND appInstance.DesiredState = 1
       AND ((desired.InstanceTemplateHostId IS NOT NULL AND appInstance.HostId = desired.HostId)
            OR (desired.InstanceTemplateHostId IS NULL AND appInstance.HostId IS NULL
                AND ISNULL(appInstance.TargetHostTemplateId, -1) = ISNULL(desired.TargetHostTemplateId, -1)))
    LEFT JOIN omp.HostAppDeploymentStates state
        ON state.HostId = desired.HostId AND state.AppInstanceId = appInstance.AppInstanceId
    WHERE desired.DesiredPackageType = N'web-app'
)
SELECT HostKey, AppInstanceKey, PoolName, ActualRuntimeIdentity, DesiredRuntimeIdentity
FROM MaterializedWebIdentities
ORDER BY HostKey, AppInstanceKey;
"@
        $webProbeSql = @"
WITH DesiredTemplateApps AS
(
    SELECT h.HostId, h.HostKey, mi.ModuleInstanceId, tai.AppId, tai.AppInstanceKey,
           tai.DesiredArtifactId, desiredArtifact.PackageType AS DesiredPackageType,
           tai.InstanceTemplateHostId, tai.TargetHostTemplateId
    FROM omp.Hosts h
    INNER JOIN omp.Instances i ON i.InstanceId = h.InstanceId
    INNER JOIN omp.InstanceTemplates it ON it.InstanceTemplateId = i.InstanceTemplateId
    INNER JOIN omp.InstanceTemplateModuleInstances tmi
        ON tmi.InstanceTemplateId = it.InstanceTemplateId AND tmi.IsEnabled = 1
    INNER JOIN omp.ModuleInstances mi
        ON mi.InstanceId = i.InstanceId AND mi.ModuleInstanceKey = tmi.ModuleInstanceKey AND mi.IsEnabled = 1
    INNER JOIN omp.InstanceTemplateAppInstances tai
        ON tai.InstanceTemplateModuleInstanceId = tmi.InstanceTemplateModuleInstanceId
       AND tai.IsEnabled = 1 AND tai.IsAllowed = 1 AND tai.DesiredState = 1
    INNER JOIN omp.Apps app ON app.AppId = tai.AppId AND app.IsEnabled = 1
    INNER JOIN omp.Artifacts desiredArtifact
        ON desiredArtifact.ArtifactId = tai.DesiredArtifactId
       AND desiredArtifact.IsEnabled = 1
       AND desiredArtifact.PackageType IN (N'web-app', N'service-app')
    LEFT JOIN omp.InstanceTemplateHosts pinnedHost
        ON pinnedHost.InstanceTemplateHostId = tai.InstanceTemplateHostId AND pinnedHost.IsEnabled = 1
    WHERE h.IsEnabled = 1 AND i.IsEnabled = 1 AND it.IsEnabled = 1
      $hostFilter
      AND
      (
          (tai.InstanceTemplateHostId IS NOT NULL AND pinnedHost.HostKey = h.HostKey
           AND EXISTS (SELECT 1 FROM omp.HostDeploymentAssignments assignment
                       WHERE assignment.HostId = h.HostId AND assignment.HostTemplateId = pinnedHost.HostTemplateId AND assignment.IsActive = 1))
          OR (tai.InstanceTemplateHostId IS NULL AND tai.TargetHostTemplateId IS NULL AND desiredArtifact.PackageType = N'web-app')
          OR (tai.InstanceTemplateHostId IS NULL AND tai.TargetHostTemplateId IS NOT NULL
              AND EXISTS (SELECT 1 FROM omp.HostDeploymentAssignments assignment
                          WHERE assignment.HostId = h.HostId AND assignment.HostTemplateId = tai.TargetHostTemplateId AND assignment.IsActive = 1))
      )
),
MaterializedWebApps AS
(
    SELECT h.HostKey, $baseUrlColumn AS BaseUrl, appInstance.AppInstanceKey,
           $routePathColumn AS RoutePath, $publicUrlColumn AS PublicUrl,
           $installationNameColumn AS InstallationName
    FROM DesiredTemplateApps desired
    INNER JOIN omp.Hosts h ON h.HostId = desired.HostId
    INNER JOIN omp.AppInstances appInstance
        ON appInstance.ModuleInstanceId = desired.ModuleInstanceId
       AND appInstance.AppId = desired.AppId AND appInstance.AppInstanceKey = desired.AppInstanceKey
       AND appInstance.IsEnabled = 1 AND appInstance.IsAllowed = 1 AND appInstance.DesiredState = 1
       AND ((desired.InstanceTemplateHostId IS NOT NULL AND appInstance.HostId = desired.HostId)
            OR (desired.InstanceTemplateHostId IS NULL AND appInstance.HostId IS NULL
                AND ISNULL(appInstance.TargetHostTemplateId, -1) = ISNULL(desired.TargetHostTemplateId, -1)))
    WHERE desired.DesiredPackageType = N'web-app'
)
SELECT HostKey, BaseUrl, AppInstanceKey, RoutePath, PublicUrl, InstallationName
FROM MaterializedWebApps
ORDER BY HostKey, AppInstanceKey;
"@

        $summary = Invoke-Query $conn $summarySql
        $identityRows = Invoke-Query $conn $webIdentitySql
        $artifacts = Invoke-Query $conn $artifactSql
        $workers = Invoke-Query $conn $workerSql
        $requirementCoverage = Invoke-Query $conn $requirementCoverageSql
        $webHealth = @()
        if ($IncludeWebHealth) {
            $probeRows = Invoke-Query $conn $webProbeSql
            $webHealth = @(Get-WebAppHealth -ProbeRows $probeRows -TimeoutSeconds $ProbeTimeoutSeconds -BaseUrlOverride $ProbeBaseUrl)
        }

        # Converged is a claim about hosts that were examined. Zero rows means no enabled
        # host matched -- a wrong -HostKey, a disabled host, an empty database -- and
        # answering "Converged" to that is answering a question nobody asked. The old code
        # started at $true and only ever cleared it, so checking nothing passed (R7-G11).
        $converged = $summary.Rows.Count -gt 0
        $information = @()
        $notes = @()
        if ($summary.Rows.Count -eq 0) {
            $notes += 'No enabled host matched the query; nothing was checked, so convergence is unknown.'
        }
        if (-not $hasWorkerInstanceStates) {
            $notes += 'This database predates omp.WorkerInstanceRuntimeStates; worker siblings share one state row, so a single failed worker can be masked by a healthy one.'
        }
        if (-not $hasWorkerVersionColumns) {
            # Said once here as the cause, and again per worker row as the consequence.
            # The per-row issues are what fail the gate; this note is what explains them.
            $notes += 'This database has no RuntimeArtifactId/RuntimeArtifactVersion columns on the worker runtime state, so which build each worker actually runs cannot be read at all. Apply the omp_core schema migration (R12-F2).'
        }

        foreach ($row in $summary.Rows) {
            $information += @(Merge-DeploymentDiagnostics $row)
            $rowHostKey = [string]$row.HostKey
            $desiredApps = [int]$row.DesiredApps
            $inSyncApps = [int]$row.InSync

            # R12-F6/INV3. The whole gate hangs on this one comparison. Every desired app
            # must have reached InSync; anything else -- a named problem bucket or a state
            # no bucket names -- is a difference, and a difference is not convergence.
            if ($desiredApps -ne $inSyncApps) {
                $converged = $false
                $notes += ("{0}: {1} of {2} desired apps are in sync (pending {3}, failed {4}, warnings {5}, unclassified {6})." -f `
                    $rowHostKey, $inSyncApps, $desiredApps, [int]$row.Pending, [int]$row.Failed, [int]$row.Warnings, [int]$row.Unclassified)
            }

            if ([bool]$row.HostAgentUpgradePending) {
                $converged = $false
                $notes += ("{0}: HostAgent runs {1} but {2} is desired." -f $rowHostKey, $row.HostAgentCurrent, $row.HostAgentDesired)
            }

            if ([bool]$row.HostAgentDesiredMissing) {
                $converged = $false
                $notes += ("{0}: no desired HostAgent artifact is assigned, so the agent version cannot be verified." -f $rowHostKey)
            }

            # R12-F3. Without this the gate answered "converged" the instant a dead
            # HostAgent stopped importing: nothing changed, every app still matched the
            # OLD desired artifact, and -Wait returned 0 immediately while the package sat
            # untouched in ArtifactImports.
            if (-not (Test-StateAgeIsFresh $row.HostAgentAgeSeconds $MaxStateAgeSeconds)) {
                $converged = $false
                $notes += ("{0}: HostAgent last reported {1}, older than the {2} s freshness limit -- the deployment state below may describe a host that stopped working." -f `
                    $rowHostKey, (Format-AgeSeconds $row.HostAgentAgeSeconds), $MaxStateAgeSeconds)
            }

            if ($desiredApps -gt 0 -and -not (Test-StateAgeIsFresh $row.OldestAppStateAgeSeconds $MaxStateAgeSeconds)) {
                $converged = $false
                $notes += ("{0}: the oldest app deployment state was checked {1}, older than the {2} s freshness limit." -f `
                    $rowHostKey, (Format-AgeSeconds $row.OldestAppStateAgeSeconds), $MaxStateAgeSeconds)
            }
        }

        $workerIssueRows = @($workers | Where-Object { $_.Issue -isnot [System.DBNull] -and $_.Issue })

        # R12-F8. A target required at two different builds on the same host is a
        # half-applied rollout, and both rows can be perfectly provisioned -- so this is
        # the only place it can fail the gate.
        $requirementSplitRows = @($requirementCoverage | Where-Object { [int]$_.DistinctArtifacts -gt 1 })
        foreach ($split in $requirementSplitRows) {
            $notes += ("{0}: {1}/{2} is required at {3} different versions by {4} enabled requirement rows; a rollout updated some rows and not others." -f `
                $split.HostKey, $split.PackageType, $split.TargetName, [int]$split.DistinctArtifacts, [int]$split.RequiredRows)
        }

        if ($artifacts.Rows.Count -gt 0 -or $workerIssueRows.Count -gt 0 -or $requirementSplitRows.Count -gt 0) {
            $converged = $false
        }
        # Web health governs convergence like every other witness (see the
        # header): Merge-WebAppHealth folds it into the verdict.
        $sqlAccess = @(Get-WebAppSqlAccess -Connection $conn -IdentityRows $identityRows)
        $sqlMerge = Merge-SqlAccess -Converged $converged -Notes $notes -SqlAccess $sqlAccess
        $converged = [bool]$sqlMerge.Converged
        $notes = @($sqlMerge.Notes)
        $webMerge = Merge-WebAppHealth -Converged $converged -Notes $notes -WebHealth $webHealth
        $converged = [bool]$webMerge.Converged
        $notes = @($webMerge.Notes)
        foreach ($workerIssue in $workerIssueRows) {
            $notes += ("{0}: {1} {2}/{3} -- {4}" -f `
                $workerIssue.HostKey, $workerIssue.PackageType, $workerIssue.AppKey,
                $(if ($workerIssue.WorkerInstanceKey -is [System.DBNull]) { '(app instance)' } else { $workerIssue.WorkerInstanceKey }),
                $workerIssue.Issue)
        }

        return [pscustomobject]@{
            CheckedUtc = (Get-Date).ToUniversalTime().ToString('s') + 'Z'
            Converged  = $converged
            MaxStateAgeSeconds = $MaxStateAgeSeconds
            Notes      = $notes
            Information = $information
            Hosts      = @($summary | Select-Object HostKey, DesiredApps, InSync, Pending, Failed, Warnings, Unclassified, HostAgentDesired, HostAgentCurrent, HostAgentUpgradePending, HostAgentDesiredMissing, HostAgentLastSeenUtc, HostAgentAgeSeconds, OldestAppStateAgeSeconds)
            ArtifactIssues = @($artifacts | Select-Object HostKey, PackageType, TargetName, Version, ProvisioningState, LastError, UpdatedUtc)
            # R12-F8. Emitted whether or not anything is wrong, so the reader can see
            # which package types were actually checked instead of inferring it from an
            # empty issue list. This is where channel-type coverage becomes visible.
            RequiredArtifacts = @($requirementCoverage | Select-Object HostKey, PackageType, TargetName, RequiredRows, DistinctArtifacts, SampleVersion, ProvisionedRows)
            # Every desired worker and worker-host row, healthy ones included: a
            # component nobody can see must not be able to pass for healthy by being
            # absent from the output (R12-F2).
            Workers    = @($workers | Select-Object HostKey, PackageType, AppKey, AppInstanceKey, WorkerInstanceKey, DesiredVersion, RuntimeVersion, ProvisioningState, ObservedState, StateAgeSeconds, StartedUtc, LastExitCode, StatusMessage, Issue)
            WorkerIssues = @($workerIssueRows | Select-Object HostKey, PackageType, AppKey, AppInstanceKey, WorkerInstanceKey, DesiredVersion, RuntimeVersion, ProvisioningState, ObservedState, StateAgeSeconds, StatusMessage, Issue)
            # One record per desired web app, healthy ones included: an app
            # nobody can reach must not be able to pass for healthy by being
            # absent from the output. Only appended to, never renamed: the
            # fields above are consumed by DEV dashboards.
            WebHealth = @($webHealth | Select-Object HostKey, AppInstanceKey, HealthClass, HttpStatusCode, Reason)
            SqlAccess = @($sqlAccess | Select-Object Account, Kind, Access, HostKeys, AppInstanceKeys, PoolNames, LoginPresent, UserPresent, IsReader, IsWriter, RemediationSql, Reason)
        }
    }
    finally {
        $conn.Dispose()
    }
}

function Write-Snapshot {
    param($Snapshot)
    if ($Json) {
        $Snapshot | ConvertTo-Json -Depth 6
        return
    }

    Write-Host ("Converged: {0}   ({1}, state freshness limit {2} s)" -f $Snapshot.Converged, $Snapshot.CheckedUtc, $Snapshot.MaxStateAgeSeconds)
    foreach ($note in $Snapshot.Notes) {
        Write-Warning $note
    }
    foreach ($line in $Snapshot.Information) {
        Write-Host "Information: $line"
    }
    Write-Host ''
    $Snapshot.Hosts | Format-Table HostKey, DesiredApps, InSync, Pending, Failed, Warnings, Unclassified, HostAgentDesired, HostAgentCurrent, HostAgentUpgradePending, HostAgentAgeSeconds, OldestAppStateAgeSeconds -AutoSize | Out-String -Width 240 | Write-Host
    if (@($Snapshot.WebHealth).Count -gt 0) {
        Write-Host 'Web app health (base path, plus /health/ready when the base path answers 404; no redirects followed):'
        $Snapshot.WebHealth | Format-Table HostKey, AppInstanceKey, HealthClass, HttpStatusCode, Reason -AutoSize | Out-String -Width 240 | Write-Host
        # Responded apps answered with a status outside the started set and do
        # not block convergence; list them explicitly with their code so an
        # operator can still see them at a glance.
        $respondedApps = @($Snapshot.WebHealth | Where-Object { $_.HealthClass -eq 'Responded' })
        if ($respondedApps.Count -gt 0) {
            Write-Host 'Responded apps (answered with a status outside the started set; does not block convergence):'
            foreach ($responded in $respondedApps) {
                Write-Host ("  {0}: web app '{1}' responded with HTTP {2}" -f $responded.HostKey, $responded.AppInstanceKey, $responded.HttpStatusCode)
            }
        }
    }
    $sqlAccessRows = @()
    if ($Snapshot.PSObject.Properties['SqlAccess']) {
        $sqlAccessRows = @($Snapshot.SqlAccess | Where-Object { $_ })
    }
    if ($sqlAccessRows.Count -gt 0) {
        Write-Host 'SQL access for web app runtime accounts (read-only; an administrator runs the remediation):'
        $sqlAccessRows | Format-Table Account, Kind, Access, Reason -AutoSize | Out-String -Width 240 | Write-Host
        $sqlDriftRows = @($sqlAccessRows | Where-Object { @('LoginMissing', 'UserMissing', 'RoleIncomplete') -contains $_.Access })
        foreach ($sqlRow in $sqlDriftRows) {
            Write-Host ("  Remediation for '{0}' (apps: {1}):" -f $sqlRow.Account, (@($sqlRow.AppInstanceKeys) -join ', '))
            foreach ($statement in @($sqlRow.RemediationSql)) {
                Write-Host ("    {0}" -f $statement)
            }
        }
    }
    if ($Snapshot.ArtifactIssues.Count -gt 0) {
        Write-Host 'Artifact provisioning issues (state<>2 or error):'
        $Snapshot.ArtifactIssues | Format-Table HostKey, PackageType, TargetName, Version, ProvisioningState, LastError -AutoSize | Out-String -Width 240 | Write-Host
    }
    if ($Snapshot.RequiredArtifacts.Count -gt 0) {
        Write-Host 'Host artifact requirements (what this gate checks per package type):'
        $Snapshot.RequiredArtifacts | Format-Table HostKey, PackageType, TargetName, RequiredRows, DistinctArtifacts, SampleVersion, ProvisionedRows -AutoSize | Out-String -Width 240 | Write-Host
    }
    if ($Snapshot.Workers.Count -gt 0) {
        Write-Host 'Workers and worker hosts (desired version vs reported running build):'
        $Snapshot.Workers | Format-Table HostKey, PackageType, AppKey, WorkerInstanceKey, DesiredVersion, RuntimeVersion, ObservedState, StateAgeSeconds, StartedUtc, Issue -AutoSize | Out-String -Width 240 | Write-Host
        if (@($Snapshot.Workers | Where-Object { $_.RuntimeVersion -eq 'unknown' }).Count -gt 0) {
            Write-Host "  RuntimeVersion 'unknown' means the running build could not be read -- see the Issue column. It is never counted as agreement." -ForegroundColor Yellow
        }
    }
}

# Pester suites dot-source this script to exercise the probe functions without
# a database; InvocationName is '.' only then. Define functions, run nothing.
if ($MyInvocation.InvocationName -eq '.') {
    return
}

if (-not $Wait) {
    $snapshot = Get-DriftSnapshot -IncludeWebHealth -ProbeTimeoutSeconds $ProbeTimeoutSeconds -ProbeBaseUrl $ProbeBaseUrl
    Write-Snapshot $snapshot
    exit (Get-DriftExitCode -Converged $snapshot.Converged)
}

$deadline = (Get-Date).AddSeconds($TimeoutSeconds)
while ($true) {
    $snapshot = Get-DriftSnapshot
    if ($snapshot.Converged) {
        # One probe pass, now that the version picture converged (never on
        # every poll): its verdict governs the exit code.
        $probed = Get-DriftSnapshot -IncludeWebHealth -ProbeTimeoutSeconds $ProbeTimeoutSeconds -ProbeBaseUrl $ProbeBaseUrl
        Write-Snapshot $probed
        exit (Get-DriftExitCode -Converged $probed.Converged)
    }

    if ((Get-Date) -ge $deadline) {
        Write-Snapshot $snapshot
        Write-Warning "Deployment did not converge within $TimeoutSeconds seconds (web health was not probed because the version picture never converged)."
        exit 2
    }

    if (-not $Json) {
        $outstanding = 0
        foreach ($hostRow in $snapshot.Hosts) {
            $outstanding += ([int]$hostRow.DesiredApps - [int]$hostRow.InSync)
        }
        $artifactCount = $snapshot.ArtifactIssues.Count
        $workerCount = $snapshot.WorkerIssues.Count
        $sqlAccessCount = @($snapshot.SqlAccess | Where-Object { $_ -and ($_.Access -notin 'Ok', 'Unmeasured') }).Count
        Write-Host ("Waiting... apps not in sync: {0}, artifact issues: {1}, worker issues: {2}, SQL access issues: {3}" -f $outstanding, $artifactCount, $workerCount, $sqlAccessCount)
    }
    Start-Sleep -Seconds $PollSeconds
}
