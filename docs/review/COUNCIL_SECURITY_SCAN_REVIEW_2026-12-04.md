# Council review of the external security scan (2026-12-04)

**Target.** An external automated scan (static, offline) of revision `ebdc89e`. Its tree is identical to
`claude/panel-review-1126-fixes` at `560c560`, so every finding applies to the current code. The scan reported three
findings, all High with high confidence. The owner asked the council to review them.

**Verdict.** None of the three is High as written. One new same-user-to-administrator path **was** found while checking
finding 2 (SC-2b, Medium); it is not in the scan. Two owner decisions are needed (end of file). No code was changed.

| # | Scan finding | Scan rating | Council rating | Status |
|---|---|---|---|---|
| SC-1 | Machine-scope WinGet re-downloads unbound installer bytes after elevation | High | **Low** | The claimed same-user source swap is refuted; only the recorded S4 residual remains |
| SC-2a | Chocolatey route runs unbound Community package scripts as administrator | High | **Low** | Restates the owner-accepted trust in the official Community repository |
| SC-2b | *(new)* Chocolatey download follows the per-user proxy and trusts `CurrentUser\Root` | — | **Medium** | Confirmed by source reading; one hinge not tested live |
| SC-3 | Release staging can be swapped before release-key signing | High | **Low** (Astra: Medium) | Real gap in the signing script; downstream installs already reject a changed executable |

## How it was run

| Member | Settings | Round 1 | Round 2 |
|---|---|---|---|
| Claude Opus 5.5 (main agent) | high effort | Read the admission, helper stages and release scripts; read-only ACL check on the owner's PC | Settled SC-1 with the ACL evidence; wrote this file |
| Claude Fable 5.2 | high effort | Tried to refute SC-1 and SC-2; raised the SC-1 hinge and SC-2b | — |
| ChatGPT Astra 6.2 | high reasoning effort | Tried to refute SC-1 and SC-3 | Checked Fable's SC-1 hinge against WinGet `v1.29.380` |
| Gemini 4 Neon | high thought level | Tried to refute SC-2 and SC-3 | Checked Fable's SC-2b against Chocolatey 2.7.5 and NuGet.Client 3.5.0 |

Each finding had two independent reads by members who did not raise it. Fable 5.1 and Astra 6 were started first and
stopped before reporting, at the owner's request to use the newer versions; nothing from them is used.

**Limits.** Source and documentation reading only, plus read-only ACL, registry and certificate-store queries on the
owner's PC. No WinGet, Chocolatey, signing, installer or UAC action was run. No exploit was attempted.

## SC-1. Machine WinGet: checked download, then a fresh online upgrade — Low

**What is true.** Stage C hashes one download against the review and deletes it
(`WingetMachineHelperWork.cs:90-111`, `:183-190`). Stage D rechecks the client, the H7 settings allow-list and the HKLM
registration (`:115-126`, through `ObserveMachine`, which runs H4, H7 and H6 at `:212-213`). The final `upgrade` pins
ID, version, source, scope, architecture and installer type but carries no digest
(`WingetMachineReviewedArguments.cs:22-29`). The scan missed the H7 recheck.

**What is refuted: a same-user process cannot repoint `--source winget`.** All against `microsoft/winget-cli` `v1.29.380`:
- `source add`, `remove`, `reset` and `edit` all require administrator (`SourceCommand.cpp:120-125`, `:239-243`,
  `:280-293`, `:383`).
- The helper's WinGet runs unpackaged. Its `user_sources` is a plain user file, but it is a secure stream: if the file
  exists with no verification hash, loading the source list fails with `SPAPI_E_FILE_HASH_NOT_IN_CATALOG`; a wrong
  hash fails with `ERROR_DATA_CHECKSUM_ERROR`. Both checks run before YAML parsing and source-name precedence, elevated or
  not (`Settings.cpp:312-331`, `SourceList.cpp:143-172`).
