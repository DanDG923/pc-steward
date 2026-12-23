using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using PCSteward.Domain;
using PCSteward.Persistence.Sqlite;

namespace PCSteward.Application.IntegrationTests;

/// <summary>
/// Owner request 2026-12-22: scripts/Start-PCStewardClaudeTest.ps1, the owner's one command for the Claude host test
/// (docs/review/AI_VERSION_CHECK_HOST_TEST.md). It reads the results straight from PC Steward's database, so these tests keep its
/// copies of the app's numbers right and, on Windows, run its reading and scoring in Windows PowerShell 5.1 on a real database.
/// The build, download and launch steps need the owner's GitHub sign-in and aren't run here.
/// </summary>
[TestClass]
public sealed class ClaudeHostTestScriptTests
{
    private static readonly string[] MadeByTheScript = ["$folder", "$work", "$downloadErrors", "$zip", "$build"];

    [TestMethod]
    [TestCategory("FR-AIV-09")]
    public void ItsCopiesOfTheAppsNumbersAreTheApps()
    {
        string script = Script();
        Assert.AreEqual(List<AiVersionReason>(), Regex.Match(script, @"\$reasonNames = @\((.*?)\)").Groups[1].Value);
        Assert.AreEqual(List<AiVersionVerdict>(), Regex.Match(script, @"\$verdictNames = @\((.*?)\)").Groups[1].Value);
        Assert.AreEqual(List<AiVersionShadowOutcome>(), Regex.Match(script, @"\$outcomeNames = @\((.*?)\)").Groups[1].Value);
        StringAssert.Contains(script, "$envelope = " + AdvisoryAiReservationRule.TestEnvelopeFor(AdvisoryAiProviderId.Anthropic).Value.ToString(CultureInfo.InvariantCulture) + "\n");
        // FR-AIV-12: one search's worst case at the prices the script asks the owner to confirm.
        AdvisoryAiTariff prices = new(1, AiVersionLookupModels.DefaultModelId, "standard", new(4_000_000), new(200_000), new(20_000_000), DateTimeOffset.UtcNow);
        AiVersionLookupInput input = AiVersionSearchInput.Create("Example Viewer", null, null, null)!;
        Assert.AreEqual(AiVersionRequestProblem.None, AiVersionSearchInput.TryBuild("viewer", input, AiVersionLookupModels.ClaudeOpus56Candidate, AiVersionSearchTerms.Limits, out AiVersionLookupRequest? search));
        StringAssert.Contains(script, "$worstCasePerApp = " + search!.WorstCase(prices).Value.ToString(CultureInfo.InvariantCulture) + "\n");
        Assert.IsLessThan(1_000_000, search.WorstCase(prices).Value, "the script tells the owner to set $1 per request");
        StringAssert.Contains(script, "$outputLimit = " + AiVersionSearchTerms.Limits.MaximumOutputTokens.ToString(CultureInfo.InvariantCulture) + "\n");
        StringAssert.Contains(script, "$model = '" + AiVersionLookupModels.DefaultModelId + "'\n");
        StringAssert.Contains(script, "$credentialTarget = '" + AdvisoryAiProviders.Anthropic.CredentialTarget + "'\n");
        StringAssert.Contains(script, "$pricingPage = '" + AdvisoryAiProviders.Anthropic.PricingPage.AbsoluteUri + "'\n");

        // The database version: an installed PC Steward that is older would refuse a database the test build had upgraded.
        int newest = Directory.EnumerateFiles(Path.Combine(FindRepositoryRoot(), "src", "PCSteward.Persistence.Sqlite"), "*.cs")
            .SelectMany(file => Regex.Matches(File.ReadAllText(file), @"INTO schema_migrations\(version\) VALUES \((\d+)\)"))
            .Max(match => int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture));
        StringAssert.Contains(script, "$databaseVersion = " + newest.ToString(CultureInfo.InvariantCulture) + "\n");
    }

    [TestMethod]
    [TestCategory("FR-AIV-09")]
    public void ItLeavesTheKeyThePricesAndTheApprovalToTheOwnerAndNeverPublishes()
    {
        string script = Script();
        string code = string.Join("\n", script.Split('\n').Where(line => !line.TrimStart().StartsWith('#')));
        StringAssert.Contains(script, "if ($PSVersionTable.PSEdition -ne 'Desktop') { throw 'Run this script in Windows PowerShell 5.1 (powershell.exe).' }");
        StringAssert.Contains(script, "$testBranch = 'v3/ce-plus'");
        Assert.IsFalse(Regex.IsMatch(script, @"[^\x00-\x7F]"), "Windows PowerShell 5.1 reads a script without a BOM as ANSI");
        Assert.IsFalse(Regex.IsMatch(code, @"phase/4-beta|'main'|'push'|'merge'|'tag'|'release'|'-X'|signtool|Set-AuthenticodeSignature|Publish-PCSteward", RegexOptions.IgnoreCase), "it only starts the test build and downloads it");
        Assert.IsFalse(Regex.IsMatch(code, @"CredRead|CredEnumerate|cmdkey(\.exe)? /(add|generic|delete)|SecureString|ANTHROPIC_API_KEY|sk-ant|auth', 'token'|api\.anthropic\.com", RegexOptions.IgnoreCase), "it never handles a key or calls Anthropic");
        Assert.IsFalse(Regex.IsMatch(code, @"Start-Process[^\n]*(https?:|Page|Uri)|explorer|Invoke-Item", RegexOptions.IgnoreCase), "it opens no web page (owner request 2026-12-22)");
        Assert.IsFalse(Regex.IsMatch(code, @"Read-Host[^\n]*version", RegexOptions.IgnoreCase), "it asks the owner for no version");
        Assert.IsFalse(Regex.IsMatch(code, @"SendKeys|UIAutomation|SendInput|mouse_event", RegexOptions.IgnoreCase), "it never presses anything in the app");
        Assert.IsFalse(Regex.IsMatch(code, @"\b(INSERT|UPDATE|DELETE|DROP|ALTER|CREATE)\s+(INTO|FROM|TABLE|INDEX|ai_)", RegexOptions.IgnoreCase), "it only reads, and only from a copy");
        StringAssert.Contains(script, "if ((Get-PCStewardFileSha256 $zip) -cne $expectedZip) { throw");
        // A file is started only after every file was checked, and only what the script made is deleted.
        Assert.IsLessThan(script.IndexOf("'PCSteward.Desktop.exe')", StringComparison.Ordinal), script.IndexOf("A file is not the one the build made", StringComparison.Ordinal));
        foreach (Match removed in Regex.Matches(code, @"Remove-Item -LiteralPath (\S+)"))
            CollectionAssert.Contains(MadeByTheScript, removed.Groups[1].Value);
    }

    [TestMethod]
    [TestCategory("FR-AIV-09")]
    public async Task ItRecordsBothSamplesFromARealDatabaseWithoutChangingIt()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("The script needs Windows PowerShell 5.1 and Windows' own SQLite; this is Windows-CI evidence.");
        string folder = Path.Combine(Path.GetTempPath(), "pcsteward-claude-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string database = Path.Combine(folder, "pcsteward.db");
            await SeedAsync(database);
            byte[] before = await File.ReadAllBytesAsync(database);

            string output = await RunAsync(["-RecordOnly", "-DatabasePath", database, "-WorkRoot", Path.Combine(folder, "work")]);

            string record = await File.ReadAllTextAsync(Directory.EnumerateFiles(Path.Combine(folder, "work"), "claude-test-results.md", SearchOption.AllDirectories).Single());
            StringAssert.Contains(record, "- New version available: 1", output);
            StringAssert.Contains(record, "- Up to date: 0");
            StringAssert.Contains(record, "- Couldn't tell: 3");
            StringAssert.Contains(record, "- Spending rules after the test: per request $0.2500, per month $200.0000, test used $0.1200 of $10.0000, earlier use NotEstablished, paused for review no");
            StringAssert.Contains(record, "- WinGet comparison: agree 1, disagree 1, unknown 1");
            StringAssert.Contains(record, "- Ran out of output: 2");
            StringAssert.Contains(record, "- Requests to Claude: 2 (Settled 1, Uncertain 1)");
            StringAssert.Contains(record, "- Web searches: 2");
            StringAssert.Contains(record, "- Cost as PC Steward counts it: $0.1200, dearest request $0.1000");
            StringAssert.Contains(record, "- Input tokens per request: lowest 9000, average 9000, highest 9000");
            StringAssert.Contains(record, "- Output tokens per request: lowest 812, average 812, highest 812 (the limit is 8192, thinking included)");
            StringAssert.Contains(record, "| Example \u00C9ditor | 1.4.2 | 1.5.0 | www.example.com | Example / Editor 1.5.0 | 812 |");
            StringAssert.Contains(record, "- 1, Claude ran out of output (OutputLimitReached): viewer");
            StringAssert.Contains(record, "- 2, not sent to Claude: paid requests are paused (SpendingPaused): paused, paused-too");
            Assert.IsFalse(record.Contains("last-week", StringComparison.Ordinal), "only this test's results are recorded");
            Assert.IsLessThan(record.IndexOf("| agrees |", StringComparison.Ordinal), record.IndexOf("| differs |", StringComparison.Ordinal), "disagreements come first");
            CollectionAssert.AreEqual(before, await File.ReadAllBytesAsync(database), "PC Steward's own database isn't written to");
            Assert.IsEmpty(Directory.EnumerateDirectories(Path.Combine(folder, "work"), "reading-*", SearchOption.AllDirectories), "the copy it read is deleted");
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    private static async Task SeedAsync(string path)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        SqliteDatabase store = new(path);
        await store.MigrateAsync(CancellationToken.None);
        await store.PromoteAsync([new CanonicalProduct(Guid.NewGuid(), "editor", "Example \u00C9ditor")], [], CancellationToken.None);
        AiVersionFinding editor = new("editor", AiVersionVerdict.NewerVersionFound, AiVersionReason.None, "1.4.2", "1.5.0", "Example |\nEditor 1.5.0", AiVersionSourceOrigin.WebSearch,
            new Uri("https://www.example.com/download"), new Uri("https://www.example.com/download"), now, null, null, "claude-opus-5-6", now)
        { ReadBy = AiVersionReadMethod.WebSearch, ModelOutputTokens = 812 };
        await store.SaveFindingsAsync([
            editor with { StableProductKey = "last-week", CheckedAtUtc = now.AddDays(-7) },
            editor,
            AiVersionFinding.UnknownFor("viewer", AiVersionReason.OutputLimitReached, "3.0", now),
            AiVersionFinding.UnknownFor("paused", AiVersionReason.SpendingPaused, "3.0", now),
            AiVersionFinding.UnknownFor("paused-too", AiVersionReason.SpendingPaused, "3.0", now)], CancellationToken.None);
        AiVersionShadowResult agrees = new("agrees", "2.0", AiVersionShadowOutcome.Agrees, AiVersionVerdict.NewerVersionFound, AiVersionReason.None, "2.0", "claude-opus-5-6", 512, now);
        await store.SaveShadowResultsAsync([
            agrees,
            agrees with { StableProductKey = "differs", WingetVersion = "2.1", Outcome = AiVersionShadowOutcome.Disagrees },
            agrees with { StableProductKey = "ran-out", Outcome = AiVersionShadowOutcome.Unknown, Verdict = AiVersionVerdict.Unknown, Reason = AiVersionReason.OutputLimitReached, PageVersion = null }], CancellationToken.None);

        Guid searched = Guid.NewGuid();
        string at = now.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        string request = "INSERT INTO ai_requests(request_id,period,model_id,model_profile_version,tariff_version,settings_version,input_token_bound,max_output_tokens,reservation,committed,first_live_test,state,reason,above_reservation,reserved_at,input_tokens,output_tokens) VALUES ";
        await using SqliteConnection connection = new(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        await connection.OpenAsync();
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = $"INSERT INTO ai_tariffs VALUES (1,'claude-opus-5-6','standard',4000000,200000,20000000,'{at}'); " +
            request + $"('{searched:D}',202612,'claude-opus-5-6',1,1,1,150000,8192,783840,20000,1,'Settled','Settled',0,'{at}',9000,812); " +
            $"INSERT INTO ai_request_extras VALUES ('{searched:D}',2,0,0); " +
            request + $"('{Guid.NewGuid():D}',202612,'claude-opus-5-6',1,1,1,150000,8192,783840,100000,1,'Uncertain','Timeout',0,'{at}',NULL,NULL);";
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<string> RunAsync(string[] arguments)
    {
        ProcessStartInfo start = new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"))
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        // Windows PowerShell must not load PowerShell 7's modules, whose folders a test run started from pwsh passes on.
        start.Environment.Remove("PSModulePath");
        foreach (string argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", ScriptPath() }.Concat(arguments)) start.ArgumentList.Add(argument);
        using Process process = Process.Start(start) ?? throw new InvalidOperationException("powershell.exe");
        Task<string> error = process.StandardError.ReadToEndAsync();
        string output = await process.StandardOutput.ReadToEndAsync();
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(120));
        await process.WaitForExitAsync(deadline.Token);
        output += await error;
        Assert.AreEqual(0, process.ExitCode, output);
        return output;
    }

    private static string List<T>() where T : struct, Enum =>
        string.Join(", ", Enum.GetValues<T>().Select((value, index) =>
        {
            Assert.AreEqual(index, Convert.ToInt32(value, CultureInfo.InvariantCulture), "the script finds a name by its place");
            return "'" + value + "'";
        }));

    private static string Script() => File.ReadAllText(ScriptPath()).Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string ScriptPath() => Path.Combine(FindRepositoryRoot(), "scripts", "Start-PCStewardClaudeTest.ps1");

    private static string FindRepositoryRoot()
    {
        for (DirectoryInfo? current = new(AppContext.BaseDirectory); current is not null; current = current.Parent)
            if (File.Exists(Path.Combine(current.FullName, "PCSteward.slnx"))) return current.FullName;
        throw new InvalidOperationException("Repository root was not found.");
    }
}
