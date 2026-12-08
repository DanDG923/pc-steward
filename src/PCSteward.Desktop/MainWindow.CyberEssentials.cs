using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using PCSteward.Application;
using PCSteward.Domain;

namespace PCSteward.Desktop;

public sealed partial class MainWindow
{
    // V3 step 1 (FR-CE-01–03, ADR-036): the Cyber Essentials page's state. Settings are read when the page is first opened and
    // when the owner asks to check again; results live only in memory and are never saved.
    private readonly ICeDeviceFactsSource? ceDeviceFacts;
    private CeReadinessPresentation? ceReadiness;
    private DateTimeOffset? ceCheckedAt;
    private bool ceChecking;
    private bool ceCheckFailed;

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

        if (ceCheckFailed)
            panel.Children.Add(StewardVisuals.InformationBanner("Check didn't finish", "PC Steward couldn't finish reading this PC's settings. Nothing was changed. Try again.", "attention"));

        if (ceReadiness is { } readiness)
        {
            panel.Children.Add(StewardVisuals.RowCard(readiness.Glyph, readiness.Headline, readiness.Summary, tone: StewardVisuals.ToneName(readiness.Tone)));
            foreach (CeControlSection section in readiness.Sections)
            {
                panel.Children.Add(StewardVisuals.SectionHeading(section.Title));
                panel.Children.Add(PageCopy(section.Description));
                panel.Children.Add(StewardVisuals.ListCard([.. section.Checks.Select(CyberEssentialsCheckElement)]));
            }

            if (ceCheckedAt is { } at)
                panel.Children.Add(StewardVisuals.FootNote("", CeReadinessPresenter.CheckedAtText(at, CultureInfo.CurrentCulture, TimeZoneInfo.Local) + " " + CeReadinessPresenter.RequirementsVersion));
        }

        return panel;
    }

    private FrameworkElement CyberEssentialsCheckElement(CeCheckRow row)
    {
        string tone = StewardVisuals.ToneName(row.Tone);
        Border badge = StewardVisuals.Badge(row.OutcomeLabel, row.Glyph, tone, $"{row.Title}: {row.OutcomeLabel}");
        if (row.HowToFix is null) return StewardVisuals.RowCard(row.Glyph, row.Title, row.Finding, badge, tone);

        StackPanel content = new() { Spacing = StewardSpacing.Small };
        content.Children.Add(badge);
        content.Children.Add(PageCopy(row.HowToFix));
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
            CeDeviceFacts facts = await ceDeviceFacts.ReadAsync(CancellationToken.None);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            facts = facts with { AppUpdatesWaiting = CyberEssentialsAppUpdatesWaiting(now) };
            ceReadiness = CeReadinessPresenter.Build(CeReadinessRules.Evaluate(facts, now));
            ceCheckedAt = now;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ceCheckFailed = true;
        }
        finally
        {
            ceChecking = false;
        }

        if (!windowClosed && navigation.Current == ShellPage.CyberEssentials) Render();
    }

    /// <summary>
    /// Ready app updates from the latest saved check, as Home counts them. Null when update checks are off or no source has been
    /// checked yet, so the readiness check says "not checked" instead of passing on no evidence.
    /// </summary>
    private int? CyberEssentialsAppUpdatesWaiting(DateTimeOffset now)
    {
        if (!viewModel.IsUpdateSourceEnabled || viewModel.Sources.Count == 0) return null;
        IReadOnlyList<UpdateJobRecord> jobs = UpdateJobHistory.Group(updateHistory);
        IReadOnlyList<ActivityEntry> activity = ActivityPresenter.Entries(jobs, scanRuns, activeDecisions, manualMappings, viewModel.AllRows, packageNames: viewModel.PackageNames);
        HomePresentation home = HomePresenter.Build(new HomeInputs(viewModel.AllRows, viewModel.UpdateDetails, viewModel.IsUpdateSourceEnabled, viewModel.Sources,
            activeDecisions, [.. jobs], activity, viewModel.LastScanAt, now, LastBootAt()));
        return home.ReadyKeys.Count;
    }
}
