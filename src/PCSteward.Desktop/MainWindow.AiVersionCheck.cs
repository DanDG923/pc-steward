using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using PCSteward.Application;
using PCSteward.Domain;
using PCSteward.Storage;

namespace PCSteward.Desktop;

/// <summary>
/// FR-AIV-01–10 (ADR-038): "Check apps with AI" on the Cyber Essentials page, for apps no update source knows. The section
/// shows how many it covers, lets the owner save a page for an app, and lists the newest stored findings ("New version available",
/// "Up to date" or "Couldn't tell"), which are notes only: they never change a check's result or offer an update. Claude searches
/// the web; PC Steward opens only pages the owner saved. A run is two owner steps: the preview
/// (exact requests built, nothing sent) and approving it, which sends exactly those requests. In a build without a
/// reviewed model for the check (every build but the Claude AI test build, until the owner ends its first-live-test mode) the run button is disabled and says why; nothing is fetched.
/// </summary>
public sealed partial class MainWindow
{
    private readonly AiVersionCheckService? aiVersionCheck;
    private AiVersionCheckState? aiVersionState;
    private bool aiVersionBusy;
    private string? aiVersionMessage;
    private TextBlock? aiVersionSaid;
    private CancellationTokenSource? aiVersionStop;

    /// <summary>The section, added under the Cyber Essentials checks once a check has run.</summary>
    private void AddAiVersionCheckSection(StackPanel panel)
    {
        if (aiVersionCheck is not AiVersionCheckService check) return;
        panel.Children.Add(StewardVisuals.SectionHeading(AiVersionCheckPresentation.Title));
        panel.Children.Add(PageCopy(AiVersionCheckPresentation.Description));
        if (aiVersionState is not AiVersionCheckState state)
        {
            panel.Children.Add(PageCopy(aiVersionBusy ? "Reading the apps and your saved results…" : "Run the check above to see which apps this can look at."));
            return;
        }

        panel.Children.Add(PageCopy(AiVersionCoverageText(state)));
        if (!check.CanCheck) panel.Children.Add(StewardVisuals.InformationBanner("Not turned on yet", AiVersionCheckService.BlockText(AiVersionCheckBlock.NotInThisBuild), "neutral"));
        if (aiVersionMessage is { } message)
        {
            TextBlock said = PageCopy(message);
            AutomationProperties.SetLiveSetting(said, AutomationLiveSetting.Polite);
            panel.Children.Add(said);
            aiVersionSaid = said;
        }
        if (aiVersionStop is { } stop)
        {
            StewardWrapPanel running = StewardVisuals.ActionRow();
            Button end = StewardVisuals.ActionButton("Stop after this app", "(the search already sent is finished and kept; no more are sent)");
            end.IsEnabled = !stop.IsCancellationRequested;
            end.Click += (_, _) =>
            {
                stop.Cancel();
                end.IsEnabled = false;
                aiVersionMessage = "Stopping once Claude has finished with this app…";
                if (aiVersionSaid is { } line) line.Text = aiVersionMessage;
            };
            running.Children.Add(end);
            panel.Children.Add(running);
        }

        StewardWrapPanel actions = StewardVisuals.ActionRow();
        Button prepare = StewardVisuals.PrimaryButton("Prepare a check…", "(shows what it can cost and exactly what would be sent; nothing is sent until you approve it)");
        prepare.IsEnabled = check.CanCheck && !aiVersionBusy && !ceChecking && !ceFixing && state.Apps.Count != 0;
        prepare.Click += async (_, _) => await PrepareAiVersionCheckAsync(check, state, prepare, compareWithWinget: false);
        actions.Children.Add(prepare);
        Button save = StewardVisuals.ActionButton("Save a page for an app…", "(PC Steward reads this page for the app instead of Claude searching the web)");
        save.IsEnabled = !aiVersionBusy && state.Apps.Count != 0;
        save.Click += async (_, _) => await SaveAiVersionPageAsync(check, state, save);
        actions.Children.Add(save);
        panel.Children.Add(actions);

        if (state.OwnerUrls.Count != 0) AddAiVersionSavedPages(panel, check, state);

        IReadOnlyList<AiVersionResultRow> results = AiVersionCheckPresentation.Results(state.Findings, state.AppNames);
        if (results.Count != 0)
        {
            panel.Children.Add(SectionHeading("Latest results", AutomationHeadingLevel.Level3));
            panel.Children.Add(StewardVisuals.InformationBanner("A guide only", "Claude can be wrong. Each result keeps the app at Confirm on the checks above, and PC Steward doesn't install these updates.", "neutral"));
            panel.Children.Add(StewardVisuals.ListCard([.. results.Take(100).Select(AiVersionResultElement)]));
        }
        AddAiVersionComparison(panel, check, state);
    }

