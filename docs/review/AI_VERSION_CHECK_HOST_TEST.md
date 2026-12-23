# AI version check: host test on the owner's PC (Claude test build)

**Purpose:** the first use of the AI check for outdated apps (ADR-038 rule 22 and 23): real Claude Opus 5.6 web searches at high effort, for the owner's own "No update source" apps, inside a fixed $10 total for the Claude test (ADR-038 revision 5). It records what the check found, its score against WinGet, the output tokens each request used (thinking included), what it cost, and how the "Check apps with AI" section looks on Windows.

**What it is not:** a release, an install, or a change to any app. The Claude test build can't update apps, change the scheduled check, clear or reset data, or update itself. Every finding is a note; nothing is installed or offered.

**Before you start**

- The pull request that lets Claude search the web is merged into `v3/ce-plus`. Delete any earlier test build and make a new one: an older one can't search, and it would read a search's charge as a mistake and pause paid requests.
- An Anthropic API key from your own Console organisation (the individual one with the $200 monthly credits, not enrolled in any programme). A new key named, for example, "PC Steward test" makes it easy to revoke afterwards.
- **Limits in Settings: per request $1, per month $10 or more.** One app can reserve up to about $0.78, so at the usual $0.25 per request PC Steward refuses the check and says so.
- An hour or more. Claude searches for one app at a time; most of that time you only wait. "Stop after this app" ends a check early and keeps what it found.
- Expect to spend a few dollars: roughly $4 to $8 for a full check of about 40 apps, plus up to $2.50 for the comparison. These are estimates; the test measures them. PC Steward sends nothing that could take the test over $10. That relies on its estimate of the most a search can use, which Anthropic doesn't promise; a dearer reply is recorded in full and pauses further requests.

## One command

`scripts/Start-PCStewardClaudeTest.ps1` does everything below except the parts that are yours. In Windows PowerShell 5.1 (not elevated), in your pc-steward folder, with gh signed in, paste:

```powershell
git fetch -q origin v3/ce-plus; git show origin/v3/ce-plus:scripts/Start-PCStewardClaudeTest.ps1 | Set-Content -Encoding Ascii $env:TEMP\claude-test.ps1; powershell.exe -NoProfile -ExecutionPolicy Bypass -File $env:TEMP\claude-test.ps1
```

It builds (or reuses a green build of the same commit), downloads and checks the test build, checks this PC is ready, copies PC Steward's database as it was, starts the test build and waits. When you close the app it reads the results and writes the record: new versions available, apps that are up to date, why it couldn't tell for the rest, the score against WinGet and your spending rules as they stood. Then it checks your key is gone and deletes the test build. It opens no web page and asks you for no version.

**Yours, in the app:** paste the API key, confirm the prices, run the two checks (reading each preview before you send it), and Disconnect. The script never sees the key, confirms a price or approves a run.

`-CheckOnly` only reports where things stand. If you closed the window too early, `-RecordOnly` writes the results of the last 24 hours again.

The rest of this page is the same test by hand. It also covers the hand-checked sample (steps 3 and 6), which the script leaves out and which is optional for you.

## 1. Build the Claude test build (GitHub, about 15 minutes)

1. GitHub → **Actions** → **AI first live test build** → **Run workflow**.
2. **Use workflow from:** `v3/ce-plus`. **model:** `claude-opus-5-6`. Run it.
3. When it finishes, note the run number and the line that starts `AI-TEST-BUILD model=claude-opus-5-6 commit=…` in the build log.
4. Download the artifact **pc-steward-ai-first-live-test-claude** and unzip it to a folder of its own, for example `Desktop\pcsteward-claude-test`. It holds the app and `ai-first-live-test-manifest.json`.

It is framework-dependent: if Windows asks for the .NET 10 Desktop Runtime, install that from Microsoft and start again.

## 2. Start it and connect Claude