- The hash lives under `%ProgramData%\Microsoft\WinGet\<SID>\settings\win\defaultState`. Fable noted that WinGet sets
  the ACL only when it writes, so the question was whether a standard user could create that chain first. On the
  owner's PC `C:\ProgramData\Microsoft` is owned by SYSTEM with a protected ACL (SYSTEM and Administrators full; Users and
  Everyone read and execute only), so a standard user cannot create `WinGet` under it. `WinGet` does not exist there
  today, and there is no `user_sources` file.
- `sources_metadata` holds only refresh timing and agreement state (`SourceList.cpp:215-235`). The cached index is a
  write-locked MSIX that must be Store-origin before it is opened (`PreIndexedPackageSourceFactory.cpp:729-763`); a
  same-user process can at most keep an older genuine index.

**What remains.** S4 as already recorded in the D4b design: Microsoft's own source could serve a different manifest for
the same ID and version between H7b and the upgrade. WinGet still checks that manifest's hash, and the desktop's
post-update check refuses anything but the reviewed version.

**Not verified.** That the `%ProgramData%\Microsoft` ACL above is the Windows default on every installation (it was
observed on one PC only).

**Documentation correction.** `PHASE_D4B_MACHINE_WINGET_UPDATE_DESIGN.md` §3 (source-data row) and S4 cite the packaged
branch (`Runtime.cpp:306-325`), but the helper runs WinGet unpackaged. The conclusion stands; the reasoning should read
"the unpackaged helper verifies the secure source stream against its ProgramData hash and validates the cached source
MSIX before opening its index", citing `Runtime.cpp:428-449`, `Settings.cpp:312-331` and
`PreIndexedPackageSourceFactory.cpp:729-763`. Not yet edited.

**Optional hardening (not required).** The helper could refuse when the verification folder chain exists and is not
owned by Administrators or SYSTEM. Running the held installer instead of re-downloading, as the scan proposes, is a much
larger change and is not needed for this residual.

## SC-2a. Chocolatey: unbound Community package scripts — Low

**What is true.** Package admission is compiled on for ripgrep only (`ChocolateyPackageUpdateAdmission.cs:25`, `:38`)
and composed in production (`App.xaml.cs:144-153`, `PCSteward.DeploymentCapability.txt`). The reviewed operation has no
package digest (`ReviewedUpdateOperation.cs:412-427`). Stage C runs only `list --exact` and `outdated`
(`NativeChocolateyHelperItem.cs:396-417`). The launch is a fresh `choco upgrade` from the Community URL
(`ChocolateyReviewedUpdateArguments.cs:23-25`). `--require-checksums` has nothing to check for ripgrep's embedded zip
(`TASK_50_G9_TARGET_CANDIDATES.md:14`). The live route passed a real update on 2026-11-11 (STATUS, G9-T4).

**Why Low.** The scan's attacker is the Community repository itself, which the owner accepted: "Chocolatey is fine as
long it uses the official community repo" (ADR-025). A review-time package digest would not help against a compromised
repository, which would serve the same bad package at review and at install. A same-user process cannot redirect
Chocolatey's config, sources, binary, HTTP cache or environment: the profile check covers `ProgramData\chocolatey` and
`ChocolateyHttpCache`, pins the 56 release files and `choco.exe`, requires the exact Community URL
(`ChocolateySourceResolution.cs:6-27`) and launches with a compiled 17-key environment
(`ChocolateyCompiledEnvironment.cs:26-38`). The remaining known same-user residuals are already owner-accepted (ADR-025
M1; Codex scan 2026-11-12). SC-2b below is the exception the council found.

**Not verified.** Whether Chocolatey 2.7.5 or its NuGet fork reads per-user files through `APPDATA`, `LOCALAPPDATA` or
`USERPROFILE`, which the compiled environment passes through (Gemini, round 1).

**Records gap found on the way.** ADR-025 limits the M1 acceptance to "the owner-only test deployment", which ADR-034 has
since removed, and AGENTS.md still says WinGet is the only actionable provider in the core MVP. Admission is on in the
0.1.20 MSI. The owner did approve real Chocolatey package updates (2026-11-06, recorded in
`ChocolateyPackageUpdateAdmission.cs`) and ran one (STATUS, 2026-11-11), and releases are still for the owner only
(`ADR-034-*.md:128`), so the audience has not changed. But no extension of the acceptance from the test deployment to MSI
releases was found in ADR-025, ADR-034, `TASK_50_CHOCOLATEY_PACKAGE_CONFIRM_ADDENDUM.md` or STATUS. See owner decision D1.

