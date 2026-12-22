using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using PCSteward.AdvisoryAi.Windows;
using PCSteward.Application;
using PCSteward.Diagnostics;
using PCSteward.Execution;
using PCSteward.Persistence.Sqlite;
using PCSteward.Provider.WinGet;
using PCSteward.Provider.Chocolatey;
using PCSteward.Storage;
using PCSteward.Scheduling.Windows;
using System.Security.Principal;
using Windows.ApplicationModel.DataTransfer;

namespace PCSteward.Desktop;

public partial class App : global::Microsoft.UI.Xaml.Application
{
    private Window? activeWindow;

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // Qualification probe spec rev 4 §5.1 (review M3): classify first, before the gate below. A probe or malformed start
        // never reaches that gate, reset handling, the database or any window; the probe's result file is authoritative (§5.4).
        QualificationProbeLaunch launch = QualificationProbeEntry.Classify(Environment.GetCommandLineArgs());
        if (launch != QualificationProbeLaunch.Normal)
        {
            Environment.Exit(launch == QualificationProbeLaunch.Probe
                ? QualificationProbeEntry.Run(QualificationProbeLaunchGate.TryAcquire)
                : QualificationProbeEntry.MalformedExitCode);
            return;
        }
        // Common current-user gate (Global SID gate, then legacy Local v1). The held session is passed through reset
        // completion and initial loading via the bootstrap scope: no recursive acquisition.
        CurrentUserDataOperationSession? session;
        try { session = CurrentUserDataOperationSession.TryAcquire(TimeSpan.Zero, CancellationToken.None); }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ActivateWindow(new StartupFailureWindow(exception));
            return;
        }
        if (session is null)
        {
            ActivateWindow(new DataOperationBusyWindow());
            return;
        }
        using IDisposable bootstrapScope = DataOperationLease.EnterBootstrap(session);
        try
        {
        InventoryExperienceViewModel viewModel = new();
        string stateDirectory = FactoryReset.GetStateRoot();
        WindowsCurrentUserScheduledTaskRegistrar scheduleRegistrar = new(Path.Combine(AppContext.BaseDirectory, "PCSteward.ScheduledHost.exe"));
        // Task 71 (T71-01): the AI test build shares the installed copy's data, ledger, task and key, so it leaves any reset state
        // alone and stops here, before a schedule or key callback, a migration or a fresh store.
        FactoryResetStartup startup = FactoryReset.RecoverAtStartup(scheduleRegistrar.EnsureAbsentAsync, RemoveAdvisoryAiKeysAsync, PCSteward.Domain.AdvisoryAiFirstLiveTestBuild.IsTestBuild, stateDirectory);
        if (startup.Kind == FactoryResetStartupKind.RefusedInTestBuild)
        {
            ActivateWindow(new TestBuildResetPendingWindow());
            return;
        }
        if (startup.Kind == FactoryResetStartupKind.NeedsAttention)
        {
            ActivateWindow(new ResetRecoveryWindow(startup.Result));
            return;
        }
        bool showPostResetOnboarding = startup.Kind == FactoryResetStartupKind.Onboarding;
        Directory.CreateDirectory(stateDirectory);
        SqliteDatabase database = new(Path.Combine(stateDirectory, "pcsteward.db"), new ChocolateyHelperVersionGrammar());
        database.MigrateAsync(CancellationToken.None).GetAwaiter().GetResult();
        // FR-AI-06: saved AI explanations past their 30 days are removed at every start, not only when another one is saved.
        _ = database.RemoveExpiredExplanationsAsync(DateTimeOffset.UtcNow, CancellationToken.None).GetAwaiter().GetResult();
        DataOperationLease.ConfigureReconciliation(new UpdateDispatchReconciliation(database).ReconcileAsync);
        // An unresolved update barrier keeps read-only UI available; every mutating operation fails closed until reconciled.
        try { DataOperationLease.ReconcileBootstrap(CancellationToken.None); }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException) { }
        if (showPostResetOnboarding && !database.IsFreshResetStoreAsync(CancellationToken.None).GetAwaiter().GetResult())
        {
            ActivateWindow(new ResetRecoveryWindow(new FactoryResetResult(false, [new FactoryResetResidual("Fresh store", "VerificationFailed", "Post-reset defaults or prior state could not be verified.")])));
            return;
        }
        List<ILocalInventoryProvider> providers = [];
        providers.AddRange([new RegistryLocalInventoryProvider(), new MsixLocalInventoryProvider(() => viewModel.Connectors.Single(connector => connector.Name == "Current-user AppX/MSIX catalog").IsEnabled), new WingetLocalInventoryProvider(() => viewModel.Connectors.Single(connector => connector.Name == "WinGet installed inventory").IsEnabled), new ChocolateyLocalInventoryProvider(() => viewModel.Connectors.Single(connector => connector.Name == "WinGet package sources").IsEnabled)]);
        IReadOnlyCollection<IUpdateSourceConnector> updateSources = [
            new WingetUpdateSourceConnector("winget"),
            new WingetUpdateSourceConnector("msstore"),
            new ChocolateyUpdateSourceConnector()
        ];
        InventoryWorkflow workflow = new(
            database,
            database,
            database,
            providers,
            new BoundedScanEventSink(),
            database,
            database,
            updateSources,
            new CompositePostUpdatePackageInventory([new WingetPostUpdatePackageInventory(), new ChocolateyPostUpdatePackageInventory()]),
            new CompositeStructuredUpdateCandidateAuthority([new WingetStructuredUpdateCandidateAuthority(), new ChocolateyUpdateSourceConnector()]),
            database,
            UpdateExecutionCapabilities.UserAndMachine);
        DownloadedArtifactCache downloads = new(database);
        // Stage C4 (Task 54 R1, FR-UPD-15): per-user WinGet updates run only through the reviewed executor, from the reviewed
        // operation whose Silent mode was bound at review. Phase D stage D4b, stage 3: whole-PC WinGet updates run only from their
        // frozen WinGetMachineSilentV1 operation on the protocol-2 helper (protocol 1 is retired).
        // Task 71: the AI test build composes no elevated runner, so even a machine-wide job that got past the window's refusal
        // could not ask Windows for permission from the test build's folder.
        ApprovedUpdateExecutor executor = new(new NonElevatedUpdateRunner(new WingetReviewedUserUpdateExecutor()),
            PCSteward.Domain.AdvisoryAiFirstLiveTestBuild.IsTestBuild ? null : WingetMachineUpdateComposition.CreateElevatedRunner());
        PackageDerivedRunningApplicationDetector runningApplications = new();
        SequentialUpdateBatchCoordinator coordinator = new(executor, workflow, database, runningApplications,
            events: new BoundedUpdateExecutionEventSink());
        // Task 73 Phase 6 review M2: a batch review shares one fresh inventory observation; each app is still re-prepared alone before it starts.
        WingetMachineInstallerEvidenceSource machineEvidence = new(new ReviewDownloadFolders(downloads.CacheRoot));
        ReviewedUpdateExecutionWorkflow updates = new(workflow.PrepareApprovedUpdateSelectionAsync, new UpdateJobApprovalService(database), coordinator, runningApplications,
            prepareSelections: workflow.PrepareApprovedUpdateSelectionsAsync, requestingUserSid: CurrentUserSid,
            // D4b: a whole-PC review reads its installer evidence from its own non-elevated winget download, into a review folder
            // that storage creates and deletes under the download cache. The same source proves the architecture of a 64-bit app
            // registered in the 32-bit view (design note PHASE_D4B_32BIT_REGISTERED_APPS_DESIGN §3.3).
            machineInstallerEvidence: machineEvidence, architectureProof: machineEvidence,
            // D7 (per-user vendor installers): a per-user review reads and binds the installer WinGet would use (no download), and
            // Confirm reads it again before approval.
            userInstallerEvidence: new WingetUserInstallerEvidenceSource());
        // Chocolatey Confirm design §3 item 1: the single production composition of the Chocolatey client self-update's reviewed
        // dispatch pipeline. It runs under the common current-user gate and the durable store; nothing is observed or started until
        // the owner opens the review, and Confirm stays refused while owner admission is not compiled in.
        ChocolateyClientUpdateComposition chocolateyClientUpdates = new(DataOperationLease.RunReviewedUpdateAsync, database,
            (operation, token) => DataOperationLease.RunAsync(cancellation => database.SaveReviewedOperationAsync(operation, cancellation), token),
            async token =>
            {
                try { return await DataOperationLease.RunReadAsync(cancellation => database.GetReviewedUpdateHistoryAsync(ChocolateyClientUpdateAttention.HistoryWindow, cancellation), token); }
                catch (Exception exception) when (exception is not OutOfMemoryException) { return null; }
            });
        // Chocolatey package Confirm addendum §5: the single production composition of the package route's reviewed dispatch
        // pipeline, over the same gate, store, draft save and history read. Nothing is checked or started until the owner opens a
        // package review, and Confirm stays refused while its own owner admission is not compiled in.
        ChocolateyPackageUpdateComposition chocolateyPackageUpdates = new(DataOperationLease.RunReviewedUpdateAsync, database,
            (operation, token) => DataOperationLease.RunAsync(cancellation => database.SaveReviewedOperationAsync(operation, cancellation), token),
            async token =>
            {
                try { return await DataOperationLease.RunReadAsync(cancellation => database.GetReviewedUpdateHistoryAsync(ChocolateyClientUpdateAttention.HistoryWindow, cancellation), token); }
                catch (Exception exception) when (exception is not OutOfMemoryException) { return null; }
            });
        (AdvisoryAiSetupService? Setup, AdvisoryAiExplainService? Explain) advisoryAi = CreateAdvisoryAi(database);
        // Independent review L5 (FR-UPD-15, ADR-031): a fault building the compiled reviewed-release list never fails startup; it shows as unavailable.
        MainWindow window = new(workflow, viewModel, downloads, updates, database, new ScheduledCheckRegistrationService(scheduleRegistrar), database, database, ChocolateyReviewedRouteProbe.ProbeSplitTokenState, ChocolateyClientReleaseCatalogFacts.ReadOrUnavailable(() => ChocolateyClientReleaseCatalog.Current), ChocolateyInstalledClientProbe.ObserveAsync, chocolateyClientUpdates.CreateSession, chocolateyPackageUpdates.CreateSession, CreateDiagnostics(database), showPostResetOnboarding, () => AcknowledgeOnboarding(stateDirectory, database), advisoryAi.Setup, advisoryAi.Explain, new PCSteward.Readiness.Windows.WindowsCeDeviceFactsSource(),
            // FR-CE-04a: before the clock is read, release dates still missing are asked of WinGet (outside the data lease) and saved.
            token => CeReleaseDateRefresh.ReadClockAsync(cancellation => DataOperationLease.RunReadAsync(database.GetCeReleaseDatesToReadAsync, cancellation),
                new WingetReleaseDateSource(), (answers, cancellation) => DataOperationLease.RunAsync(inner => database.SaveCeReleaseDatesAsync(answers, inner), cancellation),
                cancellation => DataOperationLease.RunReadAsync(database.GetCeOutstandingUpdatesAsync, cancellation), token),
            CeSettingsFixComposition.Create(), new PCSteward.Inventory.Windows.WindowsCeAppCoverageSource(), new GatedCeFixRecordStore(database), CreateAiVersionCheck(database));
        ActivateWindow(window);
        }
        catch (Exception exception)
        {
            ActivateWindow(new StartupFailureWindow(exception));
        }
        finally { session.Dispose(); }
    }

    /// <summary>
    /// Task 64 stage 4 (FR-DIA-01, ADR-027): the diagnostic timeline's one composition. PC Steward's own history is read under the
    /// common data gate; the four Windows readers are the read-only, unelevated, allowlisted readers. The account and computer names
    /// are redacted from anything kept. A collection is created only when the owner has agreed to one.
    /// </summary>
    private static DiagnosticsServices CreateDiagnostics(SqliteDatabase database)
    {
        GatedDiagnosticAppHistory history = new(database);
        PCSteward.Domain.DiagnosticRedactionContext redaction = IdentityRedaction();
        return new(database, () => new DiagnosticCollectionOrchestrator([new PcStewardHistoryDiagnosticReader(history), .. PCSteward.Diagnostics.Windows.WindowsDiagnosticReaders.Create()], redaction));
    }

    /// <summary>The PC's computer, account and domain names, redacted from diagnostic records and from AI drafts, edits and answers.</summary>
    private static PCSteward.Domain.DiagnosticRedactionContext IdentityRedaction()
    {
        string[] identity = [.. new[] { Environment.MachineName, Environment.UserName, Environment.UserDomainName }.Where(token => !string.IsNullOrWhiteSpace(token)).Distinct(StringComparer.OrdinalIgnoreCase)];
        return new(identity);
    }

    /// <summary>Reads PC Steward's update history for a diagnostic collection under the same gate as every other read.</summary>
    private sealed class GatedDiagnosticAppHistory(IDiagnosticAppHistorySource history) : IDiagnosticAppHistorySource
    {
        public Task<(IReadOnlyList<DiagnosticAppHistoryEntry?> Entries, bool MoreMatched)> GetUpdateHistoryBetweenAsync(DateTimeOffset fromUtc, DateTimeOffset toUtc, int maximumEntries, CancellationToken cancellationToken) =>
            DataOperationLease.RunReadAsync(token => history.GetUpdateHistoryBetweenAsync(fromUtc, toUtc, maximumEntries, token), cancellationToken);
    }

    /// <summary>
    /// Task 67 stages 4b and 4c (ADR-028, addendum A1): AI is composed only when this build has a reviewed model. Then the provider's
    /// exact Credential Manager store and its transport are its one adapter pair, shared by set-up and by "Explain with AI…", whose
    /// one request workflow runs under the compiled paid-request policy. Composing them reads and sends nothing. Otherwise nothing
    /// AI-related is composed: Settings only says what this version offers and no row offers "Explain with AI…".
    /// </summary>
    private static (AdvisoryAiSetupService? Setup, AdvisoryAiExplainService? Explain) CreateAdvisoryAi(SqliteDatabase database)
    {
        AdvisoryAiAvailability availability = AdvisoryAiAvailability.Current;
        if (!availability.CanSetUp || availability.Provider is not PCSteward.Domain.AdvisoryAiProvider provider) return (null, null);
        AdvisoryAiProviderAdapters adapters = provider.Id switch
        {
            PCSteward.Domain.AdvisoryAiProviderId.OpenAI => new((new WindowsCredentialManagerStore(provider), new OpenAiResponsesTransport())),
            // ADR-038 "First use": Anthropic's key, for the AI version check, which sends through its own client. Set-up connects,
            // replaces and removes it; explanations have no Anthropic transport, so none is offered.
            PCSteward.Domain.AdvisoryAiProviderId.Anthropic => AdvisoryAiProviderAdapters.KeyOnly(new WindowsCredentialManagerStore(provider)),
            _ => new()
        };
        AdvisoryAiSetupService setup = new(database, database, adapters, availability, () => DateTimeOffset.UtcNow);
        if (!adapters.TryGet(provider.Id, out _, out _)) return (setup, null);
        AdvisoryAiRequestWorkflow workflow = new(database, database, adapters, database, PCSteward.Domain.AdvisoryAiModelProfiles.Reviewed,
            PCSteward.Domain.AdvisoryAiBuildPolicy.PaidRequests, () => DateTimeOffset.UtcNow, AdvisoryAiClockWatch.ForSystem());
        AdvisoryAiExplainService explain = new(database, database, database, workflow, availability, () => DateTimeOffset.UtcNow, IdentityRedaction());
        return (setup, explain);
    }

    /// <summary>
    /// FR-AIV-01–10 (ADR-038): the AI check for apps no update source knows. The saved pages, stored findings and the apps'
    /// own addresses (read by their own registry reader, never the scan) are always composed. The page fetcher, the Claude transport
    /// and the ledgered client are composed only when this build has a reviewed model for the check, which only the Claude AI test
    /// build has (ADR-038 "First use"); every other build fetches and sends nothing. Composing reads and sends nothing.
    /// </summary>
    private static AiVersionCheckService CreateAiVersionCheck(SqliteDatabase database)
    {
        PCSteward.Domain.AdvisoryAiProvider anthropic = PCSteward.Domain.AdvisoryAiProviders.Anthropic;
        IReadOnlyList<PCSteward.Domain.AdvisoryAiModelProfile> reviewed = PCSteward.Domain.AdvisoryAiModelProfiles.Reviewed;
        AiVersionCheckRunParts? run = null;
        if (reviewed.Any(model => model.Provider == anthropic.Id))
        {
            PCSteward.Domain.AdvisoryAiPaidRequestMode mode = PCSteward.Domain.AdvisoryAiBuildPolicy.PaidRequests;
            WindowsCredentialManagerStore key = new(anthropic);
            IAiVersionModelClient model = new AiVersionLedgeredModelClient(database, database, key, new AnthropicVersionLookupClient(mode, reviewed), reviewed, mode,
                () => DateTimeOffset.UtcNow, AdvisoryAiClockWatch.ForSystem());
            run = new(new AiVersionLookupWorkflow(new VersionPageFetcher(), model, () => DateTimeOffset.UtcNow), database, database, reviewed, key, mode);
        }
        PCSteward.Inventory.Windows.RegistryDeclaredUrlReader addresses = new(new PCSteward.Inventory.Windows.WindowsUninstallRegistry());
        return new(database, token => Task.Run<IReadOnlyCollection<AiVersionDeclaredUrls>?>(() => addresses.ReadAll(token).Apps, token), run, () => DateTimeOffset.UtcNow, IdentityRedaction());
    }

    /// <summary>
    /// ADR-028 "Factory reset" and ADR-029 (Task 67 stage 4b): the reset's one AI step. For every registered provider it runs the
    /// same compiled removal of that provider's one exact Credential Manager entry, with absence verified by a fresh read, and
    /// returns true only when every entry is verifiably gone. It reads nothing else, needs no database and makes no network call.
    /// It runs only while a reset is pending or its first-run setup is open (start-up verification and Continue), never at ordinary
    /// start-up.
    /// </summary>
    private static async Task<bool> RemoveAdvisoryAiKeysAsync(CancellationToken cancellationToken)
    {
        foreach (PCSteward.Domain.AdvisoryAiProvider provider in PCSteward.Domain.AdvisoryAiProviders.All)
        {
            AdvisoryAiCredentialRemoval removal = await new WindowsCredentialManagerStore(provider).RemoveAndVerifyAsync(cancellationToken).ConfigureAwait(false);
            if (removal is not (AdvisoryAiCredentialRemoval.Removed or AdvisoryAiCredentialRemoval.AlreadyAbsent)) return false;
        }
        return true;
    }

    /// <summary>Stage C4: the current Windows account's SID, frozen into a per-user reviewed operation (data only).</summary>
    private static string? CurrentUserSid()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        return identity.User?.Value;
    }

    private static FactoryResetResult AcknowledgeOnboarding(string stateDirectory, SqliteDatabase database)
    {
        // Codex security scan finding 3: Continue re-checks that the store at the path is still the fresh one.
        try { return DataOperationLease.RunResetControlSynchronous(() => FactoryReset.AcknowledgeOnboarding(stateDirectory, () => database.IsFreshResetStoreAsync(CancellationToken.None).GetAwaiter().GetResult(), RemoveAdvisoryAiKeysAsync)); }
        catch (InvalidOperationException)
        {
            return new(false, [new FactoryResetResidual("Data operation", "ActiveOperation", "Another PC Steward operation still owns the data-operation gate.")]);
        }
    }

    private void ActivateWindow(Window window)
    {
        activeWindow = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(activeWindow, window)) activeWindow = null;
        };
        window.Activate();
    }
}

