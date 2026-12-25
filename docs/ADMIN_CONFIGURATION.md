# Manual administration configuration

## Purpose

The Portal is intended to be the normal path for manual OMP configuration.
After the SQL bootstrap has completed, an administrator should not normally need to edit core objects directly in the database.

## Recommended order of work

### 1. Verify RBAC

Start by confirming that the correct principal has Portal administrator access.

Important:

- set `@BootstrapPortalAdminPrincipal` when running bootstrap SQL directly, or use the HostAgent-first installer so the bootstrapper escapes it safely
- verify that the correct user, OMP user, provider principal, or AD group exists in `RolePrincipals`
- sign in to the Portal and confirm that the administration pages are available

`RolePrincipals` supports both first-class OMP users and external principals:

- use `OMPSystem` only for the built-in `Everyone` and `AuthenticatedUsers` baseline roles created by OMP initialization
- use `OmpUser` when the role should follow a row in `omp.users`
- use `ADUser` for a direct Windows/AD user assignment
- use `ADGroup` for large AD groups that should grant access without creating `omp.users` rows for every member
- use `LocalUser` for identities authenticated by the built-in `lpwd` provider

Legacy `User` role-principal rows are migrated to `ADUser` by the OMP SQL setup
and initialization scripts.

When an AD account is linked to an OMP user, use the OMP user as the primary
role principal. Direct `ADUser` assignments for linked AD keys can be moved to
the OMP user from `/admin/users/edit/{userId}`. The migration only handles
direct `ADUser` assignments; `ADGroup` assignments are intentionally left as-is.

OMP users can be created from `/admin/users/create` before the person has ever
signed in with AD. The create page can also create an initial AD link, an
initial local password login, or both in the same transaction. Use this path for
users who should sign in through a known AD identity or through the built-in
`lpwd` provider. Existing OMP users can still get additional AD links or a local
login later from `/admin/users/edit/{userId}`. The edit page can remove AD links
and local logins, and it can reset the password for an existing local login.
The last enabled authentication link cannot be removed, so an administrator
cannot accidentally leave a user with no way to sign in. A successful removal
rotates the user's security stamp and ends existing sessions at their first
request after the cached account state expires
(`auth/sessionRevocationCacheSeconds`, 60 seconds by default).

The Portal role editor supports adding `OmpUser`, `ADUser`, and `ADGroup`
principals. OMP users are ticked in a searchable list, while AD users and AD
groups are pasted as newline-separated text; groups are entered as SIDs or
`DOMAIN\Group` names, and a local group name is resolved to its SID when the
Portal host can translate it (`Pages/Admin/Rbac/Role.cshtml`,
`Role.cshtml.cs`).

For broad app access, prefer adding permissions to the built-in `Everyone` or
`AuthenticatedUsers` roles instead of creating one role per app. These built-in
roles behave like baseline permission buckets: their permissions are added to
the user's active role at runtime, so a Portal admin can keep `PortalAdmins` as
the active role and still inherit general app access from `AuthenticatedUsers`.
`PortalAdmins`, `Everyone`, and `AuthenticatedUsers` cannot be renamed or
deleted, and their last remaining principal cannot be removed. Their permission
sets and additional principals remain editable.

`AuthenticatedUsers` defaults to any authenticated principal. To restrict it to
specific Windows account prefixes, set the `rbac/authenticatedUsersWindowsDomains`
configuration value from `/admin/configsettings`, for example `CONTOSO` or
`CONTOSO;OTHERDOMAIN`. Empty or `*` means no domain/workgroup/computer prefix
restriction.

The built-in auth app is mounted at `/auth`. AD sign-in goes through `/auth/ad`, and local password sign-in goes through `/auth/login`.

For the full authentication and RBAC model, see [`AUTHENTICATION_AND_RBAC.md`](AUTHENTICATION_AND_RBAC.md).

### Instance display names

The visible platform and portal names are installation settings, not literals in
the UI. The shared web layer reads the allowed setting keys from
`omp.config_setting_definitions` and the installation-specific values from
`omp.config_settings`:

- `branding/platformName` defaults to `OMP`
- `branding/portalName` defaults to `Portal`

Deployment configs can seed or update them through `ConfigSettings`. A customer
might use `ACME` as the platform name, while the local developer install can
use `OMP DEV` to make branding substitutions easy to verify. Technical identifiers, permission
names, schemas, cookies, and assembly names keep their stable OMP names.
Windows service names, Windows service display names, IIS app-pool names, table
names, and other system-facing identifiers also keep OMP naming. Customer or
environment branding is user-facing only and must not rename operational
objects that technicians sort, script, monitor, or troubleshoot.

Portal administrators can maintain the concrete values from
`/admin/configsettings`. The page intentionally does not allow editing the list
of available category/setting combinations; that list belongs to OMP SQL
upgrades so the UI only exposes settings that the runtime code understands.

### Portal navigation entries

Manage global navigation entries at `/admin/portalentries`. **Reset default
entries** restores the built-in entries, including their names, descriptions,
enabled state and default order. It can overwrite administrator customisations;
it is not required after importing a new app.

