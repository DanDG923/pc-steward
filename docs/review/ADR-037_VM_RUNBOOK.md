# ADR-037 settings fixes: VM test runbook

**For:** whoever runs the first real test of PC Steward's Cyber Essentials settings fixes, including an outside computer-use agent. It is self-contained: you need nothing else from this repository to follow it.
**Why:** acceptance item 4 of the outside review of [ADR-037](../adr/ADR-037-CYBER-ESSENTIALS-SETTINGS-FIXES.md): "First real run on a disposable VM with a snapshot. Accept when each fix has run from at least two starting states and the read-back values match Windows' own tools."
**Time:** about 2 hours, most of it installing Windows.

## Rules for the tester

1. Only ever run this in the virtual machine (VM) made in step 1. Never run any command here on a real PC: the steps switch security settings off on purpose.
2. Run each command exactly as written. Commands marked **admin** run in an administrator terminal (Start, type `terminal`, right-click Terminal, **Run as administrator**, approve the prompt). Commands marked **user** run in a normal terminal.
3. Copy every command's full output into the results file (step 7). Take a screenshot of every PC Steward dialog and banner the steps mention.
4. If anything doesn't match "Expected", don't fix it. Write down what you saw, then carry on with the next step.
5. Don't restart the VM unless a step says so.

## 0. What you need

- A Windows 11 PC with Hyper-V (Windows 11 Pro or Enterprise), or VirtualBox 7 on any PC. About 70 GB of free disk and 8 GB of RAM.
- A Windows 11 (24H2 or 25H2, Pro edition) installation ISO from Microsoft.
- **From Dan:** the signed test MSI of branch `v3/ce-plus` (its version ends in `-ce-plus-test`), made with `scripts\Start-PCStewardV3TestBuild.ps1` (docs/release/RELEASING.md, "A signed test build from `v3/ce-plus`"). Parts A and E don't need it; parts B, C and D do. (Settings fixes refuse to run from anything but the installed, signed PC Steward, so a copied folder or a debug build can't be used.)

## 1. Make the VM and take a checkpoint

1. Create a VM: Generation 2 (Hyper-V) or EFI (VirtualBox), 2 processors, 4 GB RAM, 64 GB disk, Secure Boot and a virtual TPM turned on.
2. Install Windows 11 Pro from the ISO. Choose **English (United Kingdom)** or **English (United States)**: the steps read English output.
3. During setup, make a **local** account, not a Microsoft or work account: on the network screen choose "I don't have internet" (or press Shift+F10 and run `oobe\bypassnro`), then "Continue with limited setup". Name the account `Tester` and give it a password. `Tester` is an administrator, like a home PC's owner.
4. Don't join a domain or sign in to "Access work or school".
5. Sign in as `Tester`. In an **admin** terminal, create a second, standard account (used in part A):
   ```
   net user Standard Pa55-word-Standard /add
   ```
6. Record, in an **admin** terminal:
   ```
   winver
   whoami /groups
   net accounts
   dsregcmd /status
   ```
   Expected: `dsregcmd` shows `DomainJoined : NO`, `AzureAdJoined : NO`, `WorkplaceJoined : NO`. On Windows 11 22H2 or later, `net accounts` usually shows a lockout threshold of 10, duration 10 and window 10.
7. Shut the VM down and take a checkpoint (snapshot) named **clean-windows**.

## 2. Install PC Steward and take a checkpoint

1. Start the VM, sign in as `Tester`, copy the MSI in, and install it: in an **admin** terminal, `msiexec /i <path to the MSI>` (or double-click it and approve the prompt).
2. Start PC Steward from the Start menu. Open **Cyber Essentials** in the left menu. Wait for the check to finish.
3. Screenshot the page. Write down the PC Steward version from **About**.
4. Shut down and take a checkpoint named **pcsteward-installed**.

## 3. How to read each setting back with Windows' own tools

Use these after every fix. All are **admin** commands.

