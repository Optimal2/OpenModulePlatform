# Code signing with Azure Trusted Signing

Official releases sign every first-party `.exe`/`.dll` with
[Azure Trusted Signing](https://learn.microsoft.com/azure/trusted-signing/)
before the binaries are zipped into artifact packages. Signed binaries carry a
platform-vendor signature with an RFC 3161 timestamp, are trusted by SmartScreen
and Smart App Control, and remain valid after certificate rotation.

Component signing is off by default, even with a Trusted Signing configuration
present. Enable it explicitly when building a release.

## One-time Azure setup (operator steps)

1. **Azure subscription** — use or create a subscription owned by the platform vendor.
2. **Create the Trusted Signing account** — Azure Portal → *Trusted Signing
   Accounts* → *Create*. Pick a nearby region and a SKU whose current price and
   signing quota fit the expected release volume; verify both in Azure because
   they can change independently of OMP.
3. **Identity validation** — in the Trusted Signing account, create a new
   *Identity validation* of type *Public*. Enter the platform vendor's legal name,
   organisation number, and a verifiable company email. Validation typically
   completes within a few days; respond promptly if the validation team emails.
4. **Certificate profile** — once validation is complete, create a
   *Certificate profile* of type *Public Trust* bound to the validated
   identity. The profile name goes into the config below.
5. **Grant the signer role** — on the Trusted Signing account, assign the role
   `Trusted Signing Certificate Profile Signer` to whoever signs:
   - your own user account for interactive signing (`az login`), and/or
   - a service principal (app registration) for unattended/CI signing; set
     `AZURE_TENANT_ID`, `AZURE_CLIENT_ID`, `AZURE_CLIENT_SECRET` in the build
     environment.
6. **No tooling install is required** on the build machine: both
   `signtool.exe` (from the Microsoft.Windows.SDK.BuildTools package) and the
   Trusted Signing client library are downloaded from NuGet automatically on
   first use and cached locally.

## Enable signing in the packaging pipeline

Copy `scripts/deployment/trusted-signing.sample.json` to
`scripts/deployment/trusted-signing.json` (git-ignored) and fill in your
values:

```json
{
  "Endpoint": "https://<account-region>.codesigning.azure.net",
  "CodeSigningAccountName": "<your Trusted Signing account name>",
  "CertificateProfileName": "<your certificate profile name>",
  "ExpectedSignerSubject": "<optional: exact signer certificate Subject>"
}
```

`ExpectedSignerSubject` is optional. When it is absent, a release run learns
the signer once by signing one synthetic probe binary at the start of the run
(see [The expected signer](#the-expected-signer) below). The sample value above
is a placeholder: replace it with the real Subject or remove the key.

Use the endpoint shown on the signing account overview. The endpoint host must
match the account region. For example, an account in North Europe uses
`https://neu.codesigning.azure.net`; requests sent to another region's endpoint,
such as `https://weu.codesigning.azure.net`, fail.

Use the release switch on the surface that builds your package.

- **Bootstrapper CLI** accepts `--release-signing` with
  `--refresh-and-stage-package` and `--sync-package-objects`.
- **Bootstrapper GUI** has one **Release signing** checkbox for **Refresh +
  stage global package** and **Sync package objects**.
- **PowerShell** accepts `-ReleaseSigning` on
  `scripts/deployment/package-hostagent-first.ps1` and
  `scripts/deployment/Invoke-OmpInstallerRefresh.ps1`. The latter runs
  `--sync-package-objects --release-signing` against the existing installer
  package. Add `-Apply` to apply the synced release after verification succeeds.

Set `OMP_TRUSTED_SIGNING_CONFIG` to use a configuration outside the source
checkout, or pass `-CodeSigningConfigPath` to `package-hostagent-first.ps1`.
With the switch off, each component build prints one line stating that release
signing was not requested. The installer runner keeps its existing
configuration-gated signing, but it signs only the runner executable itself
(`OpenModulePlatform.Bootstrapper.exe`): the rest of the multi-file
Bootstrapper publish closure is never signed unless the release switch is on,
and external overlay patterns are disabled for this call so overlay-named
binaries cannot be signed without the release switch either.
With the switch on, the whole runner folder is signed and the resulting
package is verified like a component archive. Reusing an archive preserves its
existing signatures.

With the switch on, missing or unusable configuration, a signing tool or
authentication failure, or a payload signature that is not `Valid` fails the
operation. The Bootstrapper rebuilds unsigned archives when a source project
is available and refuses to ship any unverified archive. It verifies all
selected artifact ZIPs before creating the universal package. Fast mode
continues to apply to non-artifact objects.

`--refresh-and-stage-package --release-signing --skip-refresh` is refused
with a clear message: the release identity gate and the component signing run
inside the refresh, so skipping it would stage content the release never
gated or signed. The GUI has no skip control on its release path. A release
also refuses artifact packages selected for the release that no configured
source component backs: the version gate only evaluates planned
(source-backed) packages, so such files would be signature-verified at build
time but never version-gated. Only the latest version per
module/app/package/target slot is judged, mirroring the universal package
build's latest-only selection; older library versions are never written and
are ignored. Add the owning source repository to the developer sources or
remove the file, then run the release again.

## The expected signer

A `Valid` signature alone does not prove a binary is ours: a first-party
binary signed by someone else still reports `Valid`. Release mode therefore
pins the expected signer once per run and compares the signer certificate
Subject (exact string) on every sign and verify step:

- If the configuration carries an `ExpectedSignerSubject` string, it is used.
- Otherwise the release signs one tiny synthetic first-party probe binary in
  a scratch folder at the start of the run (one signature) and takes the
  signer certificate Subject from the fresh signature. Besides learning the
  signer, the probe fails fast on a missing Azure login before anything is
  built. The probe prints the Subject on a single
  `EXPECTED_SIGNER_SUBJECT=<subject>` marker line; callers take exactly that
  line (download progress and build output around it are ignored) and fail
  closed when it is absent or duplicated.

The comparison uses the Subject, not the certificate thumbprint: Trusted
Signing certificates are short-lived and rotate. A `Valid` binary whose
Subject differs is treated as a failure, never skipped or re-signed: Sign
mode refuses the release and names the file with both the expected and the
actual Subject, because a foreign-signed first-party binary is a red flag to
investigate before releasing. Already-signed binaries whose Subject matches
are skipped without spending another signature. Without the switch none of
this runs and no probe signature is spent.

The check also covers renamed binaries: a file whose first two bytes are
`MZ` (a portable executable) and whose base name matches a first-party
pattern stem is verified regardless of its file extension, but only when an
expected signer is pinned — which every release verification does.

Sign something manually (for example a hotfix binary):

```powershell
.\scripts\deployment\sign-artifacts.ps1 -Path <publish-folder>
```

Authentication uses `DefaultAzureCredential`: run `az login` first for
interactive use, or set the `AZURE_*` service principal variables.

## Release identity

An artifact's identity is its app key, version, package type and target name,
together with the SHA-256 of its payload tree. Signing changes the binary bytes
and adds a unique RFC 3161 timestamp. A signed build therefore has a different
content hash from an unsigned build of the same commit, and two separate signing
operations also differ from each other.

The HostAgent import refuses changed content under an unchanged version. Release
signing does not weaken that identity check. Before spending the first
component signature (the signer probe, when needed, has already used one), the
Bootstrapper release route checks every component against the registered
`omp.Artifacts` identity. If a component that must be rebuilt and
signed already has its version registered, the entire release is refused and all
blocked components are listed. An unreadable registered state also fails the
release closed. Bump each affected version with the canonical command shown in
the refusal:

```powershell
.\scripts\omp\bump-version.ps1 -ComponentKey <component-key>
```

When every component is blocked, `.\scripts\omp\bump-version.ps1 -AllComponents`
is the equivalent repository-wide bump. A reused archive whose first-party
payload signatures are all `Valid` may keep the same version only when its
payload hash equals the registered hash, which makes it an identical-content
re-import rather than changed content.

A node that never imported the unsigned version can import the signed artifact
with that same version cleanly. The `package-hostagent-first.ps1` fresh-install
route has no target database to check and is intended for such nodes. On a node
that already imported the unsigned version, bump the component before building
the signed package; the HostAgent same-version content refusal still applies.

A full universal release measured 272 first-party signatures on 2026-12-15,
plus one signer-probe signature at the start of the run, for 273 in total. A
release that must bump and rebuild everything therefore also re-signs
everything. At 5,000 signatures per month, that is approximately 18 full
releases.

## What gets signed

The signing and verification steps use the same first-party filename patterns
in `sign-artifacts.ps1`. The defaults cover OpenModulePlatform.* and ODVGateway.*
binaries. Binaries of modules built in other
repositories are added per machine, either with `-AdditionalIncludePattern
'ExampleModule.*.dll','ExampleModule.*.exe'` or through the
`codeSigning.includePatterns` array in the optional, gitignored
`omp-components.external.json` overlay in the repository root (see
[OMP_COMPONENT_MANIFEST.md](OMP_COMPONENT_MANIFEST.md#code-signing-section)).
An overlay that exists without `codeSigning.includePatterns` entries produces a
warning, or an error with `-Strict`.
Microsoft and other third-party dependencies are outside the include patterns.
First-party binaries with a `Valid` signature from the expected signer are
reused; a `Valid` signature from any other signer fails the release (see
[The expected signer](#the-expected-signer)). Each copy of a DLL in
a different component costs a signature when signed, even if those copies
started with identical bytes. See [Release identity](#release-identity) for the
measured full-release volume and the version-bump rule.

## Verifying a release

```powershell
Get-AuthenticodeSignature <publish-folder>\OpenModulePlatform.HostAgent.WindowsService.exe
signtool verify /pa /v <publish-folder>\OpenModulePlatform.HostAgent.WindowsService.exe
```

A valid official release shows `Status: Valid` with a platform-vendor signer
certificate issued by Microsoft's public trust CA and a timestamp from
`timestamp.acs.microsoft.com`.

For an opt-in live proof using an existing Azure session, run
`scripts/deployment/Invoke-ReleaseSigningProof.ps1 -ConfigPath <path>` in
PowerShell 7. It uses two synthetic first-party binaries and a Microsoft-signed
DLL, checks switch-on, switch-off, and missing-configuration behavior, prints
the learned expected signer in the switch-on case, and uses at most three live
signatures (one probe, two binaries). The offline test suite does not run this
proof.