After each module definition's SQL phase, HostAgent and the Portal Import/Export
page automatically insert missing
home entries for enabled, allowed WebApp and Portal app instances. This also runs
when the imported definition is older than the installed version. It does nothing
until `omp_portal.portal_entries` exists, so either module import order works. The
sync uses `app:<appInstanceId without dashes, lower case>:home`, matching the reset
operation, and never changes an existing row. Renamed, disabled and reordered
entries remain unchanged by this automatic sync.

Deleting an app home entry is temporary: the next module import recreates it.
**Disable the entry to hide it persistently.** This automatic sync does not create
child links or change permissions. A sync failure logs a warning with the module
key and attempted entry count (unknown if the count could not be read); it never
turns committed definition SQL into a failed import or prevents artifact pointer
fill. The next module import retries the sync. The table probe and insert run in
one transaction, with target key-range locks held between counting and inserting.

Install the updated HostAgent service and Portal web artifacts to enable it in
both import paths; no new Portal definition is needed for the sync itself. The
Portal's own setup scripts also add only missing entries and leave existing ones
unchanged, apart from disabling the retired `portal:admin-dashboard-widgets`
entry. Use **Reset default entries** to restore the default values.

### Portal dashboard

The Portal start page includes a user-customizable dashboard. The dashboard is
defined in the Portal schema and is intentionally separate from the global
Portal navigation entries:

- `omp_portal.widgets` stores reusable widget definitions
- `omp_portal.widget_permissions` optionally limits a widget to a role or
  permission; widgets without rows in this table are available to every signed-in
  OMP user
- `omp_portal.user_active_widgets` stores one user's placed widgets, including
  position, size, z-order, optional title, titlebar display preference, and
  small typed values
- `omp_portal.user_active_widget_data` is reserved for larger per-widget user
  data when a future widget needs more than the inline int/string fields
- `omp_portal.widget_data` stores shared widget-level JSON data that belongs to
  a widget definition rather than to one user's placed widget
- `omp_portal.widget_binary_data` stores shared widget-owned binary media, such
  as MP3 files for the built-in music player. Code that inserts binary media
  must calculate and store the SHA-256 content hash; this keeps the database
  model independent of SQL Server computed-column or trigger behavior and gives
  portable packages a stable way to reference media before target ids exist.

