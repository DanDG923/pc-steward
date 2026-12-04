# Dependency servicing for 0.1.22 (2026-12-04)

Base: `phase/4-beta` at `3699356` (release 0.1.21). Requirements: `NFR-MNT-01`, `NFR-MNT-05`, `NFR-REL-01–05`. This change follows the [Task 53A](TASK_53A_DEPENDENCY_SERVICING.md) model.

The owner asked: "Might also well look at version bumps and if they can be done at the same time too." Four read-only subagents each assessed one open Dependabot pull request (#171 to #174), using its CI logs, the packages themselves and the upstream release notes.

## Owner decisions (2026-12-04)

- **Bumps:** ship the MSTest and SQLite updates together in one servicing pull request for 0.1.22. Close #173 and #174.
- **SQLite engine:** pin the native SQLite engine at 3.54.1, so it moves forward rather than back.
- **Windows App SDK:** Dependabot skips its major versions until the 2.x move has its own servicing task.

## Package delta

`Directory.Packages.props`:

| Package | Before | After | Ships in the app |
|---|---|---|---|
| Microsoft.NET.Test.Sdk | 18.11.0 | 18.12.0 | No (tests only) |
| MSTest.TestAdapter / TestFramework | 4.5.2 | 4.5.3 | No (tests only) |
| Microsoft.Data.Sqlite (and .Core) | 10.0.14 | 11.0.0 | Yes |
| SQLitePCLRaw.bundle_e_sqlite3 / core / provider.e_sqlite3 | 2.1.13 | 3.0.5 | Yes |
| SQLitePCLRaw.config.e_sqlite3 | — | 3.0.5 (new; now carries `batteries_v2`) | Yes |
| SQLitePCLRaw.lib.e_sqlite3 | 2.1.14 (pinned) | removed (3.x no longer uses it) | — |
| SQLite (SourceGear's native `e_sqlite3`) | — (was inside lib.e_sqlite3: engine 3.54.0) | **3.54.1, pinned** | Yes |

**Why SQLite is pinned.** Microsoft.Data.Sqlite 11.0.0 brings SQLitePCLRaw 3.0.5, which resolves the `SQLite` package to 3.53.4. That engine is older than the 3.54.0 that 0.1.21 ships. With the 3.54.1 pin, the owner's existing database is never opened by an older engine. The published payload's `e_sqlite3.dll` (2,009,088 bytes) carries source id `2026-10-16 14:45:20 555e07ef33f69a0957d2` and version 3.54.1.

**Compatibility.** Microsoft.Data.Sqlite 11 targets net10.0 only, and drops .NET Framework and some bundles (sqlcipher, winsqlite3), none of which PC Steward uses. SQLitePCLRaw's v3 notes say bundle_e_sqlite3 users should "Just Work". `PCSteward.Persistence.Sqlite` does not call Batteries itself. It turns pooling off, writes dates as formatted text, and reads them back as strings. There is no schema migration.

MSTest 4.5.3 and Test SDK 18.12.0 contain fixes only. (Not part of this change: MSTest 5.0 will remove `CollectionAssert` and `StringAssert`, so a future 5.x bump is a migration task.)

## Files changed

- `Directory.Packages.props`: the versions above. The dead `SQLitePCLRaw.lib.e_sqlite3` line is replaced by the `SQLite` 3.54.1 pin.
- `scripts/release-toolchain-pins.json`: the six old SQLite entries are replaced by seven new ones. Their SHA-512s come from the restored `.nupkg` files; the `SQLite` 3.54.1 hash matches the subagent's independent nuget.org download. No other entry changes. MSTest is not in the release projects, so it has no pins.
- `scripts/PCStewardThirdPartyNotices.ps1`: licence map entries.
  - Microsoft.Data.Sqlite: MIT.
  - SQLitePCLRaw: Apache-2.0. The copyright years come from each nuspec: 2014-2026 for bundle and config, 2014-2025 for core and provider.
  - The new `SQLite/3.54.1` entry uses its `LICENSE.txt` ("SQLite is Public Domain"), with copyright `Copyright 2014-2026 SourceGear, LLC`.
- `scripts/Test-PrivateBetaPackageEvidence.ps1`: "SQLite is Public Domain" is added to the approved file licences. The engine shipped before inside lib.e_sqlite3 and now comes as its own package, under the owner's approval of SQLite 3.54.1.
- `.github/dependabot.yml`:
  - `SQLite` joins the sqlite group.
  - Windows App SDK major versions are ignored.

## Not taken

- **#173, WinGet InProcCom 1.29.380 → 1.30.310.** Dependabot moved only InProcCom. ComInterop has no 1.30.310 on nuget.org, and `BothWinGetComPackagesShareOneExactStablePinThatThePackagingEvidenceFollows` requires the pair to match. Upstream also marks 1.30.310 as a release candidate. Revisit as a Task 54B-style change once both packages reach 1.30.x stable. Closed.
- **#174, Windows App SDK 1.8 → 2.7.** The app would then need the Windows App Runtime 2.x (`Microsoft.WindowsAppRuntime.2`, 2.7.0.0 or later). Nothing in the installer, self-updater or release scripts checks for it or installs it. Without it the app stops at start-up, so an in-app update could install a build that cannot start. Closed. Microsoft lists 1.8's end of servicing as 24 September 2026, so the 2.x move is due as its own servicing task. It needs:
  - an owner decision on the exact package set and the runtime prerequisite;
  - regenerated pins and licence map, including a new WebView2;
  - a measured payload;
  - a runtime check in the release gate;
  - a framework-dependent launch on the owner's PC.

  The [V2 servicing proposal](V2_DEPENDENCY_SERVICING_PROPOSAL.md) already lists it as a deferred candidate.

## Evidence

- **Local** (SDK 10.0.404; CI uses the pinned 10.0.403):
  - restore of the three release projects;
  - `New-PrivateBetaPackage.ps1` and `Test-PrivateBetaPackageEvidence.ps1` (the `package-licence-map` job) both pass;
  - build and full test suite: see STATUS.
- **CI's pinned-toolchain check** is the authority for the pin file. It runs on the pull request.
- **Dependabot CI history:** the "Only a local fixed NTFS volume is supported" failures on #171 and #173 were runner-environment failures on 2026-12-01, not caused by the bumps. Jobs on the same runner image passed then and on 2026-12-04.
