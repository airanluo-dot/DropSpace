using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using DropSpace.App.Services;
using DropSpace.App.ViewModels;
using DropSpace.Core.Abstractions;
using DropSpace.Core.Actions;
using DropSpace.Core.Compatibility;
using DropSpace.Core.Content;
using DropSpace.Core.Models;
using DropSpace.Core.Overlay;
using DropSpace.Core.Policies;
using DropSpace.Core.Preview;
using DropSpace.Core.Shell;
using DropSpace.Core.Updates;
using DropSpace.Infrastructure.Data;
using DropSpace.Infrastructure.Content;
using DropSpace.Infrastructure.Logging;
using DropSpace.Infrastructure.Lyrics;
using DropSpace.Infrastructure.Actions;
using DropSpace.Infrastructure.Settings;
using DropSpace.Infrastructure.Storage;
using DropSpace.Infrastructure.Network;
using DropSpace.Infrastructure.Preview;
using DropSpace.Infrastructure.Sharing;
using DropSpace.Infrastructure.Updates;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;

namespace DropSpace.App;

public partial class App : Application
{
    private ServiceProvider? _services;
    private MainWindow? _window;
    private bool _startupReady;
    private volatile bool _receivedRedirectedActivation;
    private readonly DispatcherQueue _activationDispatcher = DispatcherQueue.GetForCurrentThread();
    private readonly Queue<AppActivationArguments> _pendingActivations = new();
    private OverlayWindowService? _overlayWindows;
    private Services.Media.MediaExperienceService? _mediaExperience;
    private GlobalMusicWindowHotkeyService? _musicWindowHotkey;
    private Services.Dlc.DlcManagerService? _dlcManager;
    private Services.Dlc.FeatureModuleRuntime? _featureModules;
    private Task? _featureModuleStartup;
    private SystemActivityExperienceService? _systemActivities;
    private AppInstance? _mainInstance;
    private readonly object _shutdownSync = new();
    private Task? _shutdownTask;
    private readonly CancellationTokenSource _appLifetimeCancellation = new();
    private Task? _startupUpdateTask;
    private RedactingFileLoggerProvider? _fileLogger;
    private Services.Diagnostics.FeatureModuleUiSmokeOptions? _moduleUiOptions;

    public App()
    {
        XamlResourceOverride.RegisterDependencyProperties();
        InitializeComponent();
        UnhandledException += OnUnhandledException;
    }

    public static App CurrentApp => (App)Current;

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            var commandLine = Environment.GetCommandLineArgs();
            if (GetCommandLineArgumentValue(commandLine, "--liquid-glass-check") is { } glassCheckOutput)
            {
                UnhandledException -= OnUnhandledException;
                Environment.Exit(await Services.Diagnostics.LiquidGlassCheck.RunAsync(glassCheckOutput, BuildServices,
                    commandLine.Contains("--liquid-glass-music", StringComparer.OrdinalIgnoreCase),
                    GetCommandLineArgumentValue(commandLine, "--liquid-glass-settings")));
                return;
            }
            if (GetCommandLineArgumentValue(commandLine, "--music-window-check") is { } musicCheckOutput)
            {
                UnhandledException -= OnUnhandledException;
                Environment.Exit(await Services.Diagnostics.MusicWindowCheck.RunAsync(musicCheckOutput, BuildServices,
                    GetCommandLineArgumentValue(commandLine, "--music-check-focus")));
                return;
            }
            if (GetCommandLineArgumentValue(commandLine, "--agent-integration-check") is { } agentCheckOutput)
            {
                UnhandledException -= OnUnhandledException;
                Environment.Exit(await Services.Diagnostics.AgentIntegrationCheck.RunAsync(agentCheckOutput, BuildServices,
                    GetCommandLineArgumentValue(commandLine, "--agent-check-focus")));
                return;
            }
            if (GetCommandLineArgumentValue(commandLine, "--local-delivery-check") is { } localCheckOutput)
            {
                UnhandledException -= OnUnhandledException;
                Environment.Exit(await Services.Diagnostics.LocalDeliveryCheck.RunAsync(localCheckOutput, BuildServices));
                return;
            }
            if (Services.Diagnostics.BetaUiDiagnostics.IsRequested(commandLine))
            {
                // This isolated entry point owns its receipts and never enters the user's
                // normal instance, crash-marker, clipboard, media or startup lifecycle.
                UnhandledException -= OnUnhandledException;
                Environment.Exit(await Services.Diagnostics.BetaUiDiagnostics.RunAsync(commandLine, BuildServices, async () =>
                {
                    var logger = _fileLogger;
                    _fileLogger = null;
                    if (logger is not null) await logger.DisposeAsync();
                }));
                return;
            }
            if (Services.Diagnostics.FeatureModuleUiSmoke.IsRequested(commandLine))
            {
                try
                {
                    _moduleUiOptions = Services.Diagnostics.FeatureModuleUiSmoke.Parse(commandLine,
                        Environment.GetEnvironmentVariable("DROPSPACE_TEST_DATA_ROOT"));
                    await Services.Diagnostics.FeatureModuleUiSmokeFixture.PrepareRootAsync(_moduleUiOptions.Root);
                }
                catch (Exception error)
                { Debug.WriteLine(error); Environment.Exit(3); return; }
            }
            if (Services.Diagnostics.LyricsLanguageSmoke.IsRequested(commandLine))
            {
                Environment.Exit(await Services.Diagnostics.LyricsLanguageSmoke.RunAsync(commandLine, GetStoragePaths())); return;
            }
            if (Services.Diagnostics.MusicVisualSmoke.IsRequested(commandLine))
            {
                UnhandledException -= OnUnhandledException;
                Environment.Exit(await Services.Diagnostics.MusicVisualSmoke.RunAsync(commandLine, BuildServices));
                return;
            }
            var shellIntake = ShellIntakeCommandLineParser.Parse(commandLine);
            if (commandLine.Contains("--shutdown-for-maintenance", StringComparer.OrdinalIgnoreCase))
            {
                var result = await MaintenanceShutdownService.RequestRunningInstanceAsync(
                    TimeSpan.FromSeconds(MaintenanceShutdownService.RequestTimeoutSeconds));
                Environment.Exit(result);
                return;
            }

            var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
            var instanceKey = _moduleUiOptions is null ? "DropSpace.Main" : "DropSpace.ModuleUi." + Path.GetFileName(_moduleUiOptions.Root);
            _mainInstance = AppInstance.FindOrRegisterForKey(LocalPreview.ScopeName(instanceKey));
            if (!_mainInstance.IsCurrent)
            {
                await _mainInstance.RedirectActivationToAsync(activation);
                Environment.Exit(0);
                return;
            }

            _mainInstance.Activated += OnInstanceActivated;
            _services = BuildServices();
            var isStartupLaunch = commandLine.Contains("--startup", StringComparer.OrdinalIgnoreCase);
            var isShareActivation = activation.Kind == ExtendedActivationKind.ShareTarget;
            var isShellActivation = shellIntake.IsShellIntake;
            _services.GetRequiredService<CrashDiagnosticsService>().Start();
            var compatibility = _services.GetRequiredService<IWindowsCapabilityService>();
            _services.GetRequiredService<ILogger<App>>().LogInformation(
                "Windows compatibility probe: OS {OperatingSystem}, supported={IsSupported}, runtime={RuntimeStatus}.",
                compatibility.Snapshot.OperatingSystem,
                compatibility.Snapshot.IsSupported,
                compatibility.Snapshot.RuntimeDependency.Status);
            if (!compatibility.Snapshot.IsSupported)
            {
                var exception = new PlatformNotSupportedException(
                    $"DropSpace requires Windows build {WindowsCompatibilityPolicy.MinimumSupportedWindowsBuild} " +
                    $"or later; detected build {compatibility.Snapshot.OperatingSystem.Build}.");
                WriteCrashMarker("compatibility", exception);
                if (commandLine.Contains("--smoke-test", StringComparer.OrdinalIgnoreCase))
                {
                    WriteSmokeFailureMarker("compatibility", exception);
                }

                WindowsCompatibilityErrorDialog.Show(exception.Message);
                await ShutdownAsync();
                Environment.Exit(2);
                return;
            }