The dashboard renderer supports two widget types. For `portal` widgets,
`payload` selects which Portal-rendered widget body is used; for example,
`admin-overview` renders the Portal administration metric cards and is
restricted by `OMP.Portal.Admin`. For `module-fragment` widgets, the body is an
HTML fragment served by a module's own web app (see
[Module-owned widgets](#module-owned-widgets-module-fragment) below), so the
module owns its widget completely. The client script only persists user layout
state. Widget definitions, permissions, and seeded widgets are owned by Portal
SQL/module definition upgrades or imported as widget definition documents.

`user_id = 0` in `omp_portal.user_active_widgets` is reserved for the shared
default dashboard layout. A signed-in OMP user who has no personal dashboard
layout sees this default layout, filtered through the same widget access rules
as any other dashboard. When the user saves, removes, clears, or otherwise
changes the dashboard, Portal marks that user as having a custom dashboard
layout in `omp_portal.user_dashboard_preferences` and future loads use only that
user's rows. Resetting to default clears the user's rows and removes that custom
layout marker; clearing the dashboard clears the rows but keeps the marker so
the dashboard stays empty instead of falling back to `user_id = 0`.

Adding or removing a widget is saved as a local dashboard change and becomes the
user's personal layout when saved. Moving and resizing widgets is saved when the
user leaves dashboard edit mode with the Done button. Portal administrators can
save their current dashboard as the shared default layout from
`/account/settings?tab=admin`; this replaces the rows stored for `user_id = 0`
and does not change global widget definitions.

The built-in music player widget reads its shared server playlist from
`omp_portal.widget_data` and streams MP3 files from
`omp_portal.widget_binary_data`. Portal administrators can open the music
library control on the widget and upload one MP3 with manual metadata, or import
a zip containing MP3 files plus `playlist.json` or `Songs.txt` metadata. Users
can still add local MP3 files in the browser session through the widget controls
or drag-and-drop. Local files are held as browser object URLs and are never
uploaded to the server.

The widget's player surface is selected in the Portal `appsettings.json`
(`OpenModulePlatform.Portal/Options/MusicPlayerWidgetOptions.cs`):

```json
"MusicPlayerWidget": {
  "Mode": "webamp"
}
```

`Mode` is `webamp` (default; the vendored Winamp-style player under
`wwwroot/lib/webamp`, which is why the Portal policy allows `blob:` in `img-src`
and `media-src`) or `classic` (the plain audio-element player). The classic
markup is always rendered as the fallback; an unsupported browser or a missing
bundle degrades to it automatically.

The public repository should keep only playlist format samples and
documentation for this widget. MP3 files are runtime data and must not be placed
inside the Portal web artifact because upgrades replace that folder. See
[`../OpenModulePlatform.Portal/wwwroot/media/music-player/README.md`](../OpenModulePlatform.Portal/wwwroot/media/music-player/README.md)
for the import format and storage guidance.

The blank widget keeps its built-in static variants for existing dashboards, but
Portal administrators can also attach shared custom images or GIF files. Custom
blank-widget media is stored in the same generic widget storage tables:
`omp_portal.widget_data` stores the shared image list and
`omp_portal.widget_binary_data` stores the image bytes. Portal administrators
upload shared images from the blank widget in normal view mode; dashboard edit
mode is only needed to add, move, resize, or remove the widget. Users who can
edit their dashboard can switch between shared images with the widget controls,
and can add session-only local images through the file picker or drag-and-drop.
Local images are browser object URLs and are never uploaded to the server. A
user's placed blank widget stores only the selected shared image id in
`user_active_widgets.string_data`. This keeps image media out of the Portal web
artifact so upgrades do not remove administrator-uploaded dashboard decoration.

Shared widget runtime data can be transported in universal packages. Select the
widget definitions in the universal export form and enable `Include runtime data
for selected widgets`. Portal writes a `widget-data/*.zip` object containing the
shared `widget_data` JSON plus the referenced `widget_binary_data` rows. During
import, Portal and HostAgent insert or reuse binary rows and remap source
`binaryDataId` values in the JSON to the target installation's database ids.
New packages also include `binaryDataHash` beside those ids. Importers prefer
the hash when the target id is not known, so widget runtime JSON can refer to
media deterministically across installations. This is the preferred transport
for music-player MP3s and custom blank-widget images when moving dashboard media
between environments.

Portal administrators can import and export widget definitions from
`/admin/dashboardwidgets`. This lets module-specific widgets live beside the
module that owns them, including modules maintained in private repositories.
The portable JSON format is:

```json
{
  "format": "omp.portal.dashboard.widgets",
  "formatVersion": 1,
  "packageVersion": "1.0.0",
  "moduleKey": "example_module",
  "author": "Example module",
  "widgets": [
    {
      "widgetKey": "example:status",
      "widgetVersion": "1.0.0",
      "title": "Example status",
      "description": "Shows the current example module status.",
      "widgetType": "portal",
      "payload": "example-status",
      "permissionNames": [ "Example.View" ],
      "roleNames": []
    }
  ]
}
```

`widgetKey` is the stable portable identity for a widget and must be globally
unique within one OMP installation. `moduleKey` is optional ownership metadata
used for filtering and export; it is not part of the widget identity.
`widgetVersion` is the installed version for that widget definition. New
packages should set both `packageVersion` and each widget's `widgetVersion`;
legacy packages without those values import as version `0.0.0`.

Normal universal imports only update an existing widget when the imported
`widgetVersion` is newer. Older versions are skipped, and same-version packages
are skipped when their content already matches. Same-version packages with
different content are rejected so operators do not accidentally create the
"same version, different content" problem for widgets. Portal full import can
explicitly replace existing dashboard widgets to repair or roll back a widget;
HostAgent import-folder imports remain unattended and require a new
`widgetVersion` for changed content.

Use empty `permissionNames` and `roleNames` arrays only when the widget should
be available to every signed-in OMP user.

#### Module-owned widgets (`module-fragment`)

A module that wants a dashboard widget does not need any code in the Portal. It
serves an HTML fragment from its own web app and ships a widget definition with
`widgetType: "module-fragment"`:

```json
{
  "widgetKey": "example:overview",
  "widgetVersion": "1.0.0",
  "title": "Example overview",
  "widgetType": "module-fragment",
  "appKey": "example_module_web",
  "fragmentPath": "/widgets/overview",
  "defaultWidth": 416,
  "defaultHeight": 320,
  "permissionNames": [ "Example.View" ],
  "roleNames": []
}
```

Definition rules, enforced on import. Both import paths apply the same rules
through the shared `ModuleFragmentWidgetPayload` in `OpenModulePlatform.Artifacts`:
the Portal widget import (Portal UI and full import) and the HostAgent
universal-package import, which is how module packages are installed in
operation. A definition that breaks a rule is never stored. The Portal import
then fails the whole widget file with an error message. HostAgent skips only the
invalid widget and imports the valid ones in the same file. It reports
`skipped (invalid): N` with each widget key and reason, and lists the widget
under **Maintenance > Dashboard widget readiness**; a skipped widget does not
move the package to `failed`. The rules:

- `appKey` is required and names the module's web app. The Portal resolves the
  app's registered address exactly like the app links on the dashboard
  (`omp.AppInstances.RoutePath`, host base URL, or `PublicUrl`); the fragment URL
  is that address plus `fragmentPath`.
- `fragmentPath` is required, must start with a single `/`, and must not contain
  a scheme, host, `..` or `.` segment (also percent-encoded), backslash, `#`,
  `@`, `:`, whitespace, or control characters. A query string is allowed.
- `defaultWidth` (160-1800) and `defaultHeight` (96-1400) are optional pixel
  sizes for a newly added widget. Without them a `module-fragment` widget starts
  at 416 x 320.
- `payload` must be empty; the import normalizes `appKey`, `fragmentPath`, and
  the default size into JSON in `omp_portal.widgets.payload`, for example
  `{"appKey":"example_module_web","fragmentPath":"/widgets/overview","defaultWidth":416,"defaultHeight":320}`,
  and the Portal exports them as the named fields again. Both import paths
  write byte-identical JSON, so re-importing the same `widgetVersion` is
  skipped as unchanged; a changed `fragmentPath` needs a new `widgetVersion`.
- `appKey`, `fragmentPath`, `defaultWidth`, and `defaultHeight` are rejected on
  every other widget type.

`examples/WebAppModule` is the reference: its web app serves the fragment page
`/widgets/overview`, and `examples/WebAppModule/widgets/example_webapp-widgets.json`
(listed under `widgetFiles` in `omp-components.json`) ships the definition in
the example module's universal package.

Permissions are the same as for every widget: a user who does not match
`permissionNames`/`roleNames` never sees the widget, and the Portal never
requests its fragment. The fragment is also only requested when the user may
open the module's web app itself.

**How the Portal fetches the fragment.** The Portal requests the fragment
server-side while it renders the dashboard, with `Accept: text/html` and the
header `X-OMP-Dashboard-Fragment: 1`. It forwards the user's identity the way
every OMP web app already authenticates: only the shared OMP cookie (including
its chunks), the active-role cookie, and the culture cookies are copied onto the
request, and the module validates them as it would for the browser. The module
endpoint must therefore enforce its own permissions, exactly like its pages do.
Redirects are not followed; a redirect, an error status, a non-`text/html`
response, or a response above the size limit shows the neutral placeholder
"The widget could not be loaded." to the user. Details only go to the Portal log.
A timeout instead shows "The widget is loading…" with a polite live region.
The browser retries through the Portal after 2 seconds and, if that also times
out, after another 5 seconds. There are at most two retries per widget instance
and page view, even across Reset/Discard and draft restoration; instances of the
same widget have independent budgets. Repeated initialization
of an unchanged widget does not start duplicate
requests. A final timeout shows the
ordinary error placeholder. Other failures never trigger these retries. The
default server timeout remains 3000 ms. Each browser request has a 15-second
deadline covering both headers and body; expiry aborts the request and uses the
same timeout retry budget, ending with the ordinary error when exhausted.

The request target is chosen so that a client cannot steer it:

1. `ModuleFragmentWidgets:InternalBaseUrl`, when configured (scheme and
   authority only; the path always comes from the module registration).
2. The module's registered absolute address, when it is on another host. For an
   HTTPS request, an address registered with plain HTTP is not used unless
   `ModuleFragmentWidgets:AllowInsecureInternalBaseUrl` is `true`: the widget
   shows the placeholder, no later destination is tried, and a warning in the
   Portal log names the setting.
3. For an HTTPS request, the operator-configured
   `Portal:PortalTopBar:PortalBaseUrl`, when it is an absolute HTTPS URL without
   user information. Only its scheme and authority are used; the module's path
   is preserved. The incoming `Host` and raw `X-Forwarded-Host` do not choose
   this network destination.
4. Otherwise this server's own local endpoint (`localhost` and the port the
   request arrived on) with the incoming host name as the `Host` header. .NET
   also uses this header for TLS SNI and certificate name validation. Merely
   testing `https://localhost` without that header is not an equivalent check.

