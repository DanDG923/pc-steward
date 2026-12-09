using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using PCSteward.Application;
using PCSteward.Domain;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace PCSteward.Desktop;

public sealed partial class MainWindow
{
    // V3 step 1 (FR-CE-01–03, ADR-036): the Cyber Essentials page's state. Settings are read when the page is first opened and
    // when the owner asks to check again; results live only in memory and are never saved.
    private readonly ICeDeviceFactsSource? ceDeviceFacts;
    private readonly Func<CancellationToken, Task<IReadOnlyList<CeOutstandingUpdate>>>? ceUpdateClock;
    private IReadOnlyList<CeOutstandingUpdate>? ceOutstandingUpdates;
    private IReadOnlyList<CeInstalledApp>? ceInstalledApps;
    private readonly ICeAppCoverageSource? ceAppCoverage;
    private CeAppCoverage? ceAppCoverageFacts;
    private IReadOnlyList<CeWindowsPendingUpdate>? ceWindowsPending;

    // FR-CE-08: an imported scanner report, compared with the latest check. Kept in memory for this session only.
    private CeScanReport? ceScanReport;
    private CeScanReconciliation? ceScan;
    private CeReadinessPresentation? ceReadiness;
    private DateTimeOffset? ceCheckedAt;
    private bool ceChecking;
    private bool ceCheckFailed;

    // V3 step 3 (FR-CE-05, ADR-037): one-click settings fixes, applied by the elevated helper after the owner confirms, then
    // confirmed by a fresh check. The last result stays on the page until the next fix or check.
    private readonly ICeSettingsFixer? ceSettingsFixer;
    private IReadOnlyList<CeCheckResult>? ceResults;
    private CeFixResultPresentation? ceFixResult;
    private string? ceFixUndo;
    private bool ceFixing;

    // V3 step 4 (FR-CE-06): what the evidence report needs beyond the results: the Windows facts read with them, and the settings
    // fixes made in this session as the fresh check confirmed them. Kept in memory only, like the results.
    private CeWindowsFacts? ceWindows;
    private List<CeFixLogEntry> ceFixLog = [];

    // ADR-037 review: the facts the last check read (the confirmation shows their values and the managed-PC rule uses them), and
    // the saved record of every settings fix (item 3), which the report lists and the check after a restart completes (item 8).
    private CeDeviceFacts? ceFacts;
    private readonly ICeFixRecordStore? ceFixRecords;

    /// <summary>
    /// FR-CE-01–03 (ADR-036): the Cyber Essentials readiness check. It reads this PC's settings (no administrator permission, no
    /// network), then shows the five controls with each check's finding and, where it didn't pass, how to fix it in Windows.
    /// Nothing on this page changes a setting.
    /// </summary>
    private StackPanel BuildCyberEssentialsPage()
    {
        StackPanel panel = CreatePagePanel();
        Button check = StewardVisuals.PrimaryButton(ceReadiness is null ? CeReadinessPresenter.CheckLabel : CeReadinessPresenter.CheckAgainLabel, CeReadinessPresenter.CheckHelp);
        check.IsEnabled = !ceChecking && ceDeviceFacts is not null;
        check.Click += async (_, _) => await RunCyberEssentialsCheckAsync();
        panel.Children.Add(StewardVisuals.PageHeader(CeReadinessPresenter.Title, CeReadinessPresenter.PageDescription, action: check));
        panel.Children.Add(StewardVisuals.InformationBanner("A self-check, not a certificate", CeReadinessPresenter.Disclaimer, "neutral"));
        // Second review item 3: never closable; replaced by the imported report's name, scanner and date while one is imported.
        panel.Children.Add(ceScan is { } compared
            ? StewardVisuals.InformationBanner("Compared with a vulnerability scan", compared.SourceLine(CultureInfo.CurrentCulture), "neutral")
            : StewardVisuals.InformationBanner(CeReadinessPresenter.CoverageDisclaimerTitle, CeReadinessPresenter.CoverageDisclaimer, "attention"));

        if (ceDeviceFacts is null)
        {
            panel.Children.Add(PageCopy("The readiness check isn't available in this build."));
            return panel;
        }

        if (ceChecking)
        {
            StackPanel progress = new() { Spacing = StewardSpacing.Small };
            progress.Children.Add(new ProgressBar { IsIndeterminate = true });
            TextBlock text = new() { Text = CeReadinessPresenter.CheckingText, Style = AppStyle("StewardBodyStyle"), TextWrapping = TextWrapping.Wrap };
            AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Polite);
            progress.Children.Add(text);
            panel.Children.Add(Card(progress));
        }
        else if (ceReadiness is null && !ceCheckFailed)
        {
            _ = RunCyberEssentialsCheckAsync();
        }

