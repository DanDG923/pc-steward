# PC Steward V3 — Cyber Essentials Plus readiness

**Planning status:** Owner-approved plan, 2026-12-08. V3 is developed on the long-lived `v3/ce-plus` branch, cut from `phase/4-beta` (0.1.22). V2 keeps releasing from `phase/4-beta`, and V2 fixes can be merged into `v3/ce-plus`. Decision record: [ADR-036](../adr/ADR-036-CYBER-ESSENTIALS-READINESS.md).

## Objective

Help a UK organisation prepare a Windows 11 PC for Cyber Essentials and Cyber Essentials Plus (CE+): **prove** where the PC stands against the five technical controls, and **remediate** what fails. The scheme's current baseline is the NCSC *Requirements for IT Infrastructure* v3.3 with IASME's Danzell question set (from April 2026). Under it, missing high-risk or critical updates beyond 14 days is an automatic fail, and a CE+ assessor who finds unpatched devices has to test extra ones as well.

## Owner decisions (2026-12-08)

- Scope: a pilot on the owner's own PC, possibly a public UK tool later. One PC; supporting more than one PC comes after the pilot.
- Purpose: prove compliance **and** remediate findings.
- Controls: all five (firewalls, secure configuration, security update management, user access control, malware protection).
- No certificate or assessment date yet.
- Constraints: local-first, account-free; WinGet stays the update route.

## Plan