internal sealed class DataOperationBusyWindow : Window
{
    public DataOperationBusyWindow()
    {
        Title = "PC Steward is busy";
        Content = StartupNotice.Build(this, "", "Another PC Steward operation is still active",
            "PC Steward did not start a scan or change local state. Wait for the other operation to finish, then restart PC Steward.", null);
    }
}

internal sealed class ResetRecoveryWindow : Window
{
    public ResetRecoveryWindow(FactoryResetResult result)
    {
        Title = "PC Steward reset needs attention";
        Content = StartupNotice.Build(this, "", "Factory reset is incomplete",
            "PC Steward did not reopen prior data. Close applications holding the listed items and restart PC Steward to retry.",
            StartupNoticeText.ResidualDetails(result.Residuals.Select(item => (item.Category, item.Reason, item.Detail))));
    }
}

/// <summary>Task 71 (T71-01): the AI test build found a reset that the installed copy started, and left it alone.</summary>
internal sealed class TestBuildResetPendingWindow : Window
{
    public TestBuildResetPendingWindow()
    {
        Title = AppIdentity.WindowName;
        Content = StartupNotice.Build(this, "\uE7BA", "A factory reset is still pending", AppIdentity.TestBuildResetPending, null);
    }
}

internal sealed class StartupFailureWindow : Window
{
    public StartupFailureWindow(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        Title = "PC Steward needs attention";
        Content = StartupNotice.Build(this, "", "PC Steward could not finish starting",
            "No scan or update was started. Select Copy details and include the diagnostic when reporting this problem.",
            StartupNoticeText.ExceptionDetails(exception.GetType().Name, exception.Message));
    }
}