        if (ceFixing)
        {
            TextBlock fixing = new() { Text = CeFixPresenter.WorkingText, Style = AppStyle("StewardBodyStyle"), TextWrapping = TextWrapping.Wrap };
            AutomationProperties.SetLiveSetting(fixing, AutomationLiveSetting.Polite);
            panel.Children.Add(Card(fixing));
        }

        if (ceFixResult is { } fixResult)
        {
            panel.Children.Add(StewardVisuals.InformationBanner(fixResult.Title, fixResult.Body, StewardStatus.ToneName(fixResult.Tone)));
            if (ceFixUndo is { } undo) panel.Children.Add(StewardVisuals.InformationBanner("How to undo", undo, "neutral"));
        }

        if (ceCheckFailed)
            panel.Children.Add(StewardVisuals.InformationBanner("Check didn't finish", "PC Steward couldn't finish reading this PC's settings. Nothing was changed. Try again.", "attention"));

        if (ceReadiness is { } readiness)
        {
            panel.Children.Add(StewardVisuals.RowCard(readiness.Glyph, readiness.Headline, readiness.Summary, tone: StewardStatus.ToneName(readiness.Tone)));
            IReadOnlyList<CeFixId> offered = ceResults is null ? [] : CeFixCatalog.Offered(ceResults, ceFacts?.Management);
            // ADR-037 review item 5: an organisation's PC gets the guided steps only, and the page says why.
            if (ceSettingsFixer is not null && ceFacts?.Management is { IsManaged: true } managed && ceResults is { } checkResults && checkResults.Any(result => CeFixCatalog.For(result) is not null))
                panel.Children.Add(StewardVisuals.InformationBanner(CeFixPresenter.ManagedTitle, CeFixPresenter.ManagedBody(managed), "neutral"));
            if (ceSettingsFixer is not null && offered.Count > 1)
            {
                Button fixAll = StewardVisuals.PrimaryButton(CeFixPresenter.FixAllLabel(offered.Count), "Change every setting below that has a one-click fix. You'll see the list first.");
                fixAll.IsEnabled = !ceFixing && !ceChecking;
                fixAll.Click += async (_, _) => await ConfirmAndApplyCeFixesAsync(offered, fixAll);
                panel.Children.Add(fixAll);
            }
            foreach (CeControlSection section in readiness.Sections)
            {
                panel.Children.Add(StewardVisuals.SectionHeading(section.Title));
                panel.Children.Add(PageCopy(section.Description));
                panel.Children.Add(StewardVisuals.ListCard([.. section.Checks.Select(CyberEssentialsCheckElement)]));
                if (section.Control == CeControl.SecurityUpdateManagement && ceOutstandingUpdates is { Count: > 0 } waiting && ceCheckedAt is { } clockAt)
                    AddCyberEssentialsPatchClock(panel, waiting, clockAt);
            }

            // FR-AIV-10: the AI page check for apps no update source knows; its findings are notes that never change a result.
            AddAiVersionCheckSection(panel);
            if (ceScan is { } scan) AddCyberEssentialsScanComparison(panel, scan);
            Button import = StewardVisuals.ActionButton(CeScanReportParser.ImportLabel, CeScanReportParser.ImportHelp);
            import.IsEnabled = !ceFixing && !ceChecking;
            import.Click += async (_, _) => await ImportCyberEssentialsScanAsync(import);
            panel.Children.Add(import);

            Button export = StewardVisuals.ActionButton(CeEvidenceReportBuilder.ExportLabel, CeEvidenceReportBuilder.ExportHelp);
            export.IsEnabled = !ceFixing && !ceChecking && ceResults is not null && ceCheckedAt is not null;
            export.Click += async (_, _) => await ExportCyberEssentialsEvidenceAsync(export);
            panel.Children.Add(export);

            if (ceCheckedAt is { } at)
                panel.Children.Add(StewardVisuals.FootNote("", CeReadinessPresenter.CheckedAtText(at, CultureInfo.CurrentCulture, TimeZoneInfo.Local) + " " + CeReadinessPresenter.RequirementsVersion));
        }

