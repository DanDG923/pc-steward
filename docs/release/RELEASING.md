# Releasing a new version

`scripts/Start-PCStewardRelease.ps1` runs the whole release from the owner's PC: the version pull request, the release payload build, the draft release, and signing and publishing. It runs the same reviewed steps as before ([ADR-032](../adr/ADR-032-IN-APP-SELF-UPDATE-FROM-GITHUB-RELEASES.md) revision 2 §12, ADR-034 §5) in order, waits for each one and checks its result before the next. It never signs anything itself.

## Before the first run

- **Windows PowerShell 5.1**, not elevated, in this repository (any branch; it uses separate checkouts and leaves yours alone).
- **The GitHub CLI**, signed in as the owner (`gh auth status`). The script uses it to open and merge the version pull request and to start the two release workflows.
- **This repository's commit email** must be the GitHub noreply address (`git config user.email`), or GitHub refuses the push (GH007).
- **The release token** for `Publish-PCStewardRelease.ps1` (fine-grained, this repository only). It asks for it once and keeps it encrypted, as before. The gh sign-in is never passed to it.
- **The YubiKey**, for its PIN and a touch per signature.

## Run it

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\Start-PCStewardRelease.ps1 -Version 0.1.21 -Notes "Carries the council scan fixes (#175)."
```

- `-Notes` is one paragraph for the STATUS entry and the version commit. It is needed only while `phase/4-beta` does not have the version yet.
- `-CheckOnly` reports where the release stands and changes nothing.
- It shows the version, the commit and the steps, and waits for you to type the version before it changes anything.

## What it does

1. **Version.** It opens a pull request into `phase/4-beta` that changes only `VersionPrefix` in `Directory.Build.props` and adds the STATUS entry. It waits for the required checks, then merges with a merge commit. This step is skipped when `phase/4-beta` already has the version.
2. **The release commit.** This is the merge of that version commit onto `phase/4-beta` as it was, read from local git. If anything else was merged in between, it stops.
3. **Release payload.** It starts `release-payload.yml` on `phase/4-beta` and waits. The run must have built exactly the release commit.
4. **Draft release.** It starts `publish-release.yml` for that run and waits. The draft `v<version>` must target the release commit.
5. **Sign and publish.** It runs that commit's own `Publish-PCStewardRelease.ps1` from a separate checkout of exactly that commit. That script makes all of its usual checks, signs with the YubiKey, uploads, and publishes the immutable release.

## If it stops

Fix what it names, then run the same command again. It carries on where it stopped:

- a version already on `phase/4-beta` is not changed again;
- an open version pull request is reused, but only if it is still exactly the version change: one commit on top of `phase/4-beta` that changes VersionPrefix and adds the STATUS entry at the top. Anything else is refused before merging;
- a green release payload run at the commit is reused;
- an existing draft at the commit is reused, along with the run it names.

It never deletes a release, tag or branch. A draft at the wrong commit, or a leftover `release/<version>` branch with no pull request, is yours to delete on GitHub.

Each attempt signs into its own new `release-<version>-<time>` folder under `%LOCALAPPDATA%\PCSteward-Release`, or under `-WorkRoot` if you give one. So running the same command again never meets a folder left by a failed attempt. The signed files stay there, and so does the checkout of a failed attempt.

After a successful attempt the script removes its temporary checkouts. OneDrive marks the folders of git's record of a checkout (under `.git\worktrees`) read-only, and git cannot delete those, so the script clears that flag on the record's folders and lets `git worktree prune` finish. If anything is still left, it only warns: the release is already published.

## A signed test build from `v3/ce-plus` (VM tests only)

Owner decision 2026-12-09 (ADR-037 amendment 1 item 4): the settings fixes run only from the installed, signed PC Steward, so the VM run needs a signed MSI of the V3 branch. On `v3/ce-plus` only, `release-payload.yml` and `New-PCStewardRelease.ps1` also accept that branch. Its version ends in `-ce-plus-test`. Publishing still accepts `phase/4-beta` only (`Publish-PCStewardRelease.ps1`, `publish-release.yml`, and the app's own release check), so such a build can be signed but never published or offered as an update.

**One command.** In Windows PowerShell 5.1 (not elevated), in your pc-steward folder, with gh signed in and the YubiKey to hand, paste:

```powershell
git fetch -q origin v3/ce-plus; git show origin/v3/ce-plus:scripts/Start-PCStewardV3TestBuild.ps1 | Set-Content -Encoding Ascii $env:TEMP\v3-test-build.ps1; powershell.exe -NoProfile -ExecutionPolicy Bypass -File $env:TEMP\v3-test-build.ps1
```

This takes the script from GitHub without pulling: your folder's branch and files stay as they are, and the script works in separate checkouts. The only thing to do by hand is the YubiKey PIN and a touch per signature.

If `v3/ce-plus` can't build test MSIs yet, it needs `-PullRequest <number>` naming your pull request that lets it. It merges only a pull request you opened from a branch of this repository (never a fork, since the repository is public), waits for its checks and merges exactly the commit it checked, into `v3/ce-plus` only. `v3/ce-plus` can build test MSIs since #196, so `-PullRequest` is no longer needed. Then it starts the payload build on `v3/ce-plus` (or reuses a green one at the same commit), waits, downloads the payload and checks its SHA-256, and runs that commit's own `New-PCStewardRelease.ps1` from a separate checkout. It prints where the signed MSI is. `-CheckOnly` reports what it would do and changes nothing. It never publishes, pushes, tags, pulls or deletes anything.

The same steps by hand:

1. On GitHub, open **Actions > Release payload > Run workflow** and choose branch `v3/ce-plus`. Wait for it to finish green. Download its `pc-steward-release-payload` artefact and note the run number in the run's address.
2. In Windows PowerShell 5.1, not elevated, in a clone checked out at exactly that run's commit (`git checkout <commit>`):
   ```powershell
   powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\New-PCStewardRelease.ps1 -PayloadZip <downloaded zip> -RunId <run number> -OutputRoot <a new folder>
   ```
   It checks the run and the payload, then asks for the YubiKey PIN and a touch per signature. It prints `PASS: signed PC Steward 0.1.22-ce-plus-test MSI at …`. Nothing is uploaded.
3. Don't run `Start-PCStewardRelease.ps1` or `Publish-PCStewardRelease.ps1` for it. Copy the MSI into the test VM only, and install it there (`msiexec /i <msi>`, or double-click it). Don't install it on a PC you use.