/// <summary>
/// Task 73 Phase 4 (audit P-L5): the shared look of the startup busy, reset-recovery and startup-failure windows — the app canvas, a
/// card with an icon and heading, selectable diagnostic details with "Copy details", and "Close" as the clear next action. It only
/// presents: it never retries, resets, deletes or starts anything, and each window's start-up decision is made before it is shown.
/// </summary>
internal static class StartupNotice
{
    public static UIElement Build(Window window, string glyph, string heading, string message, string? details)
    {
        ArgumentNullException.ThrowIfNull(window);
        WindowDisplay.ResizeEffective(window, 720, details is null ? 420 : 560);
        StackPanel content = new() { Spacing = StewardSpacing.Medium };
        StackPanel title = new() { Orientation = Orientation.Horizontal, Spacing = StewardSpacing.Medium };
        title.Children.Add(new FontIcon { Glyph = glyph, FontSize = 24, Foreground = StewardVisuals.Brush("StewardBrandBrush"), VerticalAlignment = VerticalAlignment.Center });
        title.Children.Add(StewardVisuals.PageTitle(heading));
        content.Children.Add(title);
        content.Children.Add(new TextBlock { Text = message, Style = StewardVisuals.Style("StewardBodyStyle"), TextWrapping = TextWrapping.Wrap });
        StewardWrapPanel actions = StewardVisuals.ActionRow();
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        if (details is not null)
        {
            TextBlock detailText = new() { Text = details, IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("Consolas"), Foreground = StewardVisuals.Brush("StewardTextBrush") };
            AutomationProperties.SetName(detailText, "Details: " + details);
            content.Children.Add(new Border { Background = StewardVisuals.Brush("StewardSurfaceSubtleBrush"), BorderBrush = StewardVisuals.Brush("StewardBorderBrush"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(StewardSpacing.Medium), Child = detailText });
            TextBlock status = new() { Style = StewardVisuals.Style("StewardDescriptionStyle"), TextWrapping = TextWrapping.Wrap };
            AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
            content.Children.Add(status);
            Button copy = StewardVisuals.ActionButton(StartupNoticeText.CopyDetailsLabel, "to the clipboard");
            copy.Style = StewardVisuals.Style("StewardButtonStyle");
            copy.Click += (_, _) =>
            {
                try
                {
                    DataPackage package = new();
                    package.SetText(details);
                    Clipboard.SetContent(package);
                    // Keeps the copied details on the clipboard after PC Steward closes (the next action is Close).
                    Clipboard.Flush();
                    StewardVisuals.SetLiveText(status, StartupNoticeText.DetailsCopied, announce: true);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException) { StewardVisuals.SetLiveText(status, StartupNoticeText.DetailsNotCopied, announce: true); }
            };
            actions.Children.Add(copy);
        }
        Button close = StewardVisuals.PrimaryButton(StartupNoticeText.CloseLabel, "PC Steward");
        close.Click += (_, _) => window.Close();
        actions.Children.Add(close);
        content.Children.Add(actions);
        Border card = new() { Style = StewardVisuals.Style("StewardCardStyle"), MaxWidth = 640, Margin = new Thickness(StewardSpacing.XLarge), Child = content };
        return new Grid { Background = StewardVisuals.Brush("StewardCanvasBrush"), Children = { new ScrollViewer { Content = card, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } } };
    }
}