| Setting | Command | What to write down |
|---|---|---|
| AutoPlay | `reg query HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer /v NoDriveTypeAutoRun` | The value, such as `0xff`, or "unable to find" when it isn't set |
| Guest account | `net user Guest` | The `Account active` line (`Yes` or `No`) |
| Account lockout | `net accounts` | `Lockout threshold`, `Lockout duration (minutes)` and `Lockout observation window (minutes)` |
| User Account Control | `reg query HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System /v EnableLUA` and the same with `/v ConsentPromptBehaviorAdmin` | Both values |
| Managed by an organisation | `dsregcmd /status` | `DomainJoined`, `AzureAdJoined`, `WorkplaceJoined` |
| Full security policy | `secedit /export /cfg %TEMP%\policy.inf /areas SECURITYPOLICY` then `type %TEMP%\policy.inf` | The `[System Access]` lockout lines |

PC Steward writes values in seconds; `net accounts` shows minutes. So PC Steward's "10 minutes" is `net accounts`'s `10`.

## 4. Part A: the reads PC Steward relies on (no PC Steward needed)

This checks two things the review asked to verify: which number Windows reports for "locked until an administrator unlocks it", and whether a normal, unelevated account can read whether the PC is managed.

1. Save this as `C:\Probe\probe.ps1` (create the folder). It makes the same Windows calls PC Steward makes and changes nothing.
   ```powershell
   $ErrorActionPreference = 'Stop'
   Add-Type -TypeDefinition @'
   using System;
   using System.Runtime.InteropServices;
   public static class CeProbe {
       [DllImport("netapi32.dll", CharSet = CharSet.Unicode)] static extern int NetUserModalsGet(string server, int level, out IntPtr buffer);
       [DllImport("netapi32.dll", CharSet = CharSet.Unicode)] static extern int NetGetJoinInformation(string server, out IntPtr name, out int status);
       [DllImport("netapi32.dll")] static extern int NetApiBufferFree(IntPtr buffer);
       public static string Lockout() {
           IntPtr b; int r = NetUserModalsGet(null, 3, out b);
           if (r != 0) return "error " + r;
           try { return string.Format("duration={0} window={1} threshold={2}", (uint)Marshal.ReadInt32(b, 0), (uint)Marshal.ReadInt32(b, 4), (uint)Marshal.ReadInt32(b, 8)); }
           finally { NetApiBufferFree(b); }
       }
       public static string Join() {
           IntPtr n; int s; int r = NetGetJoinInformation(null, out n, out s);
           if (r != 0) return "error " + r;
           try { return string.Format("status={0} name={1}", s, Marshal.PtrToStringUni(n)); }
           finally { NetApiBufferFree(n); }
       }
   }
   '@
   $id = [Security.Principal.WindowsIdentity]::GetCurrent()
   "account=$($id.Name) elevated=$(([Security.Principal.WindowsPrincipal]$id).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator))"
   "lockout: $([CeProbe]::Lockout())"
   "domain join: $([CeProbe]::Join())  (3 = joined to a domain, 2 = workgroup)"
   try { $entra = @(Get-ChildItem 'HKLM:\SYSTEM\CurrentControlSet\Control\CloudDomainJoin\JoinInfo' -ErrorAction Stop).Count; "entra join entries: $entra" }
   catch [System.Management.Automation.ItemNotFoundException] { "entra join entries: 0 (key absent)" }
   catch { "entra join entries: NOT READABLE ($($_.Exception.GetType().Name))" }
   try {
       foreach ($e in Get-ChildItem 'HKLM:\SOFTWARE\Microsoft\Enrollments' -ErrorAction Stop | Where-Object { $_.PSChildName -match '^\{?[0-9A-Fa-f-]{36}\}?$' }) {
           $p = Get-ItemProperty $e.PSPath
           "enrollment $($e.PSChildName): state=$($p.EnrollmentState) provider=$($p.ProviderID) upn present=$([bool]$p.UPN)"
       }
       "enrollments: read"
   } catch { "enrollments: NOT READABLE ($($_.Exception.GetType().Name))" }
   $ap = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer' -ErrorAction SilentlyContinue).NoDriveTypeAutoRun
   "autoplay NoDriveTypeAutoRun: $(if ($null -eq $ap) { 'not set' } else { $ap })"
   $uac = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System'
   "uac EnableLUA=$($uac.EnableLUA) ConsentPromptBehaviorAdmin=$($uac.ConsentPromptBehaviorAdmin)"
   $guest = Get-CimInstance Win32_UserAccount -Filter "LocalAccount=True" | Where-Object { $_.SID -like '*-501' }
   "guest $($guest.Name) disabled=$($guest.Disabled)"
   ```