## SC-2b. Chocolatey's download follows the per-user proxy and trusts `CurrentUser\Root` — Medium (new)

Raised by Fable; confirmed by Gemini against `chocolatey/choco` 2.7.5 and `chocolatey/NuGet.Client` 3.5.0.

- With no proxy in `chocolatey.config` and no proxy variables (the compiled environment has none), Chocolatey calls
  `ProxyCache.Override(null)` (`NugetCommon.cs:154-179`). NuGet then uses `WebRequest.DefaultWebProxy` /
  `GetSystemWebProxy()` (`ProxyCache.cs:59-83`, `:213-252`). On .NET Framework 4.8 that reads the **per-user** WinINET
  settings under `HKCU\Software\Microsoft\Windows\CurrentVersion\Internet Settings` (proxy, PAC URL, WPAD), which a
  same-user process can write. `bypassProxy` on a source is read but never used (`NugetCommon.cs:190`, `:213-217`), and
  choco has no `--proxy-bypass` switch.
- The elevated `choco.exe` runs as the same user, so certificate chain building includes `CurrentUser\Root`. Chocolatey
  pins nothing (`HttpsSecurity.cs:48-71`).
- PC Steward fingerprints the config's proxy fields but refuses nothing (`ChocolateyCommonProfileFingerprint.cs:51-63`)
  and never reads the HKCU proxy settings or `CurrentUser\Root`. Its own GitHub client treats exactly this attack as real
  and defends against it (`ADR-032-IN-APP-SELF-UPDATE-FROM-GITHUB-RELEASES.md:117-118`; `HelperGitHubConfirmation.cs:104-160`).

**The hinge.** Proxy steering alone fails against HTTPS. The attacker also needs a root it controls in `CurrentUser\Root`.
Adding one through CryptoAPI shows a Windows security prompt; writing the registry store directly is blocked
(`ProtectedRoots`). Whether a same-user program can click that prompt was not tested. A user-trusted developer or proxy CA
whose key the user holds would also do. On the owner's PC the user's own root store
(`HKCU\Software\Microsoft\SystemCertificates\Root\Certificates`) is empty today (checked by Gemini and the main agent).

**Result if it works.** A forged `ripgrep.<v>.nupkg` whose script runs as administrator after the owner approves the
genuine prompt. Medium: it needs same-user code plus a trusted user root; High if such a root is already present.

**Fix options.**
1. Turn package admission off (`OwnerApproved = false`), one reviewed commit; this also closes D1.
2. If the route stays: the elevated helper downloads the exact `.nupkg` itself with no proxy and machine roots only, as
   `HelperGitHubConfirmation` does, into an administrator-only folder, then runs `choco` with `--source` set to that
   folder. This also lets review bind the package SHA-256.
3. Interim only: force a dummy explicit proxy with a bypass-everything list so NuGet never reads the HKCU proxy, and
   refuse when `CurrentUser\Root` is not empty. Gemini proposed it; it has not been checked by a second member.

## SC-3. Release signing reads files by path from a same-user-writable folder — Low (Astra: Medium)

**What is true.** `New-PCStewardRelease.ps1` authenticates the CI archive and candidate (`:60-117`), copies the payload
into an owner-writable folder and signs each executable by path (`:139-143`; `PCStewardReleaseSigning.ps1:86-102`).
The manifest describes the signed bytes, the MSI table comparison masks the signed files' size and hash
(`PCStewardMsiTables.ps1:105-124`), and the publisher checks the MSI against the signer's own digest
(`Publish-PCStewardRelease.ps1:203-234`). Nothing compares the two signed executables with the CI build before
publication. A same-user process could swap a file during the YubiKey session and get it signed without the PIN.