Configure `InternalBaseUrl` when the Portal runs behind a TLS-terminating proxy
or cannot reach its own public binding through `localhost`, and no usable
configured HTTPS Portal origin is available. It is also useful when multiple
hosts behind a load balancer need an explicit internal entry point. This is
one override for all fragment requests, including registered remote modules:
the selected endpoint must route every module path. For example,
`https://portal.example.com` uses that origin's DNS name for TLS and its normal
certificate trust chain. `InternalBaseUrl` must be an absolute HTTP or HTTPS URL
without user information (username or password). An unusable value does not
stop the Portal from starting; it disables only the module-fragment widgets. No
fragment request is ever sent to it, and it never falls back to another
destination.

Each blocking reason is logged once per Portal process as a warning that names
the configuration key, the reason and the action. The warnings never contain the
configured URL, so user information cannot reach the log:

| Reason | When | Logged action |
| --- | --- | --- |
| `InternalBaseUrl` is not an absolute HTTP or HTTPS URL | At startup and on first use | Correct the value, or remove it to use the default fragment routing. |
| `InternalBaseUrl` contains user information | At startup and on first use | Remove the user information from the URL. |
| HTTP `InternalBaseUrl` for an HTTPS request | On the first blocked HTTPS request | Change it to an HTTPS address, or set `ModuleFragmentWidgets:AllowInsecureInternalBaseUrl=true` if a TLS-terminating proxy makes this HTTP hop intentional. |

The same reason and action are shown to Portal administrators in the widget's
placeholder on the dashboard and under **Maintenance > Dashboard widget
readiness**, which evaluates the configuration for the scheme of the current
request. Other users only see the neutral placeholder.

