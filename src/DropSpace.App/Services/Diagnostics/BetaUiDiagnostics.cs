using System.Diagnostics;
using System.Text.Json;
using DropSpace.App.ViewModels;
using DropSpace.App.Views;
using DropSpace.App.Views.Island;
using DropSpace.Core.Abstractions;
using DropSpace.Core.Island;
using DropSpace.Core.Models;
using DropSpace.Core.Overlay;
using DropSpace.Core.Widgets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.Graphics;
using Windows.UI.ViewManagement;

namespace DropSpace.App.Services.Diagnostics;

/// <summary>Explicit, independently selected native scenarios; ordinary App startup never calls this runner.</summary>
internal static partial class BetaUiDiagnostics
{
    internal static bool IsRequested(IReadOnlyList<string> arguments) =>
        arguments.Contains("--beta-ui-diagnostics", StringComparer.OrdinalIgnoreCase);

    internal static async Task<int> RunAsync(IReadOnlyList<string> arguments, Func<string, ServiceProvider> createServices,
        Func<Task> drainLogger)
    {
        try { return await RunCoreAsync(arguments, createServices, drainLogger); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // A failed receipt write or HWND close must not reach the normal App crash
            // marker, which belongs to the user's profile. The launcher owns this failure.
            Debug.WriteLine("Beta UI diagnostic failed outside its receipt: " + Describe(error));
            return 1;
        }
    }