            if (!compatibility.Snapshot.RuntimeDependency.IsAvailable)
            {
                var exception = new InvalidOperationException(compatibility.Snapshot.RuntimeDependency.Reason);
                WriteCrashMarker("compatibility", exception);
                if (commandLine.Contains("--smoke-test", StringComparer.OrdinalIgnoreCase))
                {
                    WriteSmokeFailureMarker("compatibility", exception);
                }

                WindowsCompatibilityErrorDialog.Show(
                    $"{exception.Message}\n\nInstall the self-contained DropSpace package or repair the Windows App SDK runtime.");
                await ShutdownAsync();
                Environment.Exit(2);
                return;
            }

            var settingsService = _services.GetRequiredService<ISettingsService>();
            if (commandLine.Contains("--reset-ui-settings", StringComparer.OrdinalIgnoreCase) ||
                commandLine.Contains("--safe-mode", StringComparer.OrdinalIgnoreCase))
            {
                await settingsService.ResetUiSettingsAsync();
            }

            var persistedSettings = await settingsService.LoadAsync();
            _services.GetRequiredService<LyricsCache>().SetMaximumBytesPolicy(persistedSettings.Lyrics.CacheMaximumBytes);
            var initialSettingsRecovery = settingsService.LastLoadRecovery;
            if (string.IsNullOrEmpty(persistedSettings.DefaultDownloadDirectory))
                persistedSettings = await settingsService.UpdateAsync(settings => settings with
                { DefaultDownloadDirectory = NativeFolderPickerService.GetDownloadsDirectory() });
            var downloads = _services.GetRequiredService<DropSpace.Infrastructure.Downloads.HttpRangeDownloader>();
            downloads.Connections.SetLimit(persistedSettings.MaxDownloadConnections, persistedSettings.AutomaticDownloadConnections);
            downloads.Transfers.SetLimit(persistedSettings.MaxConcurrentDownloads);
            downloads.Bandwidth.SetLimit(persistedSettings.DownloadSpeedLimitBytesPerSecond);
            // Recovery owns its I/O failures and lifetime. A slow or inaccessible user
            // download directory must not keep the application's window from starting.
            var downloadManager = _services.GetRequiredService<DropSpace.Infrastructure.Downloads.DownloadManager>();
            await _services.GetRequiredService<IRecentItemsService>().StartAsync(_appLifetimeCancellation.Token);
            _ = Task.Run(async () =>
            {
                try { await downloadManager.RestoreAsync(defaultOutputDirectory: persistedSettings.DefaultDownloadDirectory); }
                catch (OperationCanceledException) { /* Application shutdown owns cancellation. */ }
            });
            var language = _services.GetRequiredService<AppLanguageService>();
            var requestedSmokeLanguage = GetCommandLineArgumentValue(commandLine, "--smoke-language");
            var smokeLanguage = AppLanguagePreference.System;
            if (requestedSmokeLanguage is not null &&
                !AppLanguageService.TryParseSupportedLanguage(requestedSmokeLanguage, out smokeLanguage))
            {
                throw new ArgumentException($"Unsupported smoke-test language '{requestedSmokeLanguage}'.", nameof(commandLine));
            }

            language.Apply(requestedSmokeLanguage is null ? persistedSettings.Language : smokeLanguage);

            // The payload store drains every durable deferred-delete obligation in its constructor.
            // Resolve it on a worker before MainViewModel DI can run that disk work on the UI thread.
            var startupServices = _services;
            var startupToken = _appLifetimeCancellation.Token;
            try { await Task.Run(() => startupServices.GetRequiredService<IPayloadStore>(), startupToken); }
            catch (OperationCanceledException) when (startupToken.IsCancellationRequested) { return; }
            if (startupToken.IsCancellationRequested) return;

            var viewModel = _services.GetRequiredService<MainViewModel>();
            var strings = _services.GetRequiredService<IAppStringLocalizer>();
            XamlResourceOverride.Initialize(strings);
            _dlcManager = _services.GetRequiredService<Services.Dlc.DlcManagerService>();
            await _dlcManager.RestoreAsync();
            _ = _dlcManager.RefreshAsync();
            _featureModules = _services.GetRequiredService<Services.Dlc.FeatureModuleRuntime>();
            _window = new MainWindow(
                viewModel,
                strings,
                _services.GetRequiredService<ILogger<MainWindow>>(),
                _services.GetRequiredService<IWindowsCapabilityService>(),
                _services.GetRequiredService<QuickPreviewService>(),
                _services.GetRequiredService<IItemActionRegistry>(),
                _services.GetRequiredService<QuickActionDialogService>(),
                _services.GetRequiredService<ILogger<Views.MainPage>>(),
                _services.GetRequiredService<DeviceHandoffUseCase>(),
                _services.GetRequiredService<CrossDeviceClipboardService>(),
                _services.GetRequiredService<DropLinkHost>(),
                _services.GetRequiredService<SharingUseCase>(),
                _services.GetRequiredService<NativeSettingsEditor>(),
                _services.GetRequiredService<MediaViewModel>(),
                _services.GetRequiredService<Services.Media.WindowsMediaSessionService>(),
                _services.GetRequiredService<Services.Media.MediaExperienceService>(),
                _services.GetRequiredService<Services.Media.MediaApplicationIconService>(),
                _services.GetRequiredService<NeteaseEnhancementViewModel>(),
                _dlcManager,
                _featureModules,
                _services.GetRequiredService<GlobalQuickPanelHotkeyService>(),
                _services.GetRequiredService<GlobalMusicWindowHotkeyService>(),
                _services.GetRequiredService<Services.Media.MusicWindowService>());
            // Apply the stored override before the first HWND activation. The
            // normal settings subscription still owns subsequent theme changes.
            _window.ApplyTheme(persistedSettings.Theme);
            var agentWindow = _window;
            _services.GetRequiredService<Services.Agent.AppAgentDesktopControl>().Attach(
                agentWindow.ShowAndActivate, agentWindow.Hide,
                async page => { agentWindow.ShowAndActivate(); await agentWindow.DiagnosticPage.OpenSettingsPageAsync(page); },
                () => agentWindow.DispatcherQueue.TryEnqueue(() => OnExitRequested(agentWindow, EventArgs.Empty)),
                async (operation, details, token) => { agentWindow.ShowAndActivate(); return await agentWindow.DiagnosticPage.ConfirmAgentOperationAsync(operation, details, token); });
            // Module handshake must never delay the built-in window startup.
            var moduleStartupLogger = _services.GetRequiredService<ILogger<App>>();
            _featureModuleStartup = ObserveModuleStartupAsync(_featureModules, moduleStartupLogger);
            _window.SetStartupInteractionEnabled(false);
            _window.ExitRequested += OnExitRequested;
            _services.GetRequiredService<MaintenanceShutdownService>().Start(ShutdownAsync);
            if (!isStartupLaunch && !isShareActivation && !isShellActivation)
            {
                _window.Activate();
            }
            _services.GetRequiredService<ClipboardNotificationService>().Initialize(
                WinRT.Interop.WindowNative.GetWindowHandle(_window));