1. Run `PCSteward.Desktop.exe` from that folder. The title bar says **AI test build, not a release**.
2. Run a check for updates so the app list is current.
3. **Settings → AI:** **Connect**, read the disclosure, paste the key. The disclosure says Anthropic keeps what is sent to Claude Opus 5.6, and its answers, for 30 days, and links Anthropic's retention page. A normal Console organisation needs no change; if yours has data retention turned off, Anthropic refuses every request (each app ends as "Claude couldn't be reached, or the request failed") until you turn on **Standard data retention** at platform.claude.com/data-controls/retention.
   - The "Has PC Steward made AI requests on this PC before?" question appears only at a first connection. Answer **No, never** only if that is true. "Yes, or I'm not sure" keeps the first live test closed (ADR-029), and the test can't go ahead on this app data.
4. **Confirm prices** for `claude-opus-5-6`, copied from Anthropic's pricing page: input $4.00, cached input $0.20 (the "cache hits and refreshes" column), output $20.00 per million tokens (checked 2026-12-21; use the page if it has changed). PC Steward never asks for caching, but Anthropic may use its own between two searches, so the cached price counts. Tick that these are the prices your key's organisation pays. Prices last 24 hours.
5. **Limits:** set **per request to $1** and the month to $10 or more. You can set per request back to $0.25 after the test.

## 3. Choose the hand-checked sample

1. **Cyber Essentials → Check apps with AI.** Note the line that says how many apps have no update source. Store apps, parts of Windows and Steam games aren't in it.
2. A check takes every app, up to 60, and stops before it could cost more than $8; there is no way to pick some of them. Each one sets aside up to about 78 cents and settles at its real, lower cost before the next is sent. The $10 total is shared with any earlier AI test on this PC and with step 5. Once it can't hold another worst case, the remaining apps end as not sent, with the reason, and come first in the next check. If your spending rules wouldn't allow even one request, PC Steward says which rule instead of showing a preview.
3. You don't need to save any page. If you do, PC Steward reads that page for the app instead of letting Claude search.
4. **Before reading the results**, look up each app's latest stable version by hand on the maker's site and write it down. If you can't tell, write "can't tell": those apps are counted apart, not scored.

## 4. Run it

1. **Prepare a check…** Read the preview: one line per app (the name and website sent, and its worst case), each expandable to the exact bytes, and the most the run can cost. Apps not sent are listed with the reason.
2. Approve. The run sends exactly those requests, one at a time, and the page says which app it is on. No web page opens.
3. Each result says **New version available**, **Up to date** or **Couldn't tell**, with Claude's quote, where it was found and the date, and **"N output tokens used, thinking included."** A reply that used the whole limit says "Claude used its whole output limit (thinking included) before it answered".

## 5. Compare with WinGet

This runs the same check on apps WinGet already knows and scores it against WinGet's version. It changes nothing about those apps.

1. Under **How accurate is it?**, note the line that says how many apps WinGet knows and how many can be compared.
2. **Compare with WinGet…** Read the preview as in step 4. A run takes up to 10 apps and stops before it could cost more than $2.50. The $10 total is shared with step 4, so some may end as not sent; those aren't scored, and come first in the next run.
3. Approve. The section then shows the score and one line per app, disagreements first.
4. For each disagreement, look at the maker's site and write down which was right. WinGet can be behind too.

## 6. Record

For each app:

| App | Your hand-checked version | PC Steward's result (newer / matches / unknown, and the reason) | Claude's quote | Output tokens | Score (agree / disagree / unknown / can't tell) |
|---|---|---|---|---|---|

Then:

- Hand-checked totals: agree, disagree, unknown, can't tell; how many ran out of output.
- The WinGet comparison's summary line, and who was right in each disagreement.
- **Settings → AI** spending for the run, and the same day's usage in the Anthropic Console as a cross-check.
- A screenshot of the "Check apps with AI" section (its first look on Windows) and of the preview.
- The run number and `AI-TEST-BUILD` line from step 1.

## 7. Tidy up

1. **Settings → AI → Disconnect**, which removes the key from Windows Credential Manager. Check it says the key was removed.
2. Close the test build and delete its folder.
3. Revoke the test key in the Anthropic Console if you won't use it again.

## What happens next

- If high effort often uses the whole 8,192 tokens, the choice is yours: a lower effort, or a higher limit (ADR-038 rule 19a).
- If a check costs much more or less than expected, its limits can be set to match.
- With both scores recorded, ending first-live-test mode for Claude, so ordinary builds can send, is a separate decision for you.
