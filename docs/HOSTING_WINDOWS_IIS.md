# Hosting OMP on Windows and IIS

## Baseline

The public OMP repository is now aligned on `.NET 10` for active development.

Use the latest supported `.NET 10 SDK` on development machines and the matching hosting components on Windows servers.

## Development machines

Install the current `.NET 10 SDK` before restoring, building, or publishing OMP projects.

Official download:
- https://dotnet.microsoft.com/en-us/download/dotnet/10.0

The repository also pins a .NET 10 SDK line in `global.json`.

## IIS-hosted OMP web applications

For IIS-hosted OMP web applications, install the current `.NET Hosting Bundle` on the target Windows server.

Why this matters:
- it installs the .NET runtime used by framework-dependent deployments
- it installs the ASP.NET Core Module used by IIS-hosted ASP.NET Core applications

Official guidance:
- https://learn.microsoft.com/en-us/aspnet/core/host-and-deploy/iis/?view=aspnetcore-10.0
- https://learn.microsoft.com/en-us/aspnet/core/host-and-deploy/iis/hosting-bundle?view=aspnetcore-10.0
- https://learn.microsoft.com/en-us/aspnet/core/tutorials/publish-to-iis?view=aspnetcore-10.0

### .NET runtime update advisory

OMP is built against the latest .NET security release. The recommended runtime is the central Microsoft package version (currently `10.0.16`), stamped into every assembly as `AssemblyMetadata("OmpRecommendedDotNetRuntime", ...)`.

Servers are never required to match: framework-dependent apps keep running on any installed `10.0.x` hosting bundle, and nothing refuses to start. The self-contained installer carries its own pinned runtime.

Portal administrators (`OmpPortalPermissions.Admin`) see a non-blocking warning banner in the top bar when the server runs an older `10.0.x` patch; other users see nothing. The `/runtime-versions` report includes `DotNetRuntime { Running, Recommended, IsOutdated }`. Install the latest ASP.NET Core Hosting Bundle (`10.0.x`) on the server to apply the update.

## web.config

OMP web projects use the `Microsoft.NET.Sdk.Web` SDK.

For IIS deployments, `web.config` must exist at the application content root. The ASP.NET Core Module reads it to configure the application under IIS.

Official guidance:
- https://learn.microsoft.com/en-us/aspnet/core/host-and-deploy/iis/web-config?view=aspnetcore-10.0

## URL Rewrite

The IIS URL Rewrite module is optional for OMP core applications whose
`web.config` does not contain rewrite rules. It is a prerequisite for any
installed module that does contain IIS rewrite rules. The complete development
suite includes OpenDocViewer, whose `web.config` uses those rules, and therefore
requires URL Rewrite on its IIS host.

It is useful when you need IIS-level rewrite or redirect rules, reverse-proxy style path handling, canonical URL rules, or other server-side URL transformations. It is not a universal prerequisite for every OMP deployment.

Official download:
- https://www.iis.net/downloads/microsoft/url-rewrite

## Application pool filesystem rights

