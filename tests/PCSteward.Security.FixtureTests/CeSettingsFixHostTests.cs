using System.Diagnostics;
using System.Globalization;
using System.Security.Principal;
using PCSteward.Domain;
using PCSteward.Execution;

namespace PCSteward.Security.FixtureTests;

/// <summary>
/// ADR-037 review item 4, on a disposable machine: each fix runs from at least two starting states, set with Windows' own tools
/// (<c>reg</c>, <c>net user</c>, <c>secedit</c>), and the values the elevated helper's Windows code reports are compared with
/// what Windows' own tools read back (<c>reg query</c>, <c>net user</c>, <c>net accounts</c>). It also records which value
/// <c>NetUserModalsGet</c> reports for "locked until an administrator unlocks it".
/// <para>
/// It changes security settings, so it runs only on a GitHub-hosted runner, as an administrator, when
/// <c>scripts/Test-CeSettingsFixHostCI.ps1</c> asks for it. Anywhere else it is inconclusive and changes nothing. The owner's VM
/// run (docs/review/ADR-037_VM_RUNBOOK.md) covers the desktop, the prompt and the signed helper launch, which this doesn't.
/// </para>
/// </summary>
[TestClass]
public sealed class CeSettingsFixHostTests
{
    private const string Explorer = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer";
    private const string SystemPolicies = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";

    public TestContext TestContext { get; set; } = null!;