            try
            {
                if (!persistedSettings.PrivacyChoicesCompleted)
                {
                    var choices = await _window.ChooseInitialPrivacyAsync(persistedSettings, _appLifetimeCancellation.Token);
                    if (choices is null)
                    {
                        await ShutdownAsync();
                        return;
                    }
                    // Persist before startup registration or clipboard capture can begin.
                    _appLifetimeCancellation.Token.ThrowIfCancellationRequested();
                    await settingsService.SaveAsync(choices, _appLifetimeCancellation.Token);
                }
                _appLifetimeCancellation.Token.ThrowIfCancellationRequested();
                await viewModel.InitializeAsync(_appLifetimeCancellation.Token);
                _appLifetimeCancellation.Token.ThrowIfCancellationRequested();
                _window.SetStartupInteractionEnabled(true);
                try
                {
                    await _services.GetRequiredService<StagingLeaseStore>().RecoverAbandonedAsync();
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException)
                {
                    _services.GetRequiredService<ILogger<App>>().LogWarning(
                        exception,
                        "Staging lease recovery did not fully complete; retained leases remain retryable.");
                }
                try
                {
                    await _services.GetRequiredService<SecureInternetShareService>().InitializeAsync();
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.Cryptography.CryptographicException)
                {
                    _services.GetRequiredService<ILogger<App>>().LogWarning(
                        exception,
                        "Internet Share revoke-handle recovery failed; local workspace remains available.");
                }

                try
                {
                    await _services.GetRequiredService<DeviceHandoffService>().InitializeAsync(viewModel.Settings);
                }
                catch (Exception exception) when (IsLanStartupFailure(exception))
                {
                    _services.GetRequiredService<ILogger<App>>().LogWarning(exception, "Device Handoff initialization failed; the local workspace remains available.");
                }
                try
                {
                    await _services.GetRequiredService<CrossDeviceClipboardService>().InitializeAsync(viewModel.Settings);
                }
                catch (Exception exception) when (IsLanStartupFailure(exception))
                {
                    _services.GetRequiredService<ILogger<App>>().LogWarning(exception, "Cross-device clipboard initialization failed; local clipboard capture remains available.");
                }
                var startupSettingsRecovery = initialSettingsRecovery.Recovered ? initialSettingsRecovery : settingsService.LastLoadRecovery;
                if (startupSettingsRecovery is { Recovered: true } recovery)
                {
                    _services.GetRequiredService<ILogger<App>>().LogWarning(
                        "UI settings recovery completed after {ErrorCategory}; quarantine file {QuarantineFileName}; non-UI preferences preserved={PreservedNonUi}.",
                        recovery.ErrorCategory,
                        recovery.QuarantineFileName,
                        recovery.PreservedNonUiPreferences);
                    viewModel.SetSettingsRecoveryMessage(AppUiMessage.Resource(recovery.PreservedNonUiPreferences
                        ? "SettingsRecoveredPreferencesKept" : "SettingsRecoveredDefaults"));
                }

                var updatedArgument = Array.FindIndex(commandLine, value =>
                    string.Equals(value, "--updated", StringComparison.OrdinalIgnoreCase));
                if (updatedArgument >= 0 && updatedArgument + 1 < commandLine.Length &&
                    ReleaseVersion.TryParse(commandLine[updatedArgument + 1], out var updatedVersion))
                {
                    // Record the update before display-dependent services initialize. A restarted
                    // installer process must be able to confirm the new version even when Windows
                    // is temporarily headless or the display topology is still reconnecting.
                    await viewModel.UpdateRecovery.WaitAsync(_appLifetimeCancellation.Token);
                    await _services.GetRequiredService<IUpdateService>().MarkUpdatedLaunchAsync(updatedVersion);
                    viewModel.ShowUpdatedVersion(updatedVersion);
                }

                _window.ApplyTheme(viewModel.Settings.Theme);
                _window.InitializeTray(_services.GetRequiredService<ILogger<NativeTrayService>>());
                _overlayWindows = _services.GetRequiredService<OverlayWindowService>();
                await _overlayWindows.InitializeAsync(_window.ShowAndActivate);
                _mediaExperience = _services.GetRequiredService<Services.Media.MediaExperienceService>();
                await _mediaExperience.InitializeAsync(viewModel.Settings, _overlayWindows.DisplayEvents);
                _musicWindowHotkey = _services.GetRequiredService<GlobalMusicWindowHotkeyService>();
                _musicWindowHotkey.Invoked += OnMusicWindowHotkey;
                await _musicWindowHotkey.StartAsync(viewModel.Settings.MusicWindowHotkey);
                _systemActivities = _services.GetRequiredService<SystemActivityExperienceService>();
                _systemActivities.Initialize();
                // Activation and Agent commands can observe the update state.
                // The main window, Island and media services are usable already.
                await viewModel.UpdateRecovery.WaitAsync(_appLifetimeCancellation.Token);
                _services.GetRequiredService<MaintenanceShutdownService>().MarkReady();
                _startupReady = true;
                while (_pendingActivations.TryDequeue(out var pendingActivation))
                    _ = HandleReadyActivationAsync(pendingActivation);
                try { await _services.GetRequiredService<DropSpace.Core.Agent.IAppAgentHost>().StartAsync(_appLifetimeCancellation.Token); }
                catch (Exception error) when (error is not OutOfMemoryException)
                { _services.GetRequiredService<ILogger<App>>().LogWarning("Agent access startup isolated ({Category}).", error.GetType().Name); }
                if (isShellActivation)
                {
                    await _services.GetRequiredService<ShellIntakeActivationService>()
                        .HandleCommandLineAsync(commandLine);
                    // A second launch during cold shell intake now also owns this instance.
                    if (!_receivedRedirectedActivation)
                    {
                        await ShutdownAsync();
                        Environment.Exit(0);
                        return;
                    }
                }

                if (isShareActivation)
                {
                    await _services.GetRequiredService<ShareTargetActivationService>()
                        .HandleAsync(activation);
                }

                if (_moduleUiOptions is { } moduleUiOptions)
                {
                    var runtime = _featureModules!;
                    var overlay = _overlayWindows;
                    await _featureModuleStartup!;
                    var receipt = await Services.Diagnostics.FeatureModuleUiSmoke.RunAsync(moduleUiOptions, _window, overlay, runtime,
                        _services.GetRequiredService<DropSpace.Infrastructure.Dlc.ModulePackageStore>(),
                        _services.GetRequiredService<DropSpace.Core.Island.IslandExperienceCoordinator>(), _appLifetimeCancellation.Token);
                    await ShutdownAsync();
                    var state = runtime.DiagnosticState;
                    Environment.Exit(Services.Diagnostics.FeatureModuleUiSmoke.Complete(receipt,
                        new { state.WorkerOwners, state.AliveWorkers, state.ActiveCalls, state.HasExpiryTimer, state.Disposed },
                        state.Disposed && state.WorkerOwners == 0 && state.ActiveCalls == 0 && !state.HasExpiryTimer, overlay.DiagnosticSurfaceCount));
                    return;
                }
                else if (Environment.GetCommandLineArgs().Contains("--smoke-test", StringComparer.OrdinalIgnoreCase))
                {
                    _window.VerifyLocalizedResources();
                    _overlayWindows.VerifyLocalizedResources();
                    WriteSmokeProgressMarker("clipboard-integration");
                    var clipboardMetrics = await _services.GetRequiredService<ClipboardIntegrationSmoke>()
                        .RunAsync();
                    WriteSmokeProgressMarker("hidden-backdrop-gc-lifecycle");
                    await BackdropLifetimeSmoke.RunAsync(WriteSmokeProgressMarker);
                    WriteSmokeProgressMarker("overlay-lifecycle");
                    var metrics = await _overlayWindows.RunLifecycleSmokeAsync(1_000);
                    WriteSmokeProgressMarker("visible-overlay-cf-hdrop");
                    var visibleDropMetrics = await _overlayWindows.RunVisibleOverlayDropSmokeAsync();
                    WriteSmokeProgressMarker("projection-deletion-stress");
                    var projectionMetrics = await _overlayWindows.RunProjectionDeletionStressAsync(200);
                    WriteSmokeMarker(
                        _services.GetRequiredService<AppStoragePaths>(),
                        metrics,
                        visibleDropMetrics,
                        projectionMetrics,
                        clipboardMetrics,
                        _services.GetRequiredService<IWindowsCapabilityService>(),
                        _services.GetRequiredService<IStartupRegistrationService>().IsEnabled,
                        language.EffectiveLanguageTag);
                    if (Environment.GetCommandLineArgs().Contains("--smoke-hold", StringComparer.OrdinalIgnoreCase))
                    {
                        await Task.Delay(TimeSpan.FromSeconds(10));
                    }

                    await ShutdownAsync();
                    Environment.Exit(0);
                }

                else if (!LocalPreview.IsEnabled && !commandLine.Contains("--test-mode", StringComparer.OrdinalIgnoreCase) &&
                    !string.Equals(Environment.GetEnvironmentVariable("DROPSPACE_TEST_MODE"), "1", StringComparison.Ordinal))
                {
                    // Process-lifetime ownership: opening or hiding windows never calls this path.
                    _startupUpdateTask = viewModel.CheckForUpdatesAtStartupAsync(_appLifetimeCancellation.Token);
                }
            }
            catch (OperationCanceledException) when (_appLifetimeCancellation.IsCancellationRequested) { }
            catch (Exception exception)
            {
                if (_moduleUiOptions is not null)
                {
                    WriteModuleUiStartupFailure(exception);
                    await ShutdownAsync(); Environment.Exit(1); return;
                }
                WriteCrashMarker("startup", exception);
                _services.GetService<ILogger<App>>()?.LogCritical(exception, "Application startup failed.");
                if (Environment.GetCommandLineArgs().Contains("--smoke-test", StringComparer.OrdinalIgnoreCase))
                {
                    WriteSmokeFailureMarker("startup", exception);
                    Environment.Exit(1);
                    return;
                }

                if (_window is not null)
                {
                    _services?.GetService<MaintenanceShutdownService>()?.MarkReady();
                    if (!await _window.ShowRecoveryAsync(_appLifetimeCancellation.Token))
                    {
                        // Do not leave a process without a usable window or a recovery
                        // explanation when startup failed before XamlRoot was attached.
                        await ShutdownAsync();
                        Environment.Exit(1);
                    }
                }
                else
                {
                    await ShutdownAsync();
                    Environment.Exit(1);
                }
            }
        }
        catch (Exception exception)
        {
            if (_moduleUiOptions is not null)
            {
                WriteModuleUiStartupFailure(exception);
                await ShutdownAsync(); Environment.Exit(1); return;
            }
            WriteCrashMarker("launch", exception);
            _services?.GetService<ILogger<App>>()?.LogCritical(exception, "Application launch failed.");
            if (Environment.GetCommandLineArgs().Contains("--smoke-test", StringComparer.OrdinalIgnoreCase))
            {
                WriteSmokeFailureMarker("launch", exception);
            }

            Debug.WriteLine(exception);
            await ShutdownAsync();
            Environment.Exit(1);
        }
    }

    public Task ShutdownAsync()
    {
        lock (_shutdownSync)
        {
            return _shutdownTask ??= ShutdownCoreAsync();
        }
    }

    private async Task ShutdownCoreAsync()
    {
        // Publish the shared completion task before closing windows can reenter shutdown.
        await Task.Yield();
        var services = _services;
        var logger = services?.GetService<ILogger<App>>();
        _services = null;
        if (_mainInstance is not null) _mainInstance.Activated -= OnInstanceActivated;

        // Commit the last UI edits while settings publication and its
        // participants are still live. Later DI disposal is idempotent.
        if (_window is { } activeWindow)
            await CleanupAsync("settings edits", activeWindow.RetireSettingsAsync);

        await CleanupAsync("application cancellation", () =>
        {
            _appLifetimeCancellation.Cancel();
            return Task.CompletedTask;
        });
        if (services is not null)
        {
            services.GetRequiredService<Services.Agent.AppAgentDesktopControl>().Detach();
            await CleanupAsync("Agent access", () => services.GetRequiredService<DropSpace.Core.Agent.IAppAgentHost>().StopAsync());
            if (_musicWindowHotkey is { } musicHotkey)
            {
                musicHotkey.Invoked -= OnMusicWindowHotkey;
                await CleanupAsync("music window shortcut", () => musicHotkey.StopAsync());
                _musicWindowHotkey = null;
            }
            // Retire the dispatcher-owned surface here. The DI container resumes
            // async disposal on a pool thread after disposing other services.
            await CleanupAsync("music window", () => { services.GetRequiredService<Services.Media.MusicWindowService>().Dispose(); return Task.CompletedTask; });
        }
        if (_startupUpdateTask is not null)
            await CleanupAsync("startup update", () => _startupUpdateTask);

        if (_dlcManager is { } dlcManager)
            await CleanupAsync("DLC package operations", () => dlcManager.DisposeAsync().AsTask());
        _dlcManager = null;
        if (_featureModules is { } featureModules)
            await CleanupAsync("feature module workers", () => featureModules.DisposeAsync().AsTask());
        _featureModules = null;
        if (_featureModuleStartup is { } moduleStartup)
            await CleanupAsync("feature module startup", () => moduleStartup);
        _featureModuleStartup = null;

        if (services is not null)
            await CleanupAsync("file downloads", () => services.GetRequiredService<DropSpace.Infrastructure.Downloads.DownloadManager>().ShutdownAsync());
        if (services is not null)
        {
            await CleanupAsync("reference window", () => { services.GetRequiredService<ReferenceWindowService>().Dispose(); return Task.CompletedTask; });
        }

        var overlay = _overlayWindows;
        if (_systemActivities is { } systemActivities)
            await CleanupAsync("system activities", () => systemActivities.DisposeAsync().AsTask());
        _systemActivities = null;
        if (_mediaExperience is { } mediaExperience)
            await CleanupAsync("media presentation", () => mediaExperience.DisposeAsync().AsTask());
        _mediaExperience = null;
        _overlayWindows = null;
        await CleanupAsync("overlay windows", () =>
        {
            overlay?.Dispose();
            return Task.CompletedTask;
        });

        var window = _window;
        _window = null;
        await CleanupAsync("main window detach", () =>
        {
            window?.PrepareForShutdown();
            return Task.CompletedTask;
        });
        if (window is not null)
            await CleanupAsync("main window tasks", () => window.DisposeAsync().AsTask());
        if (services?.GetRequiredService<IItemActionRegistry>() is ItemActionRegistry actionRegistry)
            await CleanupAsync("completed action registration", actionRegistry.ShutdownAsync);
        if (services is not null)
            await CleanupAsync("recent file relay", () => services.GetRequiredService<IRecentItemsService>().DisposeAsync().AsTask());
        if (services is not null)
            await CleanupAsync("application services", () => services.DisposeAsync().AsTask());

        await CleanupAsync("application cancellation resources", () =>
        {
            _appLifetimeCancellation.Dispose();
            return Task.CompletedTask;
        });
        UnhandledException -= OnUnhandledException;
        var fileLogger = _fileLogger;
        _fileLogger = null;
        if (fileLogger is not null)
        {
            try { await fileLogger.DisposeAsync(); }
            catch (Exception exception) { Debug.WriteLine(exception); }
        }

        // Keep the final HWND and its dispatcher alive while COM/native services
        // detach and asynchronous cleanup drains. Closing it earlier can tear down
        // WinUI before maintenance shutdown can acknowledge completion to Setup.
        window?.AllowCloseAndClose();

        async Task CleanupAsync(string stage, Func<Task> cleanup)
        {
            try { await cleanup(); }
            catch (OperationCanceledException) when (_appLifetimeCancellation.IsCancellationRequested)
            {
                // Owned cancellation is expected while draining application work.
            }
            catch (Exception exception)
            {
                logger?.LogError(exception, "Application shutdown failed at {Stage}; remaining cleanup will continue.", stage);
                Debug.WriteLine(exception);
            }
        }
    }

    private static async Task ObserveModuleStartupAsync(Services.Dlc.FeatureModuleRuntime modules, ILogger<App> logger)
    {
        try { await modules.InitializeAsync(); }
        catch (Exception error) when (error is not OutOfMemoryException)
        { logger.LogWarning("Feature module recovery isolated ({Category}).", error.GetType().Name); }
    }

    private ServiceProvider BuildServices() => BuildServices(null);

    private AppStoragePaths GetStoragePaths(string? diagnosticDataRoot = null)
    {
        var testRoot = diagnosticDataRoot ?? _moduleUiOptions?.Root ?? (Environment.GetCommandLineArgs().Contains("--test-mode", StringComparer.OrdinalIgnoreCase)
            ? Environment.GetEnvironmentVariable("DROPSPACE_TEST_DATA_ROOT") : null);
        var root = string.IsNullOrWhiteSpace(testRoot) ? LocalPreview.DataRoot : testRoot;
        return root is null ? AppStoragePaths.CreateForCurrentUser() : new AppStoragePaths(root);
    }

    private ServiceProvider BuildServices(string? diagnosticDataRoot)
    {
        var paths = GetStoragePaths(diagnosticDataRoot);
        var fileLogger = new RedactingFileLoggerProvider(paths);
        _fileLogger = fileLogger;
        var services = new ServiceCollection();
        services.AddSingleton(paths);
        services.AddSingleton(new LyricsCache(paths.Lyrics));
        services.AddSingleton<IOsVersionPolicy, WindowsOsVersionPolicy>();
        services.AddSingleton<IApiAvailabilityService, WindowsApiAvailabilityService>();
        services.AddSingleton<IRuntimeDependencyProbe, WindowsAppRuntimeDependencyProbe>();
        services.AddSingleton<IWindowsCapabilityService, WindowsCapabilityService>();
        services.AddSingleton<AppLanguageService>();
        services.AddSingleton<IAppStringLocalizer, ResourceStringLocalizer>();
        services.AddLogging(builder =>
        {
            builder.ClearProviders();
            builder.SetMinimumLevel(LogLevel.Information);
            builder.AddProvider(fileLogger);
        });
        services.AddSingleton(DispatcherQueue.GetForCurrentThread());
        services.AddSingleton<SqliteDatabase>();
        services.AddSingleton<SqliteItemRepository>();
        services.AddSingleton<IItemRepository>(provider => provider.GetRequiredService<SqliteItemRepository>());
        services.AddSingleton<IRecentItemsService, RecentItemsService>();
        services.AddSingleton<Services.Agent.AppAgentDesktopControl>();
        services.AddSingleton<Services.Agent.AgentSkillPackageService>();
        services.AddSingleton<Services.Agent.IAppAgentDomain, Services.Agent.ContentAgentDomain>();
        services.AddSingleton<Services.Agent.IAppAgentDomain, Services.Agent.DesktopAgentDomain>();
        services.AddSingleton<Services.Agent.IAppAgentDomain, Services.Agent.MediaAgentDomain>();
        services.AddSingleton<Services.Agent.IAppAgentDomain, Services.Agent.PackagesAgentDomain>();
        services.AddSingleton<Services.Agent.IAppAgentDomain, Services.Agent.TransferAgentDomain>();
        services.AddSingleton<DropSpace.Core.Agent.IAppAgentDispatcher, Services.Agent.AppAgentDispatcher>();
        services.AddSingleton<DropSpace.Core.Agent.IAppAgentHost, DropSpace.Infrastructure.Agent.AppAgentHost>();
        services.AddSingleton(provider => new Lazy<DropSpace.Core.Agent.IAppAgentHost>(provider.GetRequiredService<DropSpace.Core.Agent.IAppAgentHost>));
        services.AddSingleton<ReferenceWindowService>();
        services.AddSingleton<IslandRetrievalViewModel>();
        services.AddSingleton<IPayloadCleanupRepository>(provider => provider.GetRequiredService<SqliteItemRepository>());
        services.AddSingleton<IPayloadStore, FilePayloadStore>();
        services.AddSingleton<OwnedPayloadReconciler>();
        services.AddSingleton<IPayloadCleanupCoordinator, PayloadCleanupCoordinator>();
        services.AddSingleton<StagingLeaseStore>();
        services.AddSingleton<StagedFileImportService>();
        services.AddSingleton<UndoCoordinator>();
        services.AddSingleton<DeviceIdentityStore>();
        services.AddSingleton<DeviceSecretStore>();
        services.AddSingleton<DropLinkNonceCache>();
        services.AddSingleton<DropLinkPairingService>();
        services.AddSingleton<TransferRepository>();
        services.AddSingleton<DropLinkHost>();
        services.AddSingleton<DropLinkClient>();
        services.AddSingleton<WindowsDnsSdDiscoveryService>();
        services.AddSingleton<FirewallCapabilityService>();
        services.AddSingleton<DeviceHandoffService>();
        services.AddSingleton<DeviceHandoffUseCase>();
        services.AddSingleton<CrossDeviceClipboardService>();
        services.AddSingleton<IPreviewCache, FilePreviewCache>();
        services.AddSingleton<IPreviewProvider, UrlPreviewProvider>();
        services.AddSingleton<IPreviewProvider, ImagePreviewProvider>();
        services.AddSingleton<IPreviewProvider, PdfPreviewProvider>();
        services.AddSingleton<IPreviewProvider, TextPreviewProvider>();
        services.AddSingleton<IPreviewProvider, MediaPreviewProvider>();
        services.AddSingleton<IPreviewProvider, UnknownPreviewProvider>();
        services.AddSingleton<IPreviewProviderRegistry, PreviewProviderRegistry>();
        services.AddSingleton<QuickPreviewService>();
        services.AddSingleton<QuickActionDialogService>();
        services.AddSingleton<IImageTransformService, WindowsImageTransformService>();
        services.AddSingleton<IItemAction, HashActionService>();
        services.AddSingleton<IItemAction, ZipActionService>();
        services.AddSingleton<IItemAction, QrCodeActionService>();
        services.AddSingleton<IItemAction, ImageTransformActionService>();
        services.AddSingleton<IItemAction, ConvertImageActionService>();
        services.AddSingleton<IItemAction, StripMetadataActionService>();
        services.AddSingleton<IItemActionRegistry, ItemActionRegistry>();
        services.AddSingleton<ShareCryptoService>();
        services.AddSingleton<NearbyShareServer>();
        services.AddSingleton<SecureInternetShareService>();
        services.AddSingleton<ItemSharingService>();
        services.AddSingleton<SharingUseCase>();
        services.AddSingleton<ReleaseBuildInfo>();
        services.AddSingleton<ISettingsService>(provider => new JsonSettingsService(
            paths,
            provider.GetRequiredService<ILogger<JsonSettingsService>>(),
            provider.GetRequiredService<ReleaseBuildInfo>().CurrentVersion.IsPrerelease
                ? UpdateChannel.Beta
                : UpdateChannel.Stable));
        services.AddSingleton<ClipboardNotificationService>();
        services.AddSingleton<ClipboardCaptureService>();
        services.AddSingleton<ShellIntakeActivationService>();
        services.AddSingleton<ClipboardIntegrationSmoke>();
        services.AddSingleton<MaintenanceShutdownService>();
        services.AddSingleton<CrashDiagnosticsService>();
        services.AddSingleton<ShellActionService>();
        services.AddSingleton<ThumbnailService>();
        services.AddSingleton<IItemContentResolver, ItemContentResolver>();
        services.AddSingleton<DragStorageItemService>();
        services.AddSingleton<IFileReferenceService, LocalFileReferenceService>();
        services.AddSingleton<ILocalStorageMetrics, LocalStorageMetrics>();
        if (LocalPreview.IsEnabled || Services.Diagnostics.FeatureModuleUiSmoke.IsRequested(Environment.GetCommandLineArgs()))
            services.AddSingleton<IStartupRegistrationService, InMemoryStartupRegistration>();
        else services.AddSingleton<IStartupRegistrationService, StartupRegistrationService>();
        services.AddSingleton<WindowsShareIntegrationService>();
        services.AddSingleton<ShareTargetActivationService>();
        services.AddSingleton<IDeploymentModeService, DeploymentModeService>();
        services.AddSingleton<UpdateManifestParser>();
        services.AddSingleton<UpdateStateStore>();
        services.AddSingleton<IUpdateVerifier, UpdateFileVerifier>();
        services.AddSingleton<ITrustedUpdateVerifier, AuthenticodeTrustedUpdateVerifier>();
        services.AddSingleton<IUpdateInstallerLauncher, InnoUpdateInstallerLauncher>();
        services.AddSingleton<IUpdateSource>(provider =>
        {
            var version = provider.GetRequiredService<ReleaseBuildInfo>().CurrentVersion;
            IUpdateSource[] sources =
            [
                new OfficialWebsiteReleaseUpdateSource(
                    new HttpClient { Timeout = TimeSpan.FromSeconds(10) },
                    version,
                    new Uri("https://airanluo-dot.github.io/DropSpace/api/v1/releases.json")),
                new GitHubReleaseUpdateSource(
                    new HttpClient { Timeout = TimeSpan.FromSeconds(15) },
                    version),
            ];
            return new ResilientUpdateSource(
                sources,
                provider.GetRequiredService<ILogger<ResilientUpdateSource>>());
        });
        services.AddSingleton<IUpdateDownloader>(provider => new HttpUpdateDownloader(
            new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = Timeout.InfiniteTimeSpan },
            paths,
            provider.GetRequiredService<UpdateStateStore>(),
            provider.GetRequiredService<DropSpace.Infrastructure.Downloads.HttpRangeDownloader>()));
        services.AddSingleton<IUpdateService>(provider => new UpdateService(
            provider.GetRequiredService<ReleaseBuildInfo>().CurrentVersion,
            provider.GetRequiredService<IUpdateSource>(),
            provider.GetRequiredService<UpdateManifestParser>(),
            provider.GetRequiredService<IUpdateDownloader>(),
            provider.GetRequiredService<IUpdateVerifier>(),
            provider.GetRequiredService<ITrustedUpdateVerifier>(),
            provider.GetRequiredService<IUpdateInstallerLauncher>(),
            provider.GetRequiredService<IDeploymentModeService>(),
            provider.GetRequiredService<UpdateStateStore>(),
            provider.GetRequiredService<IAppStringLocalizer>(),
            provider.GetRequiredService<ILogger<UpdateService>>()));
        services.AddSingleton<OverlayStateMachine>();
        services.AddSingleton<DropSpace.Core.Island.IslandExperienceCoordinator>();
        services.AddSingleton<Services.Media.WindowsMediaSessionService>();
        services.AddSingleton<DropSpace.Core.Media.IMediaSessionService>(provider => provider.GetRequiredService<Services.Media.WindowsMediaSessionService>());
        services.AddSingleton<Services.Audio.WindowsProcessLoopbackService>();
        services.AddSingleton<Services.Media.MediaProcessResolver>();
        services.AddSingleton<Services.Media.MediaArtworkService>();
        services.AddSingleton(provider => new QqMusicSession(Path.Combine(provider.GetRequiredService<AppStoragePaths>().Data, "QqMusic")));
        services.AddSingleton<Services.Media.QqMusicLoginService>();
        services.AddSingleton<MediaViewModel>();
        services.AddSingleton<Services.NeteaseEnhancement.NeteaseInstallationProbe>();
        services.AddSingleton<Services.NeteaseEnhancement.NeteaseSmtcVerifier>();
        services.AddSingleton<Services.NeteaseEnhancement.NeteaseRuntimeInstaller>();
        services.AddSingleton(provider => new Services.NeteaseEnhancement.InfLinkDeploymentService(
            provider.GetRequiredService<DropSpace.Infrastructure.Downloads.HttpRangeDownloader>(),
            Path.Combine(provider.GetRequiredService<AppStoragePaths>().Root, "NeteaseEnhancement")));
        services.AddSingleton<DropSpace.Core.Media.INeteaseEnhancementService, Services.NeteaseEnhancement.NeteaseEnhancementService>();
        services.AddSingleton<NeteaseEnhancementViewModel>();
        services.AddSingleton<NativeFolderPickerService>();
        services.AddSingleton<NativeSettingsEditor>();
        services.AddSingleton<Services.Media.MediaApplicationIconService>();
        services.AddSingleton<Services.Widgets.NativeWidgetDataService>();
        services.AddSingleton<WidgetViewModel>();
        services.AddSingleton<ClipboardIslandViewModel>();
        services.AddSingleton<DropSpace.Infrastructure.Downloads.HttpRangeDownloader>();
        services.AddSingleton<DropSpace.Core.Lyrics.ILyricsLanguageIdentifier>(_ => new FastTextLanguageIdentifier(paths));
        services.AddSingleton<DropSpace.Core.Downloads.IDownloadTaskRepository>(provider => new DropSpace.Infrastructure.Downloads.DownloadTaskRepository(
            Path.Combine(provider.GetRequiredService<AppStoragePaths>().Root, "Downloads", "Tasks"),
            provider.GetRequiredService<ILogger<DropSpace.Infrastructure.Downloads.DownloadTaskRepository>>()));
        services.AddSingleton<DropSpace.Infrastructure.Downloads.DownloadManager>();
        services.AddSingleton(provider => new AiModelPackageService(
            Path.Combine(provider.GetRequiredService<AppStoragePaths>().Root, "AiLyrics", "Models"),
            provider.GetRequiredService<DropSpace.Infrastructure.Downloads.HttpRangeDownloader>()));
        services.AddSingleton(provider => new AiLyricsRuntimePackage(Assembly.GetExecutingAssembly(),
            Path.Combine(provider.GetRequiredService<AppStoragePaths>().Root, "AiLyrics", "Runtime")));
        services.AddSingleton(provider => new CudaLyricsRuntimePackage(Assembly.GetExecutingAssembly(),
            Path.Combine(provider.GetRequiredService<AppStoragePaths>().Root, "AiLyrics", "Runtime"),
            provider.GetRequiredService<DropSpace.Infrastructure.Downloads.HttpRangeDownloader>()));
        services.AddSingleton<IAiLyricsPackageResolver, PlainHyLyricsPackageResolver>();
        services.AddSingleton(provider => new AiLyricsCache(provider.GetRequiredService<LyricsCache>()));
        services.AddSingleton<PlainHyLyricsCoordinator>();
        services.AddSingleton<AiLyricsRuntimeOptions>();
        services.AddSingleton(provider => PersistentPlainLyricsRunner.CreateAutomatic(
            provider.GetRequiredService<AiLyricsRuntimePackage>(),
            provider.GetRequiredService<CudaLyricsRuntimePackage>(),
            provider.GetRequiredService<AiLyricsRuntimeOptions>(),
            provider.GetRequiredService<ILogger<PersistentPlainLyricsRunner>>()));
        services.AddSingleton<IAiLyricsBackend>(provider => new PlainHyLyricsBackend(
            provider.GetRequiredService<PlainHyLyricsCoordinator>(),
            provider.GetRequiredService<PersistentPlainLyricsRunner>(),
            provider.GetRequiredService<AiLyricsRuntimePackage>(),
            Path.Combine(provider.GetRequiredService<AppStoragePaths>().Root, "AiLyrics", "Staging"),
            provider.GetRequiredService<CudaLyricsRuntimePackage>()));
        services.AddSingleton<Services.Media.AiLyricsService>();
        services.AddSingleton<IDlcPackageProvider, Services.Dlc.AiModelDlcProvider>();
        services.AddSingleton<IDlcPackageProvider, Services.Dlc.CudaRuntimeDlcProvider>();
        services.AddSingleton<IDlcPackageProvider, Services.Dlc.NeteaseComponentsDlcProvider>();
        services.AddSingleton<Services.Dlc.DlcManagerService>();
        services.AddSingleton(_ => _moduleUiOptions is null
            ? new DropSpace.Infrastructure.Dlc.OfficialModuleCatalog()
            : DropSpace.Infrastructure.Dlc.OfficialModuleCatalog.CreateForUiFixture());
        services.AddSingleton(provider => new DropSpace.Infrastructure.Dlc.ModulePackageStore(
            Path.Combine(provider.GetRequiredService<AppStoragePaths>().Root, "Modules"),
            provider.GetRequiredService<DropSpace.Infrastructure.Downloads.HttpRangeDownloader>()));
        services.AddSingleton<Services.Dlc.FeatureModuleRuntime>();
        services.AddSingleton<Services.Media.MediaExperienceService>();
        services.AddSingleton<Services.Media.MusicWindowService>();
        services.AddSingleton<DisplayIdentityService>();
        services.AddSingleton<MonitorLayoutService>();
        services.AddSingleton<ForegroundWindowMonitor>();
        services.AddSingleton<OleDragDropService>();
        services.AddSingleton<DragSessionDetector>();
        services.AddSingleton<GlobalQuickPanelHotkeyService>();
        services.AddSingleton<GlobalMusicWindowHotkeyService>();
        services.AddSingleton<SystemVisualPreferenceService>();
        services.AddSingleton<ItemProjectionService>();
        services.AddSingleton<SettingsApplicationCoordinator>();
        services.AddSingleton<PinItemsUseCase>();
        services.AddSingleton<WorkspaceMutationUseCase>();
        services.AddSingleton<MainViewModel>();
        services.AddSingleton<SystemActivityViewModel>();
        services.AddSingleton<SystemActivityExperienceService>();
        services.AddSingleton<Services.Notifications.WindowsNotificationActivityService>();
        services.AddSingleton<Services.Volume.WindowsVolumeActivityService>();
        services.AddSingleton<OverlayViewModel>();
        services.AddSingleton<OverlayWindowService>();
        return services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true,
        });
    }

    private void OnMusicWindowHotkey(object? sender, EventArgs args) => _window?.DispatcherQueue.TryEnqueue(() =>
    {
        if (!_startupReady || _appLifetimeCancellation.IsCancellationRequested) return;
        _services?.GetRequiredService<Services.Media.MusicWindowService>().Open();
    });

    private static bool IsLanStartupFailure(Exception error) =>
        error is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or
            System.Security.Cryptography.CryptographicException or System.Net.Sockets.SocketException or
            System.Net.NetworkInformation.NetworkInformationException;

    private void OnInstanceActivated(object? sender, AppActivationArguments args)
    {
        _receivedRedirectedActivation = true;
        // The same UI dispatcher owns admission and the startup handoff, even before the window exists.
        _activationDispatcher.TryEnqueue(() =>
        {
            if (_appLifetimeCancellation.IsCancellationRequested) return;
            if (!_startupReady)
            {
                _pendingActivations.Enqueue(args);
                _window?.ShowAndActivate();
                return;
            }
            _ = HandleReadyActivationAsync(args);
        });
    }

    private async Task HandleReadyActivationAsync(AppActivationArguments args)
    {
        try
        {
            var shareTarget = _services?.GetService<ShareTargetActivationService>();
            if (shareTarget?.CanHandle(args) == true)
            {
                await shareTarget.HandleAsync(args);
                return;
            }
            var shellIntake = _services?.GetService<ShellIntakeActivationService>();
            if (shellIntake is not null && await shellIntake.HandleActivationAsync(args)) return;
            _window?.ShowAndActivate();
        }
        catch (Exception exception)
        {
            WriteCrashMarker("redirected-activation", exception);
            _services?.GetService<ILogger<App>>()?.LogError(exception, "Redirected activation failed.");
        }
    }

    private async void OnExitRequested(object? sender, EventArgs args)
    {
        try
        {
            await ShutdownAsync();
        }
        catch (Exception exception)
        {
            WriteCrashMarker("shutdown", exception);
            _window?.AllowCloseAndClose();
        }
    }

    private void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs args)
    {
        WriteCrashMarker("unhandled", args.Exception);
        _services?.GetService<ILogger<App>>()?.LogCritical(args.Exception, "Unhandled UI exception.");
        if (Environment.GetCommandLineArgs().Contains("--smoke-test", StringComparer.OrdinalIgnoreCase))
        {
            WriteSmokeFailureMarker("unhandled", args.Exception);
        }
    }

    private void WriteCrashMarker(string stage, Exception exception)
    {
        try
        {
            var paths = GetStoragePaths();
            Directory.CreateDirectory(paths.Logs);
            var marker = $"{DateTimeOffset.UtcNow:O} stage={stage} exception={LogRedactor.Redact(SummarizeExceptionChain(exception))}";
            if (!string.IsNullOrWhiteSpace(exception.StackTrace))
            {
                marker += $"{Environment.NewLine}stack={LogRedactor.Redact(exception.StackTrace.ReplaceLineEndings(" | "))}";
            }
            File.WriteAllText(Path.Combine(paths.Logs, "crash.marker"), marker);
        }
        catch (Exception markerException) when (markerException is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine(markerException.GetType().Name);
        }
    }

    private void WriteModuleUiStartupFailure(Exception exception)
    {
        if (_moduleUiOptions is not { } options) return;
        WriteCrashMarker("module-ui-startup", exception);
        File.WriteAllText(Path.Combine(options.Root, "module-ui-startup-failure.json"), JsonSerializer.Serialize(new
        { status = "failed", functionalScenarioExecutions = 1, failedAtUtc = DateTimeOffset.UtcNow, error = SummarizeExceptionChain(exception) }));
    }

    private sealed class InMemoryStartupRegistration : IStartupRegistrationService
    {
        public bool IsEnabled { get; private set; }
        public Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
        { cancellationToken.ThrowIfCancellationRequested(); IsEnabled = enabled; return Task.CompletedTask; }
    }

    private static string SummarizeExceptionChain(Exception exception)
    {
        var summaries = new List<string>();
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            var message = current.Message.ReplaceLineEndings(" ");
            summaries.Add($"{current.GetType().Name}(0x{current.HResult:X8}):{message}");
        }

        return string.Join(" -> ", summaries);
    }

    private static string? GetCommandLineArgumentValue(IReadOnlyList<string> commandLine, string name)
    {
        for (var index = 0; index + 1 < commandLine.Count; index++)
        {
            if (string.Equals(commandLine[index], name, StringComparison.OrdinalIgnoreCase))
            {
                return commandLine[index + 1];
            }
        }

        return null;
    }

    private static void WriteSmokeMarker(
        AppStoragePaths paths,
        OverlayLifecycleMetrics metrics,
        VisibleOverlayDropSmokeMetrics visibleDrop,
        ProjectionDeletionStressMetrics projection,
        ClipboardIntegrationMetrics clipboard,
        IWindowsCapabilityService compatibility,
        bool startupRegistrationEnabled,
        string resourceLanguage)
    {
        var markerPath = Path.Combine(Path.GetTempPath(), $"DropSpace-smoke-{Environment.ProcessId}.json");
        var marker = JsonSerializer.Serialize(new
        {
            ready = true,
            failed = false,
            stage = "complete",
            schemaVersion = SqliteDatabase.CurrentSchemaVersion,
            storageWritable = Directory.Exists(paths.Data),
            windowsBuild = compatibility.Snapshot.OperatingSystem.Build,
            minimumWindowsBuild = WindowsCompatibilityPolicy.MinimumSupportedWindowsBuild,
            windowsRuntimeStatus = compatibility.Snapshot.RuntimeDependency.Status.ToString(),
            modernWindowAppearanceAvailable = compatibility.IsAvailable(WindowsCapability.ModernWindowAppearance),
            modernDwmAttributesAvailable = compatibility.IsAvailable(WindowsCapability.ModernDwmAttributes),
            transientSystemBackdropAvailable = compatibility.IsAvailable(WindowsCapability.TransientSystemBackdrop),
            desktopAcrylicAvailable = compatibility.IsAvailable(WindowsCapability.DesktopAcrylic),
            compositionEffectsAvailable = compatibility.IsAvailable(WindowsCapability.CompositionEffects),
            advancedMotionAvailable = compatibility.IsAvailable(WindowsCapability.AdvancedMotion),
            pdfPreviewAvailable = compatibility.IsAvailable(WindowsCapability.PdfPreview),
            mediaPreviewAvailable = compatibility.IsAvailable(WindowsCapability.MediaPreview),
            overlayCycles = metrics.Cycles,
            overlayWindowCount = metrics.WindowCount,
            dragActivationHostCount = metrics.ActivationHostCount,
            overlayHandleDelta = metrics.HandleDelta,
            overlayGdiObjectDelta = metrics.GdiObjectDelta,
            overlayUserObjectDelta = metrics.UserObjectDelta,
            overlayPrivateBytesDelta = metrics.PrivateBytesDelta,
            overlayResourceSamples = metrics.ResourceSamples,
            overlayLongRunPlateauVerified = metrics.LongRunPlateauVerified,
            noContinuousFrameLoop = metrics.NoContinuousFrameSubscription,
            overlayGeometryStressCycles = metrics.GeometryStressCycles,
            overlayRegionFailureCount = metrics.RegionFailureCount,
            idleTopEdgePassThrough = metrics.IdleTopEdgePassThrough,
            wakeModeSwitchVerified = metrics.WakeModeSwitchVerified,
            smartObserverRegistered = metrics.SmartObserverRegistered,
            compactVisualTargetDiscoverable = metrics.CompactVisualTargetDiscoverable,
            expandedVisualTargetDiscoverable = metrics.ExpandedVisualTargetDiscoverable,
            compactSyntheticCfHDropAccepted = visibleDrop.CompactDropAccepted,
            expandedSyntheticCfHDropAccepted = visibleDrop.ExpandedDropAccepted,
            expandedDropStayedOpen = visibleDrop.ExpandedStayedOpen,
            visibleDropAddedItemCount = visibleDrop.AddedItemCount,
            projectionDeletionStressCycles = projection.Cycles,
            projectionFinalSpaceItemCount = projection.FinalSpaceItemCount,
            projectionFinalRecentItemCount = projection.FinalRecentItemCount,
            projectionUnhandledExceptionDelta = projection.UnhandledExceptionDelta,
            projectionUnobservedTaskExceptionDelta = projection.UnobservedTaskExceptionDelta,
            projectionExternalSentinelPreserved = projection.ExternalSentinelPreserved,
            clipboardListenerRegistered = clipboard.ListenerRegistered,
            clipboardObservedUpdateDelta = clipboard.ObservedUpdateDelta,
            clipboardSuccessfulCaptureDelta = clipboard.SuccessfulCaptureDelta,
            clipboardSuppressedConsecutiveDuplicateDelta = clipboard.SuppressedConsecutiveDuplicateDelta,
            clipboardFailedReadDelta = clipboard.FailedReadDelta,
            clipboardFirstTextPersisted = clipboard.FirstTextPersisted,
            clipboardSecondTextPersisted = clipboard.SecondTextPersisted,
            clipboardConsecutiveDuplicateSuppressionVerified = clipboard.ConsecutiveDuplicateSuppressionVerified,
            clipboardNonConsecutiveDuplicatePreserved = clipboard.NonConsecutiveDuplicatePreserved,
            clipboardFileReferencePersisted = clipboard.FileReferencePersisted,
            clipboardPauseVerified = clipboard.PauseVerified,
            clipboardResumeVerified = clipboard.ResumeVerified,
            clipboardSelfWriteSuppressionVerified = clipboard.SelfWriteSuppressionVerified,
            startupRegistrationEnabled,
            resourceLanguage,
            localizedUiResourcesResolved = true,
        });
        File.WriteAllText(markerPath, marker);
    }

    private static void WriteSmokeProgressMarker(string stage)
    {
        WriteSmokeDiagnosticMarker(new
        {
            ready = false,
            failed = false,
            stage,
        });
    }

    private static void WriteSmokeFailureMarker(string stage, Exception exception)
    {
        WriteSmokeDiagnosticMarker(new
        {
            ready = false,
            failed = true,
            stage,
            exceptionType = exception.GetType().Name,
            errorCode = exception.HResult,
            error = LogRedactor.Redact(exception.Message),
            errorDetail = LogRedactor.Redact(exception.ToString()),
        });
    }

    private static void WriteSmokeDiagnosticMarker<T>(T marker)
    {
        var markerPath = Path.Combine(Path.GetTempPath(), $"DropSpace-smoke-{Environment.ProcessId}.json");
        var temporaryPath = markerPath + $".{Guid.NewGuid():N}.tmp";
        var payload = JsonSerializer.Serialize(marker);
        const int maxAttempts = 20;

        try
        {
            for (var attempt = 0; attempt < maxAttempts; attempt++)
            {
                try
                {
                    File.WriteAllText(temporaryPath, payload);
                    File.Move(temporaryPath, markerPath, true);
                    return;
                }
                catch (IOException) when (attempt + 1 < maxAttempts)
                {
                    DeleteSmokeDiagnosticTemporaryFile(temporaryPath);
                }
                catch (UnauthorizedAccessException) when (attempt + 1 < maxAttempts)
                {
                    DeleteSmokeDiagnosticTemporaryFile(temporaryPath);
                }

                Thread.Sleep(TimeSpan.FromMilliseconds(50 + (attempt * 50)));
            }
        }
        finally
        {
            DeleteSmokeDiagnosticTemporaryFile(temporaryPath);
        }
    }

    private static void DeleteSmokeDiagnosticTemporaryFile(string temporaryPath)
    {
        try
        {
            File.Delete(temporaryPath);
        }
        catch (IOException)
        {
            // A concurrent antivirus or filesystem filter can briefly retain the temp file.
        }
        catch (UnauthorizedAccessException)
        {
            // The original marker write is more useful than cleanup failure diagnostics.
        }
    }
}