    /// <summary>
    /// FR-AIV-09 (ADR-038 rule 20): the WinGet comparison: the same check on apps WinGet knows, scored against WinGet. Shown only where a
    /// comparison can run or has run; its results are a measure of the check and never appear as an app's result.
    /// </summary>
    private void AddAiVersionComparison(StackPanel panel, AiVersionCheckService check, AiVersionCheckState state)
    {
        if (!check.CanCheck && state.Comparison.Results.Count == 0) return;
        AiVersionComparisonView view = AiVersionCheckPresentation.Comparison(state.Comparison);
        panel.Children.Add(SectionHeading(AiVersionCheckPresentation.ComparisonTitle, AutomationHeadingLevel.Level3));
        panel.Children.Add(PageCopy(AiVersionCheckPresentation.ComparisonDescription));
        panel.Children.Add(PageCopy(view.Coverage));
        if (check.CanCheck)
        {
            StewardWrapPanel actions = StewardVisuals.ActionRow();
            Button compare = StewardVisuals.ActionButton("Compare with WinGet…", "(shows what it can cost and exactly what would be sent; nothing is sent until you approve it)");
            compare.IsEnabled = !aiVersionBusy && !ceChecking && !ceFixing && state.Comparison.Apps.Count != 0;
            compare.Click += async (_, _) => await PrepareAiVersionCheckAsync(check, state, compare, compareWithWinget: true);
            actions.Children.Add(compare);
            panel.Children.Add(actions);
        }
        if (view.Summary is not { } summary) return;
        panel.Children.Add(PageCopy(summary));
        panel.Children.Add(StewardVisuals.ListCard([.. view.Rows.Take(100).Select(AiVersionComparisonElement)]));
    }

    private static FrameworkElement AiVersionComparisonElement(AiVersionComparisonRow row)
    {
        bool disagrees = row.Outcome == AiVersionShadowOutcome.Disagrees;
        string tone = disagrees ? "attention" : "neutral";
        string label = row.Outcome switch
        {
            AiVersionShadowOutcome.Agrees => "Agrees",
            AiVersionShadowOutcome.Disagrees => "Disagrees",
            _ => "Unknown",
        };
        Border badge = StewardVisuals.Badge(label, disagrees ? "" : "", tone, $"{row.AppName}: {label}");
        return StewardVisuals.RowCard("", row.AppName, $"{row.Result} {row.Detail}", badge, tone);
    }

    private static string AiVersionCoverageText(AiVersionCheckState state)
    {
        AiVersionSourceCoverage coverage = state.Coverage;
        if (coverage.Apps == 0) return AiVersionCheckService.BlockText(AiVersionCheckBlock.NoApps);
        return AiVersionCheckPresentation.CoverageText(coverage);
    }

    private static FrameworkElement AiVersionResultElement(AiVersionResultRow row)
    {
        string tone = row.Effect == AiVersionCeEffect.ConfirmNewerAgeUnknown ? "attention" : "neutral";
        string label = AiVersionCheckPresentation.ResultLabel(row.Effect);
        Border badge = StewardVisuals.Badge(label, row.Effect == AiVersionCeEffect.ConfirmNewerAgeUnknown ? "" : "", tone, $"{row.AppName}: {label}");
        string detail = row.Evidence is { } evidence ? $"{row.Result} {evidence}" : row.Result;
        return StewardVisuals.RowCard("", row.AppName, detail, badge, tone);
    }