        return panel;
    }

    private FrameworkElement CyberEssentialsCheckElement(CeCheckRow row)
    {
        string tone = StewardStatus.ToneName(row.Tone);
        Border badge = StewardVisuals.Badge(row.OutcomeLabel, row.Glyph, tone, $"{row.Title}: {row.OutcomeLabel}");
        if (row.HowToFix is null) return StewardVisuals.RowCard(row.Glyph, row.Title, row.Finding, badge, tone);

        StackPanel content = new() { Spacing = StewardSpacing.Small };
        content.Children.Add(badge);
        content.Children.Add(PageCopy(row.HowToFix));
        if (row.OneClickFix is { } fix && ceSettingsFixer is not null && ceFacts?.Management?.IsManaged != true)
        {
            Button fixButton = StewardVisuals.PrimaryButton(CeFixPresenter.FixLabel + ": " + CeFixPresenter.Name(fix), CeFixPresenter.FixHelp(fix));
            fixButton.IsEnabled = !ceFixing && !ceChecking;
            fixButton.Click += async (_, _) => await ConfirmAndApplyCeFixesAsync([fix], fixButton);
            content.Children.Add(fixButton);
        }
        if (row.OpenPage is { } page)
        {
            Button open = StewardVisuals.ActionButton("Open " + ShellNavigation.TitleOf(page));
            open.Click += (_, _) => NavigateTo(page);
            content.Children.Add(open);
        }

        return StewardVisuals.ExpanderRow(row.Glyph, row.Title, row.Finding, content, tone);
    }

    private async Task RunCyberEssentialsCheckAsync()
    {
        if (ceChecking || ceDeviceFacts is null) return;
        ceChecking = true;
        ceCheckFailed = false;
        if (navigation.Current == ShellPage.CyberEssentials) Render();
        try
        {
            Task<CeAppCoverageRead?> coverage = CyberEssentialsAppCoverageAsync();
            CeDeviceFacts facts = await ceDeviceFacts.ReadAsync(CancellationToken.None);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            ceOutstandingUpdates = await CyberEssentialsOutstandingUpdatesAsync();
            IReadOnlyList<CeInstalledApp>? inventory = CyberEssentialsInstalledApps();
            CeAppCoverageRead? extra = await coverage;
            // FR-CE-10: other accounts' apps and portable programs join the list only once the main inventory exists.
            ceInstalledApps = inventory is null ? null : CePortablePrograms.Merge(inventory, extra);
            ceAppCoverageFacts = extra?.Coverage;
            facts = facts with { OutstandingAppUpdates = ceOutstandingUpdates, AppUpdatesCheckedUtc = CeReadinessPresenter.UpdateSourcesCheckedAt(viewModel.Sources), InstalledApps = ceInstalledApps, AppCoverage = ceAppCoverageFacts };
            ceWindows = facts.Windows;
            ceWindowsPending = facts.WindowsPatches?.Pending;
            if (ceScanReport is { } imported) ceScan = CeScanReconciler.Reconcile(imported, ceOutstandingUpdates, ceInstalledApps, ceWindowsPending);
            ceResults = CeReadinessRules.Evaluate(facts, now);
            ceReadiness = CeReadinessPresenter.Build(ceResults);
            ceCheckedAt = now;
            ceFacts = facts;
            await RefreshCeFixRecordsAsync(ceResults, now);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ceCheckFailed = true;
        }
        finally
        {
            ceChecking = false;
        }

        // FR-AIV-01: the AI check's apps follow the latest scan, so its section is read again with each check (local reads only).
        if (!ceCheckFailed) await LoadAiVersionCheckAsync();
        if (!windowClosed && navigation.Current == ShellPage.CyberEssentials) Render();
    }

    /// <summary>
    /// FR-CE-05 (ADR-037): shows exactly what will change and how to undo it; only after the owner confirms does PC Steward start
    /// the elevated helper (one Windows prompt for the whole list). Then it reads the settings again and shows, for each fix,
    /// whether the fresh check confirms it.
    /// </summary>
    private async Task ConfirmAndApplyCeFixesAsync(IReadOnlyList<CeFixId> fixes, Button invoker)
    {
        if (ceSettingsFixer is null || ceFixing || ceChecking || !CeFixCatalog.IsCanonicalRequest(fixes)) return;
        if (ceFacts?.Management?.IsManaged == true) return;
        StackPanel details = new() { Spacing = StewardSpacing.Small };
        details.Children.Add(PageCopy(CeFixPresenter.ConfirmIntro));
        // ADR-037 review question (b) and item 6: the values the check read, and what the same rules the helper uses would make them.
        Dictionary<CeFixId, IReadOnlyList<long?>?> shown = [];
        foreach (CeFixId fix in fixes)
        {
            IReadOnlyList<long?>? now = ceFacts is null ? null : CeFixValues.Read(fix, ceFacts);
            shown[fix] = now;
            details.Children.Add(new TextBlock { Text = CeFixPresenter.Name(fix), Style = AppStyle("StewardBodyStrongStyle"), TextWrapping = TextWrapping.Wrap });
            details.Children.Add(PageCopy(CeFixPresenter.Change(fix)));
            details.Children.Add(PageCopy(CeFixPresenter.Plan(fix, now)));
            if (ceFacts is not null && CeFixPresenter.Warning(fix, ceFacts) is { } warning)
                details.Children.Add(StewardVisuals.InformationBanner("Lockout", warning, "attention"));
            details.Children.Add(PageCopy(CeFixPresenter.Undo(fix)));
        }
        if (ceFacts?.Management is not { } management || management.DomainJoined is null || management.EntraJoined is null || management.DeviceManagement is null)
            details.Children.Add(PageCopy(CeFixPresenter.ManagementUnknown));
        details.Children.Add(PageCopy(CeFixPresenter.ConfirmFooter));
        ContentDialog confirmation = new()
        {
            XamlRoot = Content.XamlRoot,
            Title = CeFixPresenter.ConfirmTitle(fixes),
            Content = new ScrollViewer { Content = details },
            PrimaryButtonText = CeFixPresenter.ConfirmButton,
            CloseButtonText = CeFixPresenter.CancelButton,
            DefaultButton = ContentDialogButton.Close
        };
        if (await confirmation.ShowAsync() != ContentDialogResult.Primary)
        {
            invoker.Focus(FocusState.Programmatic);
            return;
        }

        ceFixing = true;
        ceFixResult = null;
        ceFixUndo = null;
        if (navigation.Current == ShellPage.CyberEssentials) Render();
        CeFixRun run;
        try
        {
            run = await ceSettingsFixer.ApplyAsync(fixes, CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            run = new(CeFixRunOutcome.NoValidAnswer, []);
        }
        finally
        {
            ceFixing = false;
        }

        IReadOnlyList<CeCheckResult>? after = null;
        if (run.Outcome is CeFixRunOutcome.Completed or CeFixRunOutcome.NoValidAnswer)
        {
            await RunCyberEssentialsCheckAsync();
            after = ceCheckFailed ? null : ceResults;
        }

        ceFixResult = CeFixPresenter.Result(run, after, shown);
        ceFixUndo = CeFixPresenter.UndoText(run);
        DateTimeOffset fixedAt = DateTimeOffset.UtcNow;
        await SaveCeFixRecordsAsync(run, ceFixResult, fixedAt);
        AnnounceCompletion(OperationAnnouncements.Completed(ceFixResult.Title), "ce-settings-fixed");
        if (!windowClosed && navigation.Current == ShellPage.CyberEssentials) Render();
    }

    /// <summary>
    /// ADR-037 review item 3: every fix the helper answered for is saved with the values it read before and after. Without a store
    /// (or if saving fails) the fixes are kept in memory for this session, so the report still lists them.
    /// </summary>
    private async Task SaveCeFixRecordsAsync(CeFixRun run, CeFixResultPresentation result, DateTimeOffset fixedAt)
    {
        IReadOnlyList<CeFixRecordDraft> drafts = CeFixRecords.Drafts(run, result, fixedAt);
        if (drafts.Count == 0) return;
        if (ceFixRecords is not null)
        {
            try
            {
                await ceFixRecords.SaveCeFixRecordsAsync(drafts, CancellationToken.None);
                await LoadCeFixLogAsync();
                return;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException) { }
        }
        ceFixLog.AddRange(drafts.Select(draft => new CeFixLogEntry(draft.AppliedAtUtc, draft.Fix, draft.Verdict, draft.Before, draft.After)));
    }

    /// <summary>
    /// ADR-037 review item 8: a fix that needed a restart is checked again by the first check after one, and its saved verdict
    /// updated. Then the report's list is read from the saved record.
    /// </summary>
    private async Task RefreshCeFixRecordsAsync(IReadOnlyList<CeCheckResult> fresh, DateTimeOffset now)
    {
        if (ceFixRecords is null) return;
        try
        {
            IReadOnlyList<CeFixRecord> records = await ceFixRecords.GetCeFixRecordsAsync(CancellationToken.None);
            DateTimeOffset bootedAt = now - TimeSpan.FromMilliseconds(Environment.TickCount64);
            IReadOnlyList<CeFixVerdictUpdate> updates = CeFixRecords.AfterRestart(records, fresh, bootedAt, now);
            if (updates.Count > 0) await ceFixRecords.UpdateCeFixVerdictsAsync(updates, CancellationToken.None);
            await LoadCeFixLogAsync();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException) { }
    }

    private async Task LoadCeFixLogAsync()
    {
        if (ceFixRecords is null) return;
        IReadOnlyList<CeFixRecord> records = await ceFixRecords.GetCeFixRecordsAsync(CancellationToken.None);
        ceFixLog = [.. records.Select(record => new CeFixLogEntry(record.AppliedAtUtc, record.Fix, record.Verdict, record.Before, record.After))];
    }

    /// <summary>
    /// FR-CE-06: saves the dated evidence report for the check on screen. A preview says what the report contains and that nothing
    /// is sent anywhere; the owner chooses where to save it.
    /// </summary>
    private async Task ExportCyberEssentialsEvidenceAsync(Button invoker)
    {
        if (ceResults is not { } results || ceCheckedAt is not { } checkedAt) return;
        StackPanel body = new() { Spacing = StewardSpacing.Small };
        body.Children.Add(PageCopy(CeEvidenceReportBuilder.PreviewBody));
        body.Children.Add(StewardVisuals.InformationBanner("Before you share it", CeEvidenceReportBuilder.PreviewWarning, "attention"));
        ContentDialog preview = new()
        {
            XamlRoot = Content.XamlRoot,
            Title = CeEvidenceReportBuilder.PreviewTitle,
            Content = new ScrollViewer { Content = body },
            PrimaryButtonText = "Choose where to save…",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close
        };
        if (await preview.ShowAsync() != ContentDialogResult.Primary)
        {
            invoker.Focus(FocusState.Programmatic);
            return;
        }

        CeEvidenceReport report = CeEvidenceReportBuilder.Build(
            new(Environment.MachineName, ProductVersion(), ceWindows, checkedAt, results, ceOutstandingUpdates, [.. ceFixLog], ceInstalledApps, ceScan, ceAppCoverageFacts, AiVersionFindings: aiVersionState?.Findings),
            CultureInfo.CurrentCulture, TimeZoneInfo.Local);
        FileSavePicker picker = new() { SuggestedFileName = Path.GetFileNameWithoutExtension(report.SuggestedFileName) };
        picker.FileTypeChoices.Add("Web page", [".html"]);
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        StorageFile? file = await picker.PickSaveFileAsync();
        if (file is null)
        {
            invoker.Focus(FocusState.Programmatic);
            return;
        }

        bool saved;
        try
        {
            await FileIO.WriteTextAsync(file, report.Html);
            saved = true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            saved = false;
        }
        AnnounceCompletion(OperationAnnouncements.Completed(saved ? "Evidence report saved" : "Evidence report not saved"), "ce-evidence-exported");
        await new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = saved ? "Evidence report saved" : "Evidence report not saved",
            Content = saved ? $"Saved as {file.Name}. Open it in a browser to read or print it." : "PC Steward couldn't write the file. Try another folder.",
            CloseButtonText = "Close"
        }.ShowAsync();
    }

    /// <summary>
    /// FR-CE-08: the owner picks a Nessus or Greenbone export; it is read on this PC as untrusted data and compared with the latest
    /// check. Findings are evidence to review: they never change a check's result.
    /// </summary>
    private async Task ImportCyberEssentialsScanAsync(Button invoker)
    {
        FileOpenPicker picker = new();
        picker.FileTypeFilter.Add(".nessus");
        picker.FileTypeFilter.Add(".xml");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        StorageFile? file = await picker.PickSingleFileAsync();
        if (file is null)
        {
            invoker.Focus(FocusState.Programmatic);
            return;
        }

        string? problem = null;
        try
        {
            if ((await file.GetBasicPropertiesAsync()).Size > (ulong)CeScanReportParser.MaximumBytes) problem = "The file is larger than 64 MB.";
            else if (CeScanReportParser.TryParse(await FileIO.ReadTextAsync(file), file.Name, Environment.MachineName, out CeScanReport? report, out CeScanImportError error) && report is not null)
            {
                ceScanReport = report;
                ceScan = CeScanReconciler.Reconcile(report, ceOutstandingUpdates, ceInstalledApps, ceWindowsPending);
            }
            else problem = error switch
            {
                CeScanImportError.UnknownFormat => "PC Steward reads Nessus (.nessus) and Greenbone XML reports only.",
                CeScanImportError.NoFindings => "The report has no findings PC Steward can read.",
                CeScanImportError.TooLarge => "The file is larger than 64 MB.",
                _ => "The file isn't a readable XML report."
            };
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            problem = "PC Steward couldn't read the file.";
        }

        if (problem is not null)
            await new ContentDialog { XamlRoot = Content.XamlRoot, Title = "Report not imported", Content = problem, CloseButtonText = "Close" }.ShowAsync();
        else AnnounceCompletion(OperationAnnouncements.Completed("Scanner report imported"), "ce-scan-imported");
        if (navigation.Current == ShellPage.CyberEssentials) Render();
    }

    /// <summary>FR-CE-08: what the imported scan found that PC Steward doesn't show, and the reverse.</summary>
    private static void AddCyberEssentialsScanComparison(StackPanel panel, CeScanReconciliation scan)
    {
        panel.Children.Add(StewardVisuals.SectionHeading("Compared with a vulnerability scan"));
        panel.Children.Add(PageCopy(scan.Headline + " " + CeScanAccuracy.Line(scan)));
        List<FrameworkElement> rows = [];
        foreach (CeScanMatch match in scan.ScannerOnly.Take(50))
        {
            string label = CeScanText.SeverityLabel(match.Finding.Severity);
            rows.Add(StewardVisuals.RowCard("\uE7BA", match.Finding.Title, CeScanText.Detail(match), StewardVisuals.Badge(label, "\uE7BA", "attention", $"{match.Finding.Title}: {label}"), "attention"));
        }
        foreach (string item in scan.PcStewardOnly.Take(50))
            rows.Add(StewardVisuals.RowCard("\uE895", item, "PC Steward shows this; the scanner didn't report it."));
        if (rows.Count != 0) panel.Children.Add(StewardVisuals.ListCard(rows));
        panel.Children.Add(PageCopy(CeScanText.Summary(scan)));
    }

    /// <summary>
    /// FR-CE-04: app updates still waiting, with when each was first seen. Null when update checks are off, no source has been
    /// checked yet, every source failed, or the saved checks can't be read, so the readiness check says "not checked" instead of
    /// passing on no evidence.
    /// </summary>
    private async Task<IReadOnlyList<CeOutstandingUpdate>?> CyberEssentialsOutstandingUpdatesAsync()
    {
        if (ceUpdateClock is null || !viewModel.IsUpdateSourceEnabled || !CeReadinessPresenter.AnyUpdateSourceChecked(viewModel.Sources)) return null;
        try
        {
            // A pin, ignore or skip never hides a waiting update from the clock; it is marked so the page and report say so.
            return CeReadinessPresenter.WithOwnerHolds(await ceUpdateClock(CancellationToken.None), viewModel.UpdateItems);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>FR-CE-10: other accounts' apps and portable programs; null when the search isn't available or failed.</summary>
    private async Task<CeAppCoverageRead?> CyberEssentialsAppCoverageAsync()
    {
        if (ceAppCoverage is null) return null;
        try
        {
            return await ceAppCoverage.ReadAsync(CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>FR-CE-04: installed apps from the latest scan, for the end-of-support list and the apps to confirm; null before the first scan.</summary>
    private IReadOnlyList<CeInstalledApp>? CyberEssentialsInstalledApps() =>
        viewModel.LastScanAt is null && viewModel.AllRows.Count == 0 ? null : [.. viewModel.AllRows.Select(row => new CeInstalledApp(row.Name, string.IsNullOrWhiteSpace(row.Version) ? null : row.Version,
            CeReadinessPresenter.LacksUpdateEvidence(row.Status)) { StableProductKey = row.StableProductKey })];

    /// <summary>FR-CE-04: the 14-day clock under Security update management, most urgent first.</summary>
    private void AddCyberEssentialsPatchClock(StackPanel panel, IReadOnlyList<CeOutstandingUpdate> waiting, DateTimeOffset now)
    {
        panel.Children.Add(StewardVisuals.SectionHeading(CeReadinessPresenter.PatchClockTitle, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level3));
        panel.Children.Add(PageCopy(CeReadinessPresenter.PatchClockDescription));
        List<FrameworkElement> rows = [];
        foreach (CePatchClockRow row in CeReadinessPresenter.PatchClock(waiting, now, CultureInfo.CurrentCulture, TimeZoneInfo.Local))
        {
            string tone = StewardStatus.ToneName(row.Tone);
            Border due = StewardVisuals.Badge(row.Due, row.State == CePatchState.Overdue ? "\uE7BA" : "\uE823", tone, $"{row.Name}: {row.Due}");
            rows.Add(StewardVisuals.RowCard("\uE895", row.Name, row.OwnerHold is { } held ? $"{row.Versions} · {row.Since} · {held}" : $"{row.Versions} · {row.Since}", due, tone));
        }
        panel.Children.Add(StewardVisuals.ListCard(rows));
        Button open = StewardVisuals.ActionButton("Open Updates");
        open.Click += (_, _) => NavigateTo(ShellPage.Updates);
        panel.Children.Add(open);
    }
}
