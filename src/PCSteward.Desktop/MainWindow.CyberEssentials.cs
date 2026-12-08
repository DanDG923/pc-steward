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
    private readonly Func<CancellationToken, Task<IReadOnlyList<CeOutstandingUpdate>>>? ceUpdateClock;
    private IReadOnlyList<CeOutstandingUpdate>? ceOutstandingUpdates;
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
            panel.Children.Add(StewardVisuals.RowCard(readiness.Glyph, readiness.Headline, readiness.Summary, tone: StewardStatus.ToneName(readiness.Tone)));
            foreach (CeControlSection section in readiness.Sections)
            {
                panel.Children.Add(StewardVisuals.SectionHeading(section.Title));
                panel.Children.Add(PageCopy(section.Description));
                panel.Children.Add(StewardVisuals.ListCard([.. section.Checks.Select(CyberEssentialsCheckElement)]));
                if (section.Control == CeControl.SecurityUpdateManagement && ceOutstandingUpdates is { Count: > 0 } waiting && ceCheckedAt is { } clockAt)
                    AddCyberEssentialsPatchClock(panel, waiting, clockAt);
            }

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
            ceOutstandingUpdates = await CyberEssentialsOutstandingUpdatesAsync();
            facts = facts with { OutstandingAppUpdates = ceOutstandingUpdates, InstalledApps = CyberEssentialsInstalledApps() };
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
    /// FR-CE-04: app updates still waiting, with when each was first seen. Null when update checks are off, no source has been
    /// checked yet, or the saved checks can't be read, so the readiness check says "not checked" instead of passing on no evidence.
    /// </summary>
    private async Task<IReadOnlyList<CeOutstandingUpdate>?> CyberEssentialsOutstandingUpdatesAsync()
    {
        if (ceUpdateClock is null || !viewModel.IsUpdateSourceEnabled || viewModel.Sources.Count == 0) return null;
        try
        {
            return await ceUpdateClock(CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>FR-CE-04: installed apps from the latest scan, for the end-of-support list; null before the first scan.</summary>
    private IReadOnlyList<CeInstalledApp>? CyberEssentialsInstalledApps() =>
        viewModel.LastScanAt is null && viewModel.AllRows.Count == 0 ? null : [.. viewModel.AllRows.Select(row => new CeInstalledApp(row.Name, string.IsNullOrWhiteSpace(row.Version) ? null : row.Version))];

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
            rows.Add(StewardVisuals.RowCard("\uE895", row.Name, $"{row.Versions} · {row.FirstSeen}", due, tone));
        }
        panel.Children.Add(StewardVisuals.ListCard(rows));
        Button open = StewardVisuals.ActionButton("Open Updates");
        open.Click += (_, _) => NavigateTo(ShellPage.Updates);
        panel.Children.Add(open);
    }
}
