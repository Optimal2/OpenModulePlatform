# Changelog

All notable changes to this repository should be documented in this file.

The format is inspired by Keep a Changelog and the project follows semantic versioning at the repository level.

## [Unreleased]

### Security

- **.NET 10.0.16 runtime band.** Central Microsoft packages and the pinned
  self-contained installer runtime move from `10.0.15` to `10.0.16`, which
  carries the December 2026 .NET security fixes (CVE-2026-128145,
  CVE-2026-133285, CVE-2026-133293, CVE-2026-133297, CVE-2026-133299,
  CVE-2026-136568, CVE-2026-136581). The recommended server runtime shown by
  the Portal advisory follows the same band.

### Added

- **Read-only preflight for the HostAgent folder import.**
  `HostAgent:ArtifactZipImport:PreflightMode` (`Off`, `Warn`, `Block`;
  default `Warn`) checks every item of a universal package before the first
  write, reusing the import's own comparison code: unreadable or misnamed
  items, artifact identities or store paths with other content, same-key
  same-version module definitions and host configurations with other JSON, and
  unmet `minModuleDefinitionVersion`. `Warn` logs what would fail and imports
  as before; `Block` archives the package to `failed\` with every reason and
  writes nothing. Unknown values refuse startup in settings validation.
- **Import receipt and pointer restore.** Every import that wrote something
  leaves `<archived package name>.receipt.json` beside the archived package
  (processed and failed alike), listing items and every moved pointer with
  table, row id, and old and new artifact id and version; the receipt holds
  identifiers, versions and statuses only and prunes with its package. A write
  counts even when no pointer moved: restored store content, a desired-state-only
  change, added Portal home entries, maintenance findings for widgets, carried
  configuration rows, and a partial write before a later failure still leave a
  receipt. Reused widget binary data that changed nothing does not.
  `scripts/deployment/Restore-OmpArtifactPointers.ps1` restores pointers from
  a receipt (whole plan first without `-Apply`, one transaction with it),
  restoring the first old value when the current value equals the last new
  value, stamping `UpdatedUtc`, naming disabled old artifacts, and leaving
  pointers that have moved again alone. The script runs in Windows PowerShell
  5.1 as well as pwsh. Cancelled imports keep the package in place and
  name the moves already made in the log.
- **HostAgent import of widget binary data.** Inserting a new binary row failed
  with `Must declare the scalar variable "@file_name"`; the file name and content
  type are now passed. The preflight also accepts identical content that is
  already in the artifact store, as the import does.
- **Backup notice before folder imports.** Before the first write HostAgent
  reads the latest FULL backup finish time from `msdb`, warns when it is older
  than 24 hours or missing, and records `not measured` when the history cannot
  be read (logged once per import with the reason type). The `msdb` grant is
  `GRANT SELECT ON dbo.backupset`. It never blocks and never backs up
  automatically. See "Back up before an import" in `docs/HOST_AGENT.md`.
- **Automatic global universal package retention.** After a refresh-and-stage build
  has been staged successfully, the Bootstrapper keeps the three newest automatic
  global package zips by default. The host profile's top-level
  `KeepGlobalUniversalPackages` setting accepts `null` for the default. `0` disables pruning and
  invalid values refuse the run. Cleanup is name-timestamp ordered, limited to exact
  global package/content-list names in the exports folder, fail-open for locked files,
  and never touches `__core`, host/customer variants, subfolders, or reparse points.

- Local CI supports three optional parallel lanes after the quick checks.
  The default remains sequential. Parallel runs isolate probe outputs, stop
  sibling processes on failure and merge step timings into one gate record.

- Local and hosted CI discover and run `tests/*.test.cjs`. Local CI records
  step durations and failures, finishes all quick checks before stopping on
  failure, and supports `-ContinueOnFailure` for full diagnostics.

- **Post-deployment SQL-access check for web app runtime accounts.**
  After HostAgent deploys (or re-applies) a web app, it resolves the Windows
  account the IIS application pool runs as and checks it read-only against the
  OMP database: SQL Server login present, database user present,
  `db_datareader`/`db_datawriter` memberships present. A missing login, user,
  or role membership is appended to the deployment row's `LastWarning` as a
  structured `SqlAccess.*` line, which the Portal HostDeployments page renders
  with the administrator SQL to run by hand; the deployment itself still
  succeeds. An unverifiable check (no principal visibility, built-in identity,
  unreadable pool) is `Unmeasured`, never silently healthy. Each distinct
  account is probed once per deployment cycle. HostAgent never creates logins
  and never grants server-level permissions. No schema change: the existing
  `LastWarning` column carries the finding.
- **Drift SQL-access check for web app runtime accounts.**
  `scripts/diagnostics/Get-OmpDeploymentDrift.ps1` now resolves the Windows
  account each enabled web app runs as (HostAgent-reported identity, else the
  IIS pool identity) and checks it read-only against the OMP database's SQL
  Server: login present, database user present, `db_datareader`/`db_datawriter`
  memberships present. A missing login or user is drift with the administrator
  SQL to run by hand; an unverifiable check (no principal visibility, pool
  unreadable here) is `Unmeasured`, never silently healthy.
- **Runtime database access warnings in the final summary.** The installer and
  the Bootstrapper now end with a `WARNING` naming every runtime account whose
  SQL Server login is missing, whose database user is missing, or whose access
  could not be verified, together with the `CREATE LOGIN` / `CREATE USER` /
  role SQL an administrator can run. A check that cannot be made is reported as
  unmeasured, never as ok. The installer still never creates logins itself.

- **Opt-in To/Today action in the shared range picker.** A host with
  `data-omp-daterange` can set `data-to-today="true"` to show a localized Today
  button beside the To field. It changes only the to-date draft, respects the
  configured calendar and range limits, and leaves hosts without the attribute
  unchanged.

- **Parallel Pester suites.** `scripts/omp/run-script-tests.ps1` partitions the
  inventoried suites longest-first across 3 hidden, non-interactive child
  processes running under the parent's PowerShell engine by default
  (`-MaxParallel 3`). `-MaxParallel 1` runs sequentially in-process.
  The parent restores the module cache once before fan-out. Every inventory
  and per-container guard holds over the combined result, and a crashed or
  killed child fails the gate. The parent prints per-suite seconds and the
  wall-clock total.
- **Parallel Pester time limit.** `-ChildTimeoutSeconds` sets a wall-clock
  limit for each child. The default of 1800 s is about 2.6 times the longest
  estimated child runtime (682 s), matching the 2.6-fold variation observed
  under load for the slowest suite. The parent writes each child's stdout
  and stderr to log files as it runs. If a child exceeds the limit, the
  parent fails the gate with `GATE FAIL` naming the assigned suites, kills
  the child's entire process tree and prints the last lines logged so far.
- **Retired web app settings.** Artifact packages can declare intentional
  `appsettings.json` removals in `appsettings.retired-keys.json`. HostAgent keeps
  failing deployments on undeclared losses and uses the declaration only for the
  continuity check.

- **Module validator cache identity.** Module repositories can call
  `scripts/omp/get-module-sql-validator-identity.ps1` to bind a cached green
  local-CI run to the resolved platform checkout, its HEAD and the actual
  validator working-tree content, including uncommitted guard changes.

- **Context Guard module v1.** `OpenModulePlatform.Web.ContextGuardModule`
  accepts a one-time hand-off from a calling system, redeems it only after OMP
  authentication, and maintains one live target-application context per
  configured owner scope. The module includes origin/profile validation,
  heartbeat and end endpoints, bounded in-memory stores, and operator/integration
  documentation. Version 1 has no SQL objects and supports one deployed instance
  per route. See `docs/CONTEXT_GUARD_MODULE.md`.
- **Selected browser UI gate.** CI runs the module-fragment authorization,
  Content editor, and Context Guard browser tests in Chromium with executed-test
  assertions. The local pre-push gate runs them when `OMP_LOCAL_CI_INCLUDE_UI=1`
  is set. The general `Category=Ui` exclusion remains for the rest of the UI
  suite; see `docs/TEST_DEBT.md`.
- **Worker app instance provisioning for module admin pages.**
  `WorkerAppInstanceProvisioningService` in OpenModulePlatform.Web.Shared creates
  one host-neutral worker app instance and one worker per selected host in a
  single transaction, so a module can offer "create new app instance" without
  writing SQL against platform tables. Module instance, installation name and a
  compatible artifact come from platform metadata or a template instance. Each
  worker's HostAgent RPC settings come from its own host: the host
  configuration's new `values.hostAgentRpc` (the document with the highest
  `ConfigurationVersion` among the active ones), else the pipe an active HostAgent
  seen in the last ten minutes registered in the new nullable
  `omp.HostAgentRuntimeStates.RpcPipeName` column. The pipe is never derived from
  the host key; a host without either refuses the whole call, and a HostAgent
  older than the registration needs `values.hostAgentRpc.pipeName` set. A reused
  instance without an artifact is refused, a module permission counts only when
  an enabled app declares it, and a lock deadlock or cancellation reports
  `LockFailed` instead of `Busy`. Repeated and concurrent calls with the same key
  reuse the instance and only add missing workers. See `docs/WORKER_RUNTIME.md`.
- **HostAgent registers its RPC pipe.** Every runtime-state publish writes the
  named pipe the process actually serves to
  `omp.HostAgentRuntimeStates.RpcPipeName` (NULL while RPC is off or not started).
  Against a database without the column, HostAgent keeps publishing the rest.
- **HostAgent registers its refresh interval; provisioning sizes freshness to it.**
  Every runtime-state publish also writes `HostAgent:RefreshSeconds` to the new
  nullable `omp.HostAgentRuntimeStates.RefreshSeconds` column. Worker app instance
  provisioning trusts a registered pipe seen within ten minutes, or within three
  of the agent's own intervals when that is longer, so a healthy agent with
  `RefreshSeconds` above 200 no longer looks stale. A refusal now names the
  registering agent's service, version and why it was not trusted, and every
  pipe taken from a registration is logged with the agent version. An active
  host configuration that cannot be read now refuses the call with the new
  `HostConfigurationInvalid` instead of silently falling back to the
  registration. A downgrade below the pipe registration keeps the registered
  pipe trusted, by design (see `docs/WORKER_RUNTIME.md`).
- **Do not disturb, from the tray, the user menu and the toast itself.** The
  two notification settings the settings page edits, toasts muted
  (NotificationToastsMuted) and sounds (NotificationSoundsEnabled), are now
  independent on the open page too: toasts can show silently, and a sound can
  play without a toast. Do not disturb is both off at once. The user menu
  opens, after
  the grey who-you-are box, with a Do not disturb row (a switch, its
  knob in the middle when only one of the two is off) whose expander
  extends the panel with on/off switches for Notification sounds and
  Toasts (a shared `omp-switch` control, drawn from the theme tokens, read
  from its row's aria-checked), then Settings,
  a rule, Switch role and Log out; and every toast carries a Do not disturb
  button beside its close button. All of them post to one shared endpoint
  (`/notifications/mute`, fields muted, toasts, sounds) mapped in every app
  that shows the top bar, and tell the page through an event, so the page
  stops showing or sounding toasts at once. The bell in the bar keeps its
  glyph whatever the mode, and the tray's header has no toggle of its own:
  the user menu is the place. The rows use Material Symbols do_not_disturb_on,
  web_asset (toasts) and volume_up, and the expander expand_more. The Portal
  renders the toast root while muted, so unmuting resumes toasts without a
  reload.

- **List info boxes placed by CSS anchor positioning.** Where the browser
  has it, the info box of `.info-badge` and `.list-message` is anchored to
  its badge (below it, left edges aligned, flipping above or leftward when
  the viewport leaves no room) and its copy button to the box, so both
  follow the badge through scrolling and reflow instead of staying where
  the script left them. The script still checks the placed box and places
  both itself where CSS left it off screen, and everywhere without support,
  as before.

- **Search on this page, with depth, in the top bar.** A find bar the size
  of the browser's own, opened with Ctrl+Shift+F or the search icon among
  the top bar's actions (`js/omp-search.js` in Web.Shared, mounted by the
  PortalTopBar view and its Blazor twin; the mount stays hidden in an app
  that does not load the script). With room in the bar the field grows
  leftward out of the icon, taking only the space the navigation leaves
  free; without room, or on a compact viewport, it hangs from the bar's
  bottom edge under the icon instead. It finds text everywhere the page
  has it: rows on
  other pages of a paged list and text in collapsed details included, which
  the browser's find never sees. Matches are painted with the CSS Custom
  Highlight API; the match the user steps to is revealed by asking the page
  (`omp:reveal`), which pages the list and opens the detail, then scrolled
  into view. Enter and Shift+Enter step, Escape closes. The pilot's mount
  on the maintenance page is gone; the page keeps answering `omp:reveal`.
  The shared list script answers `omp:reveal` for its own rows: a row it
  has paged out is shown by jumping its pager to that row's page, a row cut
  off behind "show more" by widening the window; the search no longer
  presses the pager itself, and knows nothing about lists. The icon is
  Material Symbols' `find_in_page`, a page with a magnifier, so it reads as
  "on this page" rather than "search the portal". A page the search cannot
  reach says so with `data-omp-search-disabled="<reason>"` on `<body>` (the
  iframe web app does): the icon stays in the bar, greyed, with the reason
  as its tooltip; a browser without the Highlight API gets the same
  treatment instead of a missing icon. A row the list's own search or filter hides is
  reported as such instead of walking the pager to its last page; Enter
  typed before the search has caught up runs it rather than stepping the
  old term's matches; closing returns the focus to where it was. Depth is
  a checkbox in the panel, on by default: off, the search sees only the text
  the reader sees, as the browser's find does; the choice is kept in the
  browser until a user setting carries it. A new portal user setting,
  "Let Ctrl+F open the page search" (Portal/PageSearchOverridesCtrlF, off
  by default, on the account settings page), hands Ctrl+F to the page
  search on pages that have it; Ctrl+Shift+F always opens it.

### Changed

- **Legacy service-name prefixes come from configuration.** The built-in HostAgent
  and WorkerManager service-name prefixes are now only `OMP.*` and
  `OpenModulePlatform.*`. A host whose services were installed under an older
  prefix lists it in `HostAgent:LegacyHostAgentServiceNamePrefixes` or
  `HostAgent:LegacyWorkerManagerServiceNamePrefixes` (string arrays, empty by
  default); self-upgrade, maintenance scan and cleanup, service-app removal and
  rename cleanup, and runtime process targets honour them. A configured legacy
  prefix must carry at least two dot-separated segments: a single-segment entry
  is ignored (named in a warning) instead of matching every service below it.
  The installation profile has the same two lists under `HostAgent`; the installer
  and Bootstrapper use them to detect an existing HostAgent and merge them into
  the HostAgent appsettings without dropping values already there. **Upgrade note:**
  before upgrading a host whose HostAgent or WorkerManager services use a prefix
  other than `OMP.*` or `OpenModulePlatform.*`, add that prefix to these settings
  (or to the installation profile) so cleanup keeps treating those services as
  platform services. See `docs/HOST_AGENT.md`, "Legacy service-name prefixes".

- **Upgrade notes for operators.** Importing a module definition keeps what the
  operator has set for an existing app: enabled state, placement, route and
  selected artifact. Service apps that a policy blocks are stopped. A service
  account other than the account used for the HostAgent self-upgrade needs its
  own password or key. Web apps configured by HostAgent use the push outbox by
  default.
- **Sign-in identity.** A display name is no longer used as a principal or as a
  lookup alias. Installations that use OpenID Connect should check the existing
  links in `omp.user_auth` after the upgrade.
- **Packaging and upload checks.** An uploaded artifact's file name must match
  the values in the form. `build-repository-objects.ps1` refuses to reuse a
  package when configuration was supplied for it, and a package for one host
  must name its target host profile.
- **Version script.** `bump-version.ps1 -Version` refuses to lower a component,
  module definition or widget. A definition that only follows a component
  always gets its own next patch version.

- **Faster universal package export.** `export-universal-package.ps1` validates
  all generated module definitions in one `Test-ModuleSqlGuards.ps1` call
  instead of one dotnet host start per file, with the same failure behaviour
  (a failing file still fails the export and is still named). Check 11
  (`validate-component-versions.ps1`) extracts git archives with
  `[System.IO.Compression.ZipFile]` instead of `Expand-Archive`
  (byte-identical files) and, when the base and HEAD trees are provably
  identical (`git rev-parse <ref>^{tree}`), archives, extracts and builds
  Web.Shared once and reuses that one DLL hash for both sides of the
  comparison; any difference still runs both cycles as before. The comparison
  itself is unchanged. See `docs/VALIDATOR_CHECKS.md` (Check 11).

- **Cheaper Pester script suites.** The heavy suites build each shared fixture
  once per Describe and file-copy it per test instead of re-running the git
  init/config/add/commit cycle per test: `LocalCiSharedFilePropagation`
  (platform/consumer pair), `ModuleSqlValidatorIdentity` (committed fixtures),
  `EmbeddedSqlLineEndings` (committed and files-only bases) and the Check 7
  cascade variants in `Validate-ComponentVersions` (each variant is a file copy
  of the base plus one commit, with byte-identical working trees). The overlay
  tests in `Validate-ComponentVersions` share one working copy, and the three
  drift assertions in `Validate-SharedScripts` share one guard run. Every test
  keeps its name and asserts the same thing.

- **Consolidated Pester fixtures.** Bootstrap and parallel-runner tests share
  compatible child launches and restore fixtures, while Check 11 reuses build
  output only for byte-identical archived inputs beneath its call-counting test
  shim. All original test names and assertions remain, with extra guard counts
  where shared output would otherwise hide a scenario-specific failure.

- **Recalibrated parallel Pester weights.** The canonical runner now partitions
  suites by rounded median durations from three measured runs, and a regression
  test rejects weights for suites missing from the tests inventory.

- **Faster, measurable package refreshes.** `--refresh-and-stage-package` now
  reports UTC start/end and monotonic elapsed-time lines for each step and keeps
  a persisted source hash cache for eligible unsigned refreshes. npm restore is
  skipped only when its stamp proves the manifests, tool versions and hidden
  lockfile unchanged. Each repository gets one shared .NET restore, covered
  projects publish with `--no-restore`, and failed or incomplete restore coverage
  falls back to implicit restore.

- **Content Web App configuration.** The artifact declares `ContentWebAppModule:HomeSlug`
  as retired so HostAgent accepts its removal during deployment.

- **Plain OMP versions.** The version bump tool requires plain
  major.minor.patch (X.Y.Z) and refuses prerelease and build suffixes before
  writing any files.

- **Server-side text search on the user log and the system log.** Both pages
  have a "Server search" field whose text travels with GET as `Q` (the row
  search still filters only the loaded rows in the browser). The search keeps
  every other active filter and starts from the default page size, and its
  Clear action removes the text but keeps the rest.

- **.NET 10 servicing and runtime update advisory.** The SDK floor is
  `10.0.404`, central Microsoft packages use the `10.0.15` runtime band, and
  assemblies carry the recommended runtime as metadata. Portal administrators
  see a non-blocking warning when a server runs an older `10.0.x` patch; the
  `/runtime-versions` report includes running and recommended versions. See
  `docs/HOSTING_WINDOWS_IIS.md`.
- **Installation-wide configuration overlays.** Config overlays can explicitly
  use `hostScope: "AllHosts"`. Artifact configuration applies first, then an
  AllHosts overlay, then an exact-host overlay per relative path. Portal CRUD,
  effective-source views, persistence, import/export, and HostAgent resolution
  support the scope. See `docs/CONFIG_OVERLAYS.md` and
  `docs/CONFIG_OVERLAY_ADMINISTRATION.md`.
- **Section cards keep their distance.** On Operations and Installation the
  section cards stacked in the navigator layout's content column touched
  each other; sibling section cards now stand apart by the layout's own
  gap (`--section-navigator-gap`, 16px).

- **Two small admin tidy-ups.** The Installation page no longer carries its
  own "Configuration overlays" button above the pane: the admin quick links
  in the pane already hold that link. The Dashboard widgets list shows a
  widget's payload on one line, truncated, with the shared click-to-show
  popover for the whole value, so a long payload no longer stretches the
  row.

- **The settings page is a shell: sections in a menu on the left, rows in a
  panel on the right.** User, System, Dashboard and Admin replace the three
  tabs (Dashboard was a card under Portal; "Portal" is now "System"). The
  header's explanation sits in an info badge by the title. Each setting is
  a boxed row with its label left and its control right, an info badge
  explaining it; drop-downs centre their text. Every section with settings
  is one form that saves on request: as soon as something differs from what
  is stored, a non-modal "Unsaved changes" popover floats above the bottom
  of the screen with Discard and Save, and leaving for another section (or
  the page) with changes pending asks Save / Keep editing, Enter being
  Save. System holds Theme and Language (the theme is applied through the
  theme script on Save, the language is written to the same cookies the top
  bar's switcher uses) and switches for hover menus, Toasts, Notification
  sounds and Ctrl+F; Dashboard holds the navbar switch, then the actions
  "Put the menu back" and the two resets; Admin holds "Save current layout
  as default" under a Dashboard subheading. Red buttons are actions that
  ask first and run at once. The user section is a card with the avatar,
  the name and the user id, then a Display name row and a Profile image
  row (Choose file, and a reset arrow, Material Symbols restart_alt, that
  drops the stored image); the chosen image previews in the card. The page
  is as wide as the content shell; the menu and the panel are always the
  same height, the room under them down to just below the popover's bottom
  edge, and scroll inside themselves when their content is taller. The
  popover rises from the bottom edge when it appears and sinks back when it
  closes, both quickly.

- **The Instances, Hosts, Module instances and App instances admin lists use
  the shared list component.** The four pages render the same rows and
  actions as before but through `omp-lists` (sortable columns, row search, a
  row counter, filters on Enabled/Allowed, Environment and OS,
  and paging at 50 rows), so they gain the list features every other admin
  list already has, including page search's reveal.

- **The theme menu has a heading.** The top bar's theme menu opens with a
  heading row (icon and "Theme") and a rule above its options, the same
  shape as the language, notification and message menus.

- **The info box's copy button shows on hover.** The button beside a list
  info box (`.info-badge`, `.list-message`) appears while the pointer is
  over the box or the button, or while either has keyboard focus, and fades
  out otherwise, so the box reads as plain text until the reader reaches
  for it. On devices without a pointer to hover with it is always shown.

- **Form fields keep their height beside taller neighbours.** A form field
  is a grid, and in a row of fields it was stretched to the tallest one with
  the extra height shared out among its label and control, so an input
  beside a select with a help line grew taller and sat lower (the Title
  field on the navigation admin page). Fields now align their content to
  the top, on every page that uses the shared field grid.

- **The navigation admin page reads and fits better.** "Required
  permission" is "Visible to" with the option "Everyone", on the box, the
  link rows and the add form alike; a group's rename field and its Save
  button sit on one line in a row of normal height, centred with the group
  chip and the count, instead of a full-width field with the button
  wrapped beneath it.

- **On/off user settings are stored as bits, and theme and culture get a
  home in the database.** The Portal module's user settings gain a third
  value kind, bit (`omp_portal.user_setting_bit_values`, value_kind 3,
  `default_bit_value` on the definition), and the six on/off settings
  (AdminMetricsCollapsed, TopbarDropdownsOpenOnHover, ShowPortalNavbar,
  NotificationToastsMuted, NotificationSoundsEnabled,
  PageSearchOverridesCtrlF) move from int to bit under the schema migration
  `20261020-user-settings-bool-to-bit`, keeping every stored value and its
  timestamp. Three definitions are added for the settings that follow:
  `Search/DeepByDefault` (bit), `Appearance/Theme` (int: 0 follows the
  system, 1 light, 2 dark) and `Appearance/Culture` (string), so a user's
  choices can follow them between computers while the browser cookies stay
  the fast path. The admin user page edits bit settings as true or false.
  Consumers of the shared top bar read the hover setting from the bit table
  once they take this Web.Shared; until then they fall back to its default.

- **The dashboard's Reset button lights up only with changes to reset.**
  It now follows the same question as Save (does the canvas differ from
  what was last saved?) and sits disabled and muted until the first
  change, instead of showing its warning amber at all times.

- **Dashboard refresh submenu placed by CSS anchor positioning.** Where the
  browser has it (Chromium 129), the submenu is a popover in the top layer
  anchored to its tile; CSS opens it above the tile and flips it below or
  leftward when the viewport leaves no room, sized to the room on that side.
  The script still measures the placed list and corrects it where CSS cannot
  (under the fixed header, and on Chromium 129-143 whose spanning areas may
  overflow). Older browsers keep the script's own positioning, untouched,
  behind `@supports`.

- **List info popovers in the browser's top layer.** Where the browser has
  the Popover API, the info popover of `.info-badge` and `.list-message`
  and its copy box are shown as manual popovers, so they lie above every
  element on the page whatever its z-index. Placement, closing (a click
  outside, Escape, the opener again) and the copy box are unchanged, and
  inside a modal dialog both still live in the dialog so the copy box
  takes a click; a modal dialog opened while a popover outside it is up
  closes the popover, which would otherwise be painted above the dialog
  without taking a click. Older browsers get the fixed boxes as before.

- **Maintenance scan: a paused instance still owns its directory.** The
  orphan scan judged ownership from the set the HostAgent deploys right now
  (instances that are enabled, allowed, desired and provisioned), so the
  directory of every disabled or not-yet-deployed instance was reported as an
  orphan. It now also counts every instance on the host that can show a
  claim, whether or not it is active: a recorded deployment
  (`omp.HostAppDeploymentStates.TargetPath`, which survives the instance
  being disabled) or an install path / installation name. The cleanup-time
  re-check uses the same two sets, and the query that drives deployments is
  untouched. A new host-local setting, `HostAgent:MaintenanceAllowedDirectories`,
  lists directories (a simulator rig, a hand-placed tool) that are owned by
  declaration: never flagged, never removed.

- **Read-only fields on the user edit page look like fields.** The read-only
  inputs on Admin > Users > Edit (user id, created, updated, last login,
  account status, portal setting key and default, and the two users in the
  ADFS duplicate preview) and the entry key on the
  portal entry edit page had no `type`, so the portal's text-input styling
  (border, rounded corners, padding) did not apply and they rendered as bare
  browser inputs beside styled ones. They are `type="text"` now, the same
  width and shape as the editable fields in the same grid.
- **Maintenance cleanup quarantines instead of deleting.** A directory the
  maintenance cleanup removes (an orphan service-app directory, a leftover
  HostAgent install directory) is moved to a maintenance quarantine below the
  services root (`HostAgent:MaintenanceQuarantine`, default
  `.maintenance-quarantine`) with a sidecar naming where it came from, which
  finding asked for it and when, instead of being deleted. The quarantine is
  swept after each host maintenance job with the import archives' retention
  rule (30 days, 4 GB, newest kept), now shared as `RetentionSweepPlanner`.
  The orphan scan never flags the quarantine, the cleanup refuses to remove it,
  and a move to a quarantine on another volume is refused rather than copied.

- **Maintenance page: the lists page.** The findings list shows 25 rows a
  page and the HostAgent jobs list 10, with a pager (previous, "Page x of
  y", next) under each table instead of one long list; a search or filter
  goes back to the first page. "Select all" selects the page shown; rows
  ticked on other pages stay ticked and count, so a bulk action can still
  span pages. The shared list script gained the pager as an opt-in next to
  its "show more" button (`data-page-size` plus a `[data-list-pager]`
  element).
- **Dashboard: the edit menu is a row of tiles.** While editing, the
  actions (add widget, refresh, save, reset) fan out to the right of the
  wrench as tiles of its size, icon-first with the name as tooltip, instead
  of a labelled list above it; the refresh submenu opens above its tile.
  The refresh tiles are a livelier blue. At rest the tiles are stacked
  behind the cross, each showing an edge like fanned cards, and fan out
  while the menu is hovered, focused or has its submenu open, so the page
  behind it stays reachable. A column of two small grips grows out of the
  back button to its left while editing (the button stays put): the upper
  drags the whole menu anywhere the row still fits (a double-click on it,
  or "Put the menu back" under Dashboard in the user's settings, returns
  it to the corner), the lower pins the row fanned out; both remembered
  per user in the browser. The menu cannot be dragged under the page's
  fixed header (the top bar, and the navbar when it is on), where it could
  not be reached again, and the refresh submenu opens on the side of its
  tile with more room when the header leaves too little above. The menu's
  buttons at rest are thinner glass (less surface, less tint, a lighter
  blur), so the page shows through until they are hovered; the back button
  while editing is blue glass with a blue glyph at rest and solid blue on
  hover. Save, last in the row, stays faint until there are changes. The
  refresh tile's tooltip names the setting ("Refresh interval - every
  minute"). A middle click on a widget removes it while editing, as it
  closes a browser tab.
- **Dashboard: "Refresh now" as a floating button.** Beside the edit menu's
  wrench, tucked behind it with an edge showing and slid out beside it when
  the pair is hovered or focused; the wrench's size, the same burst of
  fetches and the same cooldown as the submenu's item (one wait between the
  two). Hidden while editing, where the submenu has it. Cyan, against the
  wrench's amber, so the edge showing behind the wrench reads as another
  button.
- **Admin lists: the Filter button shows its border at rest.** On the
  Maintenance page and the other admin lists the Filter button was a ghost
  that showed its edge only on hover; it now reads as a bordered control
  (the theme's control border), takes the link colour on hover and while
  its menu is open, and keeps the active look of a filter in force.
- **The generated uninstall script never follows links when it removes runtime
  folders.** `uninstall-hostagent-first.ps1` (written by
  `scripts/deployment/package-hostagent-first.ps1`) removed each configured
  runtime folder with a recursive `Remove-Item`, which on some Windows
  PowerShell 5.1 builds walks into junctions and symbolic links and deletes the
  content they point at. The script now refuses a folder that is a drive root or
  is itself a junction or symbolic link (the message names the link and what the
  operator does), and before the recursive delete it walks the tree without
  entering links and deletes each link as a link, keeping its target. The guard
  lives in the generated text, because the script runs on hosts without the
  repository. Covered by `tests/HostAgentFirstUninstallLinks.Tests.ps1`.
  Repository version 0.3.928 (installer package identity).

- **The clean guard gives the same verdict for every form of a path.**
  `scripts/omp/Assert-SafeToClean.ps1` compared the caller's path with git's
  final path as strings, so a folder named through a junction (the AI
  Orchestrator layout) or an 8.3 short name was either allowed although it held
  tracked files or failed with an `ArgumentOutOfRangeException`. It now asks
  git from inside the folder (`rev-parse --show-prefix`) and only compares
  git's answers with each other. It also refuses a drive root, a folder that is
  itself a junction or symbolic link, and a folder that holds a `.git` folder
  or file or any junction or symbolic link, since Windows PowerShell 5.1
  `Remove-Item -Recurse` deletes what a junction points at.
  `scripts/deployment/package-hostagent-first.ps1` now calls the guard before
  it replaces the package folder and before it removes abandoned build roots.
  `OMPBUILD001` also rejects a drive-relative `OmpIsolatedBuildRoot` such as
  `C:artifacts\...`, and `OMPBUILD002` also catches a root that reaches this
  repository through a junction or an 8.3 short name. Covered by new cases in
  `tests/SafeToClean.Tests.ps1` and `tests/IsolatedBuildRoot.Tests.ps1`.

- **Consumer builds and scripts can no longer write into or delete from this
  repository.** `Directory.Build.targets` stops a build whose
  `OmpIsolatedBuildRoot` is relative (`OMPBUILD001`) or lies inside this
  repository (`OMPBUILD002`), and `Directory.Build.props` no longer applies
  such a value; a relative value was resolved per referenced OMP project and
  left `obj`/`bin` in `<project>\artifacts\omp-isolated-build`, which the next
  build compiled in (CS0579). `<project>\artifacts\**` is now excluded from the
  default compile globs. `publish-all.ps1 -CleanOutput`,
  `scripts/omp/merge-universal-package-objects.ps1` and
  `scripts/dev/test-deterministic-web-publish.ps1` call the new
  `scripts/omp/Assert-SafeToClean.ps1` before deleting their output folder: it
  refuses a git repository root, a folder containing this repository, a folder
  with tracked files, and a folder of another repository that is not ignored
  there. A consumer CI run once deleted the tracked `artifacts/README.md` this
  way. Covered by `tests/SafeToClean.Tests.ps1` and
  `tests/IsolatedBuildRoot.Tests.ps1`.

- **Continuity gate reads the deployed file like ASP.NET Core and fails
  closed.** The carry-over of host-owned keys and the continuity gate now
  accept comments, trailing commas and a byte order mark in the deployed
  `appsettings.json`, as the ASP.NET Core JSON provider does. Before, such a
  file, which runs fine, was silently treated as no evidence, so a restrictive
  `AllowedHosts` disappeared again. A deployed file that exists but cannot be
  read or is not a JSON object now fails the deployment with the file path and
  what to do (correct it, or delete it), never its content. A service-level
  test pins the carry-over call in the deployment, and the once-per-version
  log memory now holds one entry per app instance. `omp-hostagent-service`
  0.3.305.
- **Host-owned keys keep the host's value.** When the new resolution leaves
  out `AllowedHosts` or `Logging` and the previously deployed
  `appsettings.json` has it, HostAgent now copies the previous value into the
  new file and logs the key name (never the value). Before, the resolved file
  replaced the deployed one whole, so a restrictive `AllowedHosts` such as
  `localhost;127.0.0.1`, or a value the operator put there, disappeared
  silently and host filtering was turned off. A key the artifact or an overlay
  sets itself still wins. `docs/VERSIONING_AND_IDENTITIES.md` now describes
  this mechanism instead of claiming that host filtering depends on the site
  bindings. New tests also pin that host-owned keys match case-insensitively,
  that a module section such as `LoggingSettings` still fails the gate, and
  that a nested key with a host-owned name inside a module section is still
  compared. `omp-hostagent-service` 0.3.303.
- **Continuity gate ignores host-owned keys and tells the operator what to
  do.** A web app deployment no longer fails because the previously deployed
  `appsettings.json` has `AllowedHosts` or `Logging` (or keys below them) that
  the new resolution leaves out; the host owns those keys, and modules may drop
  them from their packaged configuration. A lost module section still fails
  the deployment, and the message now says that the current version keeps
  running and lists both ways forward: provide the settings through a config
  overlay or the artifact configuration file, or delete the sections from the
  previous file when the removal is intended. The host-owned key list is
  documented in `docs/VERSIONING_AND_IDENTITIES.md`. `omp-hostagent-service`
  0.3.302.
- **Pester inventory counts only the repository's files; an all-skipped
  suite fails; a missing platform checkout is an error.**
  `run-script-tests.ps1` takes its suite inventory from
  `git ls-files --cached --others --exclude-standard` inside a git work tree
  (a directory walk outside one), skips `bin/`, `obj/` and `node_modules/`,
  includes hidden files, and hands Pester exactly the inventoried suites, so
  generated scripts in test build output no longer fail the run. A suite
  whose every test is skipped now fails the run unless it declares
  `# omp-pester: allow-all-skipped <reason>`. Check 15 decides whether a
  repository needs the Pester step from the same inventory (still `tests/`
  only; see `Test-NeedsPesterStep`). The shared validator core gains
  `Resolve-PlatformCheckScript`: consumers that cannot find the
  OpenModulePlatform checkout for Checks 14 and 15 get a validation error
  that says how to set `OMP_PLATFORM_ROOT`, or a `NOT VERIFIED` warning under
  the explicit `OMP_ALLOW_MISSING_PLATFORM=1` exception.
- **Canonical Pester step carries every guard; Check 15 holds the copies
  identical.** `scripts/omp/run-script-tests.ps1` now also refuses a
  `Pester.dll` of another version already loaded in the process (with the
  instruction to start a new process), counts suites recursively, fails on a
  `*.ps1` under `tests/` that is neither a suite nor a `*.TestHelpers.ps1`
  helper (a suite renamed away from the glob), compares the containers that
  ran with the suite files by path, and fails a suite that runs zero tests.
  `validate-shared-scripts.ps1` (Check 15) requires `run-script-tests.ps1`
  and `pester-bootstrap.ps1` verbatim in every repository that runs Pester
  suites or carries a copy of either.

### Fixed

- **Installation and HostAgent.** The installer refuses unusable platform roots
  and artifact targets that collide. A failed HostAgent update is restored file
  by file, so one locked file no longer leaves the rest behind. A host-wide
  deployment lease is renewed before each app, and the sweep stops if the lease
  is lost. Removed legacy service prefixes are named in a warning.
- **Portal.** The dashboard draft keeps the stored widget IDs when removals
  remain to be saved. Artifact upload fills blank fields from the file name and
  checks the values. Links to modules and apps that are switched off are hidden.
- **Database.** Overlapping telemetry roll-ups no longer add the same hourly rows
  twice. Query cost snapshots keep the day's totals when the server's counters
  restart. Error 51052 names the app instance that holds the placement. Setup no
  longer stops on two local user names that fold to the same name.
- **Deployment drift web health probe.** When a web app's base path answers
  `404`, `Get-OmpDeploymentDrift.ps1` sends one more `GET` to
  `<base path>/health/ready`: `200` is `Started`, `500`-`599` is `NotHealthy`,
  anything else keeps `NotReached` with the `404` code. Only the Portal and
  the auth app map that endpoint; the module web apps map none, so an app
  with neither a root page nor the endpoint stays `NotReached`.
- **Scripts.** The validators and HostAgent scripts name what they could not
  check, and local CI lanes report a lane that ended without a result.

- **Shared packaging and version scripts.** Git warnings on stderr, for
  example about CRLF, are no longer read as changed files, so they cannot
  demand a version bump or mark a source tree as dirty. `bump-version.ps1
  -Version` no longer copies a component's version to a module definition that
  only follows it. `export-universal-package.ps1` no longer counts packages it
  wrote earlier to the same folder as source changes. The package version check
  follows the exact project a `ProjectReference` names and fails when that
  project is missing. `build-repository-objects.ps1` packages the platform with
  its own script, refuses a named platform root that is not a checkout or two
  environment variables that disagree, and names the component when a
  configuration path uses `.`, `..` or `:`.

- **`--refresh-installer-package` keeps profile-only artifact entries.** The
  payload-metadata merge replaced the profile's whole `artifacts` array and both
  SQL version-override maps with the generated values, so an artifact entry that
  existed only in the host profile was lost without a message. Entries whose
  component identity (module, app, package type, target) is missing from the
  generated list are now kept and logged, one line per kept entry. A kept entry
  whose module no longer exists in the package sources is still kept, with a
  named warning. Entries with a generated counterpart are still replaced.
  The generated package owns the SQL version-override keys for every script
  it ships: a profile-only override key survives only when it resolves - under
  the same matching rule the installer uses (normalized path, suffix, or file
  name) - to neither a shipped script nor a generated key. Dropped and kept
  keys are each logged by name, and slash/case variants collapse to one entry
  with the generated value winning, so no stale version comes back through a
  file-name twin or a retired script. Each kept or dropped entry is logged
  once per config file.

- **Shared scripts accept Unix absolute platform roots.** `Get-OmpPlatformFullPath`
  in `scripts/omp/validate-component-versions.helpers.ps1` rejected every path
  with a leading slash as Windows root-relative, so consumer builds on Linux
  failed with an absolute platform root such as `/tmp/.../OpenModulePlatform`.
  On Unix a leading slash is now accepted as fully qualified, while drive-letter
  and backslash-rooted paths are rejected there. Windows behaviour is unchanged.

- **SQL access tests pass over logins that SQL Server cannot look up.** The HostAgent
  and installer tests took the first unmapped login. `IS_ROLEMEMBER` fails with error
  15404 for some of them, such as a removed app pool or the server's own service
  account. The tests now try the next login.

- **No empty universal packages.** `export-universal-package.ps1` stops when the
  selection produces no objects, instead of writing a package without items and
  reporting success.

- **Parallel script tests no longer race for the Pester registry root.** On a fresh
  machine the parallel children created `HKCU\Software\Pester` at the same time, and
  the loser failed its first suite. The parent now creates the key before it starts
  them, and a failed child's log output includes failures that precede the log tail.

- **Bootstrapper selective publish passes the canonical platform root.**
  The Bootstrapper's selective `dotnet publish` now passes
  `-p:OpenModulePlatformRoot=<canonical platform root>` for a component whose
  source root is not the platform itself, and omits it for the platform
  self-build, mirroring `scripts/omp/build-repository-objects.ps1`
  (`Find-OmpRepositoryRoot` plus the self-build suppression). Platform-root
  precedence follows a direct script run without an explicit override.
  The Bootstrapper checks `OMP_PLATFORM_ROOT`, `OpenModulePlatformRoot`,
  the component source root and the sibling `OpenModulePlatform` checkout
  in order, then falls back to the developer source root. Each candidate
  must contain `scripts/deployment/new-omp-artifact-package.ps1`. Relative
  paths start at the component root. Windows resolves parent junctions
  and short names before the case-insensitive self-build comparison.
- HostAgent now forgets SQL diagnostics for removed web apps and logs a single clear when a resolved account has no configured probe.
- Deployment diagnostics display unmeasured SQL access as information. A failed
  account lookup no longer interrupts checks for other accounts.

- Deployment drift reads IIS pool identities in PowerShell 7 and checks SQL access by SID, including database owners, renamed users and sysadmins. Visible database access can be verified even when server logins are hidden.

- The Portal now explains why the HostAgent could not verify SQL access for a web app, while preserving older deployment warnings.
- **HostAgent and installer SQL-access checks recognise the database owner and
  other mapped users.** Both looked the database user up by the login's name.
  The login that owns the database is mapped to `dbo`, so an account with full
  access was reported as `SqlAccess.UserMissing`, the suggested `CREATE USER`
  failed with error 15063, and the installer ran the same statement when
  `GrantRuntimeDatabaseAccess` was on. Both now look the user up by SID first.
  Both accept `dbo`, `db_owner`, `sysadmin` or both data roles and use visible
  database evidence when server logins are hidden. An installer SQL error for
  one account no longer stops the remaining checks. HostAgent names the mapped
  user in role advice and refreshes `LastWarning` every cycle, logging only
  changes and clears. The Portal groups unmeasured checks by host and cause
  as information and keeps actionable warnings on each app.
- **Database-principal visibility in the drift SQL-access check.** When a SQL
  Server login is present but the caller lacks database-level `VIEW DEFINITION`
  and `db_owner` membership, the drift script now reports database user and role
  access as `Unmeasured`, with no remediation SQL, instead of claiming a missing
  user or incomplete roles.
- Installer and Bootstrapper now ensure reader and writer roles for an existing database
  user even when the SQL Server login check remains unmeasured.
- **Leaving the Portal while the music player loads no longer stops the page change.**
  Webamp reports a skin it could not load with a blocking `alert()`, and leaving the
  dashboard during the download cut the skin off. While the player loads, the
  dashboard now catches that message and falls back to the classic player instead of
  showing Webamp's built-in skin.
- **Review of the whole platform.** Corrections in sign-in, Portal pages,
  messages and notifications, HostAgent deployment and recovery, the installer,
  module SQL and the build scripts, with regression tests.
- **Message and notification tables** are looked up per database. Earlier a
  positive answer was reused for every database the process connected to.
- **First dashboard widget file.** `build-repository-objects.ps1 -WidgetFile`
  accepts the first file instead of refusing an empty list.

- **Parallel Pester compatibility and diagnostics.** Children now use the
  parent's executable (`powershell.exe` for Windows PowerShell 5.1 or `pwsh`
  for PowerShell 7). Forcing children to run under 5.1 caused suites that
  require PowerShell 7 to fail. The gate now prints the last lines of a
  failed child's logs so the error is visible in the gate output.
- **Sentinel boot-time warning documented.** The operator guide and the
  architecture overview now document Application event 11 (Warning) from
  `OMP.HostAgent.Sentinel`: when Sentinel cannot read the Windows boot time it
  skips automatic HostAgent start recovery, so events 110/111 will not appear.
  The evidence query in the guide includes event 11.
- **Config setting picker items line up.** On Admin > Configuration, a setting
  whose key, category and description were all short was drawn indented
  compared with its neighbours. The Portal's global button rule centers
  content, and on the picker's grid buttons that centered the whole text
  column instead of letting it fill the card. The column now always fills the
  card, so every item starts at the same left edge.

- **Log text search keeps its path and live text.** The Clear links on the user
  log and system log include the request path base, so they keep the other
  filters and remove Q when the Portal is hosted below a sub-path. During
  in-place searches, the refreshed form keeps the Q text, focus and caret that
  are live in the browser, and an older response can no longer overwrite newer
  results or rewrite the address bar.

- **Web.Shared contract validation restored.**
  `scripts/omp/validate-webshared-contracts.ps1` accepts a shared project
  declared as a source directory, while `.csproj` entries must still name
  existing files. Razor, startup and topbar warnings apply only to Web.Shared
  consumers and remain informational. The scanner again runs as a blocking step
  in the local gate and CI after falling out when the pre-push hook started
  delegating to `scripts/local-ci.ps1`.

- **Consumer builds and validators cannot silently select different platform
  checkouts.** The shared `Resolve-OmpPlatformRoot` implementation and canonical
  `resolve-platform-root.ps1` wrapper reject conflicting `OMP_PLATFORM_ROOT` and
  `OpenModulePlatformRoot` values while accepting path aliases of one checkout.

- **Concurrent module SQL guards no longer share build output.**
  `Test-ModuleSqlGuards.ps1` builds with a per-consumer absolute
  `OmpIsolatedBuildRoot`, keeping intermediate and output folders outside the
  shared platform checkout. `-NoBuild` continues to use the solution-built DLL.


- HostAgent self-upgrade no longer trusts a database-selected install root when
  no local root is configured, all known WorkerManager names are protected during
  rename cleanup, and manual HostAgent installation preserves Sentinel and writes
  credential-store paths for the final rather than staging directory.
- Portal refuses removal of a user's last enabled sign-in link, rotates the
  security stamp after a successful removal, and protects built-in roles from
  deletion, renaming, and removal of their last principal. Template artifact
  upgrades and profile-image removal now keep their multi-step database writes
  in one transaction.
- Auth distinguishes configuration read failures from unset values: session
  ticket creation retries instead of assuming 600 minutes, and external-user
  provisioning fails closed to Manual with an error log.
- Portal, Bootstrapper, and HostAgent directory hashes all skip reparse points
  and use ordinal relative-path ordering. Context Guard end calls now prune
  expired hand-off payloads even when no correlation matches.
- Selective installer builds of document-viewer artifacts now inject the default
  runtime configuration integrity hash, matching repository-script builds.
- Renew the WorkerManager artifact identity after its published binary content changed.
- Core-maintenance tests derive the expected version from their actual payload so
  routine module-definition version bumps preserve the newer-version refusal checks.
- **Concurrent package builds are refused with the typed file-exists error.**
  When two builds race for the same package name, the loser of the atomic
  claim is now told the name is taken (`OutputFileExistsException`), even when
  the winner released its reservation in the same instant; that timing
  previously escaped as a bare `IOException`. The brief gap between releasing
  the reservation and publishing stays by design — on Windows a hold that pins
  the name against swaps also blocks the atomic replace itself — and the rare
  build preempted there is refused as replaced instead of overwriting anything.
  At most one build publishes (a contested owner can still fail, leaving no
  winner); what never depends on scheduling is that no two files are produced
  and no build's file is replaced. Contention that outlives the bounded retry
  windows can still surface as a raw access or IO error.

- **The theme menu opens on hover like the top bar's other menus.** The
  theme switch opened only on a click; on a pointer that can hover it now
  opens unpinned on hover and closes a moment after the pointer leaves,
  while a click pins it open, the same way as System and Administration.
  The top bar's `DropdownsOpenOnHover` setting governs it too.
- **Confirm dialog: the focused button is visibly marked.** The shared
  dialog (ompConfirm, omp-forms.css) puts the focus on a button when it
  opens, but the only sign was a hairline border tint, invisible after a
  mouse click. The focused button now wears a focus ring set off from the
  button by a gap, so it shows on the primary button's blue as well as on
  a plain one. First seen in the period picker's unsaved-changes question.
- **The widget picker's preview shows the widget as it will be.** A module
  fragment widget previewed as nothing: its fragment is now fetched from the
  module for the preview. The music player previewed as its fallback markup
  rather than its skin: the preview's player is brought to life like a new
  widget's, keeps no window layout of its own, and is let go of when the
  preview changes or the picker closes, by Escape as well. The compact view
  builds no preview; the detailed view renders it when it comes back.
- **Theme menu in the Blazor example without the top bar; contrast gate at
  4.5:1.** The Blazor theme menu is now a shared component,
  `Components/Layout/OmpThemeSwitch.razor` in Web.Shared, used by the Blazor
  top bar and by the Blazor example's `MainLayout.razor`, which renders it
  when `PortalTopBar:Enabled` is off. Before, that app had no theme menu at
  all without the top bar. The browser tests cover the Blazor example and the
  iFrame module with the top bar off, and the iFrame module's standalone view
  (contrast, hover and exactly one theme toggle). No page reported text between
  3:1 and 4.5:1 any more, so the temporary 3:1 gate and its warning reports are
  removed: every theme test now fails below 4.5:1, the Portal and Auth
  included (omp-portal-web 0.3.828, omp-auth-web 0.3.348, content-webapp
  0.3.344, iframe-webapp 0.3.337, example-webapp 0.3.342,
  example-webapp-blazor 0.3.336, example-serviceapp-web/-service and
  example-workerapp-web 0.3.317, example-workerapp-worker 0.3.193).
- **Dark theme in the module web apps.** The content and iFrame modules and
  the example web apps (Razor, Blazor, service and worker) alias their colour
  variables to the `--omp-*` tokens, so headers, navigation, notices, banners,
  validation output and hover states follow the palette. With the shared top
  bar off, each Razor layout renders the theme menu in its own header, never
  both; the iFrame standalone view gets a slim row with only the menu. The
  browser tests measure these apps at 4.5:1 in both palettes (content-webapp
  0.3.343, iframe-webapp 0.3.336, example-webapp 0.3.341,
  example-webapp-blazor 0.3.335, example-serviceapp and example-workerapp
  0.3.316).
- **Dark theme: the remaining one-palette surfaces.** A sweep of every
  colour literal in the Portal's site.css and Web.Shared's stylesheets
  tokenised the surfaces whose background was literal under tokenised text,
  or the reverse: `.grid` row hover (1.15:1 in dark), `.card.danger-zone`
  (1.13:1), the shared error view (1.18:1), the dashboard's reset, add and
  save buttons (2.15:1 in both palettes), the messages send button, the
  active-role and week-number text, and the toast wash. `omp-theme.css`
  gains `--omp-danger-surface`. Dead rules `.dashboard-module-widget__pill--muted`
  and `.universal-package-builder-frame` are removed. `omp-theme.js` now
  copies the newest stored value to the other store on every re-read, as
  `docs/THEME_CONTRACT.md` says, not only on page start. The contrast test
  covers the dashboard, the error view, table-row hover and icon-only
  controls (omp-portal-web 0.3.820).
- **Worker plugins import with their host in every package composition.** The
  earlier fix below only reordered artifacts within one module batch, and a
  worker-host artifact whose module definition the package does not carry was
  imported after every module batch, so a plugin whose definition was in the
  package was still checked first and failed with `<not selected>`. HostAgent
  now imports such hosts in a pre-pass before the first module batch; the
  import is covered by an end-to-end test through the universal package path.
  `docs/ARTIFACT_PACKAGES.md` now documents the remaining limitation: a
  same-package host that later fails to provision shows up in
  `omp.HostArtifactStates` and the Portal host deployment view, not at import
  (omp-hostagent-service 0.3.304).
- **Worker plugins import together with the WorkerProcessHost they need.** A
  universal package carrying a new `omp-workerprocesshost` and worker plugins
  that require it lost the plugins on its first import, because the host it had
  just selected was not provisioned until the next HostAgent cycle; only a
  re-import succeeded. HostAgent now imports worker-host artifacts first in each
  batch (see the entry above for hosts outside the plugin's batch) and also accepts the selected host version when this same package
  registered it. A host that is neither provisioned nor in the package is still
  rejected (omp-hostagent-service 0.3.301).
- **Dark theme: readable group messages, error pills, banners and hovers.**
  Incoming bubbles in group conversations, `.pill-danger`,
  `.integrity-pill--error`, the failed-send banner, the dashboard draft
  banner and the hover states of `.btn-success`, `.btn-warning` and
  `.btn-danger` kept light backgrounds under dark-palette text (1.0–1.7:1).
  They now use tokens. `omp-theme.css` gains
  `--omp-{success,warning,danger,info}-bg-hover` and the categorical
  `--omp-series-{1..6}-{bg,border}`; the sender colours moved from the view
  into site.css classes. `omp-theme.js` orders cookie, localStorage mirror
  and session value by revision, so an older cookie no longer overrides a
  newer choice when a cookie write was dropped. The contrast test now also
  covers `/Admin/SystemLog`, `/Admin/HostDeployments`, `/Admin/Maintenance`,
  a conversation page, data-dependent states and button hovers, and reports
  3:1–4.5:1 as warnings (the 3:1 gate is temporary, see
  `docs/THEME_CONTRACT.md`).
- **The script package export never replaces an existing package.**
  `scripts/omp/export-universal-package.ps1` (and `build-universal-package.ps1`,
  which delegates to it) deleted an existing output file and wrote a new one
  under the same versioned name. It now refuses an existing file with a clear
  error and claims the name with `FileMode.CreateNew` before writing.
- **NoOverwriteFile replaces only its own claim.** The final rename first
  verifies that the target is still the empty file the writer created (same
  volume serial number and file index); a claim that could not be removed is
  reported instead of swallowed, and an empty file at the package name is
  explained as a live or interrupted reservation.
- **The shared-source gate judges only the consumed projectPath.** Like
  Check 14, the package build now judges only the sibling project folders a
  published component compiles against, so an untracked file elsewhere in the
  sibling repository no longer fails the build.
- **Required config section warnings describe the resolved file.** HostAgent
  already validates `appsettings.json` after a merge-mode overlay is merged onto
  the artifact configuration; the warning no longer claims that the overlay
  itself must carry every section.

- **Period picker: reversed ends swap days, not times.** Arming Till and
  picking a day before Från, then Apply, gave a start at 23:59 and an end
  at 00:00: the two values changed places whole. The days now change
  places and each end keeps its own time of day (00:00 and 23:59 unless
  typed); one day with its times reversed swaps the times.

- **Module repositories inherit the deterministic web publish; the pinning
  target no longer adds a trailing newline.** The pinning target wrote the
  manifest with `WriteLinesToFile`, which appended a line break the SDK
  manifest does not have; an inline task now rewrites only the `Last-Modified`
  values and round-trips every other byte. Every repository with a
  `Microsoft.NET.Sdk.Web` project carries a verbatim copy of the target at the
  same path and imports it from its root `Directory.Build.targets`;
  `scripts/omp/validate-shared-scripts.ps1` (Check 15) fails when that copy is
  missing, differs or is not imported. `scripts/dev/test-deterministic-web-publish.ps1`
  proves it per project: publish, touch `wwwroot`, publish again, compare
  the artifact SHA-256. All web-app components were bumped because their
  published manifest loses the trailing newline once.
- **The pre-stage artifact probe reads packages like the import.** It accepts
  the import's file name tokens (a leading letter or digit, `+` allowed),
  finds packages in subfolders of `artifacts/` as the universal package reader
  does, and only compares against artifacts of an enabled module and app, the
  same rows the import resolves.
- **Same source, same version, same artifact SHA-256 for web apps.** The
  SDK writes a `Last-Modified` header per static web asset into
  `<app>.staticwebassets.endpoints.json`, taken from file system timestamps,
  so a fresh checkout published a different artifact under an unchanged
  version and the import refused it ("The artifact content has changed under
  the same version"). `build/OpenModulePlatform.DeterministicStaticWebAssets.targets`
  (imported by `Directory.Build.targets`) pins those values in the publish
  manifest. Repositories that publish web projects referencing
  `OpenModulePlatform.Web.Shared` should import the same file. All web-app
  components were bumped because their published manifest changes once.
- **The Bootstrapper pre-stage gate compares content, not only versions.**
  The gate was fed the developer source status `DIFF`, which means "source
  older than installed", so a same-version content change always passed it.
  It now extracts every artifact package in the built universal package, hashes
  it like the host agent import does and compares with `omp.Artifacts.Sha256`
  for the same app, version, package type and target.
- **The Bootstrapper refresh packages the manifest's configuration files.**
  The selective build handed the artifact writer an empty configuration-files
  list, so an artifact built by `--refresh-and-stage-package` carried no
  `artifactConfigurationFiles` even when `omp-components.json` declared them;
  only the script-built packages did. HostAgent then kept the `appsettings.json`
  the slot already had, and a packaged change (the SecurityHeaders and NLog
  sections added to Portal, Auth and Content) never reached a refresh-deployed
  host. Measured on a development host: the deployed Portal `appsettings.json`
  was dated 2026-07-31 after a deploy on 2026-09-21. The build now reads the
  manifest entries, packages the files in the configuration-files section and
  hashes their content into the per-component source stamp, so a change in a
  packaged configuration file rebuilds the artifact. Five regression tests.
- **A date popup near the right edge stays on the page.** The period
  picker's popup (and a date field's calendar) hangs from the field's left
  edge; from a field at the right of a row it ran past the viewport and
  gave the page a horizontal scroll. When it does not fit it hangs from the
  field's right edge instead, so it still belongs to its field, or shifts
  just far enough when even that is too wide; and it is placed again when
  the page changes width under it or when it changes size itself (fonts
  settling, the calendar growing a row). Its tip aims at the field's
  calendar glyph from wherever the popup ended up.

- **Deployed Portal, Auth and Content run with the repository's CSP and log
  to file.** The checked-in `appsettings.json` never reaches a host: the
  payload strips it and HostAgent writes `Packaging/appsettings.json` over a
  built-in template that has neither a `SecurityHeaders` nor an `NLog`
  section, so every deployed web app fell back to the baseline policy with
  `script-src 'unsafe-inline'` and wrote no log file. The three packaging
  files now carry the same policy and `NLog` section as the checked-in
  files; `PortalInlineScriptGuardTests` pins the packaged Portal policy to
  the checked-in one and `PackagedNLogConfigurationTests` parses every
  section the way NLog does at startup. Because the package baseline of
  these three files changes, the first import of the new artifacts reports
  a carry-forward conflict for an operator-edited `appsettings.json` row
  (the package file wins); re-apply such edits once from the artifact's
  configuration page. The Portal, Content and iFrame
  layouts render the request correlation id
  (`${scopeproperty:item=CorrelationId}`) that the shared middleware has
  opened a scope for since it was introduced. The HostAgent template lists
  `ResourceTelemetry:RetainDays` and `CollectWorkerProcesses` with their
  defaults; `ADMIN_CONFIGURATION.md` documents the IIS request-filtering
  copy of the upload limit in `web.config`, the `MusicPlayerWidget` and
  `ArtifactUpload` folder keys; `HOST_AGENT.md` documents that a
  service-app instance needs a host or a host template and that the
  post-deploy health check reads IIS through `appcmd` unless
  `DeploymentHealthUrls` is set.

- **Sentinel's database heartbeat can look up a configured HostKey.** The
  optional `omp.Hosts.LastSeenUtc` check queried `Environment.MachineName`
  only, so a host whose `HostAgent:HostKey` differs from its machine name got
  event 103 while HostAgent was alive. A new `HostKey` app setting names the
  key; empty keeps the machine name. The Bootstrapper no longer counts
  `OMP.HostAgent.Sentinel` as a HostAgent service when upgrade/complete decides
  whether a missing HostAgent must be installed (self-upgrade already excluded
  it), parses `net localgroup` output by shape instead of by English or Swedish
  completion text, reads an unquoted service `BINARY_PATH_NAME` up to the `.exe`
  that ends a token rather than the first `.exe` anywhere in the path, refuses
  to remove a runtime directory that is or contains Windows, Program Files,
  ProgramData or the user profile, and saves a host profile from the GUI
  without a UTF-8 BOM like the two merge writes already did. HostAgent's
  IIS/appcmd, sc.exe, service-name and directory-deletion helpers, the shared
  data-protection key path fallback, the artifact directory hash and the
  expected-deployment-fault list each have one definition instead of two to
  five copies; the import-side hash now refuses to follow reparse points like
  the packaging and provisioning hashes do.

- **The confirmation dialog's OK button is filled again.** The base rule for
  the dialog's buttons outweighed the primary button's own class, so OK sat
  next to Cancel in the same grey; the primary rule now carries the same
  weight and comes after.

- **The OIDC/ADFS sign-in path no longer depends on a single claim mapping for
  the `DOMAIN\name` principal form.** The claim resolver reads `unique_name` and
  `windowsaccountname` (short names and WS URIs) as user-principal candidates
  and, when `TranslateSidClaimsToAccountNames` is enabled (the default),
  translates SID claims to account names on the domain-joined auth server,
  mirroring the Windows path. Group claims are enriched in both directions, so a
  role row matches whether the provider sends a SID or a `DOMAIN\Group` name.
  Translation is fail-safe and cached per sign-in.

- **Ambiguous AD-user links now fail closed instead of guessing.** The RBAC role
  admin page resolved an AD user principal with `SELECT TOP (1) ... ORDER BY
  user_id`. Uniqueness on `omp.user_auth` is `(provider_id,
  provider_user_hash)`, a SHA-256 over the raw key and therefore case-sensitive,
  so two active AD links differing only in letter case can point at different
  OMP users -- and the page silently rewrote the principal to the lowest user
  id. The lookup now counts distinct active linked users and abstains when more
  than one resolves, reporting the ambiguity with the same wording as the bulk
  move. No role is assigned on a guess. The page also reports every
  `ADUser -> OmpUser` rewrite with its reason and offers a preserve-literal
  checkbox for storing the exact `DOMAIN\name` principal when that is intended.

- **Module-definition SQL is deferred when an artifact in the same import
  fails.** A failed artifact item (a version conflict, for example) previously
  still let the definition SQL run, recording a `Succeeded` execution over the
  pre-failure artifact state; the version gate would then never re-run it after
  the artifact was repaired and re-imported. With the SQL deferred, no execution
  is recorded and the next clean import runs the scripts. Portal defers only
  when `ExecuteSqlRepairs` is on and the module is not platform core.

- **A definition-SQL failure in Portal no longer causes a double artifact
  import.** The reordered SQL phase threw out of `ImportAsync` after the
  artifacts had imported, losing their results; the standalone artifact
  fall-through then imported the same artifacts a second time, rewriting
  configuration rows and reporting the fresh import as an identical skip.
  `ImportAsync` now reports the failure in the result (`DefinitionSqlError`)
  when the universal loop asks it to, and the loop marks the module-definition
  item failed while keeping the artifact results. Legacy single-module import
  paths keep the throwing contract.

- **`bump-version.ps1` now carries the module definition's own
  `definitionVersion` with a component bump.** A component bump rewrites
  `compatibleArtifacts.maxVersion` in the module definition, which changes the
  definition -- and HostAgent rejects a re-imported definition carrying the same
  `definitionVersion` with different content. The bump left that version
  untouched, so `local-ci` and the pre-push gate refused the result with a
  message that never named the second command the operator then had to find. A
  definition touched by a component bump is now added to the normal selection
  and goes through exactly the same path as an explicit `-ModuleKey`.

- WorkerManager robustness (review findings R7-F4–F7): the runtime-observation
  upsert now guards both foreign keys of `omp.WorkerInstanceRuntimeStates` (and
  the `omp.AppInstanceRuntimeStates` fallback write) instead of only the one the
  MERGE matches on, so an observation arriving after its app instance was
  deleted is dropped instead of faulting the publish; the HostAgent RPC caller
  identity WMI lookup disposes its result collection and every enumerated
  `ManagementObject`; and a broken OMP database worker catalog row (duplicate
  id, incompatible package type, unresolvable plugin path, unreadable value) is
  skipped per row instead of failing reconciliation for every worker on the
  host. The drain lifecycle (begin/cancel/timeout) is now covered by unit tests
  against the three historical drain defects (R5-F1, R6-F6/W6, R7-F1).

- Operator-edited artifact configuration files (`omp.ArtifactConfigurationFiles`)
  are no longer lost silently when a new artifact version is imported with
  packaged configuration files. Each package-registered row now stores the
  pristine packaged content in the new `PackageFileContent` baseline column, and
  HostAgent import, Portal upload, Portal universal import, and the Bootstrapper
  run a shared three-way carry-forward: when the packaged file is unchanged
  against the previous version's baseline, the operator-edited content and
  enabled state follow the new version automatically. When the packaged file
  changed over an operator edit, or the row predates the baseline column, the
  package file wins and the import result warns about the affected files instead
  of dropping the edits silently. Re-registering the same artifact version also
  preserves operator edits while the packaged file is unchanged.

- HostAgent now redeploys web apps and service apps when the artifact content
  SHA-256 changes behind an unchanged artifact id and version. The already-applied
  check compares the desired `omp.HostArtifactStates.ContentSha256` with the
  deployed `omp.HostAppDeploymentStates.ContentSha256`, so replaced artifact
  content no longer requires a version bump to reach the runtime.

- **Version bumps must be strict increases.** Checks 7, 8, 9, 12 and 13 now
  require a strictly greater `[System.Version]` than the base tip: an equal,
  lower, empty or unparseable version is a validation error naming the base
  and current values instead of passing silently or aborting the run.
- **Repository-wide build inputs are watched by Check 13.**
  `Directory.Build.props`, `Directory.Build.targets`, `global.json` and
  `build/` force a component and repositoryVersion bump for every component;
  `Directory.Packages.props` forces one only for packages in the component's
  transitive `PackageReference` closure, so test-only and unrelated package
  updates stay exempt. Unreadable build inputs are validation errors, never
  silent passes.
- **Direct artifact builds honour the platform-root environment.**
  `build-repository-objects.ps1` resolves the platform checkout with the same
  precedence as `resolve-platform-root.ps1` (explicit `-OmpRepositoryRoot`,
  then `OMP_PLATFORM_ROOT`, then `OpenModulePlatformRoot`, then the current
  repository when it is the platform, then the sibling), so a direct run with
  `OMP_PLATFORM_ROOT` set passes that checkout to `dotnet publish` instead of
  building against the sibling.

### Added

- **Dashboard widgets can refresh themselves.** A module that puts
  `data-widget-refresh="<seconds>"` on its fragment (the least often it wants
  to be fetched again) gets fetched again at the user's interval: one
  setting for the whole dashboard, kept per user in
  `omp_portal.user_dashboard_preferences.refresh_interval_seconds` (off, 30 s,
  a minute or 5 minutes; a minute unless changed), chosen in a submenu of the
  dashboard's edit menu that also heads with "Refresh now" (every refreshing
  widget at once, then a cooldown the item counts down: 2 seconds after each
  of the first two clicks within a minute, 15 seconds after the rest). A refresh
  asks the module past the Portal's cached result (`fresh=true`). Widgets are fetched one at a
  time, never one whose settings popup is open; a hidden tab waits and a tab
  shown again catches up; the title bar shows when the content was fetched.
  A user who cannot edit the dashboard refreshes at the default minute.
- **Light/dark theme contract, first slice.** `OpenModulePlatform.Web.Shared`
  ships `js/omp-theme.js` (synchronous head script, CSP-safe, sets
  `data-theme`/`data-theme-mode` on `<html>` before first paint) and
  `css/omp-theme.css` (`--omp-*` tokens for both palettes). The choice is
  stored as `OMP_THEME_PREFERENCE` in a host-only cookie mirrored to
  localStorage. The shared top bar (Razor and Blazor) and the Auth login page
  get a System / Light / Dark menu; the Portal, Auth and the Blazor example
  alias their colour variables to the tokens. Contract:
  `docs/THEME_CONTRACT.md`; browser tests:
  `OpenModulePlatform.UiTests/ThemeContractTests.cs`.

- **Date picker: `omp-calendar-time-zone`.** A page whose business calendar
  differs from the presentation zone sets
  `<meta name="omp-calendar-time-zone" content="...">`. The picker's Today,
  Now, opening month and relative presets follow it; `OmpTime.formatUtc` and
  the topbar keep reading `omp-time-zone`. Without the tag nothing changes.
  See `docs/TIME_ZONE.md`.
- **Period picker: Space in the unsaved-draft question is Continue
  editing.** The question now opens with Continue editing focused, so
  Space keeps the popup open; Enter is still Save and Escape still
  Continue editing. `ompConfirm` takes `enter: "ok"` for this: Enter is
  OK while the focus is where the dialog put it, and presses the focused
  button once the user has moved it (Tab to Don't save, then Enter).
- **Period picker: `omp-daterange-restore`.** A page that writes the
  picker's hidden values itself (the search-lock Cancel on a consumer module
  jobs and history pages restores what it stashed) dispatches the event on
  the container, and the field's label and active look follow the values
  (an open popup closes first), the counterpart of `omp-datetime-restore`
  on a single field. A period open at one end reads "2026-09-28 00:00 –"
  or "– 2026-09-28 23:59" rather than with a dash hanging in the air.
- **Runtime maintenance steps in module definitions.** A module that keeps
  references to platform rows declares, in the new optional
  `runtimeMaintenance` section, versioned SQL steps for the events
  `host-removed`, `artifact-removed`, `app-instance-blocking-count` and
  `app-instance-removed`. HostAgent's orphan-host cleanup and the portal's
  artifact and app-instance deletes run the declared steps of the applied
  definitions in the same transaction, binding the event's one parameter;
  without a declared step nothing module-specific runs. Steps pass the rule
  `OMP-MODULE-RUNTIME-MAINTENANCE` at every import gate and again before
  they run: one batch, module-schema writes only, `IF OBJECT_ID(...) IS NOT
  NULL` guards, no `EXEC` or DDL. The example web app module declares one
  step per event. The module-specific cleanup SQL that used to be hardcoded
  in those delete paths is gone; a module whose tables reference platform
  rows declares its own steps. See docs/MODULE_DEFINITIONS.md, "Runtime
  maintenance steps".

- **Portal host delete runs `host-removed` steps; module FK conflicts name
  the module.** The portal's manual host delete now runs the declared
  `host-removed` steps in its transaction, as the HostAgent orphan-host
  cleanup does, so a module table with a foreign key to `omp.Hosts` no longer
  blocks it. When a platform delete still fails on a foreign key from an
  `omp_<moduleKey>` table, the raw SQL error 547 becomes an
  `OMP-MODULE-RUNTIME-MAINTENANCE` error naming the module, table, constraint
  and event, and asking for a module definition upgrade; the delete still
  rolls back. docs/MODULE_DEFINITIONS.md adds the delete-path/event table and
  the upgrade order. `PlatformDeletePathsModuleSchemaTests` now also catches
  bracket-quoted module schemas (`[omp_x].[T]`).
- **Blocked deletes show guidance on the page, not a 500.** The Portal host
  and artifact edit pages now catch the runtime maintenance error from their
  delete and re-render with the module key (or schema) and event only; the
  full error goes to the Portal log. Error 547 is recognized by number and
  read from the quoted names in the localized text, with generic guidance
  when the table cannot be read. A module schema that `omp.Modules` does not
  register is reported as a leftover schema instead of asking for a module
  upgrade. The delete-path guard test also catches double-quoted identifiers
  (`"omp_x"."T"`).

- **Runtime maintenance steps may read two platform tables.** A module
  table keyed by the platform's `WorkerInstanceId` could not reach the
  removed host or app instance under the allow-list grammar, which refused
  every `omp` reference. A step may now read exactly one platform table, in
  the one-level IN subquery form `<column> IN (SELECT <column> FROM
  omp.WorkerInstances WHERE HostId = @HostId)`, from the platform read
  allow-list: `omp.WorkerInstances` (`WorkerInstanceId`, `AppInstanceId`,
  `HostId`, `ArtifactId`) and `omp.AppInstances` (`AppInstanceId`, `HostId`,
  `ArtifactId`). The subquery must bind the column named by the event
  parameter (`HostId = @HostId`) and may use no other column; a platform
  table anywhere else - write target, the write's `FROM`, a join, the
  counted table, a second level - is still refused, at import and again
  before the step runs. The example web app module gains
  `RuntimeWorkerLeases` and releases it through `omp.WorkerInstances` on
  `host-removed` and `app-instance-removed`. See docs/MODULE_DEFINITIONS.md,
  "Platform read allow-list".

- **The system log.** What the platform's own processes report at Warn
  and above now goes to one table, `omp.SystemLog`, from every host:
  NLog's database target (async, discard on overflow, the files stay as
  the fallback) is configured in the portal, Auth, HostAgent and
  WorkerManager; the module services can follow the same recipe. The
  HostAgent prunes rows older than `HostAgent:SystemLogRetentionDays`
  (90 by default, 0 keeps forever), and each process's log files keep
  14 days (`maxArchiveDays`). The portal page System log
  (`/admin/systemlog`, permission `OMP.Portal.SystemLog.View`, held by
  PortalAdmins) lists the rows with the user log's bar: process, level,
  period, text, rows.

- **The period popup applies nothing until Confirm.** A quick pick in the
  rail is a draft like any edit of the fields: the rail lights it, Confirm
  applies it (as its rolling key), Cancel drops it. Closing the popup with
  an unsaved draft (a click outside, Escape, the field itself) asks first,
  Save on Enter or Cancel on Escape, through the shared confirm dialog
  (`ompConfirm` takes `focus: "ok"` for that); a draft is unsaved only
  when Confirm would change something. Focus that was in the popup
  returns to the field when it closes. The day arrows moved inside each
  field at its right end, beside the quick-clear X. The user log page
  names its neutral period ("all") when none is chosen, so the popup
  lights "Since the start" and does not treat picking it as a draft.
  Enter in the popup is Confirm (from a date field, the trigger field or
  with nothing focused; its buttons keep Enter, and a half-typed date
  keeps Enter until it is complete). Confirm with nothing changed just
  closes. A click on a date field
  arms it with a warm outline: the next calendar click sets that field
  alone; a click on the same field again or Escape disarms it; otherwise
  the calendar's two-click logic stands. The calendar shades the span
  between the two dates whichever field holds the earlier one. The
  neutral quick pick ("All dates") empties both fields, and the footer's
  Clear became Reset: it empties the fields and brings the calendar back
  to the current month. The unsaved-draft question offers three ways
  out: Save (Enter), Don't save, and Continue editing (Escape), which
  keeps the popup open for more editing; `ompConfirm` takes `extraLabel`
  for such a third choice and resolves with "extra" when it is chosen.
  `data-max` and the new `data-min` bound the period: "today", a day
  count from today ("today+30") or a date; the user log, the system log
  and a module log search page allow 30 days ahead. The calendar's year list stays the
  same from one pick to the next (the bounds' years, or ten years either
  side of today). Escape in the popup is Cancel: it closes with nothing
  applied, no question asked; the question comes only for a click
  outside. Wording: the popup's buttons are Cancel and Apply, and the
  unsaved question reads "You have unsaved changes." with Save, Don't
  save and Continue editing. `data-precision="minute"` gives the two
  fields a time (yyyy-mm-dd hh:mm): quick picks and calendar clicks set
  whole days, the time is typed or, while a field is armed, clicked in
  the hour and minute grid in a third column that folds out at the right
  when a field is clicked and away again when none is armed (the popup is
  placed with room for it from the start, so it never moves, and the
  column stands exactly as tall as the calendar, set off from the fields
  by a line like the rail's; on narrower windows it folds under the
  calendar); a click within the armed field
  keeps it armed, and the column's Done button leaves the armed mode
  without changing anything. The system log page uses it and its row
  search now matches the time stamp too.

- **The period popup: quick picks on the left, everything else through
  Confirm.** The rail has a heading ("Quick picks") and ends with a Today
  of its own; a quick pick applies on the spot. On the right, each date
  field has arrows that step it a day at a time, Clear only empties the
  fields, and Cancel and Confirm ("Bekräfta") close the popup with nothing
  or with what the fields hold; both fields empty confirms as the neutral
  preset. `data-cancel-text` names the new button. The rail runs in time
  order (Today, the page's periods, the neutral preset last), and the day
  arrows stand in a column as tall as their field.

- **A picker with a fixed label, a Clear in its panel, and a period that a
  page can put back.** `omp-picker` with `data-omp-picker-static` keeps the
  label the page rendered ("User") and counts the rows that are on in the
  badge; a `data-omp-picker-clear` button in the panel's footer turns every
  row off and fires the change the page listens to. `ompDatetime.applyRangePreset`
  lets a page set a period picker to a preset (the neutral one by default)
  as if picked. The user log's user and module fields say "User" and
  "Module" with the count, each panel ends with Clear, and the bar's Clear
  clears in place: the fetch swaps the results as for any other change, so
  the page no longer reloads. The page's info text is in Swedish again (its
  last sentence had no translation). The period picker's "Today" preset is
  gone from the user log (the calendar's own Today button remains), and the
  Swedish word is spelled "Idag". In the period popup, Today makes the
  current day the period and Clear puts the neutral preset back, both
  applied on the spot as a preset is; a custom period still goes through
  Apply. The user log's user and module badges show "0" when nothing is on.
  A segmented choice's fill glides from the option that was on to the one
  that is (a thumb placed by omp-picker.js; the text fades with it; not when
  the user prefers reduced motion). The user log bar's button is "Reset"
  ("Återställ"): it puts the whole bar back, while "Clear" in a panel
  empties one field.

- **A list message may stand in for a longer text.** A `.list-message`
  element with `data-list-message-text` opens that text in its popover
  instead of its own: a status pill can be the one click away from the
  whole status message, so a list keeps one short line per row.

- **A segmented choice in the picker family, and a confirmation dialog that
  can hold a field.** `omp-picker.css` now also dresses `omp-segmented`: a
  single choice with every option in view (two to four short ones), the
  chosen one filled with the link colour like a chosen picker row, no script;
  the banner page's target choice uses it instead of the portal's own
  `segmented-control`. `ompConfirm` in omp-forms takes a `title` and a
  `content` element: the page's own fields (a note, an optional text field, a
  checkbox) are borrowed into the dialog while it is open and put back where
  they were when it closes, so the page reads the values out of them; a
  checkbox marked `data-omp-confirm-requires` holds the OK button until it is
  checked, an `autofocus` element takes the focus, Enter in a text field is
  OK, and a dialog closed by other means answers no (a question asked right
  after another is not answered by the earlier dialog's queued close event).
  omp-forms.css dresses the building blocks (`__facts`, `__field`,
  `__warning`, `__check`), and a block the page hides inside the content
  stays hidden.

- **A shared choice picker (`omp-picker`) in the period picker's clothes,
  and the user log's four dropdowns as one family.** `omp-picker.css` and
  `omp-picker.js` in Web.Shared give a `<details>` of radio or checkbox rows
  the same bordered field, chevron glyph and floating panel as the period
  picker: a single choice writes its text into the field and a click on a
  row closes the panel (arrow keys browse without closing, and a panel that
  closes with the focus inside hands it back to the field), a click outside or Escape
  closes, and a host field class can be handed in the same way; pages that
  swap a picker's inputs call `window.ompPicker.sync`. The user log page's
  user, module and rows dropdowns use it, so they match the period picker in
  height, border, radius and panel; a change there now waits a beat before
  fetching, so browsing a picker by keyboard is one request, not one per
  step. A multiple choice shows a box with a tick before every row, names
  the first chosen row in the field, keeps naming it while it stays on,
  says "and others" for the rest in the page's own words ("m.fl." in
  Swedish; or "+N" in a badge without them), and lists them all in the
  field's title; the user log's module picker says "All modules"
  when none is chosen. The user log's user filter is a multiple choice too,
  so several users can be followed at once; the page reads `UserIds`. The
  period field takes the same active look as a picker with a choice on
  whenever the period is anything but "Since the start" (`data-neutral`).

- **The service and worker examples' web apps write to the user log.** Each
  records `configuration.saved`, `app_instance.saved` (allowed flag, desired
  state, configuration and artifact ids) and `job.queued` (request type,
  never the payload) in a new `ActivityLog` table in its own schema; the
  service and the worker themselves are not persons and write nothing. A
  save of a missing row answers not found instead of a green message, and
  the queued job's id comes back from the insert so the entry can name it.

- **The two example web modules write to the user log.** The Razor example
  records `configuration.saved`, `test_notification.sent` and `banner.sent`
  (level and target kinds, never the text), the Blazor example
  `configuration.saved` from its edit component using the cascading
  authentication state; each in a new `ActivityLog` table in its own
  schema, demanded by the probe so existing installations get it on the
  next import. Together they serve as the reference for wiring a Razor
  Pages module and a Blazor module into the user log.

- **Messages: the group's creator can rename the group, add members and
  hand over the admin seat.** A "Manage group" section under the member
  list holds a name field (an empty name shows the group by its members
  again; saving an unchanged name tells nobody) and a user search with
  checkboxes for adding members; someone who left earlier gets their seat
  back and starts at the current end of the thread, so old messages do not
  come back as unread, though the history stays readable as in any group
  chat. The seat cannot be handed to a disabled account, which could
  neither use it nor give it back, and the succession when the creator
  leaves passes such an account over for the same reason. A badge next to the
  cross on each other member hands them the admin seat after a confirmation
  that says plainly the creator loses the admin rights themselves. Each
  change is told to the group as a system line, everyone gets a push, and
  the Portal's user log records conversation.renamed,
  conversation.participants_added and conversation.admin_transferred. The
  Messages pages now also translate the message service's refusals
  ("Only group conversations…", "The participant is not part of…") instead
  of showing them in English.

- **Messages: delete your own message.** A bin next to the pencil on the
  sender's own messages asks for confirmation and then takes the message
  back: its text is wiped and its attachments removed, and the thread shows
  a placeholder in its place, a dashed, unfilled bubble with a bin icon and
  the italic text "This message was deleted", so nobody mistakes it for a
  message that merely says so. Deleted messages no longer count as unread
  or appear as a conversation's preview. Every participant gets a push, the
  history view deletes through a plain form post, and the Portal's user log
  records message.deleted (never the text). Also: a pasted image is ignored
  while a message is being edited, and no other message can be opened for
  editing while the composer is submitting.

- **Content and iFrame modules in the user log.** The Content module writes
  `content_page.created`, `content_page.updated`, `content_page.enabled`,
  `content_page.disabled`, `content_page.deleted` (a slug conflict is a
  `failed` entry, without the reason text) and `content_files.loaded` to a new
  `omp_content.ActivityLog`. The iFrame module writes `iframe_url.opened` to
  `omp_iframe.ActivityLog` when a configured target is shown, embedded or
  standalone, and a `denied` entry when the active role may not open it; the
  entry names the target by its id and display name and leaves the address
  out. Both probes demand the table, so existing installations get it on the
  next import.

- **Sign-in and sign-out in the user log.** The Auth app writes
  `session.signed_in` (naming the provider), `session.signed_out` and
  `user.registered` to a new `omp_auth.ActivityLog`, read by the Portal's user
  log like every other module's. The Auth module gets its own schema
  `omp_auth` for the purpose (its tables stay in the core `omp` schema): a
  module row must name a schema of its own, or the user log would list the
  core schema once per module sharing it. The probe demands the table, so an
  existing installation gets it on the next import.

- **Messages: edit your own message, leave a group, and (as the group's
  creator) remove a participant.** A pencil on the sender's own text messages
  puts the text in the composer; sending rewrites the message and marks it
  "Edited" with the time in a tooltip (attachments stay as they are, an
  empty text is refused). A group's creator is its admin: the identity column
  lists the members with an admin pill, and the admin can remove any other
  member. Everyone can leave; when the creator leaves, the member who joined
  earliest becomes the new admin. Each change is told to the group as a quiet
  system line, every participant gets a push, and a member who was removed
  while reading the thread is sent back to the list. When the last member
  leaves, the conversation is deleted with its messages and attachments,
  since nobody could ever see it again. The Portal's user log records
  message.edited (never the text), conversation.left,
  conversation.participant_removed, conversation.admin_transferred and
  conversation.deleted.

- **User log envelope version 2: a message key and arguments beside the
  summary.** `ActivityEntry` gains optional `MessageKey` and `Args`; an entry
  that carries them is stored as `v: 2` with `messageKey` and `args`, one
  without stays `v: 1` byte for byte. The reader now accepts every version
  from 1 up, newer ones included, because versions only add fields; only a
  version below 1, malformed JSON or a missing event or summary falls back to
  the raw text. The Portal pilots version 2 on its own events (roles, host
  deployments, maintenance, package import), and the user log's detail view
  shows the version, the key and the arguments. No translation reads the key
  yet; it is recorded so the line can be rendered in another language once a
  catalogue exists.

- **`OMP.Portal.UserLog.View`: read access to the Portal user log on its own.**
  The user log (`/admin/activitylog`) now opens for a Portal administrator or
  for a holder of the new permission, so an auditor can be given the audit
  trail without the rest of the admin area. Seeded by the Portal initialize
  SQL and granted to `PortalAdmins`; the Portal probe demands the row, so an
  upgraded installation gets it on the next import. The shared admin menu
  (portal navbar, dashboard navbar and module top bar), the login return-URL
  check and the favourites filter all read one table in
  `PortalAdminNavigation` that says which permission opens which admin page,
  so a user-log-only user sees an admin menu holding just that page.

- **X.509 certificate key-ring protection for ASP.NET Core Data Protection**, as
  a second encryption-at-rest mode alongside the AD-backed DPAPI-NG descriptor,
  for web farms without Active Directory. Configured with
  `OmpAuth:DataProtectionCertificateThumbprint` (looked up in
  `LocalMachine\My`). Precedence is descriptor > certificate > off > legacy
  DPAPI, and configuring both descriptor and certificate is a loud startup error
  rather than a guessed precedence. A missing certificate, a missing private
  key, a non-RSA private key, a malformed thumbprint (not 40 hex characters), or
  an expired/not-yet-valid certificate each fail startup with the thumbprint
  named -- there is never a silent fallback. Rotation is supported through
  `OmpAuth:DataProtectionRetiredCertificateThumbprints`, which feeds
  `UnprotectKeysWithAnyCertificate` so key files encrypted to an outgoing
  certificate stay readable; an expired retired certificate is accepted by
  design, but a retired entry that cannot be resolved fails startup. The
  protection-choice matrix, the post-deploy verification steps and the
  which-apps-share-a-ring analysis are in `docs/HOST_AGENT.md`.

- **Bulk AD-to-OMP role principal migration** at
  `/admin/security/ad-principal-migration` (a friendly route added in
  `OpenModulePlatform.Portal/Program.cs` for the page
  `Pages/Admin/Rbac/AdPrincipalMigration.cshtml`, which also stays reachable at
  its conventional path). It lists all `ADUser`/`User` role
  rows, previews the resolution per row (including rows that cannot be linked,
  with the reason, and a risk note when the target user has no non-AD sign-in
  link), and executes only after explicit confirmation -- in a serializable
  transaction, idempotently via `WHERE NOT EXISTS`, retried exactly once on a
  deadlock (SQL error 1205). Source AD rows are retained by design and `ADGroup`
  rows are never touched.

- **Opt-in OIDC sign-in diagnostics** (`OmpAuth:Oidc:Diagnostics`, default off;
  claim values only with `IncludeClaimValues`), plus a warn-once report for
  configured AD-mapping claim types that were absent from a validated sign-in.

- WorkerManager now publishes a `Draining` (6) observed state while a worker is
  finishing its in-flight job ahead of a configuration- or host-driven restart,
  instead of continuing to claim `Running`. The Portal worker pages and the
  example worker app label the new state, the app-instance summary ranks it
  deliberately (between Stopping and Starting), and the staleness downgrade
  covers it so a manager that dies mid-drain no longer pins `Draining` forever.
  HostAgent resource telemetry samples the live process of a draining worker too
  (observed states 1, 2, 3 and 6), since the process and its in-flight job's
  resource usage exist until the restart.

### Documentation

- **Import and takeover documentation matches the code.** `docs/HOST_AGENT.md`
  now shows the timestamp-prefixed `failed/` archive names
  (`<yyyyMMdd-HHmmss-fff>-<package-name>.zip` plus `.error.txt`), states that
  a `host-agent` artifact must travel inside a universal package, and describes
  the takeover as it is (an unreadable or foreign previous executable is left
  alone with a warning; `DeletePreviousServiceAfterTakeover` governs only the
  retirement step while the cleanup that follows normally removes the entry
  anyway). The runbook entry for `failed/`/`processed/` now says what happens
  on re-import (every item is processed again; identical content is skipped but
  pointers and module SQL still run), when definition SQL is deferred, that
  `processed/` means no item failed rather than every item imported, and when
  to re-import the same package versus rebuild with a bumped version. Pointer
  moves are conditional (empty or older pointer; newest compatible artifact
  per app slot) and rollout can slip to later cycles under
  `MaxArtifactsPerCycle`. `docs/UNIVERSAL_MODULE_PACKAGES.md` records the
  downgrade limits (no configuration carry towards an older artifact; the next
  import moves the pointer forward again unless the newer artifact is
  disabled).
- **README rewritten.** It now describes what the platform is and is not,
  shows three Mermaid diagrams derived from the code (component overview, the
  universal-package flow from build to deploy, and one HostAgent cycle, each
  with the source files it is based on), adds Portal screenshots under
  `docs/img/`, a configuration table, and the current quick-start path through
  the HostAgent-first installer. The stale "HostAgent v1" and "What is still in
  progress" sections were removed.

> **Note:** This changelog was not maintained per-release after `0.1.0`. The repository has since advanced to the `0.3.x` release line. The authoritative current version is the `repositoryVersion` in `omp-components.json` — not the newest entry below, and not `Directory.Build.props`, whose assembly version is intentionally static and decoupled from the component versions. Treat the `0.1.0` section as the initial-baseline record, not the current state; future notable changes should be logged here per the Keep a Changelog format.

## [0.1.0] - 2026-04-13

### Added

- initial public beta release line for OpenModulePlatform
- central version metadata in `Directory.Build.props`
- repository hygiene files: `.editorconfig`, `.gitattributes`, improved `.gitignore`
- GitHub Actions CI workflow for restore and release builds
- Dependabot configuration for NuGet packages and GitHub Actions
- worker runtime scaffold projects:
  - `OpenModulePlatform.WorkerManager.WindowsService`
  - `OpenModulePlatform.WorkerProcessHost`
  - `OpenModulePlatform.Worker.Abstractions`
- public contribution guidance and release-oriented documentation

### Changed

- standardized documentation in English for public release preparation
- strengthened public repository guidance and security documentation
- improved portal top bar JavaScript to coalesce resize-driven layout work into a single frame
- tightened several shared web implementation details during release preparation

### Notes

`0.1.0` is the first public beta baseline. The repository is intentionally useful and buildable, but some architectural areas remain under active design, especially template materialization, HostAgent, and the future worker runtime.