    private static async Task<int> RunCoreAsync(IReadOnlyList<string> arguments, Func<string, ServiceProvider> createServices,
        Func<Task> drainLogger)
    {
        BetaUiDiagnosticReceipt? receipt = null;
        ServiceProvider? services = null;
        Window? host = null;
        OverlayWindow? overlay = null;
        MainPage? page = null;
        void OnUnhandled(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs args)
        {
            receipt?.Exceptions.Add("UI dispatch: " + Describe(args.Exception));
            args.Handled = true;
        }
        Application.Current.UnhandledException += OnUnhandled;
        try
        {
            // Reject unsafe output before constructing any service or touching user data.
            var selection = BetaUiDiagnosticFixture.ParseSelection(arguments);
            receipt = new(BetaUiDiagnosticFixture.CreateOutput(arguments), selection);
            Stage(receipt, "desktop");
            var desktop = OpenInputDesktop(0, false, 1);
            var accessibleDesktop = desktop != 0;
            if (desktop != 0) CloseDesktop(desktop);
            using var process = Process.GetCurrentProcess();
            receipt.Environment = new
            {
                os = Environment.OSVersion.VersionString, processId = Environment.ProcessId,
                sessionId = process.SessionId, userInteractive = Environment.UserInteractive,
                inputDesktopAccessible = accessibleDesktop,
                screenWidth = GetSystemMetrics(0), screenHeight = GetSystemMetrics(1),
                textScaleFactor = new UISettings().TextScaleFactor,
            };
            if (!Environment.UserInteractive || !accessibleDesktop || GetSystemMetrics(0) <= 0 || GetSystemMetrics(1) <= 0)
            {
                receipt.Status = "blocked";
                receipt.VisualStatus = "blocked";
                receipt.Exceptions.Add("No usable interactive desktop; no scenarios or pixel validation were executed.");
            }
            else
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(120));
                var token = deadline.Token;
                Stage(receipt, "construct-isolated-controls");
                var dataRoot = Path.Combine(receipt.Output, "data");
                services = createServices(dataRoot);
                var settings = BetaUiDiagnosticFixture.Settings;
                Stage(receipt, "fixture-save-settings");
                await services.GetRequiredService<ISettingsService>().SaveAsync(settings, token);
                var main = services.GetRequiredService<MainViewModel>();
                BetaUiDiagnosticFixture.ApplySettings(main, settings);
                services.GetRequiredService<AppLanguageService>().Apply(AppLanguagePreference.English);
                var strings = services.GetRequiredService<IAppStringLocalizer>();
                XamlResourceOverride.Initialize(strings);
                services.GetRequiredService<MediaViewModel>().Settings = settings;
                var repository = services.GetRequiredService<IItemRepository>();
                Stage(receipt, "fixture-initialize-repository");
                await repository.InitializeAsync(token);
                Stage(receipt, "fixture-initial-navigation");
                await main.NavigateAsync("Space", token);
                host = new Window { Title = "DropSpace isolated beta UI diagnostics" };
                host.AppWindow.Resize(new SizeInt32(1100, 850));
                if (selection.RunBatch)
                {
                    page = ActivatorUtilities.CreateInstance<MainPage>(services, WinRT.Interop.WindowNative.GetWindowHandle(host));
                    // MainWindow normally supplies the backdrop. This diagnostic host supplies
                    // a declared opaque light backdrop so transparent pixels are not fabricated later.
                    page.RequestedTheme = ElementTheme.Light;
                    page.Background = new SolidColorBrush(Microsoft.UI.Colors.White);
                    host.Content = page;
                    page.SetPresentationActive(true);
                    host.Activate();
                    await WaitAtStageAsync(receipt, "main-page-layout",
                        () => page.IsLoaded && page.ActualWidth > 0 && page.ActualHeight > 0, token);
                    receipt.Observations.Add(new { stage = "batch-fixture", mainScale = page.XamlRoot.RasterizationScale,
                        dataRoot, mainTheme = "Light", mainBackdrop = "opaque-white-diagnostic-host" });
                }
                else
                {
                    // Keep a neutral final HWND alive for service retirement, without
                    // constructing or executing the already-passed MainPage scenario.
                    host.Content = new Grid();
                    host.Activate();
                }
                if (selection.RunOverlay)
                {
                    Stage(receipt, "construct-overlay");
                    var monitor = services.GetRequiredService<MonitorLayoutService>().GetPrimaryMonitor();
                    var island = services.GetRequiredService<IslandExperienceCoordinator>();
                    var overlayView = services.GetRequiredService<OverlayViewModel>();
                    var drag = new DragActivationCallbacks(_ => { }, (_, _) => { }, _ => { },
                        (_, _) => Task.FromException(new InvalidOperationException("Drag input is outside this diagnostic.")));
                    var diagnosticOverlay = ActivatorUtilities.CreateInstance<OverlayWindow>(services, monitor, drag, (Action)(() => { }));
                    overlay = diagnosticOverlay;
                    receipt.Observations.Add(new
                    {
                        stage = "overlay-fixture", monitorDpi = monitor.Dpi, settings.Widgets.Layout.Expanded, dataRoot,
                        nativeServices = "Widget sampling and system visual preferences only; other service dependencies remain uninitialized.",
                    });
                    if (selection.Name == "island-edges")
                        await RunCaseAsync("island-dock-directions", receipt,
                            () => CheckIslandEdgesAsync(diagnosticOverlay, monitor, overlayView, island,
                                services.GetRequiredService<MediaViewModel>(), strings, receipt, token));
                    else if (selection.RunOverlayLifecycle)
                    {
                        await RunCaseAsync("overlay-first-frame-and-system-close", receipt,
                            () => CheckOverlayLifecycleAsync(diagnosticOverlay, overlayView, island,
                                () => overlay = null, receipt, token));
                    }
                    else if (selection.RunTimerVisual)
                        await RunCaseAsync("timer-first-frame-and-popup-retirement", receipt,
                            () => CheckTimerVisualAsync(diagnosticOverlay, overlayView, island, services.GetRequiredService<WidgetViewModel>(), receipt, token));
                    else
                        await RunCaseAsync("timer-menu-retirement", receipt,
                            () => CheckTimersAsync(diagnosticOverlay, overlayView, island, services.GetRequiredService<WidgetViewModel>(), receipt, token));
                    // The lifecycle case owns shutdown; its Closed callback releases
                    // this reference so normal cleanup cannot reuse a destroyed HWND.
                    if (!selection.RunOverlayLifecycle)
                        diagnosticOverlay.ApplySnapshot(overlayView.Snapshot with { State = OverlayState.Hidden },
                            true, true, overlayView.FileDragWakeMode, overlayView.GetOverlayPlacement(diagnosticOverlay.MonitorId));
                }
                if (selection.RunBatch)
                    await RunCaseAsync("batch-collapse-selection", receipt,
                        () => CheckBatchAsync(page!, main, repository, strings, receipt, token));
                var scenarioNamesMatch = receipt.Scenarios.Select(scenario => scenario.Name).SequenceEqual(receipt.ExpectedScenarios);
                var captureNamesMatch = receipt.Captures.Select(capture => capture.File).Order(StringComparer.Ordinal)
                    .SequenceEqual(receipt.ExpectedCaptures.Order(StringComparer.Ordinal));
                receipt.VisualStatus = captureNamesMatch && receipt.CaptureFailures.Count == 0 &&
                    receipt.Captures.All(capture => capture.PixelReadbackPassed)
                    ? "passed" : "blocked";
                receipt.Status = !scenarioNamesMatch || receipt.PassedCaseCount != receipt.PlannedCaseCount || receipt.Exceptions.Count != 0 ? "failed" :
                    receipt.VisualStatus == "passed" ? "passed" : "blocked";
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (receipt is null)
            {
                // No validated writable destination: the launcher records preparation failure.
                Debug.WriteLine("Beta UI diagnostic preparation failed: " + Describe(error));
                return 3;
            }
            receipt.Status = "failed";
            receipt.FailureStage = receipt.Stage;
            receipt.Exceptions.Add(Describe(error));
        }
        finally
        {
            // Keep the final host HWND alive while asynchronous service ownership drains.
            if (receipt is not null)
            {
                receipt.Stage = "retire-controls-and-services";
                async Task RetireAsync(string owner, Func<Task> retire)
                {
                    try { await retire().WaitAsync(TimeSpan.FromSeconds(15)); }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    {
                        receipt.Status = "failed";
                        receipt.Exceptions.Add("Retirement (" + owner + "): " + Describe(error));
                    }
                }
                await RetireAsync("page", () => { page?.Retire(); return Task.CompletedTask; });
                await RetireAsync("overlay", () => { overlay?.CloseForShutdown(); return Task.CompletedTask; });
                await RetireAsync("host content", () =>
                {
                    if (host is not null) host.Content = null;
                    return Task.CompletedTask;
                });
                // Async DI disposal may resume on a worker after the first awaited service.
                // Match App.ShutdownAsync and release the dispatcher owner before that point.
                await RetireAsync("music window", () =>
                {
                    if (page is not null) services?.GetService<Media.MusicWindowService>()?.Dispose();
                    return Task.CompletedTask;
                });
                await RetireAsync("services", () => services?.DisposeAsync().AsTask() ?? Task.CompletedTask);
                await RetireAsync("logger", drainLogger);
                if (receipt.Exceptions.Count != 0 && receipt.Status == "passed") receipt.Status = "failed";
                receipt.CompletedAtUtc = DateTimeOffset.UtcNow;
                Stage(receipt, "complete");
                WriteEvidence(receipt, final: true);
                // Closing the last HWND can stop the WinUI loop. Persist its receipt first.
                var errorsBeforeClose = receipt.Exceptions.Count;
                await RetireAsync("host", () => { host?.Close(); host = null; return Task.CompletedTask; });
                if (receipt.Exceptions.Count != errorsBeforeClose)
                {
                    receipt.Status = "failed";
                    WriteEvidence(receipt, final: true);
                }
            }
            Application.Current.UnhandledException -= OnUnhandled;
        }
        return receipt.Status == "passed" ? 0 : receipt.Status == "blocked" ? 2 : 1;
    }

    private static async Task RunCaseAsync(string name, BetaUiDiagnosticReceipt receipt, Func<Task> run)
    {
        var scenario = new BetaUiDiagnosticScenario(name);
        receipt.Scenarios.Add(scenario);
        Stage(receipt, name);
        try { await run(); scenario.Status = "passed"; }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            scenario.Status = "failed";
            scenario.FailureStage = receipt.Stage;
            scenario.Failure = Describe(error);
        }
        WriteEvidence(receipt);
    }

    private static object ObserveOverlay(OverlayWindow overlay) => new
    {
        overlay = overlay.ObserveModuleOverlay(), overlay.NativeVisibilityDiagnostics, overlay.HasActiveFrameSubscription,
        layers = Descendants(overlay.Content).OfType<FrameworkElement>()
            .Where(element => element.Name is "Surface" or "ExpandedPanel" or "WidgetsExpanded")
            .Select(PresentationState).ToArray(),
    };

    private static async Task CheckTimersAsync(OverlayWindow overlay, OverlayViewModel overlayView,
        IslandExperienceCoordinator island, WidgetViewModel widgets, BetaUiDiagnosticReceipt receipt, CancellationToken token)
    {
        void Present(bool visible)
        {
            if (visible) island.Open(IslandPage.Widgets);
            else island.DismissNow();
            overlay.ApplySnapshot(overlayView.Snapshot with { State = visible ? island.Current.State : OverlayState.Hidden },
                true, true, overlayView.FileDragWakeMode, overlayView.GetOverlayPlacement(overlay.MonitorId));
        }
        Stage(receipt, "timer-overlay-present");
        Present(true);
        await WaitAtStageAsync(receipt, "timer-overlay-ready",
            () => overlay.ObserveModuleOverlay() is { Loaded: true, Visible: true, WidgetsActive: true }, token,
            () => ObserveOverlay(overlay));
        var view = Descendants(overlay.Content).OfType<WidgetsExpandedView>().Single();
        var tiles = Descendants(view).OfType<Grid>().Single(grid => grid.Name == "Tiles");
        await WaitAtStageAsync(receipt, "timer-tiles-layout",
            () => tiles.Children.Count == 2 && tiles.Children.OfType<FrameworkElement>()
                .All(tile => tile.ActualWidth > 0 && tile.ActualHeight > 0), token, () => ObserveOverlay(overlay));
        Require(widgets.Layout.Expanded.All(placement => placement.ColumnSpan == 2 && placement.RowSpan == 1),
            "The diagnostic timers did not use the explicit 2 x 1 fixture layout.");
        await CaptureAsync(overlay.DiagnosticSurface, "timers-initial", receipt, token);
        await CaptureDesktopAsync(overlay, null, "timers-initial", receipt, token);

        foreach (var id in new[] { NativeWidgetId.FocusTimer, NativeWidgetId.Countdown })
        {
            Stage(receipt, "timer-" + id + "-controls-geometry");
            var placement = widgets.Layout.Expanded.Single(item => item.Id == id);
            var tile = tiles.Children.OfType<FrameworkElement>().Single(element =>
                Grid.GetColumn(element) == placement.Column && Grid.GetRow(element) == placement.Row);
            var buttons = Descendants(tile).OfType<Button>().ToArray();
            var durationButton = buttons.Single(button => button.Flyout is MenuFlyout);
            var startButton = buttons.Single(button => button.Flyout is null);
            foreach (var button in buttons)
            {
                var origin = button.TransformToVisual(tile).TransformPoint(new Point(0, 0));
                Require(button.ActualWidth > 0 && button.ActualHeight > 0 && origin.X >= -1 && origin.Y >= -1 &&
                    origin.X + button.ActualWidth <= tile.ActualWidth + 1 && origin.Y + button.ActualHeight <= tile.ActualHeight + 1,
                    id + " controls overflowed their real 2 x 1 tile.");
            }
            var menu = (MenuFlyout)durationButton.Flyout;
            var timer = id == NativeWidgetId.FocusTimer ? widgets.FocusTimer : widgets.Countdown;
            ToggleMenuFlyoutItem? choice = null;
            string? inputPattern = null;
            string? peerType = null;
            var invokeSupported = false;
            var toggleSupported = false;
            var closed = 0;
            var choiceClicks = 0;
            var durationClicks = 0;
            var startClicks = 0;
            void OnClosed(object? sender, object args) => closed++;
            void OnChoiceClick(object sender, RoutedEventArgs args) => choiceClicks++;
            void OnDurationClick(object sender, RoutedEventArgs args) => durationClicks++;
            void OnStartClick(object sender, RoutedEventArgs args) => startClicks++;
            object Snapshot() => new
            {
                timer = id.ToString(), durationMinutes = timer.Duration.TotalMinutes, timer.IsRunning, timer.RemainingSeconds,
                inputPattern, peerType, invokeSupported, toggleSupported,
                choiceClicks, durationClicks, startClicks, menuClosedEvents = closed, menuOpen = menu.IsOpen,
                choiceChecked = choice?.IsChecked, choiceLoaded = choice?.IsLoaded, choiceEnabled = choice?.IsEnabled,
                viewLoaded = view.IsLoaded, currentViewModel = ReferenceEquals(view.ViewModel, widgets),
                tileRetained = tiles.Children.Contains(tile), durationEnabled = durationButton.IsEnabled, startEnabled = startButton.IsEnabled,
                presentation = ObserveOverlay(overlay),
            };
            void ActionStep(string step, Action action)
            {
                var stage = "timer-" + id + "-action-" + step;
                Stage(receipt, stage);
                receipt.Observations.Add(new { stage, outcome = "before", state = Snapshot() });
                WriteEvidence(receipt);
                try { action(); }
                finally
                {
                    receipt.Observations.Add(new { stage, outcome = "after", state = Snapshot() });
                    WriteEvidence(receipt);
                }
            }
            Task WaitStep(string step, Func<bool> condition) => WaitAtStageAsync(receipt,
                "timer-" + id + "-wait-" + step, condition, token, Snapshot);
            menu.Closed += OnClosed;
            durationButton.Click += OnDurationClick;
            startButton.Click += OnStartClick;
            try
            {
                var selectionMenuClosedBaseline = closed;
                ActionStep("open-duration-menu", () => Invoke(durationButton));
                await WaitStep("duration-menu-open", () => menu.IsOpen);
                var submenu = menu.Items.OfType<MenuFlyoutSubItem>().Single();
                await WaitStep("duration-presenter", () => submenu.IsLoaded && submenu.ActualWidth > 0);
                await WaitForStablePeerBoundsAsync(submenu, "timer-" + id + "-root-bounds", receipt, token);
                var submenuPeer = FrameworkElementAutomationPeer.CreatePeerForElement(submenu)
                    ?? throw new InvalidOperationException("Duration submenu has no real automation peer.");
                ActionStep("expand-duration-submenu", () =>
                    (submenuPeer.GetPattern(PatternInterface.ExpandCollapse) as IExpandCollapseProvider
                        ?? throw new InvalidOperationException("Duration submenu has no ExpandCollapse pattern.")).Expand());
                choice = submenu.Items.OfType<ToggleMenuFlyoutItem>().Single(item => item.Text == widgets.TimerDurationLabel(10));
                choice.Click += OnChoiceClick;
                await WaitStep("duration-choice-realized", () => choice.IsLoaded && choice.ActualWidth > 0);
                var popup = VisualTreeHelper.GetOpenPopupsForXamlRoot(view.XamlRoot)
                    .Select(item => item.Child).OfType<FrameworkElement>()
                    .Single(root => ReferenceEquals(root, choice) || Descendants(root).Any(child => ReferenceEquals(child, choice)));
                receipt.Observations.Add(new
                {
                    stage = "timer-menu-expanded", timer = id.ToString(), popup = Bounds(popup, popup),
                    choice = Bounds(choice, popup), menuOpen = menu.IsOpen,
                });
                await WaitForStablePeerBoundsAsync(popup, "timer-" + id + "-submenu-bounds", receipt, token);
                await CaptureDesktopAsync(overlay, popup, "timer-menu-" + id, receipt, token);
                await CaptureAsync(popup, "timer-menu-" + id, receipt, token);
                Stage(receipt, "timer-" + id + "-choice-automation-pattern");
                var choicePeer = FrameworkElementAutomationPeer.CreatePeerForElement(choice)
                    ?? throw new InvalidOperationException("Duration choice has no real automation peer.");
                peerType = choicePeer.GetType().FullName;
                var invoke = choicePeer.GetPattern(PatternInterface.Invoke) as IInvokeProvider;
                var toggle = choicePeer.GetPattern(PatternInterface.Toggle) as IToggleProvider;
                invokeSupported = invoke is not null;
                toggleSupported = toggle is not null;
                inputPattern = invokeSupported ? "Invoke" : toggleSupported ? "Toggle" : "none";
                // Preserve the first run's control path. Open-source WinUI raises Click
                // for both patterns; record actual callbacks/state instead of assuming a fix.
                ActionStep("select-ten-minutes", () =>
                {
                    if (invoke is not null) invoke.Invoke();
                    else (toggle ?? throw new InvalidOperationException("Duration choice has no Invoke or Toggle pattern.")).Toggle();
                });
                await WaitStep("duration-ten-minutes", () => timer.Duration == TimeSpan.FromMinutes(10));
                ActionStep("close-after-selection", menu.Hide);
                // IsOpen becomes false before the native close animation completes.
                // Wait for this opening cycle's Closed event before invoking the button again.
                // Capture the baseline before opening: Toggle may close synchronously.
                await WaitStep("menu-closed-after-selection", () => !menu.IsOpen && closed > selectionMenuClosedBaseline);
                ActionStep("start", () => Invoke(startButton));
                await WaitStep("running", () => timer.IsRunning);
                ActionStep("pause", () => Invoke(startButton));
                await WaitStep("paused", () => !timer.IsRunning);
                ActionStep("open-before-hide", () => Invoke(durationButton));
                await WaitStep("menu-open-before-hide", () => menu.IsOpen);
                var beforeHide = closed;
                ActionStep("hide-overlay", () => Present(false));
                await WaitStep("menu-retired-and-overlay-hidden",
                    () => !menu.IsOpen && closed > beforeHide && !overlay.ObserveModuleOverlay().Visible);
                ActionStep("reopen-overlay", () => Present(true));
                await WaitStep("overlay-reopened", () => overlay.ObserveModuleOverlay() is { Visible: true, WidgetsActive: true });
                Require(!menu.IsOpen, "A retired timer menu reopened with the retained overlay.");
                var reopenedMenuClosedBaseline = closed;
                ActionStep("open-menu-after-reopen", () => Invoke(durationButton));
                await WaitStep("menu-open-after-reopen", () => menu.IsOpen);
                Stage(receipt, "timer-" + id + "-selected-duration-retained");
                Require(choice.IsChecked, "The duration submenu lost its selected value after hide/reopen.");
                receipt.Observations.Add(new
                {
                    stage = "timer-reopened", state = Snapshot(),
                    tile = Bounds(tile, tiles), durationButton = Bounds(durationButton, tile), startButton = Bounds(startButton, tile),
                    scale = view.XamlRoot.RasterizationScale,
                });
                ActionStep("close-after-reopen", menu.Hide);
                await WaitStep("menu-closed-after-reopen", () => !menu.IsOpen && closed > reopenedMenuClosedBaseline);
            }
            finally
            {
                if (choice is not null) choice.Click -= OnChoiceClick;
                durationButton.Click -= OnDurationClick;
                startButton.Click -= OnStartClick;
                menu.Closed -= OnClosed;
                menu.Hide();
            }
        }
        await CaptureAsync(overlay.DiagnosticSurface, "timers-reopened", receipt, token);
        await CaptureDesktopAsync(overlay, null, "timers-reopened", receipt, token);
        Stage(receipt, "timer-overlay-final-hide");
        Present(false);
    }

    internal static async Task CheckSearchHandoffAsync(OverlayWindow overlay, List<string> checks)
    {
        var search = overlay.DiagnosticRetrievalView;
        var pages = Descendants(overlay.Content).OfType<Grid>().Single(element => element.Name == "ExpandedPages");
        var open = Descendants(pages).OfType<Button>().Single(b =>
            Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(b) == "IslandSearch");
        var back = Descendants(search).OfType<Button>().Single(b =>
            Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(b) == "IslandSearchBack");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var frames = 0;
        var moving = 0;
        var conflict = false;
        void Sample(object? sender, object args)
        {
            frames++;
            conflict |= search.IsHitTestVisible == pages.IsHitTestVisible ||
                Math.Min(search.Opacity, pages.Opacity) > .167;
            if (search.Opacity is > 0 and < 1 && pages.Opacity is > 0 and < 1 &&
                search.RenderTransform is ScaleTransform { ScaleX: > .94 and < 1 }) moving++;
        }
        async Task Change(bool show)
        {
            Invoke(show ? open : back);
            do { await WaitForTimerRenderingAsync(stop.Token); }
            while (search.IsHitTestVisible != show);
        }

        await overlay.WaitForMotionSettledAsync(stop.Token);
        CompositionTarget.Rendering += Sample;
        try
        {
            await Change(false);
            await overlay.WaitForMotionSettledAsync(stop.Token);
            Require(search.Visibility == Visibility.Collapsed && pages.Opacity == 1 &&
                open.FocusState != FocusState.Unfocused, "Back did not restore the search button.");
            await Change(true);
            await Change(false);
            await Change(true);
            await overlay.WaitForMotionSettledAsync(stop.Token);
            Require(search.Opacity == 1 && pages.Visibility == Visibility.Collapsed && !conflict &&
                search.DiagnosticSearchBox.FocusState != FocusState.Unfocused && !overlay.HasActiveFrameSubscription,
                "Reopening search failed to restore input or retire the transition.");
            checks.Add($"Search, Back and rapid reentry retained focus and exclusive input ({moving} intermediate frames in {frames} callbacks)");
        }
        finally { CompositionTarget.Rendering -= Sample; }
    }

    private static async Task CheckBatchAsync(MainPage page, MainViewModel main, IItemRepository repository,
        IAppStringLocalizer strings, BetaUiDiagnosticReceipt receipt, CancellationToken token)
    {
        var emptyPanel = (StackPanel)page.FindName("EmptyPanel");
        var title = (TextBlock)page.FindName("EmptyTitle");
        var description = (TextBlock)page.FindName("EmptyDescription");
        await page.SelectDiagnosticSectionAsync("Clipboard").WaitAsync(token);
        await WaitAtStageAsync(receipt, "empty-clipboard-paused", () =>
            emptyPanel.Visibility == Visibility.Visible && title.Text == strings.Get("EmptyClipboardTitle") &&
            description.Text == strings.Get("ClipboardPausedAtStartup"), token);
        await page.SelectDiagnosticSectionAsync("Space").WaitAsync(token);
        Require(emptyPanel.Visibility == Visibility.Visible && title.Text == strings.Get("EmptySpaceTitle") &&
            description.Text == strings.Get("EmptySpaceDescription"), "The empty collection retained the preceding page.");

        Stage(receipt, "batch-seed-and-realize");
        var anchorItem = await repository.AddSpaceTextAsync(new("Diagnostic trailing row 中文检索", Guid.NewGuid().ToString("N"),
            ItemKind.Text, "Diagnostic trailing row 中文检索", DetectedSubtype.Plain, DetectionConfidence.High, null), cancellationToken: token);
        var batch = Guid.NewGuid();
        for (var index = 0; index < 3; index++)
        {
            var text = "Isolated beta diagnostic batch item " + index;
            await repository.AddSpaceTextAsync(new(text, Guid.NewGuid().ToString("N"), ItemKind.Text, text,
                DetectedSubtype.Plain, DetectionConfidence.High, null),
                JsonSerializer.Serialize(new DropBatchMetadata(batch, null, index, 3, "diagnostic")), token);
        }
        Stage(receipt, "batch-navigation");
        await page.SelectDiagnosticSectionAsync("Space").WaitAsync(token);
        var list = Descendants(page).OfType<ListView>().Single(control => control.Name == "ItemsList");
        var cards = main.Items.Where(card => card.DropBatchId == batch).ToArray();
        Require(cards.Length == 3, "The real repository projection did not contain the synthetic batch.");
        var header = cards.Single(card => card.IsBatchHeader);
        list.ScrollIntoView(header);
        await WaitAtStageAsync(receipt, "batch-header-realized",
            () => list.ContainerFromItem(header) is ListViewItem { ActualWidth: > 0 }, token);
        // Scrolling the trailing row into view can recycle the original container.
        // Resolve the live one by item and still verify the actual bound toggle.
        Button Toggle()
        {
            var current = list.ContainerFromItem(header) as ListViewItem
                ?? throw new InvalidOperationException("The batch header is no longer realized.");
            return Descendants(current).OfType<Button>().Single(button =>
                ReferenceEquals(button.Tag, header) && button.Content is string text && text == header.BatchToggleLabel);
        }
        Require(page.RowAt(list) is null && page.RowAt(Toggle()) is null &&
            ReferenceEquals(page.RowAt(list.ContainerFromItem(header)), header),
            "Only the originating row can own the double-tap action.");
        Invoke(Toggle());
        await WaitAtStageAsync(receipt, "batch-expanded-members-realized", () => cards.All(card => card.IsBatchMemberVisible) &&
            cards.All(card => list.ContainerFromItem(card) is ListViewItem { ActualHeight: > 0, Visibility: Visibility.Visible }), token);
        var displayed = list.Items.Cast<ItemCardViewModel>().Where(card => card.DropBatchId == batch).ToArray();
        Require(displayed.SequenceEqual(cards.OrderBy(card => card.BatchMetadata!.ItemIndex)) &&
            ReferenceEquals(displayed[0], header), "Expanded cards did not follow the header in original drop order.");
        foreach (var card in cards) list.SelectedItems.Add(card);
        Require(list.SelectedItems.Count == 3, "The real ListView did not accept the expanded multi-selection.");
        var containers = cards.Select(card => (ListViewItem)list.ContainerFromItem(card)).ToArray();
        var anchor = main.Items.Single(card => card.Id == anchorItem.Id);
        list.ScrollIntoView(anchor);
        await WaitAtStageAsync(receipt, "batch-anchor-realized",
            () => list.ContainerFromItem(anchor) is ListViewItem { ActualHeight: > 0 }, token);
        ListViewItem AnchorContainer() => list.ContainerFromItem(anchor) as ListViewItem
            ?? throw new InvalidOperationException("The trailing item is no longer realized.");
        var scroll = Descendants(list).OfType<ScrollViewer>().First();
        list.UpdateLayout();
        var expandedAnchorY = AnchorContainer().TransformToVisual(list).TransformPoint(new Point(0, 0)).Y;
        var expandedScrollOffset = scroll.VerticalOffset;
        var expandedContentY = expandedAnchorY + expandedScrollOffset;
        await CaptureAsync(page, "batch-expanded-selected", receipt, token);
        Stage(receipt, "batch-collapse");
        Invoke(Toggle());
        await WaitAtStageAsync(receipt, "batch-hidden-selection-retired", () => cards.Where(card => !card.IsBatchHeader).All(card =>
            main.KeepsBatchSlot(card)
                ? list.ContainerFromItem(card) is ListViewItem { Visibility: Visibility.Collapsed }
                : !list.Items.Contains(card) && list.ContainerFromItem(card) is null) &&
            list.SelectedItems.Cast<ItemCardViewModel>().All(card => card.IsBatchMemberVisible), token);
        list.UpdateLayout();
        Require(list.SelectedItems.Count == 1 && ReferenceEquals(list.SelectedItems[0], header),
            "Collapsing the real batch did not retain only its selected header.");
        Require(main.SelectedItem is null || main.IsCurrentVisibleItem(main.SelectedItem),
            "Two-way SelectedItem retained a hidden batch member.");
        await WaitAtStageAsync(receipt, "batch-collapsed-layout-retired", () =>
            list.ContainerFromItem(anchor) is ListViewItem { ActualHeight: > 0 } current &&
            current.TransformToVisual(list).TransformPoint(new Point(0, 0)).Y + scroll.VerticalOffset < expandedContentY - 1, token);
        var collapsedAnchorY = AnchorContainer().TransformToVisual(list).TransformPoint(new Point(0, 0)).Y;
        var collapsedScrollOffset = scroll.VerticalOffset;
        var collapsedContentY = collapsedAnchorY + collapsedScrollOffset;
        Require(collapsedContentY < expandedContentY - 1,
            "The actual trailing row did not move into space retired by collapsed containers.");
        receipt.Observations.Add(new
        {
            stage = "batch-collapsed", selectedCount = list.SelectedItems.Count,
            expandedAnchorY, expandedScrollOffset, expandedContentY, collapsedAnchorY, collapsedScrollOffset, collapsedContentY,
            containers = containers.Select(container => Bounds(container, list)).ToArray(),
            hiddenMembers = cards.Count(card => !card.IsBatchMemberVisible), scale = page.XamlRoot.RasterizationScale,
        });
        await CaptureAsync(page, "batch-collapsed-selection", receipt, token);

        // Real editor and query, simulated composition boundaries, no installed IME required.
        var search = Descendants(page).OfType<AutoSuggestBox>().Single(box => box.Name == "SearchBox");
        Require(search.Focus(FocusState.Keyboard), "The collection search did not take keyboard focus.");
        await WaitAtStageAsync(receipt, "search-editor", () => page.SearchInput.Observing, token);
        page.SearchInput.Begin();
        search.Text = "zhong";
        await Task.Delay(180, token);
        Require(main.SearchText.Length == 0 && main.Items.Count == 4, "An uncommitted composition replaced the list.");
        search.Text = "中文检索";
        page.SearchInput.Complete();
        await WaitAtStageAsync(receipt, "search-committed", () => main.Items.Count == 1 &&
            main.Items[0].Id == anchor.Id && main.SearchText == "中文检索", token);
        search.Text = "missing-collection-fixture";
        await WaitAtStageAsync(receipt, "search-empty", () => main.HasCurrentEmptyProjection &&
            emptyPanel.Visibility == Visibility.Visible && title.Text == strings.Get("SearchNoMatches") &&
            description.Visibility == Visibility.Collapsed && !main.HasStatusMessage, token);
        await CaptureAsync(page, "search-empty", receipt, token);
        search.Text = "another-missing-fixture";
        await WaitAtStageAsync(receipt, "search-empty-again", () =>
            main.SearchText == "another-missing-fixture" && main.HasCurrentEmptyProjection &&
            emptyPanel.Visibility == Visibility.Visible && title.Text == strings.Get("SearchNoMatches"), token);
        search.Text = string.Empty;
        await WaitAtStageAsync(receipt, "search-cleared", () => main.SearchText.Length == 0 && main.Items.Count == 4 &&
            emptyPanel.Visibility == Visibility.Collapsed, token);

        // Filter to the only pinned member. The first action still pins its
        // hidden siblings. Only then can a click unpin the entire group.
        var pinnedMember = main.Items.Single(card => card.BatchMetadata?.ItemIndex == 1);
        await main.TogglePinAsync(pinnedMember, token);
        search.Text = pinnedMember.Title;
        Button? GroupButton(string key)
        {
            if (main.Items.Count != 1 || main.Items[0].Id != pinnedMember.Id ||
                list.ContainerFromItem(main.Items[0]) is not ListViewItem current) return null;
            return Descendants(current).OfType<Button>().FirstOrDefault(button => button.IsEnabled &&
                Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(button) == "PinGroup" &&
                button.Content is string label && label == strings.Get(key));
        }
        await WaitAtStageAsync(receipt, "filtered-pin", () => GroupButton("PinBatchButton.Content") is not null, token);
        Invoke(GroupButton("PinBatchButton.Content")!);
        await WaitAtStageAsync(receipt, "filtered-unpin", () => GroupButton("UnpinBatch") is not null, token);
        Require((await repository.QueryDropBatchSelectionAsync(batch, token)).AllPinned,
            "The group action failed to pin members hidden by search.");
        Require(!main.Items[0].CanExpandBatch && main.ItemCountText == strings.Format("ItemCountOne", 1) &&
            !Descendants(list).OfType<Button>().Any(button => ReferenceEquals(button.Tag, main.Items[0]) &&
                button.Content as string == main.Items[0].BatchToggleLabel && button.Visibility == Visibility.Visible),
            "A one-row search must not offer an empty disclosure.");
        await CaptureAsync(page, "batch-filtered-pinned", receipt, token);
        Invoke(GroupButton("UnpinBatch")!);
        await WaitAtStageAsync(receipt, "filtered-pin-again", () => GroupButton("PinBatchButton.Content") is not null, token);
        Require((await repository.QueryDropBatchAsync(batch, token)).All(item => !item.IsPinned),
            "Unpinning a group skipped a member hidden by search.");
    }
}
