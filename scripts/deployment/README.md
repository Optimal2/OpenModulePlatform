# OpenModulePlatform Deployment Scripts

The supported deployment flow is the HostAgent-first installer:

- `package-hostagent-first.ps1` builds the installer package.
- `update-installer-runner-only.ps1` updates the package root
  `OpenModulePlatform.Bootstrapper.exe` in an existing package, and refreshes the
  legacy `tools/OpenModulePlatform.Bootstrapper` executable and archive when
  they are still present. Use this for private developer installer packages when
  installer code changed but the package object library should stay
  generated/ignored.
- `refresh-existing-hostagent-first-package.ps1` refreshes an existing package
  through a temporary runner so package-local legacy `configs` and host data are
  not deleted by a fresh one-profile package build.
- `package-hostagent-first-public.cmd` builds a neutral public sample package.
- `new-omp-artifact-package.ps1` wraps a deployable payload and optional
  runtime configuration files as a standard OMP artifact package object.
- `Restore-OmpArtifactPointers.ps1` restores artifact pointers from a HostAgent
  import receipt (`<archived package name>.receipt.json`). It reads the receipt
  and prints the whole plan first; it changes nothing without `-Apply`. With
  `-Apply` the old-artifact existence check and every restore run in one
  transaction that rolls back on any error. Only pointers that still hold the
  receipt's last new value are restored; a pointer that has moved again is left
  alone and listed, and several moves of one row restore the first old value
  when the current value equals the last new value. Restored rows stamp
  `UpdatedUtc`, disabled old artifacts are named, and null is restored where
  the column allows it. Table and column names come from a fixed list in the
  script, values travel as SQL parameters, and unknown tables or receipt
  format versions are refused. Disable the newer artifact first, or the next
  import moves the pointer forward again; schema and data are not restored. The
  script runs in Windows PowerShell 5.1 as well as pwsh.
- `install-hostagent-manual.ps1` is a recovery tool for manually installing a
  versioned HostAgent service from a published folder, payload zip, artifact
  package, or universal package when automatic HostAgent self-upgrade cannot be
  trusted. It copies existing production settings and credential-store data,
  installs the service in normal runtime mode, and disables self-upgrade by
  default. Without `-SettingsSourcePath`, settings come from the folder of the
  version being installed, then from the folder of the running HostAgent service,
  then from the only remaining version folder. With several version folders and no
  running service, `-SettingsSourcePath` is required. A package whose artifact name
  states another version than `-Version` is rejected. If the installation or the
  requested start fails, the previous folder is restored and the HostAgent services
  that were running are started again. On both creation and reconfiguration, it
  uses delayed automatic
  startup for custom accounts and immediate automatic startup for built-in
  accounts. Pass `-NoDelayedAutoStartForCustomAccounts` for immediate automatic
  startup with a custom account. Delayed startup gives the machine more time to
  reach the domain at boot. SCM does not retry a failed start (event 7000), and
  service recovery actions apply only after the service has started. The script
  excludes Sentinel from service enumeration and account-reference selection.
  Disabling other HostAgent services leaves Sentinel running and enabled.
- `hostagent-first.config.sample.psd1` is the neutral package-build config.
  Copy it to `hostagent-first.local.psd1` for local source-package experiments
  that should not be committed.

The standard installer and HostAgent expose
`UseDelayedAutoStartForCustomAccounts` for the same policy. The standalone
Sentinel installer exposes `StartHostAgentAfterFailedStart` and `StartAttempts`.
Sentinel logs attempts as Application event 110 and recovery as 111. When it
cannot read the Windows boot time it logs Warning event 11 instead and skips
start recovery, so 110/111 will not appear. For
Sentinel SCM event 7023, exit code 100 identifies the intentional alarm after
HostAgent remains down, even when Windows displays unrelated Win32 message
text. [HostAgent startup and Sentinel configuration](../../docs/HOST_AGENT_FIRST_INSTALL.md#windows-service-startup)

The current package layout keeps shared portable objects in:

```text
data/global/module-definitions
data/global/artifacts
data/global/host-configs
data/global/config-overlays
data/global/widgets
data/global/widget-data
```

Generated host-specific bootstrap helper files belong under the matching host
profile:

```text
data/hosts/<config-file-name-without-extension>/sql
data/hosts/<config-file-name-without-extension>/artifacts
data/hosts/<config-file-name-without-extension>/files
```

Private universal installer repositories should keep canonical host input in
`hosts/<profile>/bootstrap.json` beside the generated package, with optional
`package.psd1`, `sql`, `host-configs`, and `config-overlays` under the same
profile folder. Older packages may still keep bootstrap JSON files in
package-local `configs`.

The selected bootstrap JSON decides which global artifact packages should be
installed immediately and which host-specific SQL files should run for the
selected machine. There is no separate `initial`/`available` folder split in
the package; everything in `data/global` is the package library. Host-specific
runtime differences should be expressed as host configuration and config overlay
objects, not as duplicated module or artifact packages.

When a bootstrap config references `artifacts/<package>.zip`, the bootstrapper
checks the selected host folder (`data/hosts/<config-name>`) first, then
`data/profiles/<config-name>`, and then falls back to `data/global`. Use
host-local artifacts only for bootstrap repair scenarios; normal runtime
configuration belongs in config overlays.

Older `*-omp-suite*` scripts are retained outside this public repository. Do not
use them for new local, test, production, or customer installs.

Do not point `package-hostagent-first.ps1 -OutputRoot` at an existing universal
package that contains multiple host configs. Build into a separate output folder
for a new package, or use `refresh-existing-hostagent-first-package.ps1` when
the intention is to update a package in place.

Private developer installer repositories can keep the package intentionally
minimal in Git: the package root `OpenModulePlatform.Bootstrapper.exe` plus
host profiles outside generated package content. The package object library
folders (`data`, `payload`, `sql`, `tools`) can be ignored and regenerated from
developer source roots by the installer's package sync action before
install/upgrade. For that model, commit runner-only updates with
`update-installer-runner-only.ps1`, then let each developer machine regenerate
the ignored package contents locally. If an older package still has
`tools/OpenModulePlatform.Bootstrapper`, the runner-only script refreshes that
entry point and its archive too so helper scripts and the GUI use the same
installer code. The sync action updates the running installer's in-memory
artifact targets for the current install/upgrade action, but it does not rewrite
tracked host config files.

See `docs/HOST_AGENT_FIRST_INSTALL.md` and
`docs/PORTABLE_DEPLOYMENT_OBJECTS.md` for the full model.