OMP web applications log with NLog to `${basedir}/logs`, that is a `logs\`
directory inside the deployed application directory. NLog does not report a
file target it cannot create, so a missing or read-only `logs\` directory makes
file logging fail silently.

When HostAgent manages the IIS site (`HostAgent:EnsureIisSite`), every web app
deployment that changes the application (site root and child applications)
ensures these rights with `icacls` and object/container inheritance:

| Directory | Identity | Right | On failure |
| --- | --- | --- | --- |
| Site root (`HostAgent:PortalPhysicalPath`) | Portal app pool | Modify | Deployment fails |
| `<application directory>\logs` | That application's app pool | Modify | Warning, deployment continues |

The identity is the configured app pool user when one is set, otherwise the
virtual account `IIS AppPool\<app pool name>`. For a child application,
HostAgent creates `logs\` when it is missing and grants the child app pool
Modify on that directory only; the rest of the application directory keeps its
existing, inherited rights. The grant is idempotent and does not remove or
change any other access control entry. `logs\` is excluded from the deployment
mirror, so existing log files survive redeployments.

If the grant fails, HostAgent logs the warning `Could not ensure Modify access
on the web app log directory` with the path, app pool name and a short error
(normally the `icacls` exit code, or an exception type with its HRESULT). The
account name and the `icacls` output are deliberately left out. To grant the
right manually, run as an administrator:

```powershell
icacls "<application directory>\logs" /grant "IIS AppPool\<app pool name>:(OI)(CI)(M)"
```

An `icacls` timeout also produces a warning and leaves deployment running.
If `logs\` is a junction or symbolic link, HostAgent warns and skips the grant:
an ACL applied to the link does not establish write access to its target.
An operator must review the intended target and its permissions separately.
Account-name candidates are tried once each, ignoring case, with normalized
domain names before distinct configured names and the virtual app pool account.

An application that is already deployed receives the grant at its next
deployment. When HostAgent does not manage the IIS site, create `logs\` and
grant the right as part of the site setup.

## Load-balanced IIS deployments

When multiple IIS servers serve the same OMP DNS name, configure every Portal
and module web application with the same `OmpAuth:DataProtectionKeyPath`. Use a
shared folder that every relevant application pool identity can read and write.
Without shared Data Protection keys, an auth cookie created on one node cannot
be decrypted on another node, which commonly shows up as repeated redirects to
the login flow.

If TLS is terminated by a load balancer or reverse proxy, enable forwarded
headers and configure the trusted proxy IPs or networks. HostAgent-generated
web-app `appsettings.json` files inherit `WebAppUseForwardedHeaders` and the
matching `WebAppForwardedHeaders*` settings from the HostAgent configuration.

Load-balancer health checks should be scoped to the application route they are
protecting. Do not treat one unhealthy module web application as a reason to
drain the whole IIS node unless that is the intended operational policy for the
environment.

Portal exposes these anonymous health endpoints:

- `/health/live` returns HTTP 200 when the Portal process can answer requests.
- `/health/ready` returns HTTP 200 only when Portal can also reach the OMP
  database with a small SQL probe and the schema objects Portal itself depends
  on exist: the columns `profile_image_file_name` and
  `profile_image_storage_key` in `omp.users`, and the table
  `omp_portal.widget_binary_data` with the columns `owner_ref`, `content_hash`
  and `data_value` (`PortalHealthService` in
  `OpenModulePlatform.Portal/Services/PortalHealthService.cs`). It returns
  HTTP 503 when Portal cannot serve real traffic safely; a reachable database
  with a stale schema reports "Required profile image storage schema is
  missing" and is fixed by running the SQL repair for the `omp_core` and
  `omp_portal` module definitions.

  `/health/ready` also reports the shared runtime-integrity check
  (`OpenModulePlatform.Web.Shared.Runtime.OmpRuntimeIntegrityChecker`,
  registered by `AddOmpRuntimeIntegrityCheck`). That check verifies that the
  `Microsoft.NETCore.App` and `Microsoft.AspNetCore.App` directories the
  process loaded still exist on disk and that every runtime assembly listed
  in their companion `*.deps.json` is present; a missing directory, a
  missing companion file, or any missing listed runtime file returns HTTP
  503 with a reason that names the framework, the version directory and the
  first few missing files plus a count. This guards the gap that appears
  when an ASP.NET Core Hosting Bundle update restarts IIS before the new
  shared framework files are all in place and removes the previous version
  seconds later: a worker process started in that window answers the
  readiness probe unhealthy even when the database probe alone would still
  succeed, so the load balancer stops routing traffic to it. The check
  itself does not load any assembly that is not already loaded; its deps.json
  parser only uses types from `System.Private.CoreLib`. The OMP Auth web
  app exposes the same endpoints via `MapOmpHealthEndpoints()`.

After a runtime or hosting-bundle update, follow
[After a .NET or ASP.NET Core Hosting Bundle update](runbooks/dotnet-update-shared-framework.md)
for the failure symptoms, HostAgent's bounded recycle/refusal behavior, manual
service recovery boundaries, and step-by-step recovery checks.

Use `/health/ready` for Portal-specific routing decisions. If a deployment
fronts several applications through the same DNS name, use equivalent
application-specific checks for those applications instead of a single
site-wide node check.

## Module-fragment widgets over HTTPS

The Portal fetches module-owned dashboard fragments server-side with the user's
shared OMP identity cookie. For HTTPS, set the existing operator-owned Portal
origin when local loopback routing does not represent the public binding:

```json
{
  "Portal": {
    "PortalTopBar": {
      "PortalBaseUrl": "https://portal.example.com"
    }
  }
}
```

The fragment client uses this configured HTTPS authority, preserving the module
registration's path, after checking `ModuleFragmentWidgets:InternalBaseUrl` and
the module's registered remote address. Incoming `Host` and raw forwarded
headers never select this remote destination. With the default relative Portal
URL (`/`), the fallback remains `localhost` at the incoming connection's local
port; the explicit HTTP Host header also supplies .NET's TLS SNI and certificate
name. A direct `https://localhost` probe without that header tests a different
TLS identity and may fail even when the fragment request works.

Use `ModuleFragmentWidgets:InternalBaseUrl` when TLS terminates before the local
listener, the public origin cannot be resolved/reached from the Portal server,
or multiple hosts behind a load balancer require a specific internal route:

```json
{
  "ModuleFragmentWidgets": {
    "InternalBaseUrl": "https://fragments.example.com"
  }
}
```

