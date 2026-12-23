[CmdletBinding()]
param(
    # Where the test build, the copy of your app data and the results go: a new claude-test-<time> folder inside it.
    # Default: %LOCALAPPDATA%\PCSteward-Release.
    [string]$WorkRoot,
    # Only read and report where things stand. Nothing is built, downloaded or started.
    [switch]$CheckOnly,
    # Skip the build and the app: write the results of the last 24 hours again (after closing this window too early).
    [switch]$RecordOnly,
    # The app data to read. Default: PC Steward's own database for this Windows account.
    [string]$DatabasePath
)

# Owner request 2026-12-22: one command for the Claude Opus 5.6 host test (docs/review/AI_VERSION_CHECK_HOST_TEST.md). Run it in
# Windows PowerShell 5.1 as the owner, not elevated, with the GitHub CLI (gh) signed in. It:
#   1. builds the Claude AI test build of v3/ce-plus on GitHub (or reuses a green build of the same commit) and waits;
#   2. downloads it, checks it against the SHA-256 GitHub recorded and every file against the build's own manifest;
#   3. checks this PC is ready, copies PC Steward's database, and starts the test build;
#   4. once the owner closes it, reads the results and writes the record: new versions, up to date, and couldn't tell (with why),
#      and the score against WinGet. It opens no web page and asks for no version (owner request 2026-12-22);
#   5. checks the API key is gone and deletes the test build.
# What stays with the owner, in the app: pasting the API key, confirming the prices, and approving each paid run after reading
# its preview. This script never asks for, reads or stores the key, never confirms a price and never approves a run.
# It never merges, pushes, publishes, signs or installs PC Steward. It reads the results from a copy of the database and never
# writes to PC Steward's own data.
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -ne 'Desktop') { throw 'Run this script in Windows PowerShell 5.1 (powershell.exe).' }
foreach ($module in @('Management', 'Utility')) {
    $modulePath = [IO.Path]::Combine($PSHOME, 'Modules', "Microsoft.PowerShell.$module", "Microsoft.PowerShell.$module.psd1")
    if (Test-Path -LiteralPath $modulePath) { Import-Module $modulePath -Force }
}
$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if (!$RecordOnly -and $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run this script from a normal (not elevated) PowerShell window.' }

$repository = 'DanDG923/pc-steward'
$testBranch = 'v3/ce-plus'
$buildWorkflow = 'ai-first-live-test-build.yml'
$artifactName = 'pc-steward-ai-first-live-test-claude'
$model = 'claude-opus-5-6'
# The database version the test build uses. An older database would be upgraded by it, and an older installed PC Steward would
# then refuse to open it, so the script stops instead (TASK_69 section 12).
$databaseVersion = 18
$credentialTarget = 'PCSteward/Anthropic/ApiKey.v1'
$pricingPage = 'https://platform.claude.com/docs/en/about-claude/pricing'
$keysPage = 'https://platform.claude.com/settings/keys'
# Amounts are in millionths of a dollar, as the database stores them.
$envelope = 10000000
# The most one app can cost at the prices the owner confirms: 150,000 tokens in, 8,192 out and two web searches.
$worstCasePerApp = 783840
$outputLimit = 8192
# AiVersionReason, AiVersionVerdict and AiVersionShadowOutcome, by their stored numbers (a test keeps these the same as the app's).
$reasonNames = @('None', 'NoSource', 'SourceRefused', 'FetchFailed', 'ContentNotText', 'PageTooLarge', 'PageHasTextAimedAtAi', 'NoVersionOnPage', 'RequestNotBuilt', 'OverRunCap', 'ModelNotAsked', 'ModelCallFailed', 'ModelSaidUnknown', 'AnswerMalformed', 'QuoteNotOnPage', 'VersionNotInQuote', 'PrereleaseOnly', 'VersionNotComparable', 'PageVersionOlderThanInstalled', 'InstalledVersionMissing', 'NotEligible', 'VersionNotNextToAppName', 'AppNameNotCheckable', 'FeedHasNoStableVersion', 'OutputLimitReached', 'SpendingPaused', 'AboveSpendingLimit', 'TestAllowanceUsed', 'ApprovalOutdated', 'KeyNotRead', 'SearchFoundNothing', 'SourceNotInSearch', 'SearchPageNotAboutApp')
$verdictNames = @('Unknown', 'NewerVersionFound', 'MatchesVendorPage')
$outcomeNames = @('Agrees', 'Disagrees', 'Unknown')
# Plain words for the reasons seen most; any other reason is written by its name.
$reasonWords = @{
    SourceRefused = "the page you saved isn't one PC Steward may read"; FetchFailed = "the page you saved couldn't be read"
    NoVersionOnPage = "the page you saved shows no version"; OverRunCap = 'not reached: the run stopped at its limit'; ModelNotAsked = 'not sent to Claude: the check stopped first'
    ModelCallFailed = "Claude couldn't be reached"; ModelSaidUnknown = "Claude couldn't find a clear answer"; OutputLimitReached = 'Claude ran out of output'
    SpendingPaused = 'not sent to Claude: paid requests are paused'; AboveSpendingLimit = 'not sent to Claude: over a spending limit'
    TestAllowanceUsed = 'not sent to Claude: the test allowance'; ApprovalOutdated = 'not sent to Claude: settings or prices changed after approval'
    KeyNotRead = "not sent to Claude: the saved key couldn't be read"; SearchFoundNothing = "Claude's search found no page"
    SourceNotInSearch = "Claude named a page its search didn't return"; SearchPageNotAboutApp = "the page Claude found doesn't name the app"
    AnswerMalformed = "Claude's answer didn't follow the rules"; InstalledVersionMissing = "Windows doesn't record the installed version"
    VersionNotComparable = "the versions can't be compared"; PageVersionOlderThanInstalled = 'the version found is older than the one installed'
    VersionNotInQuote = "the version isn't in Claude's quote"; PrereleaseOnly = 'only a test version was found'; AppNameNotCheckable = "the app's name is too general to check"
}

$invariant = [Globalization.CultureInfo]::InvariantCulture
$localAppData = [Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)
if (!$DatabasePath) { $DatabasePath = [IO.Path]::Combine($localAppData, 'PCSteward', 'pcsteward.db') }
$DatabasePath = [IO.Path]::GetFullPath($DatabasePath)
if (!$WorkRoot) { $WorkRoot = Join-Path $localAppData 'PCSteward-Release' }
$work = Join-Path ([IO.Path]::GetFullPath($WorkRoot)) ('claude-test-' + (Get-Date).ToString('yyyyMMdd-HHmmss', $invariant))
if (Test-Path -LiteralPath $work) { throw "The work folder already exists: $work. Run the command again." }

# gh, with its exit code checked. Its error output goes straight to the window (never redirected: under Windows PowerShell 5.1 a
# redirected native error line becomes a terminating error).
function Invoke-PCStewardGh([string[]]$Arguments) {
    $output = & gh @Arguments
    if ($LASTEXITCODE -ne 0) { throw "gh $(@($Arguments | Select-Object -First 4) -join ' ') failed (exit code $LASTEXITCODE)." }
    return (@($output) -join "`n")
}
function Get-PCStewardFileSha256([string]$Path) {
    $sha = [Security.Cryptography.SHA256]::Create(); $stream = [IO.File]::OpenRead($Path)
    try { [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '') } finally { $stream.Dispose(); $sha.Dispose() }
}
function Get-PCStewardBuildRuns {
    $page = Invoke-PCStewardGh @('api', "repos/$repository/actions/workflows/$buildWorkflow/runs?branch=$testBranch&event=workflow_dispatch&per_page=20") | ConvertFrom-Json
    return @($page.workflow_runs)
}
function Format-PCStewardDollars([long]$Millionths) { return '$' + ([decimal]$Millionths / 1000000).ToString('0.0000', $invariant) }
# Text from the database can come from a web page: one line, no control characters, and nothing that breaks a table.
function Format-PCStewardText($Value, [int]$Maximum = 200) {
    if ($null -eq $Value) { return '' }
    $text = ([regex]::Replace([string]$Value, '[\p{C}\s]+', ' ')).Trim().Replace('|', '/').Replace('`', "'")
    if ($text.Length -gt $Maximum) { $text = $text.Substring(0, $Maximum) + '...' }
    return $text
}
function Read-PCStewardYes([string]$Question) { return (Read-Host "$Question (y/n)").Trim() -imatch '\Ay(es)?\z' }

# Windows' own SQLite, used only on a copy of the database.
if (!('PCStewardClaudeTest.Sqlite' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
namespace PCStewardClaudeTest
{
    public static class Sqlite
    {
        private const string Library = "winsqlite3";
        [DllImport(Library)] private static extern int sqlite3_open_v2(byte[] name, out IntPtr db, int flags, IntPtr vfs);
        [DllImport(Library)] private static extern int sqlite3_close(IntPtr db);
        [DllImport(Library)] private static extern IntPtr sqlite3_errmsg(IntPtr db);
        [DllImport(Library)] private static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int length, out IntPtr statement, IntPtr tail);
        [DllImport(Library)] private static extern int sqlite3_step(IntPtr statement);
        [DllImport(Library)] private static extern int sqlite3_finalize(IntPtr statement);
        [DllImport(Library)] private static extern int sqlite3_column_count(IntPtr statement);
        [DllImport(Library)] private static extern int sqlite3_column_type(IntPtr statement, int column);
        [DllImport(Library)] private static extern long sqlite3_column_int64(IntPtr statement, int column);
        [DllImport(Library)] private static extern IntPtr sqlite3_column_text(IntPtr statement, int column);
        [DllImport(Library)] private static extern int sqlite3_column_bytes(IntPtr statement, int column);

        private static byte[] Utf8(string text) { return Encoding.UTF8.GetBytes(text + "\0"); }

        private static string Text(IntPtr pointer, int length)
        {
            if (pointer == IntPtr.Zero) return null;
            byte[] bytes = new byte[length];
            Marshal.Copy(pointer, bytes, 0, length);
            return Encoding.UTF8.GetString(bytes);
        }

        private static Exception Failure(IntPtr db, string step)
        {
            IntPtr message = db == IntPtr.Zero ? IntPtr.Zero : sqlite3_errmsg(db);
            int length = 0;
            if (message != IntPtr.Zero) while (Marshal.ReadByte(message, length) != 0) length++;
            return new InvalidOperationException("The database copy couldn't be read (" + step + "): " + Text(message, length));
        }

        public static object[][] Query(string path, string sql)
        {
            IntPtr db;
            // 2: read and write, never create. A copy that was still in write-ahead mode can't be opened read-only.
            int opened = sqlite3_open_v2(Utf8(path), out db, 2, IntPtr.Zero);
            try
            {
                if (opened != 0) throw Failure(db, "open");
                IntPtr statement;
                if (sqlite3_prepare_v2(db, Utf8(sql), -1, out statement, IntPtr.Zero) != 0) throw Failure(db, "prepare");
                try
                {
                    List<object[]> rows = new List<object[]>();
                    while (true)
                    {
                        int step = sqlite3_step(statement);
                        if (step == 101) return rows.ToArray();
                        if (step != 100) throw Failure(db, "read");
                        object[] row = new object[sqlite3_column_count(statement)];
                        for (int column = 0; column < row.Length; column++)
                        {
                            int type = sqlite3_column_type(statement, column);
                            if (type == 1) row[column] = sqlite3_column_int64(statement, column);
                            else if (type != 5)
                            {
                                IntPtr text = sqlite3_column_text(statement, column);
                                row[column] = Text(text, sqlite3_column_bytes(statement, column));
                            }
                        }
                        rows.Add(row);
                    }
                }
                finally { sqlite3_finalize(statement); }
            }
            finally { if (db != IntPtr.Zero) sqlite3_close(db); }
        }
    }
}
'@
}
# Rows come back as objects with the given names.
function Read-PCStewardRows([string]$Copy, [string]$Sql, [string[]]$Names) {
    foreach ($row in [PCStewardClaudeTest.Sqlite]::Query($Copy, $Sql)) {
        $item = [ordered]@{}
        for ($index = 0; $index -lt $Names.Count; $index++) { $item[$Names[$index]] = $row[$index] }
        [pscustomobject]$item
    }
}
function Copy-PCStewardDatabase([string]$Folder) {
    $null = New-Item -ItemType Directory -Path $Folder -Force
    foreach ($suffix in @('', '-wal')) {
        if (!(Test-Path -LiteralPath ($DatabasePath + $suffix) -PathType Leaf)) { continue }
        $from = [IO.File]::Open($DatabasePath + $suffix, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite)
        try {
            $to = [IO.File]::Open((Join-Path $Folder ('pcsteward.db' + $suffix)), [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
            try { $from.CopyTo($to) } finally { $to.Dispose() }
        } finally { $from.Dispose() }
    }
    return (Join-Path $Folder 'pcsteward.db')
}
# Copies the database, reads it with $Read and deletes that copy again.
function Use-PCStewardDatabaseCopy([scriptblock]$Read) {
    $folder = Join-Path $work ('reading-' + [Guid]::NewGuid().ToString('N'))
    try { & $Read (Copy-PCStewardDatabase $folder) }
    finally { if (Test-Path -LiteralPath $folder) { Remove-Item -LiteralPath $folder -Recurse -Force } }
}
function Read-PCStewardAiState {
    Use-PCStewardDatabaseCopy {
        param($copy)
        $version = [long](Read-PCStewardRows $copy 'SELECT COALESCE(MAX(version),0) FROM schema_migrations' @('version')).version
        if ($version -lt $databaseVersion) { return [pscustomobject]@{ Version = $version } }
        $settings = Read-PCStewardRows $copy 'SELECT connected, request_cap, monthly_budget FROM ai_settings WHERE id=1' @('connected', 'cap', 'month')
        $accounting = Read-PCStewardRows $copy 'SELECT continuity, last_accepted_at, review_block FROM ai_accounting_state WHERE id=1' @('continuity', 'lastAccepted', 'review')
        $test = Read-PCStewardRows $copy 'SELECT (SELECT COALESCE(SUM(committed),0) FROM ai_requests WHERE first_live_test=1) + (SELECT COALESCE(SUM(test_settled),0) FROM ai_monthly_totals)' @('used')
        [pscustomobject]@{
            Version = $version; Connected = [long]$settings.connected -eq 1; Cap = [long]$settings.cap; Month = [long]$settings.month
            Continuity = [string]$accounting.continuity; LastAccepted = [string]$accounting.lastAccepted; Review = [long]$accounting.review -eq 1; TestUsed = [long]$test.used
        }
    }
}
function Get-PCStewardProcess { return @(Get-Process -ErrorAction SilentlyContinue | Where-Object { $_.ProcessName -like 'PCSteward.*' }) }
function Wait-PCStewardClosed {
    $told = $false
    while ((Get-PCStewardProcess).Count -gt 0) {
        if (!$told) { Write-Host 'PC Steward is open. Close it to go on (this window waits).' -ForegroundColor Yellow; $told = $true }
        Start-Sleep -Seconds 2
    }
}
# Whether the key is in Credential Manager: its name only, never the key.
function Test-PCStewardKeySaved {
    $listed = @(& cmdkey.exe /list)
    return @($listed | Where-Object { ([string]$_).Contains('target=' + $credentialTarget) }).Count -gt 0
}
function Get-PCStewardName([string[]]$Names, $Number) {
    if ($null -ne $Number -and [long]$Number -ge 0 -and [long]$Number -lt $Names.Count) { return $Names[[int]$Number] }
    return "number $Number"
}
# The newest result of each app since $Since, for the check and for the WinGet comparison, and what the requests cost.
function Read-PCStewardResults([DateTimeOffset]$Since) {
    Use-PCStewardDatabaseCopy {
        param($copy)
        $recent = { param($text) $at = [DateTimeOffset]::MinValue; [DateTimeOffset]::TryParse([string]$text, $invariant, [Globalization.DateTimeStyles]::AssumeUniversal, [ref]$at) -and $at -ge $Since }
        $names = @{}
        foreach ($product in Read-PCStewardRows $copy 'SELECT stable_key, display_name FROM canonical_products' @('key', 'name')) { $names[[string]$product.key] = [string]$product.name }
        $tables = @(Read-PCStewardRows $copy "SELECT name FROM sqlite_master WHERE type='table' AND name IN ('ai_version_findings','ai_version_shadow_results')" @('name'))
        $extras = @(Read-PCStewardRows $copy "SELECT name FROM sqlite_master WHERE type='table' AND name='ai_request_extras'" @('name')).Count -eq 1
        $checked = [ordered]@{}; $compared = [ordered]@{}
        if ($tables.Count -eq 2) {
            foreach ($row in Read-PCStewardRows $copy 'SELECT stable_product_key,verdict,reason,installed_version,page_version,quote,final_url,output_tokens,checked_at FROM ai_version_findings ORDER BY id' @('key', 'verdict', 'reason', 'installed', 'page', 'quote', 'url', 'tokens', 'at')) {
                if (& $recent $row.at) { $checked[[string]$row.key] = $row }
            }
            foreach ($row in Read-PCStewardRows $copy 'SELECT stable_product_key,winget_version,outcome,verdict,reason,page_version,output_tokens,checked_at FROM ai_version_shadow_results ORDER BY id' @('key', 'winget', 'outcome', 'verdict', 'reason', 'page', 'tokens', 'at')) {
                if (& $recent $row.at) { $compared[[string]$row.key] = $row }
            }
        }
        $searched = '0'
        if ($extras) { $searched = '(SELECT COALESCE(SUM(web_searches),0) FROM ai_request_extras x WHERE x.request_id=r.request_id)' }
        $requests = @(Read-PCStewardRows $copy "SELECT state,reason,committed,input_tokens,output_tokens,reserved_at,$searched FROM ai_requests r WHERE model_id='$model' ORDER BY reserved_at" @('state', 'reason', 'committed', 'read', 'tokens', 'at', 'searches') | Where-Object { & $recent $_.at })
        foreach ($row in @($checked.Values) + @($compared.Values)) {
            $name = $names[[string]$row.key]
            if (!$name) { $name = [string]$row.key }
            $row | Add-Member -NotePropertyName 'name' -NotePropertyValue (Format-PCStewardText $name 80)
        }
        [pscustomobject]@{ Checked = @($checked.Values); Compared = @($compared.Values); Requests = $requests }
    }
}

function Format-PCStewardRange([long[]]$Values, [string]$Note) {
    if ($Values.Count -eq 0) { return 'none reported' }
    $measure = $Values | Measure-Object -Minimum -Maximum -Average
    return "lowest $($measure.Minimum), average $([Math]::Round($measure.Average)), highest $($measure.Maximum)$Note"
}
# The site a version was read from: its name only, as text.
function Get-PCStewardSite($Url) {
    $site = $null
    if (![Uri]::TryCreate([string]$Url, [UriKind]::Absolute, [ref]$site)) { return '' }
    return (Format-PCStewardText $site.Host 80)
}

# Writes the record: what Claude found, app by app, and why it couldn't tell for the rest. Returns its path.
function Write-PCStewardRecord($Results, $Build) {
    $newer = @(); $current = @(); $why = @{}; $outOfOutput = 0
    foreach ($item in @($Results.Checked | Sort-Object { $_.name })) {
        $reason = Get-PCStewardName $reasonNames $item.reason; $verdict = Get-PCStewardName $verdictNames $item.verdict
        if ($reason -ceq 'OutputLimitReached') { $outOfOutput++ }
        $row = '| ' + (@($item.name, (Format-PCStewardText $item.installed 40), (Format-PCStewardText $item.page 40), (Get-PCStewardSite $item.url), (Format-PCStewardText $item.quote), (Format-PCStewardText $item.tokens)) -join ' | ') + ' |'
        if ($verdict -ceq 'NewerVersionFound') { $newer += $row }
        elseif ($verdict -ceq 'MatchesVendorPage') { $current += $row }
        else {
            if (!$why.ContainsKey($reason)) { $why[$reason] = @() }
            $why[$reason] += $item.name
        }
    }
    $cannotTell = 0
    $whyLines = @(foreach ($reason in @($why.Keys | Sort-Object { -$why[$_].Count }, { $_ })) {
        $cannotTell += $why[$reason].Count
        $words = $reason
        if ($reasonWords.ContainsKey($reason)) { $words = "$($reasonWords[$reason]) ($reason)" }
        "- $($why[$reason].Count), $($words): $($why[$reason] -join ', ')"
    })
    $shadow = @{ Agrees = 0; Disagrees = 0; Unknown = 0 }; $shadowRows = @()
    foreach ($item in @($Results.Compared | Sort-Object { (Get-PCStewardName $outcomeNames $_.outcome) -cne 'Disagrees' }, { $_.name })) {
        $outcome = Get-PCStewardName $outcomeNames $item.outcome; $reason = Get-PCStewardName $reasonNames $item.reason
        if ($shadow.ContainsKey($outcome)) { $shadow[$outcome]++ }
        if ($reason -ceq 'OutputLimitReached') { $outOfOutput++ }
        $shadowRows += '| ' + (@($item.name, (Format-PCStewardText $item.winget 40), (Format-PCStewardText $item.page 40), $outcome, $(if ($reason -ceq 'None') { '' } else { $reason }), (Format-PCStewardText $item.tokens)) -join ' | ') + ' |'
    }
    # The spending rules as they stand now, so a run that sent nothing can be explained from the record alone.
    $after = Read-PCStewardAiState
    $paused = 'no'
    if ($after.Review) { $paused = 'yes' }
    $spending = 'not read'
    if ($after.Version -ge $databaseVersion) { $spending = "per request $(Format-PCStewardDollars $after.Cap), per month $(Format-PCStewardDollars $after.Month), test used $(Format-PCStewardDollars $after.TestUsed) of $(Format-PCStewardDollars $envelope), earlier use $($after.Continuity), paused for review $paused" }
    $cost = [long]0; $dearest = [long]0; $searches = [long]0; $tokens = @(); $read = @()
    foreach ($request in $Results.Requests) {
        $cost += [long]$request.committed; $searches += [long]$request.searches
        if ([long]$request.committed -gt $dearest) { $dearest = [long]$request.committed }
        if ($null -ne $request.tokens) { $tokens += [long]$request.tokens }
        if ($null -ne $request.read) { $read += [long]$request.read }
    }
    $states = @($Results.Requests | Group-Object { "$($_.state)" } | Sort-Object Name | ForEach-Object { "$($_.Name) $($_.Count)" }) -join ', '
    if (!$states) { $states = 'none' }
    $lines = @(
        '# Claude version check: test results', '',
        "- Written: $((Get-Date).ToString('yyyy-MM-dd HH:mm', $invariant))",
        "- Build: $Build",
        "- New version available: $($newer.Count)",
        "- Up to date: $($current.Count)",
        "- Couldn't tell: $cannotTell",
        "- WinGet comparison: agree $($shadow.Agrees), disagree $($shadow.Disagrees), unknown $($shadow.Unknown)",
        "- Ran out of output: $outOfOutput",
        "- Input tokens per request: $(Format-PCStewardRange $read '')",
        "- Output tokens per request: $(Format-PCStewardRange $tokens " (the limit is $outputLimit, thinking included)")",
        "- Requests to Claude: $($Results.Requests.Count) ($states)",
        "- Web searches: $searches",
        "- Cost as PC Steward counts it: $(Format-PCStewardDollars $cost), dearest request $(Format-PCStewardDollars $dearest)",
        "- Spending rules after the test: $spending")
    $header = @('| App | Installed | Latest found | Found on | Quote | Output tokens |', '|---|---|---|---|---|---|')
    if ($newer.Count -gt 0) { $lines += @('', '## New version available', '') + $header + $newer }
    if ($current.Count -gt 0) { $lines += @('', '## Up to date', '') + $header + $current }
    if ($whyLines.Count -gt 0) { $lines += @('', "## Couldn't tell", '') + $whyLines }
    $lines += @('', '## Comparison with WinGet', '', '| App | WinGet | Latest found | Outcome | Why | Output tokens |', '|---|---|---|---|---|---|')
    $lines += $shadowRows
    $null = New-Item -ItemType Directory -Path $work -Force
    $record = Join-Path $work 'claude-test-results.md'
    [IO.File]::WriteAllText($record, ($lines -join "`r`n") + "`r`n", [Text.UTF8Encoding]::new($false))
    return $record
}

if ($RecordOnly) {
    if (!(Test-Path -LiteralPath $DatabasePath -PathType Leaf)) { throw "There is no PC Steward database at $DatabasePath." }
    $results = Read-PCStewardResults ([DateTimeOffset]::UtcNow.AddHours(-24))
    $record = Write-PCStewardRecord $results 'not recorded (-RecordOnly)'
    Write-Host "Results: $record"
    return
}

# 1. Where things stand on GitHub and on this PC.
$null = Invoke-PCStewardGh @('auth', 'status')
$commit = ([string](Invoke-PCStewardGh @('api', "repos/$repository/commits/$($testBranch.Replace('/', '%2F'))", '--jq', '.sha'))).Trim()
if ($commit -cnotmatch '\A[0-9a-f]{40}\z') { throw "The head of $testBranch could not be read." }
$run = @(Get-PCStewardBuildRuns | Where-Object { [string]$_.head_sha -ceq $commit -and ([string]$_.status -cne 'completed' -or [string]$_.conclusion -ceq 'success') } | Sort-Object { [long]$_.id } -Descending)
if (!$CheckOnly) { Wait-PCStewardClosed }
$state = $null
if (Test-Path -LiteralPath $DatabasePath -PathType Leaf) { $state = Read-PCStewardAiState }
Write-Host ''
Write-Host "Claude Opus 5.6 test of $testBranch at $($commit.Substring(0, 7))." -ForegroundColor Cyan
if ($run.Count -gt 0) { Write-Host "GitHub already has a build of it (run $($run[0].id), $($run[0].status))." } else { Write-Host 'GitHub has no build of it yet. Building usually takes 5 to 10 minutes.' }
$todo = @()
if ($state) {
    if ($state.Version -lt $databaseVersion) { throw "PC Steward's database is version $($state.Version), and the test build uses $databaseVersion. Update your installed PC Steward to 0.1.22 and open it once, then run this again. Nothing was changed." }
    $left = $envelope - $state.TestUsed
    Write-Host "Test allowance left: $(Format-PCStewardDollars $left) of $(Format-PCStewardDollars $envelope)."
    if ($left -lt $worstCasePerApp) { throw 'Too little of the test allowance is left for even one app. Nothing was changed.' }
    if ($state.Continuity -cin @('PriorUseUnknown', 'FreshPeriodConfirmed')) { throw 'PC Steward has recorded that earlier AI spending on this PC may be unknown, which keeps the live test closed (ADR-029). Nothing was changed.' }
    if ($state.Cap -lt $worstCasePerApp -or $state.Month -lt $envelope) { $todo += "Change limits: set 'per request' to 1 and the monthly budget to 10 or more, or PC Steward refuses the check. One app can cost up to $(Format-PCStewardDollars $worstCasePerApp), though most should cost far less. They are $(Format-PCStewardDollars $state.Cap) and $(Format-PCStewardDollars $state.Month) now." }
    if ($state.Review) { $todo += "Settings shows a pause from an earlier test. Read it, and choose 'I've reviewed this' only if it is the one you know about." }
    if ($state.Continuity -ceq 'DeclaredNoPriorUse' -and $state.LastAccepted -and $state.LastAccepted.Substring(0, 7) -cne [DateTime]::UtcNow.ToString('yyyy-MM', $invariant)) { $todo += 'Confirm the new month when Settings asks.' }
}
if ($CheckOnly) {
    foreach ($line in $todo) { Write-Host "In the app: $line" }
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
    Write-Host 'CheckOnly: nothing was changed.'
    return
}

# 2. The build, of exactly that commit.
if ($run.Count -gt 0) { $runId = [long]$run[0].id }
else {
    $before = [long]0
    foreach ($old in Get-PCStewardBuildRuns) { if ([long]$old.id -gt $before) { $before = [long]$old.id } }
    $null = Invoke-PCStewardGh @('workflow', 'run', $buildWorkflow, '--repo', $repository, '--ref', $testBranch, '-f', "model=$model")
    $runId = [long]0
    for ($attempt = 0; $runId -eq 0; $attempt++) {
        if ($attempt -ge 36) { throw "$buildWorkflow was started but no run appeared within 3 minutes. Check the Actions page, then run this script again." }
        Start-Sleep -Seconds 5
        $new = @(Get-PCStewardBuildRuns | Where-Object { [long]$_.id -gt $before } | Sort-Object { [long]$_.id })
        if ($new.Count -eq 0) { continue }
        if ([string]$new[0].head_sha -cne $commit) { throw "Run $($new[0].id) builds $($new[0].head_sha), not $commit ($testBranch moved). Run this script again." }
        $runId = [long]$new[0].id
    }
}
Write-Host "Waiting for the build: https://github.com/$repository/actions/runs/$runId"
& gh run watch $runId --repo $repository --exit-status --interval 30
if ($LASTEXITCODE -ne 0) { throw "The build (run $runId) did not finish successfully. Nothing was downloaded." }
$finished = Invoke-PCStewardGh @('api', "repos/$repository/actions/runs/$runId") | ConvertFrom-Json
if ([string]$finished.path -cne ".github/workflows/$buildWorkflow" -or [string]$finished.head_branch -cne $testBranch -or [string]$finished.head_sha -cne $commit -or [string]$finished.conclusion -cne 'success') { throw "Run $runId is not a green test build of $commit on $testBranch." }

# 3. The download, byte for byte as GitHub stored it, and every file as the build listed it.
$artifacts = Invoke-PCStewardGh @('api', "repos/$repository/actions/runs/$runId/artifacts") | ConvertFrom-Json
$artifact = @($artifacts.artifacts | Where-Object { $_.name -ceq $artifactName })
if ($artifact.Count -ne 1 -or $artifact[0].expired) { throw "Run $runId has no single, unexpired $artifactName download. Builds are kept for 7 days: start a new one on the Actions page, then run this script again." }
if ([string]$artifact[0].digest -notmatch '\Asha256:([0-9a-fA-F]{64})\z') { throw 'GitHub publishes no SHA-256 for the download.' }
$expectedZip = $Matches[1].ToUpperInvariant()
$null = New-Item -ItemType Directory -Path $work -Force
$zip = Join-Path $work 'test-build.zip'
$downloadErrors = Join-Path $work 'download-errors.txt'
Write-Host 'Downloading the test build.'
$download = Start-Process -FilePath 'gh' -ArgumentList @('api', "repos/$repository/actions/artifacts/$($artifact[0].id)/zip") -RedirectStandardOutput $zip -RedirectStandardError $downloadErrors -NoNewWindow -Wait -PassThru
if ($download.ExitCode -ne 0) { throw "The download failed (exit code $($download.ExitCode)); see $downloadErrors." }
Remove-Item -LiteralPath $downloadErrors -Force
if ((Get-PCStewardFileSha256 $zip) -cne $expectedZip) { throw 'The download is not the file GitHub recorded. Run this script again.' }
$build = Join-Path $work 'build'
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::ExtractToDirectory($zip, $build)
Remove-Item -LiteralPath $zip -Force
$manifestPath = Join-Path $build 'ai-first-live-test-manifest.json'
$manifest = [IO.File]::ReadAllText($manifestPath) | ConvertFrom-Json
if ([string]$manifest.kind -cne 'pc-steward-ai-first-live-test-build' -or [string]$manifest.sourceCommit -cne $commit -or [string]$manifest.runId -cne [string]$runId -or [string]$manifest.reviewedModel -cne $model) { throw 'The download is not the Claude Opus 5.6 test build of that commit.' }
$app = Join-Path $build 'app'
$listed = @{}
foreach ($entry in $manifest.files) { $listed[[string]$entry.path] = $entry }
$actual = @(Get-ChildItem -LiteralPath $app -Recurse -File -Force)
if ($actual.Count -ne $listed.Count -or @(Get-ChildItem -LiteralPath $build -Force).Count -ne 2) { throw 'The test build does not hold exactly the files its manifest lists.' }
foreach ($file in $actual) {
    $entry = $listed[$file.FullName.Substring($app.Length + 1).Replace('\', '/')]
    if ($null -eq $entry -or [long]$entry.bytes -ne $file.Length -or [string]$entry.sha256 -cne (Get-PCStewardFileSha256 $file.FullName)) { throw "A file is not the one the build made: $($file.FullName)" }
}
Write-Host "Checked: $($actual.Count) files match the build." -ForegroundColor Green

# 4. .NET, which the test build doesn't carry.
$runtime = [IO.File]::ReadAllText((Join-Path $app 'PCSteward.Desktop.runtimeconfig.json')) | ConvertFrom-Json
$needed = @(@($runtime.runtimeOptions.framework) + @($runtime.runtimeOptions.frameworks) | Where-Object { $_ -and $_.name })
$missing = @($needed | Where-Object {
    $major = ([string]$_.version).Split('.')[0]
    !(Test-Path -Path ([IO.Path]::Combine($env:ProgramFiles, 'dotnet', 'shared', [string]$_.name, "$major.*")))
})
if ($missing.Count -gt 0) {
    $major = ([string]$missing[0].version).Split('.')[0]
    Write-Host "The test build needs Microsoft's .NET $major Desktop Runtime, which isn't on this PC." -ForegroundColor Yellow
    if (!(Read-PCStewardYes 'Install it now with WinGet? Windows will ask for permission')) { throw "Install the .NET $major Desktop Runtime from https://dotnet.microsoft.com/download/dotnet/$major.0, then run this script again." }
    & winget install --id "Microsoft.DotNet.DesktopRuntime.$major" --exact --source winget
    if ($LASTEXITCODE -ne 0) { throw "WinGet could not install .NET (exit code $LASTEXITCODE). Install it from https://dotnet.microsoft.com/download/dotnet/$major.0, then run this script again." }
}

# 5. A copy of the app data as it was, then the test itself.
Wait-PCStewardClosed
if ($state) {
    $null = Copy-PCStewardDatabase (Join-Path $work 'app-data-before-test')
    Write-Host "Copied PC Steward's database as it was to $(Join-Path $work 'app-data-before-test')."
}
$started = [DateTimeOffset]::UtcNow
$steps = @("Settings > AI explanations > Connect Anthropic: paste your key. If you need one, make it at $keysPage.")
$steps += $todo
$steps += @(
    "Confirm prices: 4.00 input, 0.20 cached input, 20.00 output. Check them against $pricingPage, then tick the box.",
    'Updates: Check for updates, and wait for it to finish.',
    "Cyber Essentials: Check this PC. Then, under 'Check apps with AI', Prepare a check. Read what would be sent and the most it can cost, then 'Send these to Claude'. Claude searches the web for each app, so this can take a while. No page opens.",
    "Under 'How accurate is it?', Compare with WinGet. Read it, then 'Send these to Claude'.",
    'Settings > AI explanations > Disconnect, which removes your key. Then close PC Steward.')
Write-Host ''
Write-Host 'PC Steward opens now. Your part, in the app:' -ForegroundColor Cyan
for ($index = 0; $index -lt $steps.Count; $index++) { Write-Host "  $($index + 1). $($steps[$index])" }
Write-Host 'This window waits, and carries on when you close PC Steward. Keep it open.'
$null = Read-Host 'Press Enter to start'
$results = $null
while ($true) {
    $process = Start-Process -FilePath (Join-Path $app 'PCSteward.Desktop.exe') -WorkingDirectory $app -PassThru
    $process.WaitForExit()
    Wait-PCStewardClosed
    if (Test-Path -LiteralPath $DatabasePath -PathType Leaf) { $results = Read-PCStewardResults $started }
    $unfinished = @()
    if (!$results -or $results.Checked.Count -eq 0) { $unfinished += 'the check has no results yet' }
    if (!$results -or $results.Compared.Count -eq 0) { $unfinished += "the WinGet comparison has no results yet (if 'Compare with WinGet' is greyed out, answer n below and say so in the project thread)" }
    if (Test-PCStewardKeySaved) { $unfinished += 'your key is still saved on this PC (Settings > AI explanations > Disconnect)' }
    if ($unfinished.Count -eq 0) { break }
    Write-Host ''
    Write-Host "Not finished: $($unfinished -join '; ')." -ForegroundColor Yellow
    if (!(Read-PCStewardYes 'Open PC Steward again?')) { break }
}

# 6. The record.
$record = $null
if ($results -and ($results.Checked.Count -gt 0 -or $results.Compared.Count -gt 0)) {
    $record = Write-PCStewardRecord $results "$model, commit $commit, run $runId, manifest SHA-256 $(Get-PCStewardFileSha256 $manifestPath)"
    try { Set-Clipboard -Value ([IO.File]::ReadAllText($record)) } catch { Write-Warning 'The results could not be copied to the clipboard.' }
}

# 7. Tidy up: only the test build this script made.
Remove-Item -LiteralPath $build -Recurse -Force
Write-Host ''
Write-Host 'The test build was deleted. Your installed PC Steward was not changed; its app data now also holds the test results and what they cost.'
if (Test-PCStewardKeySaved) { Write-Warning "Your key is still saved in Windows Credential Manager as $credentialTarget. Remove it there." } else { Write-Host 'No Anthropic key is saved on this PC.' }
Write-Host "If you made a key only for this test, delete it at $keysPage."
if ($record) {
    Write-Host "Results: $record" -ForegroundColor Green
    Write-Host 'They are on your clipboard too: paste them into the project thread.'
    Start-Process -FilePath 'notepad.exe' -ArgumentList ('"' + $record + '"')
} else { Write-Host 'There were no results to record.' }