    /// <summary>The pages the owner saved, each with Remove.</summary>
    private void AddAiVersionSavedPages(StackPanel panel, AiVersionCheckService check, AiVersionCheckState state)
    {
        panel.Children.Add(SectionHeading("Pages you saved", AutomationHeadingLevel.Level3));
        List<FrameworkElement> rows = [];
        foreach ((string key, string url) in state.OwnerUrls.OrderBy(pair => state.AppNames.GetValueOrDefault(pair.Key, pair.Key), StringComparer.CurrentCultureIgnoreCase).Take(100))
        {
            string name = state.AppNames.GetValueOrDefault(key) ?? "An app no longer on this PC";
            Button remove = StewardVisuals.ActionButton("Remove", $"(stop using this page for {name})");
            AutomationProperties.SetName(remove, $"Remove the saved page for {name}");
            remove.IsEnabled = !aiVersionBusy;
            remove.Click += async (_, _) =>
            {
                remove.IsEnabled = false;
                bool removed = await RunAiVersionWriteAsync(token => check.RemoveOwnerUrlAsync(key, token));
                aiVersionMessage = removed ? $"The saved page for {name} was removed." : "PC Steward couldn't remove it just now. Try again later.";
                await LoadAiVersionCheckAsync();
            };
            rows.Add(StewardVisuals.RowCard("", name, url, remove));
        }
        panel.Children.Add(StewardVisuals.ListCard(rows));
    }