| Step | Deliverable | Requirements |
|---|---|---|
| 1 | Read-only readiness check: a Cyber Essentials page that checks this PC against the five controls, with a plain finding and how to fix it in Windows | `FR-CE-01`, `FR-CE-02`, `FR-CE-03` |
| 2 | The 14-day patch clock: when each update was first seen, days left, no severity treated as critical, out-of-support software flagged, links to the WinGet update, and a scheduled-check notice near the limit | `FR-CE-04` |
| 3 | Confirmed one-click fixes for settings findings through the existing elevated helper, re-checked afterwards; risky ones (such as removing the owner's admin rights) are guided only | `FR-CE-05` |
| 4 | Dated evidence report mapping every check and fix to its question-set control | `FR-CE-06` |

## Requirements

- **`FR-CE-01`** Readiness check. Reads this PC's settings, unelevated, with no network use and no change to any setting. It evaluates 17 checks across the five controls (15 in step 1; `FR-CE-07` adds Windows updates installed and `FR-CE-09` unlock PIN and password length). Each check is Pass, Fail, Review (PC Steward can't decide it from this PC, such as MFA on online services) or Unknown (couldn't be read). A setting that couldn't be read is never a pass.
- **`FR-CE-02`** Windows lifecycle. Each listed Windows 11 build has its end-of-security-updates date, by edition family: Home/Pro 24 months, Enterprise/Education 36 months. A build or edition that isn't listed, such as LTSC or Server, is Review and is never guessed. A version within 60 days of its end date is Review.
- **`FR-CE-03`** Self-check, not certification. The page says it is a self-check, that only a certification body certifies, and that Cyber Essentials covers every in-scope device and service. Step 1 saves no results.
- **`FR-CE-04`** 14-day update clock and end-of-support software (ADR-036 amendment 1).
  - Every saved update check records, for each package it offers an update for, when PC Steward first saw an update. If the previous saved check already offered one, the date is taken from that check. The date is kept while any update for the package stays waiting, so a newer release never resets it, and it is dropped when a check no longer offers an update. Clear source metadata removes the dates.
  - An update counts as waiting when the source's version is newer, or when it can't be compared and differs from the installed version.
  - WinGet gives no severity, and the scheme treats an update with no stated severity as critical, so every waiting update is held to 14 days. Past 14 days is Fail, and the app is named. Within the last 3 days is "due soon". Otherwise it is Review. The page lists the clock most urgent first and says the real deadline may be sooner, because PC Steward counts from when it first saw the update, not from its release.
  - A scheduled check's notification adds "N updates are past the 14-day Cyber Essentials limit" and "N updates reach the 14-day limit within 3 days". Past the limit makes the result "Attention required".
  - A compiled, dated end-of-support list (37 entries checked on 2026-12-08) is matched against the installed apps' names, and versions where the name has none. These include Flash, Silverlight, QuickTime, Java 6/7, Python 2.7/3.8/3.9/3.10, Node.js 16-25 (odd lines and 16/18/20), non-LTS Java 22/23/24/26, Office, Visio and Project 2010–2021 (including LTSC 2021), the Visual C++ 2005–2013 runtimes, and .NET Core 3.1 and .NET 5–9. An entry counts only once its date has passed. A match is Fail. Finding none is Review, because the list can't be complete.
- **`FR-CE-04a`** Release dates, held updates and untracked apps (owner and outside review, 2026-12-08). Changes `FR-CE-04` as follows:
  - Before the clock is read, PC Steward asks WinGet once for the release date of each waiting update's first-seen version: `winget show --id <id> --exact --version <version> --source winget --disable-interactivity`. WinGet's COM API has no release date. The ID and version must use only WinGet's own characters and are passed as separate arguments. The answer counts only if WinGet names the same package and version. At most 24 reads, 20 seconds each and 60 seconds in all, run outside the data lease. A date, or WinGet's answer that it has none, is saved in `ce_release_dates` per source, package and version (an additive table, not a numbered migration). A failed read is asked again next time. Only the `winget` source has dates.
  - The clock starts at the earlier of the release date (start of that day, UTC) and first seen. A date before 2000 or after first seen is ignored. A release date can only bring the deadline forward.
  - With no release date, first seen proves only that the update is at least that old. Past 14 days is still Fail. Otherwise it is "Confirm: age unknown" (Review, naming the apps), never "within 14 days". So every Microsoft Store and Chocolatey update is "age unknown" until it is installed or 14 days pass.
  - When no update is waiting but some installed apps have no update source, the check is Review (Confirm), never Pass, and names them. The report lists them under "Apps PC Steward can't check for updates".
  - A pin, ignore or skip never removes an update from the clock. The page and report say "Pinned by you. It still counts for Cyber Essentials." (or Ignored, Skipped).
  - The page and every report always show "Not checked against a vulnerability scan: Software update results come from WinGet and Chocolatey only and have not been checked against an independent vulnerability scan. An assessor's scan may find issues not shown here." The banner can't be closed.
- **`FR-CE-04b`** Fresh evidence for "no app updates waiting" (self-review after the Codex review of PR #196, 2026-12-09). Changes `FR-CE-04` as follows:
  - "No app updates waiting" passes only when the update sources checked successfully within 3 days, the same window as Windows Update's own search (`FR-CE-07`). The time used is the oldest last successful check among the sources with a result, live or saved, since each source's apps are only as current as its check. Saved results can be up to 30 days old.
  - An older check, or one whose time isn't known, is Review: "No app updates were waiting when PC Steward last checked, on <date>. That's more than 3 days ago, so an update released since may be missing." The fix is to check for updates and check again.
  - Waiting updates are judged as before: an overdue one fails however old the check is.
  - When every update source failed and none has a saved result, the check is Unknown ("not checked"), and apps whose source couldn't be checked count like apps with no update source (Codex review of PR #196, built in PR #198).
- **`FR-CE-07`** Windows updates are installed (owner spec, 2026-12-08). Read unelevated from the Windows Update Agent's COM objects, alongside the other reads with its own 45-second limit and its own single-threaded apartment thread:
  - when Windows Update last searched successfully (`LastSearchSuccessDate`);
  - the software updates its last search found not installed, from its local store only (`Online` false, so PC Steward never starts an online search). Hidden updates are included: the search names `IsHidden=0` and `IsHidden=1`, because hidden updates are otherwise left out. Optional (browse-only) updates and feature upgrades aren't counted. Each update is aged from its `LastDeploymentChangeTime`, its publish date on the server that deploys it (UTC);
  - the newest successful install of a Windows cumulative or security update in the update history, by title (not .NET);
  - deferral of quality updates (Group Policy, MDM or the older Settings value) and a managed update server (`UseWUServer` with `WUServer`), from the registry.
  - Rules, in order: any waiting update published more than 14 days ago is Fail, naming it, even while paused. Then each of these is Review (Confirm), never Pass: updates paused or turned off by policy; no successful search within 3 days ("Confirm: Windows Update has not checked recently"); a deferral or managed-server policy, named; a waiting update with no publish date; waiting updates all within 14 days; nothing waiting but no quality update installed within 45 days (monthly releases plus two weeks), or none found. Otherwise Pass. Nothing read is Unknown.
  - The reader never installs, downloads, hides, or searches online; an architecture test pins its calls.
- **`FR-CE-08`** Optional scanner report import (second review item 3).
  - "Import scanner report" on the Cyber Essentials page opens a file picker for a Nessus (`.nessus`, NessusClientData_v2) or Greenbone XML report export. The file is read on this PC only, as untrusted data: no DTD or external entity, 64 MB at most, 20,000 findings at most, text cleaned and capped, CVE IDs kept only when well formed. It is kept in memory for the session.
  - When a report covers several hosts, the one named like this PC (whole name, or first DNS label) is used; if none is, every host's findings are kept and the page says so.
  - The comparison lists high and critical findings PC Steward shows no waiting update for (naming the installed app where one matched), and waiting updates the scanner didn't report. Lower-severity findings are counted; information findings are left out. A finding matches a waiting app update when every distinctive word of the app's name is in its title, and a Windows update when they name the same KB number.
  - With a report imported, the coverage disclaimer is replaced, on the page and in the report, by the report's scanner, file name, scan date and host, and "Imported findings are evidence to review, not a verdict." The comparison never changes a check's result. The evidence report gets a "Compared with a vulnerability scan" section.
- **`FR-CE-09`** Unlock PIN and password length (second review item 6; IASME's guidance: a PIN or password used only to unlock a device is at least 6 characters; one that also signs in to services follows the 8/12-character password rules). PC Steward reads the minimums Windows enforces, not the credential in use: the Windows Hello PIN minimum from Group Policy (`PassportForWork\PINComplexity\MinimumPINLength`; Windows' default is 4 when unset) and the local password policy minimum (`NetUserModalsGet` level 0). Pass only when both are at least 6; otherwise Review naming both; Unknown if the password policy can't be read.
- **`FR-CE-04`** end-of-support list (second review item 5), now checked on 2026-12-08 with 37 entries: adds Python 3.10 (ended 1 October 2026, python.org), the odd-numbered Node.js lines 17, 19, 21, 23 and 25 (each ended 1 June after release), and the short-term Java releases 22, 23, 24 and 26 (six months each, Oracle Java SE roadmap) for Oracle JDK, Temurin, Zulu and OpenJDK builds. A snapshot generated from endoflife.date was considered and not built: that site is blocked from the build container, and a build that fetches data can't be reproduced; the list stays reviewed and checked in.
- **`FR-CE-10`** Other accounts' apps and portable programs (coordinator follow-up 2).
  - Each account other than the one running the check that has signed in to the PC (from the machine's profile list; system and service profiles left out) is named. Its apps are read, read-only, from its own uninstall list when Windows allows it; Windows loads an account's settings only while it is signed in and lets only that account or an elevated administrator read them, so otherwise it is "not read" (signed out, or no access).
  - Portable programs: `.exe` files in the current account's Desktop and Downloads, the public desktop, `%USERPROFILE%\PortableApps`, `C:\PortableApps` and `C:\Tools`, up to 3 folders deep, within 20,000 entries, 400 programs and 15 seconds (the report says when the search stopped early). Only version resources are read; nothing is run. Links, system files and files kept only online are skipped, as are folders with an uninstaller (installed apps), code folders, and setup, installer, updater and redistributable files.
  - Both kinds join the installed apps as "no update source" (Confirm) and are matched against the end-of-support list. A portable copy of an app the inventory lists at the same version is dropped. An account whose apps weren't read makes the app update check Confirm ("couldn't read the apps installed only for …"), never Pass.
  - The report lists apps PC Steward can't check for updates under this account, "Installed only for another account" and "Portable programs", and adds "Where PC Steward looked": each other account and whether it was read, and the folders searched.
- **`FR-CE-11`** Accuracy harness (coordinator follow-up 3).
  - One shared scorer in Domain (`AccuracyScoring`, `AccuracyScore`): each detector answer against a reference answer is Agrees, Disagrees, Unknown (the detector said it can't tell), Missed, Extra or Neither found, with agreement, found (recall) and correct (precision) percentages that stay unset when there is nothing to measure. `CompareVersions` uses PC Steward's own version comparison, so the AI page check's shadow run against WinGet (FR-AIV-09) can score the same way.
  - The end-of-support list is scored against a checked-in corpus of real installed-app names (`tests/PCSteward.Domain.UnitTests/Accuracy/end-of-support-corpus.json`, 48 cases); any miss or false match fails the test with the case to inspect. It found that Office LTSC 2021 was left out although its support ended on 13 October 2026 with Office 2021; the Office rows now also cover Visio and Project of the same version.
  - With a scan imported, the page and the report say how many of the scanner's high or critical findings PC Steward showed, and how many waiting updates weren't in the scan.
- **`FR-CE-05`** Confirmed settings fixes (ADR-037).
  - One-click fixes exist for four findings: AutoPlay on, the Guest account enabled, no lockout or a threshold above 10, and UAC off. Every other finding keeps its guided steps: the built-in Administrator (it may be the owner's sign-in), an administrator daily account (needs a second account first), paused or disabled Windows updates, anti-malware, SmartScreen policy, MFA and the firewall (the Native AOT helper can't use the firewall's COM interface in the pilot).
  - Before anything changes, a dialog lists each change and how to undo it, and Cancel is the default. One Windows prompt covers the confirmed list.
  - The elevated helper reads each setting first and writes only when the rule needs it, so a stricter setting is never weakened (for example, a lockout threshold of 5 stays 5).
  - The request names fixes from a closed list only. The helper accepts it only from the signed PC Steward desktop of the installed release, over the verified pipe, for the launch's nonce.
  - After the helper answers, PC Steward checks the settings again. A fix shows as done only when the fresh check confirms it; otherwise it shows Still failing, Not changed or Not confirmed. UAC asks for a restart.
  - Outside review (ADR-037 amendment 1): the lockout fix never weakens a lockout that lasts until an administrator unlocks it (Windows reports it as 0xFFFFFFFF); the confirmation shows the values the check read and what they would become, with a lockout warning; every change is saved with its values before and after, and the undo steps quote the old value; a fix that needed a restart is checked again after one; a PC joined to a domain or Microsoft Entra ID, or enrolled in device management, gets guided steps only and says why. A first run through the signed helper is the owner's VM run ([runbook](../review/ADR-037_VM_RUNBOOK.md)).
- **`FR-CE-06`** Dated evidence report.
  - "Export evidence report" on the Cyber Essentials page saves the check on screen as one self-contained web page (no script, no external file; a content security policy blocks both), which the owner can print to PDF. A preview says what it contains, and the owner chooses where to save it. Nothing is sent anywhere.
  - It records the device name, Windows version and build, when the check ran (local time and zone), the PC Steward version and the requirements version, then every check under its control with its result, finding, how to fix it, and what Cyber Essentials asks (paraphrased, not the official wording).
  - It includes the 14-day update clock, every saved settings fix with when it was made, the values before and after, what the fresh check said and how to undo it, and a "For you to confirm" table with space for the owner's answer and evidence for each Review item.
  - Every value is HTML-encoded. Results are kept in memory only, so a report covers the current check; settings fixes are saved (ADR-037 amendment 1).
  - It ends with "What this check doesn't cover": apps of other accounts PC Steward couldn't read, portable programs outside the folders searched and bundled runtimes, apps with no update source, drivers and firmware, Windows updates Windows Update doesn't list, vulnerability severity (the clock counts from first seen, which can be later than release), software missing from the end-of-support list, and other devices, network equipment and online services.

## Checks in step 1

| Control | Check | Fails when |
|---|---|---|
| Firewalls | Firewall is on | Any Windows Firewall profile is off and no other firewall is reported on |
| Firewalls | Incoming blocked by default | Any profile's default inbound action is Allow |
| Secure configuration | AutoPlay is off | Neither `NoDriveTypeAutoRun` = 0xFF (machine or user) nor the user's `DisableAutoplay` = 1 |
| Secure configuration | Guest and built-in Administrator are off | Either is enabled |
| Secure configuration | Every account is still needed | Review: lists other enabled local accounts |
| Secure configuration | Sign-in locks after 10 wrong attempts or fewer | The lockout threshold is 0 (never) or above 10 |
| Security update management | Windows still gets security updates | The build is past its end date (`FR-CE-02`) |
| Security update management | Windows updates install automatically | `NoAutoUpdate` policy, or updates paused into the future |
| Secure configuration | Unlock PINs and passwords are at least 6 characters | Review when Windows allows a PIN or local password under 6 (`FR-CE-09`); Unknown if not read |
| Security update management | Windows updates are installed | A waiting Windows update published more than 14 days ago (`FR-CE-07`); Review when paused, not searched within 3 days, deferred or managed, undated, within 14 days, or no quality update within 45 days; Unknown if Windows Update can't be read |
| Security update management | App updates are installed | Any update waiting more than 14 days since release, or since first seen where the release date isn't known (`FR-CE-04`, `FR-CE-04a`); Review "age unknown" for undated updates inside 14 days; Review while all are within 14 days; Review when nothing waits but some apps have no update source or their source couldn't be checked; Review when nothing waits but the sources last checked more than 3 days ago (`FR-CE-04b`); Unknown before any check or when every source failed |
| Security update management | No unsupported software | An installed app matches the end-of-support list (`FR-CE-04`); Review if none match |
| User access control | Everyday account isn't an administrator | The signed-in account is in Administrators, even if UAC keeps it unelevated |
| User access control | UAC is on | `EnableLUA` = 0 or `ConsentPromptBehaviorAdmin` = 0 |
| User access control | Online services use MFA | Always Review |
| Malware protection | Anti-malware is on and up to date | No product that Security Center reports is both on and current |
| Malware protection | Known-bad websites are blocked | A policy turns SmartScreen off; otherwise Review |

## Limits

- The requirement wording was checked against secondary sources (IASME guidance, certification-body summaries). The NCSC v3.3 document couldn't be fetched from the build environment, so the owner should check the wording against it.
- Security Center's `productState` bits aren't documented by Microsoft, but they are widely used. Windows Server has no Security Center, so the malware checks there are Unknown.
- The Windows lifecycle dates and the end-of-support list are compiled in, and need updating with each feature update and as products reach their end dates.
- The 14-day clock starts when PC Steward first sees an update, which may be days after its release if checks are infrequent. Turning on scheduled checks keeps the gap small.
- The evidence report's requirement lines are paraphrased from secondary sources, not quoted from the question set, and the fix log covers only fixes made since PC Steward was opened.
- Settings fixes need the installed (MSI) PC Steward; an owner-only install refuses before the Windows prompt. A domain or MDM policy may set a fixed value back, which the fresh check then shows.
- The first-seen table isn't a numbered migration, so a V2 build can still open the database. V2 doesn't maintain the table. When a V2 build saves a check, an update it saw is dated from V2's last check once V3 runs again.