For incoming HTTPS requests, an HTTP `InternalBaseUrl` is rejected by default:
no fragment request is sent and the widget shows the placeholder. An existing
installation behind a TLS-terminating proxy with an HTTP `InternalBaseUrl` to the
Portal is affected after upgrading; check the readiness section after the upgrade.
Set `ModuleFragmentWidgets:AllowInsecureInternalBaseUrl` to `true`
only to explicitly approve a trusted loopback/private HTTP hop. That opt-in
forwards identity cookies without TLS and never permits user information in the URL.
The HTTPS check uses the request scheme after configured forwarded-header handling;
ensure a TLS-terminating proxy is trusted and correctly reports the original scheme.
Incoming HTTP requests may still use an HTTP `InternalBaseUrl` without the opt-in.
An HTTPS Portal URL never implicitly falls back to a configured HTTP Portal URL.

Certificate validation stays enabled. TLS failures log the target authority,
effective TLS host and underlying exception reason; the widget shows only the
neutral placeholder. Repair name mismatches, missing trust chains or routing
at the configured endpoint; do not disable validation. See
[IIS fragment routing](HOSTING_WINDOWS_IIS.md#module-fragment-widgets-over-https)
for configuration and verification steps.

Portal settings (`appsettings.json`, all optional):

```json
"ModuleFragmentWidgets": {
  "CacheSeconds": 30,
  "TimeoutCacheSeconds": 1,
  "TimeoutMilliseconds": 3000,
  "MaxResponseBytes": 262144,
  "InternalBaseUrl": null,
  "AllowInsecureInternalBaseUrl": false
}
```

Results, including failures other than timeouts, are cached per user, active
role, culture, and widget for `CacheSeconds` (0 disables ordinary result caching),
so the dashboard does not call a module on every page load. A dashboard
refresh (the interval or "Refresh now", `fresh=true` on the fragment request)
asks the module past a cached result and renews the cache with what comes back;
a cached timeout holds for a fresh request too. Timeouts use the same
cache isolation for `TimeoutCacheSeconds` (default 1, clamped to 0–5; 0 disables
timeout caching independently). The short lifetime shields slow modules from
immediate repeated requests while allowing bounded cold-start retries. A
widget added without a page reload uses the same server-side path and retry
budget. Resetting or discarding changes and restoring a draft also resume loading
fragments. The instance's budget survives element and fragment replacement,
including assignment of a saved instance ID to a newly added widget. A removed element's pending
retry or response cannot interfere with other instances. If loading cannot start,
or JavaScript is disabled, the ordinary error placeholder is shown instead.
Run the retry tests with `node --test tests/portal-dashboard-fragment.test.cjs`.

**Allowed fragment HTML.** The Portal inserts the fragment into its own page
after sanitizing it server-side. Everything outside this subset is removed:

- Elements: `div`, `span`, `p`, `a`, `ul`, `li`, `strong`, `em`, `table`,
  `thead`, `tbody`, `tr`, `th`, `td`, and the SVG icon elements `svg`, `g`,
  `path`, `circle`, `ellipse`, `line`, `polyline`, `polygon`, `rect`. Other
  elements are dropped together with their content, including `script`,
  `style`, `iframe`, `object`, `embed`, `img`, `form`, and SVG `use` or
  `foreignObject`.
- Attributes: `class`, `href`, `aria-*`, `data-module-*`, `colspan`, `rowspan`,
  and presentational SVG geometry attributes (`viewBox`, `d`, `fill`, `stroke`,
  and similar). `style`, `id`, and every `on*` handler are removed. Other
  `data-*` names are removed because the Portal's own dashboard scripts bind to
  `data-*` attributes; use the `data-module-` prefix for module data.
- Links: `jobs/5` and `/jobs/5` are resolved against the module's base address
  (a path that already starts with the module's base path is kept). An absolute
  `http`/`https` link is kept only when it points inside the module's base
  address. Every other link - other hosts, other modules, the Portal, `javascript:`
  or `data:` URLs, `..` segments, bare `#fragment` links - loses its `href`.

A fragment cannot carry CSS. It styles itself with the Portal's generic module
widget classes (`dashboard-module-widget`, `dashboard-module-widget__summary`,
`__kpis`, `__list`, `__item`, `__item-main`, `__item-meta`, `__action`,
`__pill` with `--ok`/`--running`/`--queued`/`--warning`/`--error`/`--muted`,
`__empty`) and the responsive helpers below.

**Responsive contract.** The widget container has
`container-type: inline-size`, so the Portal's CSS reacts to the widget's own
width rather than the window. The container also carries one width class:

| Class | Content width |
| --- | --- |
| `is-narrow` | below 360 px |
| `is-medium` | 360 px up to 639 px |
| `is-wide` | 640 px and wider |

The Portal sets the class from the widget's saved width when it renders the
dashboard. A module can suggest a mode instead by putting
`data-widget-mode="narrow|medium|wide"` on an element of the fragment; the
Portal then uses the matching class and removes the attribute. The helper
classes follow the live width through container queries, so they keep working
while a user resizes the widget, without any script:

- `omp-fragment-hide-narrow`: hidden in narrow widgets.
- `omp-fragment-narrow-only`: shown only in narrow widgets.
- `omp-fragment-hide-wide`: hidden in wide widgets.
- `omp-fragment-columns`: a grid with one column when narrow, two when medium,
  and three when wide.

In browsers without container query support the helpers fall back to the width
class set at render time.

**Refresh contract.** A module whose figures change can ask to be fetched
again by putting `data-widget-refresh="<seconds>"` on an element of the
fragment: the least often it wants that (15 to 3600; the Portal removes the
attribute). The dashboard fetches such widgets again at the user's own
interval, one setting for the whole dashboard kept per user (off, 30 seconds,
a minute or 5 minutes; a minute unless changed, in a submenu above the
refresh tile of the dashboard's edit menu), or at the module's pace when
that is slower. The
submenu heads with "Refresh now", which fetches every refreshing widget at
once, past both paces and past the Portal's cache, and then waits before it
can again: 2 seconds after each of the first two clicks within a minute, 15
seconds after the third and later (the item counts the wait down; the
interval's own fetches go on as before). Outside editing the same "Refresh
now" is a floating button tucked behind the wrench, slid out beside it when
hovered; it shares the item's cooldown. A widget
whose settings popup is open is left alone, a hidden tab waits, and a tab shown
again catches up. The title bar shows when the content was last fetched. A
fragment without the attribute is fetched once, when the page opens. A user
who cannot edit the dashboard has no menu and refreshes at the default, a
minute.

### 2. Manage the installation topology

The normal administration surface is System > Installation
(`/admin/instancetemplateedit?id=1`). It is the desired state for the current
OMP installation.

The database can store several instance-template rows, but the current Portal
workflow intentionally uses one default installation profile. Treat one OMP
database/runtime set as one OMP installation unless a future requirement
explicitly reintroduces several profiles.

From the installation page, a Portal admin manages:

- hosts that belong to the installation
- module instances that should exist
- desired apps, including artifact version, host placement, route, install path,
  and runtime policy

Desired app host placement has three modes:

- specific host: one named host in the installation runs the app
- host role: every host with that role runs the app
- host-neutral: one logical web app behind a load-balanced public identity

Use host-role placement when the same app should run on every host in a class,
for example `IISHost` for IIS applications or `ServiceHost` for Windows
services and workers.

HostAgent materializes that desired topology into the concrete runtime tables:

- `omp.Hosts`
- `omp.ModuleInstances`
- `omp.AppInstances`

`omp.HostTemplates` is still the database name, but Portal presents those rows
as host roles. They are not a second visible template layer.

If a web app instance uses a relative `RoutePath`, Portal resolves it relative to `Hosts.BaseUrl` when that value is set. When `Hosts.BaseUrl` is empty, Portal assumes the app is reachable through the same public base URL as Portal. Set `Hosts.BaseUrl` to an absolute root URL, including scheme, host, and optional port, only when that host must resolve through a different public base URL.

### 3. Verify or create modules and apps

This is the definition level of the model.

- `Modules` describe module definitions
- `Apps` describe app definitions
- `Artifacts` describe deployable build outputs

#### Uploading one artifact zip

Portal admins can upload a new artifact from `/admin/artifactupload`.
The page is intentionally scoped to one immutable artifact at a time. It
unpacks the zip into the configured central artifact store and creates the
matching `omp.Artifacts` row with the same directory-content SHA-256 that
HostAgent later verifies.

Configure the Portal with:

```json
"ArtifactUpload": {
  "ArtifactStoreRoot": "<artifact-store-root>",
  "MaxUploadBytes": 536870912
}
```

`ArtifactUpload:ArtifactStoreRoot` should normally match
`HostAgent:CentralArtifactRoot`. The Portal refuses uploads when this root is
missing. The Portal runtime identity needs write access to this root; HostAgent
needs read access to the same files.

The section has further keys (`OpenModulePlatform.Portal/Options/ArtifactUploadOptions.cs`;
the packaged `Packaging/appsettings.json` points the four library folders at
`<CentralArtifactRoot>\_available\...`):

| Key | Default | Purpose |
| --- | --- | --- |
| `TempRoot` | empty (`%TEMP%\OpenModulePlatform\PortalUploads`) | Writable folder for ASP.NET Core multipart upload buffering. The Portal creates it, probes that it can write there and sets `ASPNETCORE_TEMP` to it at startup, so a 500 MB upload is not buffered under the app pool's profile. Environment variables are expanded. |
| `AvailableModuleDefinitionsRoot` | empty | Folder of module definition JSON files offered on `/admin/moduledefinitions` for import. |
| `AvailableArtifactsRoot` | empty | Folder of artifact package zips offered for import next to the definitions. |
| `AvailableHostConfigurationsRoot` | empty | Folder of host configuration JSON files offered on `/admin/modulepackageimport`. |
| `AvailableConfigOverlaysRoot` | empty | Folder of config overlay JSON files or zip packages offered on `/admin/modulepackageimport`. |
| `MaxUploadBytes` | 536870912 (512 MB) | Upper bound for one upload; applied to Kestrel, the IIS in-process server and the multipart form limit. |

An empty library folder key hides the corresponding "available packages" list;
an import that needs one reports which key is missing.

`MaxUploadBytes` is also copied, as a static number, into the Portal's
`web.config` (`requestFiltering/requestLimits@maxAllowedContentLength`, the
same 536870912). IIS request filtering rejects a larger body with 404.13 before
the request reaches the application, so raising `MaxUploadBytes` alone does not
raise the effective limit under IIS: raise `maxAllowedContentLength` in the
deployed `web.config` as well. Lowering `MaxUploadBytes` needs no `web.config`
change.

The supported filename metadata format is:

```text
moduleKey__appKey__packageType__targetName__version.zip
```

The separator is a double underscore because OMP keys commonly use single
underscores. If the uploaded filename matches this format, the form uses it to
pre-fill the app, package type, target, version, and default relative path. If
the filename does not match the format, the upload is still accepted, but the
admin must fill the same fields manually. When the filename follows the format,
its module and app, package type, target, and version must match the form values;
otherwise the upload is refused. Letter case is ignored, and characters that
exported filenames replace with `-`, such as spaces, count as `-`. To upload under
other values, rename the file first.

Choosing another file replaces the values filled in from the previous file but
keeps values you have edited. If the new filename does not match the format, the
filled-in values are cleared.

The default relative path keeps deployment packages grouped by product root and
package-kind folder. Targets ending in `-web` or `-service` drop that suffix for
the root folder. Service targets ending in `-backend` use `backend` as the
package-kind folder, so a target such as `example-module-backend` defaults to
`example-module/backend/<version>`.

The upload page accepts both legacy artifact zips and the manifest-based OMP
artifact package format documented in [`ARTIFACT_PACKAGES.md`](ARTIFACT_PACKAGES.md).
Legacy zips are deployment-ready zips with files at the zip root. Subdirectories
are allowed, but paths must stay relative to the zip root:

- no rooted paths
- no `..` path segments
- no empty zip packages
- no wrapper-folder stripping
- no runtime configuration files such as `appsettings.json`,
  `appsettings.*.json`, or `odv.site.config.js`

Runtime configuration is intentionally outside immutable artifact payloads.
OMP-owned runtime files, such as database connection strings or app instance
identity settings, are written by the bootstrap/deployment layer. App-specific
files that must be deployment-owned, such as `odv.site.config.js`, belong in
`omp.ArtifactConfigurationFiles`. For normal releases, prefer an OMP artifact
package envelope with `omp-artifact-package.json`; it can carry both the
deployable payload and the configuration files with their relative deployment
paths. Manual configuration-file editing remains available for repair and
inspection.

Upload and import errors that say "put runtime configuration in the artifact
package configuration-files section" use the hyphenated phrase as prose. The
literal manifest key is `configurationFiles` in `omp-artifact-package.json`:

```json
{
  "formatVersion": 1,
  "payload": {
    "type": "directory",
    "path": "payload/"
  },
  "configurationFiles": [
    {
      "relativePath": "odv.site.config.js",
      "source": "configuration/odv.site.config.js"
    }
  ]
}
```

`relativePath` is the deployed path relative to the artifact root, and `source`
is the file's path inside the package zip. The full
envelope format is in [`ARTIFACT_PACKAGES.md`](ARTIFACT_PACKAGES.md).

The upload page compares the extracted directory-content SHA-256 with existing
artifact rows. Identical content is rejected when it is already registered for a
different app or package type. The same content may be uploaded as a new version
of the same app and package type. If the same app, package type, target, and
version already exist with the same content, the page rejects the upload as
unnecessary, unless the package carries configuration files (their rows are then
updated) or an interrupted configuration copy can be resumed. Zip metadata such
as timestamps and compression settings is intentionally ignored; two zip files
with the same deployable files count as the same artifact content.

If an uploaded zip targets the same app, package type, target, and version as
an existing artifact but the extracted content hash differs, the Portal upload
page requires an explicit replacement confirmation. That path is intended for
operator-controlled repair or correction of a bad artifact registration, not for
normal version progression. The automatic HostAgent import folder remains
stricter: a package with an invalid artifact filename, an unknown app definition,
an existing version with different content, or content that is already registered
for another app or package type is moved to `failed` instead of asking questions.
An already registered version with identical content does not fail the package;
its configuration file rows can still be updated from the package.

When uploading a new version, the form can copy artifact-owned configuration
file rows from the artifact that the installation currently uses for the same
app, package type and target. If no such artifact has configuration rows, each
file is taken from the newest operator-edited row among all previous enabled
versions, or from the newest row if no version has an edit. This is intended for site-local runtime files such as ODV site config
that should normally follow the app across immutable artifact versions.
If the uploaded artifact package declares configuration files, those packaged
files are registered for the artifact and the previous-version copy is skipped.

Operator edits made to configuration files from the artifact edit page are not
lost when a new version arrives with packaged configuration files. Each
package-registered row stores the pristine packaged content as a
`PackageFileContent` baseline, so import can tell operator edits apart from
package changes. When a new artifact version is registered and the packaged
file is unchanged against the previous version's baseline, the previous
version's operator-edited content (and enabled state) is carried forward to the
new version automatically. When the packaged file changed over an operator
edit, the package file wins and the upload/import status names the affected
files so the operator can merge manually.

A row with **no baseline** — created by an operator, or predating the
`PackageFileContent` column added 2026-08-12 — has unknown lineage. Since
2026-08-23 such a row is carried forward when the new version's row is still
untouched package content, and reported under its own heading naming the files.
That direction was chosen because a configured setting silently reverting to a
package default is worse than a package default arriving one version late, and
only the first was invisible. The cost is real: **if the package meant to change
one of those files, the change does not take effect** — the import message says
so, and re-saving the file adopts the package version. When the new version's row
has already been edited by an operator, the previous row is ignored entirely and
nothing is reported; the edit is kept.

When the same version is imported again, a row without a baseline also keeps its
content and enabled state. The packaged content becomes its baseline, so a
difference counts as an operator edit from then on. If the packaged file has
changed against a known baseline, the package file wins. The import message names
both the rows that were kept without a baseline and the operator edits that the
package replaced.

### Recovering configuration that was already lost

The rule above only protects versions imported **from now on**. An installation
where the loss already happened does not heal by itself, and no import will fix
it, so this needs a deliberate step.

The shape of the damage: the operator content sits on some older artifact version,
while the version the installation uses carries the package default. Carry-forward
takes its source from the enabled artifact that the app instances, the
installation template rows, or the last successful deployment **point to**; if
they point to several, the most recently created one with configuration rows is
used. When that artifact holds a default whose baseline matches it exactly, it
counts as unedited, nothing is carried forward and nothing is reported. Only when
no enabled pointed-to artifact has configuration rows does the import search all
previous enabled versions and take, per file, the newest row with an operator edit
(or the newest row if no version has an edit).

To check whether an installation is in that state, compare the configuration rows
across the enabled versions of the same app and target: if an older version has
content that the version in use lacks, it is.

Two ways out, both manual:

1. **Re-apply the content to the version in use** (preferred). Open that
   artifact's configuration file in Portal, paste the content from the older
   version, and save. It then has an operator edit against its own baseline and
   carries forward normally from there.
2. **Disable the pointed-to versions that carry the default**, so the next import
   searches all previous enabled versions and finds the operator edit. Only do this
   when those versions are genuinely not in use — disabling an artifact that an app
   instance still references is its own outage.

Check this before an upgrade rather than after: an import that succeeds while the
configuration is already lost looks exactly like a healthy one.

The upload form also has an enabled-by-default option to use the uploaded
artifact immediately. When selected, Portal updates matching desired
installation app rows and already materialized app rows to the new artifact.
HostAgent then provisions and deploys the version on its next cycle.

HostAgent can optionally import portable deployment objects from a local or
shared folder without a Portal upload. Configure this under
`HostAgent:ArtifactZipImport`; it is disabled by default and the setting name is
kept for backward compatibility. The import folder now accepts only universal
module package zips that contain `omp-universal-package.json`. Successful
imports are moved to `processed`; failed imports are moved to `failed` with an
adjacent `.error.txt` file. Put module definitions, artifact packages, host
configuration objects, config overlays, widgets, and widget runtime data inside
one universal package instead of dropping those object files into the folder
individually.

Artifact-owned configuration files are managed from the artifact edit page.
These rows belong in `omp.ArtifactConfigurationFiles` and are optional. Use them
only for deployment-owned text files that should live beside the deployed app
but should not be packaged into the artifact zip. HostAgent writes enabled rows
after deployment and repairs files whose content differs from the database.
HostAgent expands OMP tokens in the stored text before writing the file, so a
single artifact configuration row can still write the correct runtime identity
for each host/app instance deployment. Use `{{Omp.AppInstanceId}}`,
`{{Omp.HostId}}`, or the JSON-safe forms such as
`{{Omp.Json.ConnectionStrings.OmpDb}}` when the value is inside a JSON string.
The edit page supports direct text editing, text-file upload, and zip upload.
Prefer zip upload in environments with strict request filtering that blocks
script-like text even in multipart file uploads. Zip uploads must contain
exactly one UTF-8 text file; Portal reads that file and stores its text content
in `omp.ArtifactConfigurationFiles`.

Typical examples:

- `odv.site.config.js` for OpenDocViewer site configuration
- deployment-specific JSON/XML/text files that are not part of the immutable app
  package

## Runtime rows and deployment history

The concrete `Hosts`, `ModuleInstances`, and `AppInstances` rows are the
materialized result of the installation topology. They are useful for
diagnostics and runtime state, but admins should normally change desired
versions and placement from System > Installation so HostAgent can reconcile the
runtime rows consistently.

Host deployment assignments and host deployments are retained for deployment
history and future rollout workflows. They are not a separate day-to-day
configuration surface for the current one-installation model.

## Practical guidance

- use the Portal for ongoing administration whenever possible
- use SQL mainly for the initial installation and controlled bootstrap work
- treat `AppInstance` as the central runtime unit
- avoid storing runtime data on `Modules` or `Apps`