**Why not High.**
- The in-app self-updater extracts the MSI into an administrator-only folder and compares each executable's unsigned
  image with the GitHub-confirmed CI build **before** installing (`SelfUpdateSession.cs:298-359`,
  `SelfUpdateInstallPolicy.cs:178-194`, `ReleaseImageComparison.cs:24-43`).
- The first-install script runs the same comparison **after** installing and removes the install on mismatch
  (`Install-PCStewardRelease.ps1:310-322`, `:339-351`).
- A same-user attacker on the signing PC can already inject into the owner's PowerShell during the PIN-and-touch window
  and decrypt the DPAPI GitHub token, so file handles cannot fully protect the session. The weakness was recorded as H1 in
  `ADR_034_SIGNED_INSTALLER_SECURITY_REVIEW.md`. Under the owner's 2026-11-12 rule this needs a compromised PC.
- Astra rated it Medium because a published MSI run directly with `msiexec` or from Explorer gets neither check, and a
  signature once issued stays valid. The main agent settled on Low without a further round, because both members agree on
  the facts and the fix, and releases are for the owner only (`ADR-034-*.md:128`), who installs through the checked paths.

**Fix (cheap, recommended).** Immediately after each signature, run the existing `AssertSignedImage`
(`OwnerOnlyPayloadIntegrity.ps1:223-228`) on both signed executables against `candidate\payload`, and delete the output on
mismatch, before the manifest, MSI or upload. About ten lines. It stops a disk swap from reaching a release; it cannot stop
in-process injection.

## Fixes made (2026-12-04, owner: "Implement fixes as recommended")

Branch `claude/council-scan-fixes`.
- **D1 → (a).** `ChocolateyPackageUpdateAdmission.OwnerApproved = false`. No Chocolatey package review is prepared or
  offered; the client self-update route is a separate admission and is unchanged. While it is off, a Chocolatey match on
  Updates and in app details says "PC Steward doesn't run Chocolatey updates in this version. Update it with Chocolatey."
  instead of "can't tell how this app was installed" (`CantUpdateReasons.ChocolateyUpdatesOff`). The helper's
  route and capability statement are unchanged, so turning it back on stays one reviewed commit, after fix 2.
- **D2.** `New-PCStewardRelease.ps1` reads both executables' unsigned images from the candidate, bound to the authenticated
  candidate manifest (`Read-OwnerOnlyCandidateManifest` with the record's `manifestSha256`), and passes them as
  `-ApprovedImages`. `Invoke-PCStewardReleaseSigning` runs `AssertSignedImage` straight after each signature and again after
  the MSI is built; on any failure the release script deletes the signed payload and the MSI. The CI MSI job does not pass
  `-ApprovedImages` and is unchanged.
- **SC-1.** The D4b design's source-data row and S4 are corrected. The optional folder-owner check was not added.
- **Tests.** `ReleaseSigningScriptTests` (Windows PowerShell 5.1): a matching signed image passes; a one-byte-changed
  executable is refused straight after its signature and no MSI is written; an approval naming only one executable signs
  nothing. `ReleaseKeyScriptBoundaryTests` pins the order (check before the manifest, again after the MSI) and that the
  release script passes the images. The Chocolatey presentation tests now hold for either admission value.
- **Limit.** The image check stops a file swapped on disk; it cannot stop code injected into the owner's PowerShell
  during signing.

## Owner decisions (as raised; both taken above)

- **D1 (SC-2b, and the SC-2a records gap).** SC-2b is a live same-user-to-administrator path on the only admitted
  Chocolatey package. Choose: (a) turn package admission off until fix 2 is built (the main agent's recommendation;
  it also resolves the records gap), or (b) keep it, record that the ADR-025 acceptance covers owner-only MSI releases,
  and build fix 2 (Gemini's preferred fix if the route stays). The interim fix 3 is not recommended until a second
  member has checked it.
- **D2 (SC-3).** Add the post-signature `AssertSignedImage` check to the release script.

Not decisions, but follow-ups: correct the D4b design citation (SC-1); optionally add the verification-folder owner check
(SC-1).