This overrides all fragment destinations, including registered remote modules.
Only its authority is used, so that endpoint must route all registered module
paths. Its certificate must cover its configured DNS name and be trusted by the
Portal process. For incoming HTTPS requests, an HTTP override and a remote module
address registered with plain HTTP are rejected unless
`ModuleFragmentWidgets:AllowInsecureInternalBaseUrl` is `true` (default `false`).
Set it only for an operator-approved trusted hop: authentication cookies travel
without TLS there.
The Portal does not disable certificate checks or silently downgrade HTTPS.
Keep shared Data Protection keys and trusted forwarded-header settings aligned
across nodes as described above.

After applying configuration and the updated `omp-portal-web` artifact, an
operator can verify the dashboard with an authorized module-fragment widget:

1. Confirm the configured entry point reaches the module path from the Portal
   server and its HTTPS certificate covers that entry point's name.
2. Wait for the fragment cache window (30 seconds by default), then reload the
   dashboard. The fragment should render without a login redirect.
3. If the neutral placeholder remains, inspect Portal warnings. A
   `TLS/certificate` warning includes target authority, effective TLS host and
   the underlying reason. Fix name mismatch, expiry or trust-chain errors at
   the endpoint; no private certificate details are exposed in the widget UI.
   If `InternalBaseUrl` itself blocks the request (invalid URL, user
   information, or HTTP for an HTTPS request), a Portal administrator sees the
   reason and the action in the placeholder and under **Maintenance > Dashboard
   widget readiness**; the Portal still starts.

See [module-owned widgets](ADMIN_CONFIGURATION.md#module-owned-widgets-module-fragment)
for routing precedence, caching, limits and the `InternalBaseUrl` override.

## Blazor Server behind IIS and load balancers

OMP Blazor Server modules use ASP.NET Core SignalR for interactive circuits.
Keep the default SignalR transport negotiation enabled unless a module has a
specific, tested reason to override it. The normal order is WebSockets first,
then fallback transports such as Server-Sent Events or long polling when the
browser, IIS, proxy, or load balancer cannot establish WebSockets.

Fallback transports are a resilience mechanism, not a replacement for correct
hosting configuration. Long polling in particular increases request volume and
still needs the same authenticated session, routing, forwarded-header, and
timeout behavior as WebSockets. If an environment disables or intermittently
breaks WebSockets, users may see Blazor reconnect UI and short interruptions
even when the application eventually recovers.

Use this checklist for IIS-hosted Blazor Server modules:

- Install the IIS WebSocket Protocol feature on every IIS node that serves
  Blazor Server modules.
- Enable WebSockets through any reverse proxy or load balancer in front of IIS.
- Keep ARR or load-balancer cookie persistence enabled for Blazor Server
  routes. A reconnecting circuit must be routed back to the server that owns
  that circuit unless the application has explicitly been designed and tested
  for another topology.
- Share ASP.NET Core Data Protection keys across all nodes that serve the same
  OMP Portal or module DNS name.
- When TLS terminates before Kestrel/IIS, enable `UseForwardedHeaders` and set
  the trusted proxy IPs or networks so generated HTTPS URLs, redirects, and
  cookie security decisions use the public request scheme and host.
- Keep OMP authentication and role cookies same-site for same-origin Portal and
  module hosting. If a deployment intentionally embeds an OMP module cross-site,
  review the affected cookies and browser policy separately; cross-site iframe
  scenarios normally require `SameSite=None`, `Secure`, and matching frame/CSP
  policy.
- Keep iframe use same-origin where possible. The shared OMP security headers
  emit `X-Frame-Options: SAMEORIGIN` by default.
- Set load-balancer idle timeouts above the module's SignalR keep-alive and
  client-timeout values. Do not use a timeout that silently closes idle
  WebSocket connections before the app can detect and reconnect.
- Scope health checks to a lightweight application route. Do not point load
  balancer health checks at Blazor circuit endpoints such as `_blazor`.

Blazor modules should provide a clear reconnect UI when interrupted. Only tune
SignalR keep-alive, client timeout, disconnected-circuit retention, or retry
intervals after validating the actual IIS/proxy/load-balancer timeout behavior.

## Recommended OMP deployment posture on Windows

For the current public repository, the recommended baseline is:

- develop on `.NET 10`
- publish web applications with the current Web SDK defaults
- install the current `.NET Hosting Bundle` on IIS servers
- install URL Rewrite when any selected module ships IIS rewrite rules (the
  complete development suite currently does)
- keep `web.config` in the deployed application root

## Related repository files

- `global.json`
- `Directory.Packages.props`
- `OpenModulePlatform.Portal/Properties/PublishProfiles/`
- `examples/WebAppModule/WebApp/Properties/PublishProfiles/`
- `examples/WebAppBlazorModule/WebApp/Properties/PublishProfiles/`
- `examples/ServiceAppModule/WebApp/Properties/PublishProfiles/`
- `examples/WorkerAppModule/WebApp/Properties/PublishProfiles/`