    /// <summary>Reads the section's state again: the apps from the latest scan, their own pages, the saved pages and stored findings.</summary>
    private async Task LoadAiVersionCheckAsync()
    {
        if (aiVersionCheck is not AiVersionCheckService check || windowClosed) return;
        IReadOnlyList<AiVersionCandidateApp> candidates = AiVersionCheckService.Candidates(viewModel.AllRows, viewModel.UpdateItems);
        IReadOnlyList<AiVersionShadowCandidate> wingetApps = AiVersionCheckService.ShadowCandidates(viewModel.AllRows, viewModel.UpdateItems);
        try
        {
            aiVersionState = await DataOperationLease.RunReadAsync(token => check.LoadAsync(candidates, wingetApps, token), CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            aiVersionState ??= AiVersionCheckState.Empty;
            aiVersionMessage = "PC Steward couldn't read the saved pages and results just now.";
        }
        RenderAiVersionCheck();
    }

    private void RenderAiVersionCheck()
    {
        if (!windowClosed && navigation.Current == ShellPage.CyberEssentials) Render();
    }

    private static async Task<bool> RunAiVersionWriteAsync(Func<CancellationToken, Task> write)
    {
        try
        {
            await DataOperationLease.RunAsync(write, CancellationToken.None);
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return false;
        }
    }

    /// <summary>FR-AIV-03: the owner picks an app and enters one page for it. The address is checked by the same rules as the app's own.</summary>
    private async Task SaveAiVersionPageAsync(AiVersionCheckService check, AiVersionCheckState state, Button invoker)
    {
        List<AiVersionLookupApp> apps = [.. state.Apps.OrderBy(app => app.DisplayName, StringComparer.CurrentCultureIgnoreCase)];
        if (apps.Count == 0) return;
        StackPanel body = new() { Spacing = StewardSpacing.Small };
        body.Children.Add(Wrapped("PC Steward will read this page when it checks this app, and Claude won't search the web for it. Use the page on the maker's website that shows the latest version."));
        ComboBox app = new() { Header = "App", ItemsSource = apps.Select(item => item.DisplayName).ToList(), SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(app, "App");
        body.Children.Add(app);
        TextBox url = new() { Header = "Page address", PlaceholderText = "https://", IsSpellCheckEnabled = false };
        AutomationProperties.SetName(url, "Page address");
        void ShowSaved()
        {
            if (app.SelectedIndex >= 0 && state.OwnerUrls.TryGetValue(apps[app.SelectedIndex].StableProductKey, out string? saved)) url.Text = saved;
        }
        app.SelectionChanged += (_, _) => ShowSaved();
        ShowSaved();
        body.Children.Add(url);
        TextBlock problem = ProblemText();
        body.Children.Add(problem);

        ContentDialog dialog = new()
        {
            XamlRoot = Content.XamlRoot,
            Title = "Save a page for an app",
            Content = new ScrollViewer { Content = body },
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close
        };
        string? savedFor = null;
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            ContentDialogButtonClickDeferral deferral = args.GetDeferral();
            try
            {
                AiVersionLookupApp chosen = apps[Math.Max(0, app.SelectedIndex)];
                AiVersionUrlProblem result = AiVersionUrlProblem.Missing;
                bool written = await RunAiVersionWriteAsync(async token => result = await check.SaveOwnerUrlAsync(chosen.StableProductKey, url.Text.Trim(), token));
                if (written && result == AiVersionUrlProblem.None) { savedFor = chosen.DisplayName; return; }
                problem.Text = written ? AiVersionCheckService.UrlProblemText(result) : "PC Steward couldn't save it just now. Try again later.";
                problem.Visibility = Visibility.Visible;
                args.Cancel = true;
            }
            finally
            {
                deferral.Complete();
            }
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || savedFor is null)
        {
            invoker.Focus(FocusState.Programmatic);
            return;
        }
        aiVersionMessage = $"The page for {savedFor} was saved.";
        await LoadAiVersionCheckAsync();
    }

    /// <summary>
    /// FR-AIV-08: reads what a run would use, fetches the pages and builds the requests (nothing reaches a model), then shows the
    /// preview. Approving it sends exactly those requests, inside the exclusive data-operation lease, and saves the findings, or, for
    /// the WinGet comparison (FR-AIV-09), only the scores.
    /// </summary>
    private async Task PrepareAiVersionCheckAsync(AiVersionCheckService check, AiVersionCheckState state, Button invoker, bool compareWithWinget)
    {
        if (aiVersionBusy || !check.CanCheck) return;
        if (HasActiveOperation) { await ShowDataOperationUnavailableAsync(); return; }
        aiVersionBusy = true;
        aiVersionMessage = "Preparing the check. Nothing is sent to AI yet.";
        RenderAiVersionCheck();
        try
        {
            AiVersionCheckReadiness ready;
            try { ready = await DataOperationLease.RunReadAsync(token => compareWithWinget ? check.ComparisonReadinessAsync(state, null, token) : check.ReadinessAsync(state, null, token), CancellationToken.None); }
            catch (Exception exception) when (exception is not OutOfMemoryException) { ready = AiVersionCheckReadiness.Blocked(AiVersionCheckBlock.Unavailable); }
            if (!ready.CanPrepare) { aiVersionMessage = ready.Why; return; }

            AiVersionRunPreview? preview;
            AiVersionPreviewView? view;
            AiVersionComparisonRun? comparison = null;
            try
            {
                if (compareWithWinget)
                {
                    (comparison, view) = await check.PrepareComparisonAsync(state, ready, CancellationToken.None);
                    preview = comparison?.Preview;
                }
                else (preview, view) = await check.PrepareAsync(state, ready, CancellationToken.None);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException) { aiVersionMessage = "PC Steward couldn't prepare the check just now. Nothing was sent."; return; }
            if (windowClosed || preview is null || view is null) return;
            // Never ask the owner to approve a run the spending rules would refuse: say which rule instead.
            AiVersionCheckReadiness sendable;
            try { sendable = await DataOperationLease.RunReadAsync(token => check.SendReadinessAsync(preview, token), CancellationToken.None); }
            catch (Exception exception) when (exception is not OutOfMemoryException) { sendable = AiVersionCheckReadiness.Blocked(AiVersionCheckBlock.Unavailable); }
            if (windowClosed) return;
            if (!sendable.CanPrepare) { aiVersionMessage = sendable.Why; return; }
            aiVersionMessage = null;
            if (!await ShowAiVersionPreviewAsync(preview, view, comparison)) { invoker.Focus(FocusState.Programmatic); return; }
            if (HasActiveOperation) { await ShowDataOperationUnavailableAsync(); return; }

            aiVersionMessage = "Claude is searching for one app at a time. This can take a while…";
            using CancellationTokenSource stop = new();
            aiVersionStop = stop;
            void Asking(int number, int total) => DispatcherQueue.TryEnqueue(() =>
            {
                if (windowClosed || !ReferenceEquals(aiVersionStop, stop) || stop.IsCancellationRequested) return;
                // Only the line changes, so the page keeps its place and the keyboard keeps its focus.
                aiVersionMessage = $"Claude is searching for app {number} of {total}. This can take a while…";
                if (aiVersionSaid is { } line) line.Text = aiVersionMessage;
            });
            RenderAiVersionCheck();
            if (comparison is not null)
            {
                IReadOnlyList<AiVersionShadowResult> compared;
                try { compared = await DataOperationLease.RunAsync(token => check.RunComparisonAsync(comparison, Asking, stop.Token, token), CancellationToken.None); }
                catch (Exception exception) when (exception is not OutOfMemoryException) { aiVersionMessage = "The comparison didn't finish. Anything already sent is recorded in your AI spending."; return; }
                aiVersionMessage = compared.Count == 0 ? "Nothing was compared: no request was sent. Settings shows your AI spending limits and any pause." : $"Comparison finished: {compared.Count} {(compared.Count == 1 ? "app" : "apps")} compared with WinGet.";
                AnnounceCompletion(OperationAnnouncements.Completed("Comparison with WinGet finished"), "ai-version-compared");
                if (advisoryAiSetup is not null) await LoadAdvisoryAiAsync();
                return;
            }
            IReadOnlyList<AiVersionFinding> findings;
            try { findings = await DataOperationLease.RunAsync(token => check.RunAsync(preview, Asking, stop.Token, token), CancellationToken.None); }
            catch (Exception exception) when (exception is not OutOfMemoryException) { aiVersionMessage = "The check didn't finish. Anything already sent is recorded in your AI spending."; return; }
            aiVersionMessage = AiVersionCheckPresentation.RunSummary(findings);
            AnnounceCompletion(OperationAnnouncements.Completed("AI app check finished"), "ai-version-checked");
            if (advisoryAiSetup is not null) await LoadAdvisoryAiAsync();
        }
        finally
        {
            aiVersionBusy = false;
            aiVersionStop = null;
            await LoadAiVersionCheckAsync();
        }
    }

    /// <summary>
    /// FR-AIV-08 (ADR-038 rule 17; outside review item 13): one line per app to send, each expandable to its exact request body; the
    /// worst case against the cap; and why every other app isn't sent. Approve is never the default. Returns true to send.
    /// </summary>
    private async Task<bool> ShowAiVersionPreviewAsync(AiVersionRunPreview preview, AiVersionPreviewView view, AiVersionComparisonRun? comparison)
    {
        StackPanel body = new() { Spacing = StewardSpacing.Small };
        body.Children.Add(Wrapped(view.Heading));
        body.Children.Add(Wrapped(view.Cost));
        if (view.Storage is { } storage) body.Children.Add(Wrapped(storage));
        body.Children.Add(Wrapped(view.Coverage));
        body.Children.Add(comparison is null
            ? StewardVisuals.InformationBanner("A guide only", "Results never offer an update and never pass a Cyber Essentials check.", "neutral")
            : StewardVisuals.InformationBanner("A test of the check", "WinGet already keeps these apps' versions. This only counts how often Claude agrees; WinGet's version isn't sent.", "neutral"));
        if (view.ToSend.Count != 0)
        {
            body.Children.Add(SectionHeading("What will be sent", AutomationHeadingLevel.Level3));
            Dictionary<string, AiVersionLookupRequest> requests = preview.Plan.Included.ToDictionary(planned => planned.Request.StableProductKey, planned => planned.Request, StringComparer.Ordinal);
            foreach (AiVersionPreviewRow row in view.ToSend)
            {
                StackPanel exact = new() { Spacing = StewardSpacing.XSmall };
                exact.Children.Add(Wrapped(row.Detail));
                TextBlock bytes = new()
                {
                    Text = requests.TryGetValue(row.StableProductKey, out AiVersionLookupRequest? request) ? request.BodyText : string.Empty,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true,
                    FontFamily = new FontFamily("Consolas")
                };
                AutomationProperties.SetName(bytes, $"The request body for {row.AppName}");
                exact.Children.Add(bytes);
                body.Children.Add(StewardVisuals.ExpanderRow("", row.AppName, $"{row.Page} · {row.WorstCase}", exact));
            }
        }
        if (view.NotSent.Count != 0)
        {
            body.Children.Add(SectionHeading("Not sent", AutomationHeadingLevel.Level3));
            foreach (AiVersionNotSentRow row in view.NotSent.Take(100)) body.Children.Add(StewardVisuals.EvidenceRow(row.AppName, row.Why));
        }
        ContentDialog dialog = new()
        {
            XamlRoot = Content.XamlRoot,
            Title = comparison is null ? AiVersionCheckPresentation.Title : "Compare with WinGet",
            Content = new ScrollViewer { Content = body },
            PrimaryButtonText = view.CanSend ? AiVersionCheckPresentation.SendLabel : string.Empty,
            CloseButtonText = view.CanSend ? "Cancel" : "Close",
            DefaultButton = ContentDialogButton.Close
        };
        bool send = await dialog.ShowAsync() == ContentDialogResult.Primary && view.CanSend;
        if (!send && !view.CanSend && preview.SettledWithoutModel.Count != 0)
        {
            // Apps settled without AI (a release feed, or no version to compare) still have a result: it is saved without asking a model.
            await RunAiVersionWriteAsync(token => comparison is null ? aiVersionCheck!.RunAsync(preview, token) : aiVersionCheck!.RunComparisonAsync(comparison, token));
        }
        return send;
    }
}
