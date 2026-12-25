# Content Module Usage

This guide describes how to use the Content Web App module, with extra detail for server-side JSON reports.

## Routes

- `/content` lists enabled pages the current role can read.
- `/content/{slug}` renders one content page by slug.
- `/content/admin` lists editable content pages.
- `/content/admin/create` creates a new page.
- `/content/admin/edit/{contentId}` edits an existing page.

The admin UI supports four content modes:

- `markdown`
- `html`
- `html_file`
- `server_report`

Markdown and raw HTML content is stored in the database. HTML file pages are stored as compatible HTML rows with a file key. Server reports are stored as JSON files on the server and referenced by key.

## Content Type Editors

Choose the page content type before editing the body:

- `markdown` uses visual and Markdown-source tabs and opens on the visual tab.
  The editor is served from the module itself (`wwwroot/lib/toastui-editor/`),
  not from a CDN — there is no external origin to be unavailable. If the asset
  still fails to load, the raw textarea remains available and the page still
  saves Markdown. The visual tab writes back to the stored body only when the
  page was actually edited in it. Editing a Markdown page in the visual tab can
  normalize its formatting, for example rewriting `_text_` as `*text*`.
  A Markdown page that contains raw HTML tags or comments opens on the source
  tab with a warning when the visual editor would lose any of them. The same
  check runs when you switch to the visual tab.
- `html` opens on the HTML-source tab. A visual tab is offered only when the
  page survives a visual-editor round trip unchanged, compared as parsed DOM
  with whitespace-only differences ignored. An empty page counts as surviving
  the round trip, so the visual tab is offered and saving without editing
  keeps the body empty. When the round trip changes the page, the editor shows
  a warning, keeps the source, and leaves the user in the source tab. Without
  the editor asset there is nothing to compare against: the visual tab stays
  hidden, no warning is shown, and the textarea saves the page on its own.
  A link added in the visual tab keeps its query parameters: the editor's
  double-escaped ampersands are repaired when the value is written back. A
  page that already contains such a link still fails the raw round-trip
  check, so it stays in the source tab with the warning.
- `html_file` stores only a file key in the database. The trusted HTML body is
  read from the configured HTML file directory or packaged ContentPages folder.
- `server_report` hides the body editor and shows only the report-key picker.

Opening or switching tabs without editing changes nothing, for HTML and Markdown
alike: the stored body is written back only when the visual tab was actually
changed.

The visual editor is not lossless. Measured on 2026-11-06, a setHTML/getHTML
round trip removes style elements, class attributes, input elements and target
attributes, empties the `href` of a `file:` link, and rewrites every `&` in a
link's query string as `&amp;amp;`. A link written with several parameters:

```html
<a href="https://example.test/p?a=1&b=2&c=3">Report</a>
```

comes back as:

```html
<a href="https://example.test/p?a=1&amp;amp;b=2&amp;amp;c=3">Report</a>
```

Every parameter after the first is then lost. A page that uses any of these
constructs does not survive the round trip, so it is edited in the source tab.
For a Markdown page the check covers its raw HTML tags and comments. Markdown
without raw HTML, including autolinks such as `<https://example.test/>`, still
opens on the visual tab.

HTML is trusted editor content and is rendered without sanitization. That
statement is about rendering, not about the visual editor: the two are separate
stages, and the visual editor can still change what gets stored.

Content type is locked after a page has been created. Create a replacement page
when content needs to move between Markdown, inline HTML, HTML file, and server
report modes.

Use `html_file` when a deployment gateway blocks posting raw HTML or JavaScript
through the admin form, or when the same content file should be shared by several
web servers.

## Loading File-Backed Pages

The admin start page scans the configured HTML and server-report directories on
each request and shows the number of available files. Use `Load content files`
to create missing Content rows for discovered files.

HTML files are imported first. If both `example.html` and `example.json` exist,
the import creates one HTML file page for `example`; the JSON report can then be
used from that HTML file through `[DB_JSON="example"]` or
`[DB_JSON_SCRIPT="example"]`. JSON files without a matching HTML file are
imported as direct server-report pages.

The import only creates missing pages. It does not overwrite existing pages,
change role access, or delete pages whose backing files were removed.

## Permissions And Roles

Content visibility and editing rights use the shared OMP RBAC model. The
current user's active role is resolved from the shared authentication cookie and
role selector, and the module then checks the permissions configured for the
current app instance.

The built-in routes normally map to these permission intents:

- `/content`: read published content pages.
- `/content/admin`: edit and administer content pages.
- `server_report`: read access to the content page still controls whether the
  report can be rendered.

An editor who cannot manage all content can add a report to a page, directly,
through a shortcode, or through an HTML file, only when one of the editor's
roles can read an enabled `server_report` page for that report. Reading the
report through a shortcode on another page does not count. Reports that are
already on the page can stay. The report picker lists only the reports the
editor can use.

A save is refused when the page was saved, enabled, or disabled after you
opened it. The form keeps your text: copy it, reload the page, and make the
change again.

Roles, role membership, and app-instance permissions are managed in the Portal
admin UI and seeded by the OMP SQL/install scripts. See
`../docs/AUTHENTICATION_AND_RBAC.md` for the shared authentication and RBAC model.

## Server Report Files

Server report files are JSON files in the configured report directory.

Default source location:

```text
OpenModulePlatform.Web.ContentWebAppModule/App_Data/ContentReports
```

Default IIS/runtime location:

```text
C:\OMP\WebApps\content\App_Data\ContentReports
```

The configured directory is controlled by:

```json
ContentWebAppModule:ServerReportsPath
```

The default value is:

```text
App_Data/ContentReports
```

The module can also load packaged report definitions from this deployable
application folder:

```text
ContentReports
```

This folder is useful for immutable app artifacts managed by Host Agent, because
Host Agent normally preserves `App_Data` as runtime data during web-app
deployments. If the same report key exists in both locations, the configured
runtime directory wins so operators can override a packaged report without
modifying the artifact.

HTML file pages use the same two-location model.

Configured runtime/shared directory:

```json
ContentWebAppModule:HtmlFilesPath
```

Default value:

```text
App_Data/ContentPages
```

Packaged fallback folder:

```text
ContentPages
```

When running several web servers behind a load balancer, set both
`ServerReportsPath` and `HtmlFilesPath` to shared absolute paths so every server
loads the same JSON and HTML files.

For HostAgent-managed installations, prefer keeping `ServerReportsPath` and
`HtmlFilesPath` as local `App_Data` folders and configure HostAgent file mirrors
from the shared source folder into those local folders. This keeps the Content
app fast and local at runtime, while editors can still maintain one common copy
of the HTML and JSON files.

Deployments may either keep files in separate folders:

```text
\\server\share\OMP\Data\ContentReports
\\server\share\OMP\Data\ContentPages
```

or place JSON and HTML files directly in the shared `Data` folder:

```text
\\server\share\OMP\Data
```

When `ServerReportsPath` ends with `Data\ContentReports` or `HtmlFilesPath`
ends with `Data\ContentPages`, the Content app also searches the parent `Data`
folder. This supports a simple shared folder layout without changing existing
subfolder-based configurations.

## HostAgent File Mirror Flow

Use this flow when Content files should be shared by several web servers or kept
outside the web-app artifact:

1. Put report JSON files in a shared `ContentReports` folder.
2. Put HTML files in a shared `ContentPages` folder.
3. Configure HostAgent `FileMirrors` to copy those folders to the local Content
   web app `App_Data` folders.
4. Open `/content/admin` and use `Load content files` to create missing content
   rows for the discovered files.

The local development equivalent uses the same layout with ordinary local
folders, for example:

```text
G:\OMP\Data\ContentReports -> G:\OMP\WebApps\content\App_Data\ContentReports
G:\OMP\Data\ContentPages   -> G:\OMP\WebApps\content\App_Data\ContentPages
```

Another developer machine should use its own equivalent runtime root and Windows
account values. The public OMP repository should only contain neutral defaults;
private installer packages can carry machine- or environment-specific values.

For a local smoke test, the repository includes a development helper:

```powershell
.\scripts\dev\seed-content-webapp-test-pages.ps1 -RunHostAgentOnce
```

The script writes one report JSON file, one HTML file, configures the local
HostAgent file mirrors, runs HostAgent once, and creates one Content page of
each supported type: Markdown, inline HTML, HTML file, and server report.

Normal module initialization does not create sample pages. Keep test/demo
content explicit by running this helper only in development or test
environments.

For a repeatable end-to-end check of an already running local installation,
use:

```powershell
.\scripts\dev\test-content-webapp-local-install.ps1 -RuntimeRoot G:\OMP
```