    private static void RequireDisposableHost()
    {
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("PCSTEWARD_CE_FIX_DISPOSABLE_HOST") != "1" ||
            Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" || Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted")
            Assert.Inconclusive("Changes security settings: runs only on a disposable GitHub-hosted runner through Test-CeSettingsFixHostCI.ps1.");
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            Assert.Inconclusive("Needs an administrator on the disposable runner.");
    }

    [TestMethod]
    [TestCategory("CeFixDisposableHost")]
    public void AutoPlayFromFourStartingStates()
    {
        RequireDisposableHost();
        _ = Run("reg.exe", "delete", Explorer, "/v", "NoDriveTypeAutoRun", "/f");
        Expect(CeFixId.AutoPlayOff, CeFixApplyOutcome.Applied, "n", "255");
        Assert.AreEqual(255L, RegDword(Explorer, "NoDriveTypeAutoRun"), "reg query after: not set before");

        SetDword(Explorer, "NoDriveTypeAutoRun", 0x91);
        Expect(CeFixId.AutoPlayOff, CeFixApplyOutcome.Applied, "145", "255");
        Assert.AreEqual(255L, RegDword(Explorer, "NoDriveTypeAutoRun"), "reg query after: Windows' default 0x91");

        SetDword(Explorer, "NoDriveTypeAutoRun", 0x3FF);
        Expect(CeFixId.AutoPlayOff, CeFixApplyOutcome.AlreadySet, "1023", null);
        Assert.AreEqual(0x3FFL, RegDword(Explorer, "NoDriveTypeAutoRun"), "a stricter value is left alone");

        Check(Run("reg.exe", "add", Explorer, "/v", "NoDriveTypeAutoRun", "/t", "REG_SZ", "/d", "145", "/f"));
        CeFixApplyResult wrongKind = new WindowsCeSettingsMachine().Apply(CeFixId.AutoPlayOff);
        Log(wrongKind);
        Assert.AreEqual(CeFixApplyOutcome.Failed, wrongKind.Outcome, "a value of another kind is never overwritten");
        StringAssert.Contains(Run("reg.exe", "query", Explorer, "/v", "NoDriveTypeAutoRun").Output, "REG_SZ");
        _ = Run("reg.exe", "delete", Explorer, "/v", "NoDriveTypeAutoRun", "/f");
    }

    [TestMethod]
    [TestCategory("CeFixDisposableHost")]
    public void GuestFromTwoStartingStates()
    {
        RequireDisposableHost();
        Check(Run("net.exe", "user", "Guest", "/active:yes"));
        Assert.AreEqual("Yes", NetValue(Run("net.exe", "user", "Guest").Output, "Account active"));
        Expect(CeFixId.GuestAccountOff, CeFixApplyOutcome.Applied, "0", "1");
        Assert.AreEqual("No", NetValue(Run("net.exe", "user", "Guest").Output, "Account active"), "net user after");

        Expect(CeFixId.GuestAccountOff, CeFixApplyOutcome.AlreadySet, "1", null);
        Assert.AreEqual("No", NetValue(Run("net.exe", "user", "Guest").Output, "Account active"));
    }

    [TestMethod]
    [TestCategory("CeFixDisposableHost")]
    public void LockoutFromFiveStartingStates()
    {
        RequireDisposableHost();
        // Never locks: the threshold becomes 10; a duration shorter than the window is raised to it.
        SetLockout("LockoutBadCount = 0");
        CeFixApplyResult never = Apply(CeFixId.LockoutAtTen);
        Assert.AreEqual(CeFixApplyOutcome.Applied, never.Outcome);
        Assert.AreEqual(0L, never.Before![2]);
        CollectionAssert.AreEqual(CeFixValues.Planned(CeFixId.LockoutAtTen, never.Before)!.ToArray(), never.After!.ToArray());
        AssertNetAccounts(never.After!, "threshold 0");

        // Too lax, timed: only the threshold changes.
        SetLockout("LockoutBadCount = 50", "LockoutDuration = 30", "ResetLockoutCount = 15");
        Expect(CeFixId.LockoutAtTen, CeFixApplyOutcome.Applied, "1800,900,50", "1800,900,10");
        AssertNetAccounts(Values("1800,900,10"), "threshold 50");

        // Already stricter: nothing is written.
        SetLockout("LockoutBadCount = 5", "LockoutDuration = 60", "ResetLockoutCount = 30");
        Expect(CeFixId.LockoutAtTen, CeFixApplyOutcome.AlreadySet, "3600,1800,5", null);
        AssertNetAccounts(Values("3600,1800,5"), "threshold 5");

        // Until an administrator unlocks it (Group Policy's -1): the duration is never weakened.
        SetLockout("LockoutBadCount = 20", "LockoutDuration = -1", "ResetLockoutCount = 30");
        CeFixApplyResult forever = Apply(CeFixId.LockoutAtTen);
        TestContext.WriteLine($"ADR-037 verify: NetUserModalsGet reports Group Policy's lockout duration -1 as {forever.Before![0]} (0x{forever.Before[0]:X}); net accounts says \"{NetValue(Run("net.exe", "accounts").Output, "Lockout duration (minutes)")}\" before the fix.");
        Assert.AreEqual(CeFixApplyOutcome.Applied, forever.Outcome);
        Assert.IsTrue(new CeLockoutPolicy((uint)forever.Before[0]!.Value, 0, 0).UntilAdministratorUnlocks, "the rule recognises Windows' forever value");
        CollectionAssert.AreEqual(new long?[] { forever.Before[0], 1800, 10 }, forever.After!.ToArray(), "the duration stays as it was");
        Assert.AreEqual("Never", NetValue(Run("net.exe", "accounts").Output, "Lockout duration (minutes)"), "net accounts after: still until an administrator unlocks");
        Assert.AreEqual("10", NetValue(Run("net.exe", "accounts").Output, "Lockout threshold"));

        // Group Policy's 0, which its editor also shows as "until an administrator unlocks it". Recorded; never weakened.
        (int exit, string output) = SetLockoutSoft("LockoutBadCount = 20", "LockoutDuration = 0", "ResetLockoutCount = 30");
        if (exit != 0)
        {
            TestContext.WriteLine($"ADR-037 verify: secedit refused LockoutDuration = 0 ({exit}): {output.Trim()}");
            return;
        }
        CeFixApplyResult zero = Apply(CeFixId.LockoutAtTen);
        TestContext.WriteLine($"ADR-037 verify: Group Policy's lockout duration 0 reads as {zero.Before?[0]}; net accounts says \"{NetValue(Run("net.exe", "accounts").Output, "Lockout duration (minutes)")}\" after the fix.");
        Assert.AreEqual(CeFixApplyOutcome.Applied, zero.Outcome);
        Assert.AreEqual(zero.Before![0], zero.After![0], "a duration Windows treats as forever is never changed");
        Assert.AreEqual(10L, zero.After[2]);
    }

    [TestMethod]
    [TestCategory("CeFixDisposableHost")]
    public void UacFromThreeStartingStates()
    {
        RequireDisposableHost();
        // Windows reads these at the next restart; the runner is never restarted and is discarded after the job.
        SetDword(SystemPolicies, "EnableLUA", 0);
        SetDword(SystemPolicies, "ConsentPromptBehaviorAdmin", 0);
        Expect(CeFixId.UacOn, CeFixApplyOutcome.AppliedRestartNeeded, "0,0", "1,5");
        Assert.AreEqual(1L, RegDword(SystemPolicies, "EnableLUA"));
        Assert.AreEqual(5L, RegDword(SystemPolicies, "ConsentPromptBehaviorAdmin"));

        SetDword(SystemPolicies, "ConsentPromptBehaviorAdmin", 0);
        Expect(CeFixId.UacOn, CeFixApplyOutcome.Applied, "1,0", "1,5");
        Assert.AreEqual(5L, RegDword(SystemPolicies, "ConsentPromptBehaviorAdmin"));

        SetDword(SystemPolicies, "ConsentPromptBehaviorAdmin", 2);
        Expect(CeFixId.UacOn, CeFixApplyOutcome.AlreadySet, "1,2", null);
        Assert.AreEqual(2L, RegDword(SystemPolicies, "ConsentPromptBehaviorAdmin"), "a stricter prompt is left alone");
    }

    // ---- Helpers ------------------------------------------------------------------------------------------------------------

    private CeFixApplyResult Apply(CeFixId fix)
    {
        CeFixApplyResult result = new WindowsCeSettingsMachine().Apply(fix);
        Log(result);
        Assert.IsNotNull(result.Before, "the helper read the setting before writing");
        Assert.IsTrue(CeFixValues.IsValid(fix, result.Before));
        return result;
    }

    /// <summary>Expected values as text: "1800,900,10", with n for "not set".</summary>
    private static long?[] Values(string text) =>
        [.. text.Split(',').Select(part => part == "n" ? (long?)null : long.Parse(part, NumberStyles.Integer, CultureInfo.InvariantCulture))];

    private void Expect(CeFixId fix, CeFixApplyOutcome outcome, string beforeText, string? afterText)
    {
        long?[] before = Values(beforeText);
        long?[]? after = afterText is null ? null : Values(afterText);
        CeFixApplyResult result = Apply(fix);
        Assert.AreEqual(outcome, result.Outcome, fix.ToString());
        CollectionAssert.AreEqual(before, result.Before!.ToArray(), $"{fix}: values before");
        if (after is null) Assert.IsNull(result.After, $"{fix}: nothing written");
        else CollectionAssert.AreEqual(after, result.After!.ToArray(), $"{fix}: values after");
    }

    private void Log(CeFixApplyResult result) =>
        TestContext.WriteLine($"{result.Fix}: {result.Outcome}; before [{Text(result.Before)}]; after [{Text(result.After)}]");

    private static string Text(IReadOnlyList<long?>? values) =>
        values is null ? "none" : string.Join(", ", values.Select(value => value?.ToString(CultureInfo.InvariantCulture) ?? "not set"));

    private static void AssertNetAccounts(IReadOnlyList<long?> values, string state)
    {
        string output = Run("net.exe", "accounts").Output;
        Assert.AreEqual(values[2] == 0 ? "Never" : values[2]!.Value.ToString(CultureInfo.InvariantCulture), NetValue(output, "Lockout threshold"), $"{state}: threshold");
        Assert.AreEqual((values[0]!.Value / 60).ToString(CultureInfo.InvariantCulture), NetValue(output, "Lockout duration (minutes)"), $"{state}: duration");
        Assert.AreEqual((values[1]!.Value / 60).ToString(CultureInfo.InvariantCulture), NetValue(output, "Lockout observation window (minutes)"), $"{state}: window");
    }

    private static void SetLockout(params string[] lines) => Check(SetLockoutSoft(lines));

    /// <summary>Applies a security template with only these account-lockout lines, as Group Policy would.</summary>
    private static (int Exit, string Output) SetLockoutSoft(params string[] lines)
    {
        string folder = Directory.CreateTempSubdirectory("pcsteward-cefix-").FullName;
        string template = Path.Combine(folder, "lockout.inf");
        File.WriteAllLines(template, ["[Unicode]", "Unicode=yes", "[System Access]", .. lines, "[Version]", "signature=\"$CHICAGO$\"", "Revision=1"]);
        (int exit, string output) = Run("secedit.exe", "/configure", "/db", Path.Combine(folder, "lockout.sdb"), "/cfg", template, "/areas", "SECURITYPOLICY", "/quiet");
        Directory.Delete(folder, recursive: true);
        return (exit, output);
    }

    private static void SetDword(string key, string name, int value) =>
        Check(Run("reg.exe", "add", key, "/v", name, "/t", "REG_DWORD", "/d", value.ToString(CultureInfo.InvariantCulture), "/f"));

    /// <summary>The DWORD <c>reg query</c> reports, or null when it isn't set.</summary>
    private static long? RegDword(string key, string name)
    {
        (int exit, string output) = Run("reg.exe", "query", key, "/v", name);
        if (exit != 0) return null;
        string line = output.Split('\n').Single(text => text.TrimStart().StartsWith(name + " ", StringComparison.OrdinalIgnoreCase));
        string hex = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries)[^1];
        return long.Parse(hex.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
    }

    /// <summary>The value after a label in <c>net</c>'s English output.</summary>
    private static string NetValue(string output, string label)
    {
        string line = output.Split('\n').First(text => text.StartsWith(label, StringComparison.Ordinal));
        return line[label.Length..].Trim().TrimStart(':').Trim();
    }

    private static void Check((int Exit, string Output) run) => Assert.AreEqual(0, run.Exit, run.Output);

    private static (int Exit, string Output) Run(string tool, params string[] arguments)
    {
        ProcessStartInfo start = new(Path.Combine(Environment.SystemDirectory, tool))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        using Process process = Process.Start(start) ?? throw new InvalidOperationException(tool);
        Task<string> error = process.StandardError.ReadToEndAsync();
        string output = process.StandardOutput.ReadToEnd();
        if (!process.WaitForExit(60_000)) { process.Kill(); Assert.Fail($"{tool} didn't finish."); }
        return (process.ExitCode, output + error.Result);
    }
}
