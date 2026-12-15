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
  "CertificateProfileName": "<your certificate profile name>"
}
```

Use the endpoint shown on the signing account overview. The endpoint host must
match the account region.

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
signing was not requested. The installer runner and Bootstrapper keep their
existing configuration-gated signing. Reusing an archive preserves its existing
signatures.

With the switch on, missing or unusable configuration, a signing tool or
authentication failure, or a payload signature that is not `Valid` fails the
operation. The Bootstrapper rebuilds unsigned archives when a source project
is available and refuses to ship any unverified archive. It verifies all
selected artifact ZIPs before creating the universal package, including with
`--skip-refresh`. Fast mode continues to apply to non-artifact objects.

Sign something manually (for example a hotfix binary):

```powershell
.\scripts\deployment\sign-artifacts.ps1 -Path <publish-folder>
```

Authentication uses `DefaultAzureCredential`: run `az login` first for
interactive use, or set the `AZURE_*` service principal variables.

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
First-party binaries with a `Valid` signature are reused. A full universal
package measured 272 first-party binaries, which costs 272 signatures when
all are unsigned. At 5,000 signatures per month, the Basic tier covers about
18 such release builds per month. Each copy of a DLL in a different component
costs a signature when signed, even if those copies started with identical bytes.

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
DLL, checks switch-on, switch-off, and missing-configuration behavior, and uses
at most two live signatures. The offline test suite does not run this proof.