This test does not require stopping HostAgent. It writes a unique marker into
the two named test fixtures, waits for the running HostAgent cycle to mirror
both files byte-for-byte, verifies that a target-only stale probe is removed,
and runs the actual Content loaders, report query runner, renderer, and page
repository against the installed runtime and database. It also confirms that
the IIS Content route returns either the page or the configured authentication
redirect instead of an application error.

The seed helper now resolves versioned HostAgent service directories such as
`HostAgent-0.3.162`. When it updates the two Content mirrors, it preserves any
unrelated configured file mirrors. Use `-SkipHostAgentConfiguration` when the
installed settings are managed exclusively by another deployment mechanism.

Report keys map directly to JSON filenames:

```text
module-status -> module-status.json
example-test  -> example-test.json
```

Keys may only contain letters, numbers, underscores, and hyphens.
Examples of invalid keys are `my report.json`, `report@123`, `../report`, and
`folder/report`.

## Adding A Report File

For a local persistent development change, add the JSON file under:

```text
OpenModulePlatform.Web.ContentWebAppModule/App_Data/ContentReports
```

For an app-artifact packaged report, include the JSON file under:

```text
ContentReports
```

Then deploy the app artifact. HostAgent copies the packaged `ContentReports`
folder to the matching runtime folder:

```text
C:\OMP\WebApps\content\ContentReports
```

HostAgent never copies `App_Data` from an artifact. Place files in the runtime
`App_Data\ContentReports` folder directly or through a HostAgent file mirror.

For a quick runtime-only test, place the JSON file directly under:

```text
C:\OMP\WebApps\content\App_Data\ContentReports
```

Runtime-only files can be changed without rebuilding the module. HostAgent artifact deployments leave `App_Data` untouched, but a HostAgent file mirror configured for the folder can overwrite or remove them.

## Report JSON Format

Minimal example:

```json
{
  "title": "Module status",
  "queries": [
    {
      "name": "modules",
      "title": "Modules",
      "database": "OpenModulePlatform",
      "sql": "select top 100 ModuleId, ModuleKey, DisplayName from omp.Modules order by DisplayName",
      "renderer": "table",
      "maxRows": 100
    }
  ]
}
```

Supported report fields:

- `title`: optional report title.
- `database`: optional default database for all queries in the report.
- `queries`: one or more query objects.

Supported query fields:

- `name`: stable query name.
- `title`: display title above the rendered table.
- `database`: optional database for this query. This wins over report-level `database`.
- `sql`: SQL query text.
- `renderer`: currently only `table`.
- `maxRows`: maximum rendered rows for this query.

If neither report-level nor query-level `database` is set, the module uses the default `ConnectionStrings:OmpDb` database.
This connection string is configured in the app's `appsettings*.json` files at
runtime. For HostAgent-managed installs, HostAgent writes the deployed
`appsettings.Production.json` from artifact configuration file metadata; verify
the deployed file or the generated IIS runtime folder when troubleshooting
environment-specific database access.

## Allowed Databases

Server reports may only select databases that are explicitly allowlisted.

HostAgent-first sample package config:

```text
scripts/deployment/hostagent-first.config.sample.psd1
```

Host-specific runtime overlays are kept with the installer package host data,
for example:

```text
installer/hosts/sample/config-overlays
```

Relevant config section:

```powershell
ContentWebApp = @{
    ServerReportsPath = 'App_Data/ContentReports'
    HtmlFilesPath = 'App_Data/ContentPages'
    AllowedServerReportDatabases = @('OpenModulePlatform', 'example-test-db')
}
```

During publish/install, the deployment script writes the runtime config:

```text
C:\OMP\WebApps\content\appsettings.Production.json
```

Runtime config example:

```json
"ContentWebAppModule": {
  "ServerReportsPath": "App_Data/ContentReports",
  "HtmlFilesPath": "App_Data/ContentPages",
  "AllowedServerReportDatabases": [
    "OpenModulePlatform",
    "example-test-db"
  ]
}
```

Prefer changing the host-specific artifact configuration metadata and then
letting HostAgent materialize it again. Editing `appsettings.Production.json`
directly is useful for quick local tests, but that change can be overwritten by
the next HostAgent deployment.

After changing runtime config directly, recycle the Content app pool so the app reloads options:

```powershell
%windir%\System32\inetsrv\appcmd.exe recycle apppool /apppool.name:OMP_ContentWebAppModule
```

## SQL Rules

Server reports are intended for read-like queries only.

Allowed query starts:

- `select`
- `with`

Blocked commands include:

- `insert`
- `update`
- `delete`
- `drop`
- `alter`
- `truncate`
- `exec`
- `execute`
- `merge`
- `create`
- `into`
- `use`