2. As `Tester` in a **user** terminal: `powershell -ExecutionPolicy Bypass -File C:\Probe\probe.ps1`. Then the same in an **admin** terminal. Record both outputs.
3. Sign out, sign in as `Standard`, run it in a **user** terminal, record, sign out and back in as `Tester`.
   Expected for all three runs: `domain join: status=2`, `entra join entries: 0`, no enrollment with `state=1` and a UPN, nothing says `NOT READABLE`, and the lockout line matches `net accounts` (seconds = minutes × 60; threshold 0 is "Never").
4. "Locked until an administrator unlocks it": open **Local Security Policy** (`secpol.msc`, **admin**), Account Policies, Account Lockout Policy. Set **Account lockout threshold** to `20`, then **Account lockout duration** to `0` (Windows describes it as locked until an administrator unlocks it). Run the probe in a **user** terminal and `net accounts` in an **admin** one.
   Expected: `duration=4294967295` (0xFFFFFFFF) and `net accounts` shows `Lockout duration (minutes): Never`. Record exactly what you see either way.
5. Optional: in an **admin** terminal run `net accounts /lockoutduration:0`, then the probe and `net accounts` again, and record both. (This is only to learn what `net accounts` does with 0.)
6. Restore checkpoint **pcsteward-installed** (or **clean-windows** if you haven't got the MSI).

## 5. Part B: each fix from at least two starting states

For every row below: set the starting state with the **admin** commands, then in PC Steward click **Check again** on the Cyber Essentials page, and do what the row says. When a **Fix** button is clicked:

1. Screenshot the dialog ("Change this setting?"). Write down its "Now: … After: …" line and any warning.
2. Click **Change settings**. Windows asks for permission: approve it (part C covers declining).
3. Screenshot the banner at the top of the page and the "How to undo" banner under it.
4. Run the read-back command from section 3 and record it.

Start each fix's group from checkpoint **pcsteward-installed**, or carry on in the same VM; each row sets its own starting state.

### AutoPlay

| ID | Starting state (**admin**) | Do | Expected |
|---|---|---|---|
| A1 | `reg delete HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer /v NoDriveTypeAutoRun /f` (an error saying it can't find it is fine) | Expand the finding "AutoPlay is off", click **Fix: Turn off AutoPlay** | Dialog: "Now: NoDriveTypeAutoRun isn't set. After: NoDriveTypeAutoRun is 255 (0xFF)." Banner: "Setting fixed … Turn off AutoPlay: done." Undo banner says to delete the value. `reg query` shows `0xff`. The finding now passes. |
| A2 | `reg add HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer /v NoDriveTypeAutoRun /t REG_DWORD /d 145 /f` | Same | Dialog: "Now: NoDriveTypeAutoRun is 145 (0x91). After: … 255 (0xFF)." Undo banner says "back to 145 (DWORD)". `reg query` shows `0xff`. |
| A3 | `reg add HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer /v NoDriveTypeAutoRun /t REG_DWORD /d 1023 /f` | Look at the AutoPlay finding | It passes (if your user account has its own AutoPlay setting on, it may still fail for that reason; write it down). If a Fix button shows, click it: dialog says "already meets the rule, so nothing would change", and `reg query` still shows `0x3ff` afterwards. |

### Guest account

| ID | Starting state (**admin**) | Do | Expected |
|---|---|---|---|
| G1 | `net user Guest /active:yes` | Click **Fix: Turn off the Guest account** | Dialog: "Now: the Guest account is on. After: the Guest account is off." Banner: done. Undo banner says `net user Guest /active:yes`. `net user Guest` shows `Account active No`. |
| G2 | `net user Guest /active:no` | Look at the finding "Guest and built-in Administrator accounts are off" | No Guest Fix button; `net user Guest` unchanged (`No`). |

### Account lockout

| ID | Starting state (**admin**) | Do | Expected |
|---|---|---|---|
| L1 | `net accounts /lockoutthreshold:0` | Click **Fix: Lock accounts after 10 wrong attempts** | Dialog: "Now: accounts never lock, stay locked for 10 minutes, and the count resets after 10 minutes. After: accounts lock after 10 wrong attempts, …" (the minutes are whatever `net accounts` showed). A lockout warning shows ("you may be the only account…" or "after 10 wrong passwords…"). `net accounts`: threshold `10`; duration and window unchanged. |
| L2 | `net accounts /lockoutthreshold:50` then `net accounts /lockoutduration:30` then `net accounts /lockoutwindow:15` | Same | Dialog: "Now: accounts lock after 50 wrong attempts, stay locked for 30 minutes, and the count resets after 15 minutes. After: … 10 wrong attempts, stay locked for 30 minutes, … 15 minutes." `net accounts`: `10`, `30`, `15`. Undo banner: `net accounts /lockoutthreshold:50`. |
| L3 | In `secpol.msc`: threshold `20`, duration `0` (as part A step 4); window stays as Windows sets it | Same | Dialog "Now" says "stay locked until an administrator unlocks them", "After" says the same with 10 attempts. The warning also says the lockout time "until an administrator unlocks it" is kept. `net accounts`: threshold `10`, duration `Never`. |
| L4 | `net accounts /lockoutthreshold:5` | Look at the finding "Sign-in locks after 10 wrong attempts or fewer" | Passes; no lockout Fix button. `net accounts` still shows `5`. |

### User Account Control (UAC)

| ID | Starting state (**admin**) | Do | Expected |
|---|---|---|---|
| U1 | `reg add HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System /v ConsentPromptBehaviorAdmin /t REG_DWORD /d 0 /f` | Click **Fix: Turn on User Account Control** | Dialog: "Now: EnableLUA is 1 and ConsentPromptBehaviorAdmin is 0. After: EnableLUA is 1 and ConsentPromptBehaviorAdmin is 5." Banner: done (no restart). `reg query`: `0x1` and `0x5`. |
| U2 | `reg add HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System /v EnableLUA /t REG_DWORD /d 0 /f` and `reg add HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System /v ConsentPromptBehaviorAdmin /t REG_DWORD /d 0 /f`. **Don't restart.** | Same | Dialog: "Now: EnableLUA is 0 and ConsentPromptBehaviorAdmin is 0. After: EnableLUA is 1 and … 5." Banner: "Turn on User Account Control: done. Restart the PC to finish." `reg query`: `0x1` and `0x5`. Then restart the VM, start PC Steward, open Cyber Essentials, and export the report (part D): its UAC row's "Checked again" should read "Confirmed", not "takes effect after a restart". |

### Several fixes at once, and the two review questions

| ID | Starting state (**admin**) | Do | Expected |
|---|---|---|---|
| M1 | A2's, G1's, L1's and U1's commands together | Click **Fix 4 settings** | One dialog lists all four with their Now/After lines; one Windows prompt; banner "Settings fixed"; all four read-backs as in A2, G1, L1, U1. |
| M2 (question a) | `reg add HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer /v NoDriveTypeAutoRun /t REG_SZ /d 145 /f` (the wrong kind of value), plus G1's command | Check again; click **Fix 2 settings** (or each Fix button) | AutoPlay: "Windows didn't accept the change", and `reg query` still shows `REG_SZ 145` (PC Steward never overwrites a value of another kind). Guest is still turned off: one fix failing doesn't stop the next. |
| M3 (question b) | A2's command. Click **Check again**. Then, before clicking Fix, run `reg add HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer /v NoDriveTypeAutoRun /t REG_DWORD /d 149 /f` | Click **Fix: Turn off AutoPlay** | The dialog still says "Now: … 145 (0x91)" (what the check read). The banner adds "The setting had changed since the check: the helper found NoDriveTypeAutoRun is 149 (0x95) and acted on that." `reg query`: `0xff`. |

Afterwards, in an **admin** terminal: `net accounts /lockoutthreshold:10` (so the VM's tester can't be locked out while you carry on).

## 6. Part C: refusals

| ID | Do | Expected |
|---|---|---|
| C1 | Set G1's starting state, click the Fix button, click **Change settings**, then click **No** in Windows' prompt | Banner: "Nothing changed … permission prompt was declined". `net user Guest` still `Yes`. |
| C2 | Click a Fix button, then **Cancel** in PC Steward's dialog | No Windows prompt; nothing changes. |
| C3 (optional, needs a test Microsoft Entra tenant or an AD domain) | Restore **pcsteward-installed**, join the VM to the domain or Entra ID, sign in, set A2's starting state, open Cyber Essentials and click **Check again** | A banner "Settings fixes aren't offered on this PC" says how it's managed; no Fix buttons anywhere. `dsregcmd /status` shows the join. If you can't do this, write "not run". |

## 7. Part D: the evidence report

1. On the Cyber Essentials page click **Export evidence report**, save it, open it in Edge.
2. Find "Settings changed with PC Steward". Expected: one row per fix you made (including the earlier sessions; they're saved), with Before and After matching what you recorded, "Checked again", and "To undo" quoting the old value.
3. Attach the saved report to your results.

## 8. Part E: results to send back

Fill in this table (one row per ID you ran), and send it with the screenshots, the probe outputs from part A, and the report from part D.

| ID | Starting state set? | Finding before | Dialog "Now / After" text and warning | Windows prompt | Banner text | Read-back output | Matches expected? | Notes |
|---|---|---|---|---|---|---|---|---|
| A1 | | | | | | | | |
| A2 | | | | | | | | |
| A3 | | | | | | | | |
| G1 | | | | | | | | |
| G2 | | | | | | | | |
| L1 | | | | | | | | |
| L2 | | | | | | | | |
| L3 | | | | | | | | |
| L4 | | | | | | | | |
| U1 | | | | | | | | |
| U2 | | | | | | | | |
| M1 | | | | | | | | |
| M2 | | | | | | | | |
| M3 | | | | | | | | |
| C1 | | | | | | | | |
| C2 | | | | | | | | |
| C3 | | | | | | | | |

And answer:

1. Part A step 4: what number did the probe show for "until an administrator unlocks it"?
2. Part A steps 2 and 3: could the `Standard` account read every line, with nothing `NOT READABLE`?
3. Did any read-back differ from what PC Steward's dialog, banner or report said? List each one.

**Accept** (review item 4) when every fix has passed from at least two starting states (A1+A2, G1+G2, L1–L3, U1+U2) and no read-back differs from what PC Steward reported.

## What CI already proves

A CI job (`ce-settings-fix-host`) runs the same Windows code the elevated helper uses on a throwaway GitHub-hosted Windows runner, from two to five starting states per fix, and compares its values with `reg query`, `net user` and `net accounts`. On 8 December 2026 it passed every state, and it found that Windows reports "until an administrator unlocks it" as 4294967295 (0xFFFFFFFF), which PC Steward leaves unchanged. The VM run adds what CI can't: the signed install, PC Steward's dialog and banners, Windows' permission prompt, a restart, and a person's account.