Only one SQL statement is allowed. A final terminal semicolon is allowed, but multiple statements are blocked.
When this rule is violated, the rendered report shows
`Multiple SQL statements are not allowed.`.

If a database, schema, or table name contains special characters, quote it correctly for SQL Server. For example, a table with a hyphen must use brackets:

```sql
select top 100 id from dbo.[example-table]
```

The database name itself can contain a hyphen when it is passed through the report `database` field and is present in `AllowedServerReportDatabases`.

## Rendering A Full Server Report Page

Create or edit a content page under:

```text
/content/admin/create
/content/admin/edit/{contentId}
```

Choose content type:

```text
Server report
```

Then choose a report key, for example:

```text
module-status
```

The page stores only the key in the database. The SQL remains in the server-side JSON file.

## Embedding A Server Report In Markdown Or HTML

Markdown and HTML pages can embed a server report with a shortcode:

```text
[DB_JSON="module-status"]
```

The key maps to:

```text
module-status.json
```

The same key validation and report directory rules apply as for full server report pages.

HTML pages can embed the same report as JavaScript data instead of an HTML table:

```text
[DB_JSON_SCRIPT="module-status"]
```

This writes two globals:

```javascript
window.module_status = [];
window.module_statusReport = {};
```

`window.module_status` is a flat array of row objects. When a report has several
queries, each row also includes `__queryName` and `__queryTitle` so page-level
HTML and JavaScript can filter the rows. `window.module_statusReport` contains
the full report title, query metadata, per-query rows, truncation flags, and
sanitized error messages.

The default variable name is derived from the JSON file key by replacing
non-identifier characters with underscores. Use an explicit variable name when
that is clearer:

```text
[DB_JSON_SCRIPT="module-status" variable="moduleStatusRows"]
```

Some Markdown editors escape underscores and save this as:

```text
[DB\_JSON="module-status"]
```

The renderer accepts escaped underscores for both shortcode names.

Examples:

```markdown
# Status

The current module status:

[DB_JSON="module-status"]
```

```html
<h1>Status</h1>
<p>The current module status:</p>

[DB_JSON="module-status"]
```

```html
<h1>Status</h1>

[DB_JSON_SCRIPT="module-status" variable="moduleStatusRows"]

<div id="status-count"></div>
<script>
  document.getElementById('status-count').textContent =
    `${window.moduleStatusRows.length} rows loaded`;
</script>
```

## Deployment Checklist

When adding a new report that must survive future publishes:

1. Add the JSON file under `OpenModulePlatform.Web.ContentWebAppModule/ContentReports` (HostAgent does not copy `App_Data` from an artifact).
2. Add any extra database names to the host-specific artifact configuration overlay.
3. Add the same config shape to `scripts/deployment/hostagent-first.config.sample.psd1` when the new option should be documented for future environments.
4. Run the HostAgent-first installer or let HostAgent rematerialize the app.
5. Verify the file exists under `C:\OMP\WebApps\content\ContentReports`.
6. Verify the runtime allowlist in `C:\OMP\WebApps\content\appsettings.Production.json`.
7. Open the content page or embedded shortcode page in the browser.

When changing only a runtime JSON query:

1. Edit the JSON file under `C:\OMP\WebApps\content\App_Data\ContentReports`.
2. Reload the page.
3. Recycle `OMP_ContentWebAppModule` only if configuration changed, not for ordinary JSON query edits.

## Troubleshooting

`The server report definition is not valid JSON.`

- Check missing commas between properties.
- Check trailing syntax around query objects.

`The report database is not allowed.`

- Add the database to `AllowedServerReportDatabases`.
- Make sure the runtime config was regenerated or manually updated.
- Recycle `OMP_ContentWebAppModule` after runtime config changes.

`The report query failed.`

- Run the SQL manually in SQL Server first.
- Check table/schema names.
- Quote names with special characters, for example `dbo.[example-table]`.
- Confirm the IIS app pool identity can access the target database.

`Multiple SQL statements are not allowed.`

- Keep the report query to one `SELECT` or `WITH` statement.
- Remove intermediate semicolons. A single final semicolon is allowed.

The shortcode is visible as text instead of a table.

- Confirm the shortcode key only contains letters, numbers, underscores, and hyphens.
- Use `[DB_JSON="report-key"]` or `[DB\_JSON="report-key"]`.
- Confirm the matching JSON file exists in the server report directory.
