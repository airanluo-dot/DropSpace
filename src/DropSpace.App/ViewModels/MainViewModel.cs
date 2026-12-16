using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using DropSpace.Infrastructure.Storage;
using DropSpace.App.Services;
using DropSpace.Core.Abstractions;
using DropSpace.Core.Actions;
using DropSpace.Core.Collections;
using DropSpace.Core.Models;
using DropSpace.Core.Overlay;
using DropSpace.Core.Preview;
using DropSpace.Core.Transfer;
using DropSpace.Core.Updates;
using DropSpace.Core.Undo;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using PlacementMode = DropSpace.Core.Models.OverlayPlacementMode;

namespace DropSpace.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IDisposable, IAsyncDisposable
{
    internal const int MaximumManualBatchItems = 2_048;
    private const int MaximumLiveClipboardItems = 250;
    private readonly IItemRepository _repository;
    private readonly ItemProjectionService _projection;
    private readonly StagedFileImportService _stagedFiles;
    private readonly IItemActionRegistry _actions;
    private readonly Action<ItemCardViewModel, ObservableCollection<QuickActionButtonViewModel>> _populateCardActions;
    private readonly UndoCoordinator _undo;
    private readonly WorkspaceMutationUseCase _workspaceMutations;
    private readonly PinItemsUseCase _pinItems;
    private readonly SettingsApplicationCoordinator _settingsCoordinator;
    private readonly IRecentItemsService _recentItems;
    private readonly IPayloadStore _payloadStore;
    private readonly IFileReferenceService _fileReferences;
    private readonly ILocalStorageMetrics _storageMetrics;
    private readonly WindowsShareIntegrationService _windowsShareIntegration;
    private readonly MonitorLayoutService _monitorLayout;
    private readonly DragSessionDetector _dragSessionDetector;
    private readonly ClipboardCaptureService _clipboard;
    private readonly ShellActionService _shell;
    private readonly ThumbnailService _thumbnails;
    private readonly DragStorageItemService _dragStorageItems;
    private readonly IUpdateService _updates;
    private readonly DispatcherQueue _dispatcher;
    private readonly IAppStringLocalizer _strings;
    private readonly AppLanguageService _language;
    private readonly ILogger<MainViewModel> _logger;
    private ItemReadLifetime? _pendingSearch;
    private ItemReadLifetime? _projectionRead;
    private readonly SemaphoreSlim _projectionLoadGate = new(1, 1);
    private readonly SemaphoreSlim _settingsPublicationGate = new(1, 1);
    private ItemQueryCursor? _projectionCursor;
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private readonly object _backgroundTaskGate = new();
    private readonly HashSet<Task> _backgroundTasks = [];
    private readonly Dictionary<ItemCardViewModel, ItemReadLifetime> _mainCardAssetWork = new(ReferenceEqualityComparer.Instance);
    private int _asyncResourcesDisposed;
    private string _currentSection = "Space";
    private string _searchText = string.Empty;
    private string _pageTitle = string.Empty;
    private string _pageDescription = string.Empty;
    private AppUiMessage _statusMessage = AppUiMessage.Empty;
    private string _clipboardStatusText = string.Empty;
    private bool _isBusy;
    private bool _isEmpty = true;
    private bool _hasMoreItems;
    private bool _isSettingsVisible;
    private int _itemCount;
    private int _spaceItemCount;
    private long _spaceRevision;
    private long _spaceRequestRevision;
    private readonly SerializedProjectionRefreshCoordinator<int> _spaceCountRefresh;
    private long _reloadRevision;
    private ProjectionLoadJournal? _clipboardReloadCaptures;
    private readonly HashSet<ProjectionLoadJournal> _projectionLoads = [];
    private bool _batchProjectionRefreshQueued;
    private ItemCardViewModel? _selectedItem;
    private AppSettings _settings = new();
    private AppUiMessage _storageSummary = AppUiMessage.Empty;
    private long _storageRequest, _publishedStorageRequest;
    private UpdateStatusSnapshot _updateStatus;
    private int _updateRefreshQueued;
    private UndoOperationKind? _lastUndoKind;
    private bool _undoRequested;
    private bool _disposed;
    private readonly Dictionary<Guid, bool> _batchExpansion = [];

    public MainViewModel(
        IItemRepository repository,
        ItemProjectionService projection,
        StagedFileImportService stagedFiles,
        IItemActionRegistry actions,
        UndoCoordinator undo,
        WorkspaceMutationUseCase workspaceMutations,
        PinItemsUseCase pinItems,
        SettingsApplicationCoordinator settingsCoordinator,
        IRecentItemsService recentItems,
        IPayloadStore payloadStore,
        IFileReferenceService fileReferences,
        ILocalStorageMetrics storageMetrics,
        WindowsShareIntegrationService windowsShareIntegration,
        MonitorLayoutService monitorLayout,
        DragSessionDetector dragSessionDetector,
        ClipboardCaptureService clipboard,
        ShellActionService shell,
        ThumbnailService thumbnails,
        DragStorageItemService dragStorageItems,
        IUpdateService updates,
        DispatcherQueue dispatcher,
        IAppStringLocalizer strings,
        ILogger<MainViewModel> logger,
        AppLanguageService language)
    {
        _repository = repository;
        _projection = projection;
        _stagedFiles = stagedFiles;
        _actions = actions;
        _populateCardActions = PopulateCardActions;
        _undo = undo;
        _workspaceMutations = workspaceMutations;
        _pinItems = pinItems;
        _settingsCoordinator = settingsCoordinator;
        _recentItems = recentItems;
        _payloadStore = payloadStore;
        _fileReferences = fileReferences;
        _storageMetrics = storageMetrics;
        _windowsShareIntegration = windowsShareIntegration;
        _monitorLayout = monitorLayout;
        _dragSessionDetector = dragSessionDetector;
        _clipboard = clipboard;
        _shell = shell;
        _thumbnails = thumbnails;
        _dragStorageItems = dragStorageItems;
        _updates = updates;
        _updateStatus = updates.Status;
        _dispatcher = dispatcher;
        _spaceCountRefresh = new SerializedProjectionRefreshCoordinator<int>(
            token => _repository.CountAsync(ItemSource.Space, cancellationToken: token),
            ApplySpaceCountAsync);
        _strings = strings;
        _language = language;
        _logger = logger;
        _pageTitle = _strings.Get("PageTitleSpace");
        _pageDescription = _strings.Get("PageDescriptionSpace");
        _clipboardStatusText = _strings.Get("ClipboardStarting");
        _storageSummary = AppUiMessage.Resource("StorageCalculating");
        Items.CollectionChanged += OnProjectionChanged;
        _clipboard.ItemCaptured += OnItemCaptured;
        _clipboard.ItemImported += OnItemCaptured;
        _clipboard.HistoryPruned += OnClipboardHistoryPruned;
        _clipboard.StatusChanged += OnClipboardStatusChanged;
        _recentItems.DirectorySettingsChanged += OnRelayDirectorySettingsChanged;
        _updates.StatusChanged += OnUpdateStatusChanged;
        _undo.StateChanged += OnUndoStateChanged;
    }

    public ObservableCollection<ItemCardViewModel> Items { get; } = [];

    public event EventHandler<SpaceProjectionChangedEventArgs>? SpaceProjectionChanged;

    internal event EventHandler? ClipboardProjectionChanged;

    private void NotifyClipboardProjectionChanged() =>
        NativeSubscriberNotification.Invoke(ClipboardProjectionChanged, this, _logger);

    public event EventHandler? ReleaseHistoryRequested;
    public void OpenReleaseHistory() => ReleaseHistoryRequested?.Invoke(this, EventArgs.Empty);

    public event EventHandler<string>? OverlayPlacementEditRequested;

    /// <summary>
    /// The visual overlay registers this transaction hook. UI preferences are preflighted and
    /// successfully applied before settings.json is replaced, preventing a bad visual mode from
    /// becoming a persistent startup crash loop.
    /// </summary>
    public Func<AppSettings, CancellationToken, Task>? UiSettingsPreflightAsync { get; set; }

    public string CurrentSection
    {
        get => _currentSection;
        private set { if (SetProperty(ref _currentSection, value)) { OnPropertyChanged(nameof(IsMusicVisible)); OnPropertyChanged(nameof(IsCollectionVisible)); } }
    }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (!_disposed && SetProperty(ref _searchText, value))
            {
                SupersedeProjection();
                TrackBackgroundTask(DebouncedReloadAsync(), "search refresh");
            }
        }
    }

    public string PageTitle
    {
        get => _pageTitle;
        private set => SetProperty(ref _pageTitle, value);
    }

    public string PageDescription
    {
        get => _pageDescription;
        private set => SetProperty(ref _pageDescription, value);
    }

    public string StatusMessage => _statusMessage.Render(_strings);

    private AppUiMessage Status
    {
        get => _statusMessage;
        set
        {
            if (SetProperty(ref _statusMessage, value, nameof(StatusMessage)))
                OnPropertyChanged(nameof(HasStatusMessage));
        }
    }

    public bool HasStatusMessage => !string.IsNullOrWhiteSpace(StatusMessage);

    private AppUiMessage _settingsRecoveryMessage = AppUiMessage.Empty;
    public string SettingsRecoveryMessage => _settingsRecoveryMessage.Render(_strings);
    public void SetSettingsRecoveryMessage(AppUiMessage message)
    {
        if (SetProperty(ref _settingsRecoveryMessage, message, nameof(SettingsRecoveryMessage)))
            OnPropertyChanged(nameof(HasSettingsRecoveryMessage));
    }
    public bool HasSettingsRecoveryMessage => !string.IsNullOrEmpty(SettingsRecoveryMessage);

    public UndoState? UndoState => _undo.State;

    public bool HasUndo => UndoState is not null;

    public string UndoMessage => UndoState switch
    {
        null => string.Empty,
        { MessageResourceKey: "UndoRemovedItem" } => _strings.Get("UndoRemovedItem"),
        { MessageResourceKey: "UndoPinned", ItemCount: 1 } => _strings.Get("UndoPinnedOne"),
        { MessageResourceKey: "UndoUnpinned", ItemCount: 1 } => _strings.Get("UndoUnpinnedOne"),
        { MessageResourceKey: var key } state => _strings.Format(key, state.ItemCount),
    };

    public string ClipboardStatusText
    {
        get => _clipboardStatusText;
        private set => SetProperty(ref _clipboardStatusText, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value) && ItemCount == 0)
                OnPropertyChanged(nameof(ItemCountText));
        }
    }

    public bool IsEmpty
    {
        get => _isEmpty;
        private set
        {
            if (SetProperty(ref _isEmpty, value) && ItemCount == 0)
                OnPropertyChanged(nameof(ItemCountText));
        }
    }

    public bool HasMoreItems
    {
        get => _hasMoreItems;
        private set => SetProperty(ref _hasMoreItems, value);
    }

    public bool IsSettingsVisible
    {
        get => _isSettingsVisible;
        private set
        {
            if (SetProperty(ref _isSettingsVisible, value))
            {
                OnPropertyChanged(nameof(IsCollectionVisible));
            }
        }
    }

    public bool IsMusicVisible => CurrentSection == "Music";
    public bool IsCollectionVisible => !IsSettingsVisible && !IsMusicVisible;

    public int ItemCount
    {
        get => _itemCount;
        private set
        {
            if (SetProperty(ref _itemCount, value))
            {
                OnPropertyChanged(nameof(ItemCountText));
            }
        }
    }

    // An unconfirmed first page must not flash a zero count.
    public string ItemCountText => ItemCount == 0 && (IsBusy || !IsEmpty)
        ? string.Empty : _strings.Format(ItemCount == 1 ? "ItemCountOne" : "ItemCount", ItemCount);

    public int SpaceItemCount
    {
        get => _spaceItemCount;
        private set => SetProperty(ref _spaceItemCount, value);
    }

    public long SpaceRevision => Interlocked.Read(ref _spaceRevision);

    public ItemCardViewModel? SelectedItem
    {
        get => _selectedItem;
        set => SetProperty(ref _selectedItem, value);
    }

    public AppSettings Settings
    {
        get => _settings;
        private set
        {
            var languageChanged = _settings.Language != value.Language;
            var actionsChanged = languageChanged || !_settings.QuickActionPreferences.Equals(value.QuickActionPreferences);
            if (languageChanged) _language.Apply(value.Language);
            if (SetProperty(ref _settings, value))
            {
                OnPropertyChanged(nameof(IsClipboardPaused));
                OnPropertyChanged(nameof(CaptureImages));
                OnPropertyChanged(nameof(CaptureFiles));
                OnPropertyChanged(nameof(CaptureFolders));
                OnPropertyChanged(nameof(EnableDeviceHandoff));
                OnPropertyChanged(nameof(EnableCrossDeviceClipboard));
                OnPropertyChanged(nameof(EnableNearbySharing));
                OnPropertyChanged(nameof(EnableInternetSharing));
                OnPropertyChanged(nameof(DefaultClipboardSyncMode));
                OnPropertyChanged(nameof(StartWithWindows));
                OnPropertyChanged(nameof(MaxImageMegabytes));
                OnPropertyChanged(nameof(MaxImageMegapixels));
                OnPropertyChanged(nameof(MaxClipboardFileMegabytes));
                OnPropertyChanged(nameof(MaxClipboardFileTotalMegabytes));
                OnPropertyChanged(nameof(MaxClipboardFileItems));
                OnPropertyChanged(nameof(RetentionDays));
                OnPropertyChanged(nameof(RetentionItemCount));
                OnPropertyChanged(nameof(Theme));
                OnPropertyChanged(nameof(CloseBehavior));
                OnPropertyChanged(nameof(OverlayMotion));
                OnPropertyChanged(nameof(OverlayMonitor));
                OnPropertyChanged(nameof(FileDragWakeMode));
                OnPropertyChanged(nameof(OverlayPlacementMode));
                OnPropertyChanged(nameof(QuickPanelHotkey));
                OnPropertyChanged(nameof(SmartDragExcludedProcessesText));
                OnPropertyChanged(nameof(AutoCheckForUpdates));
                OnPropertyChanged(nameof(AutoDownloadUpdates));
                OnPropertyChanged(nameof(AutoInstallUpdates));
                OnPropertyChanged(nameof(UpdateChannel));
                OnPropertyChanged(nameof(Language));
                if (languageChanged)
                {
                    var keys = CurrentSection switch
                    {
                        "Clipboard" => ("PageTitleClipboard", "PageDescriptionClipboard"),
                        "Pinned" => ("PageTitlePinned", "PageDescriptionPinned"),
                        "Settings" => ("PageTitleSettings", "PageDescriptionSettings"),
                        "Music" => ("PageTitleMusic", "PageDescriptionMusic"),
                        _ => ("PageTitleSpace", "PageDescriptionSpace"),
                    };
                    PageTitle = _strings.Get(keys.Item1);
                    PageDescription = _strings.Get(keys.Item2);
                    ClipboardStatusText = FormatClipboardStatus(_clipboard.Status);
                    OnPropertyChanged(string.Empty);
                }
                OnPropertyChanged(nameof(LastUpdateCheckText));
                OnPropertyChanged(nameof(LastUpdateCheckDisplayText));
                if (!actionsChanged) return;
                foreach (var card in Items)
                {
                    RefreshPrimaryQuickActions(card);
                    if (languageChanged) card.RefreshLanguage();
                }
            }
        }
    }

    public bool IsClipboardPaused => Settings.ClipboardPaused;

    internal string ClipboardEmptyMessage(bool compact)
    {
        if (IsClipboardPaused) return _strings.Get(compact ? "ClipboardPaused" : "ClipboardPausedAtStartup");
        if (!_clipboard.Status.ListenerRegistered) return _strings.Get("ClipboardListenerUnavailable");
        return _strings.Get(compact ? "ClipboardIslandEmpty.Text" : "EmptyClipboardDescription");
    }

    public bool CaptureImages => Settings.CaptureImages;

    public bool CaptureFiles => Settings.CaptureFiles;

    public bool CaptureFolders => Settings.CaptureFolders;

    public bool EnableDeviceHandoff => Settings.EnableDeviceHandoff;

    public bool EnableCrossDeviceClipboard => Settings.EnableCrossDeviceClipboard;

    public bool EnableNearbySharing => Settings.EnableNearbySharing;

    public bool EnableInternetSharing => Settings.EnableInternetSharing;

    public ClipboardSyncMode DefaultClipboardSyncMode => Settings.DefaultClipboardSyncMode;

    public bool StartWithWindows => Settings.StartWithWindows;

    public double MaxImageMegabytes => Settings.MaxImageBytes / (1024d * 1024);

    public double MaxImageMegapixels => Settings.MaxImagePixels / 1_000_000d;

    public double MaxClipboardFileMegabytes => Settings.MaxClipboardFileBytes / (1024d * 1024);

    public double MaxClipboardFileTotalMegabytes => Settings.MaxClipboardFileTotalBytes / (1024d * 1024);

    public int MaxClipboardFileItems => Settings.MaxClipboardFileItems;

    public int RetentionDays => Settings.RetentionDays;

    public int RetentionItemCount => Settings.RetentionItemCount;

    public ThemePreference Theme => Settings.Theme;

    public CloseBehavior CloseBehavior => Settings.CloseBehavior;

    public OverlayMotionPreference OverlayMotion => Settings.OverlayMotion;

    public OverlayMonitorPreference OverlayMonitor => Settings.OverlayMonitor;

    public FileDragWakeMode FileDragWakeMode => Settings.FileDragWakeMode;

    // Retained for existing view-model consumers; the active mode is now resolved per monitor.
    public OverlayPlacementMode OverlayPlacementMode => PlacementMode.Automatic;

    public string QuickPanelHotkey => Settings.QuickPanelHotkey;

    public string SmartDragExcludedProcessesText => string.Join(", ", Settings.SmartDragExcludedProcesses);

    public IReadOnlyList<OverlayMonitorChoice> AvailableOverlayMonitors => _monitorLayout.GetMonitors()
        .Select((monitor, index) => new OverlayMonitorChoice(
            monitor,
            monitor.IsPrimary
                ? _strings.Format("OverlayMonitorPrimaryChoice", index + 1)
                : _strings.Format("OverlayMonitorChoice", index + 1)))
        .ToArray();

    public OverlayMonitorPlacement GetOverlayPlacement(
        string monitorId,
        AppSettings? settings = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(monitorId);
        settings ??= Settings;
        var monitor = _monitorLayout.GetMonitors().FirstOrDefault(candidate =>
            string.Equals(candidate.Id, monitorId, StringComparison.Ordinal));
        return ResolvePlacement(monitorId, monitor, settings);
    }

    // Surface creation already resolved the stable identity, work area and DPI.
    // Use that same topology until the host receives a display change. Persisting
    // user choices still validates the live monitor identity independently.
    internal OverlayMonitorPlacement GetOverlayPlacement(MonitorDescriptor monitor, AppSettings? settings = null) =>
        ResolvePlacement(monitor.Id, monitor, settings ?? Settings);

    private static OverlayMonitorPlacement ResolvePlacement(string monitorId, MonitorDescriptor? monitor, AppSettings settings)
    {
        if (monitor is { IsPersistent: false })
        {
            return new OverlayMonitorPlacement(PlacementMode.Automatic, 0, 0);
        }

        if (settings.OverlayPlacements.TryGetValue(monitorId, out var placement))
        {
            return placement;
        }

        if (monitor is null)
        {
            return new OverlayMonitorPlacement(PlacementMode.Automatic, 0, 0);
        }

        return new OverlayMonitorPlacement(
            PlacementMode.Automatic,
            monitor.EffectiveWorkWidth / monitor.Scale / 2,
            OverlayPlacementPolicy.GetTopOffsetDips(settings.FileDragWakeMode, monitor.Scale));
    }

    public Task SetCustomOverlayPlacementAsync(
        string monitorId,
        double x,
        double y,
        CancellationToken cancellationToken = default)
    {
        if (!CanPersistPlacement(monitorId))
        {
            return Task.CompletedTask;
        }

        var placements = new Dictionary<string, OverlayMonitorPlacement>(
            Settings.OverlayPlacements,
            StringComparer.Ordinal);
        placements[monitorId] = new OverlayMonitorPlacement(PlacementMode.Custom, x, y);
        return UpdateSettingsAsync(Settings with
        {
            OverlayPlacements = placements,
            IslandAppearance = Settings.IslandAppearance with { TaskbarLeft = false },
        }, cancellationToken);
    }

    public Task SetOverlayPlacementModeAsync(
        string monitorId,
        OverlayPlacementMode mode,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(monitorId);
        var placements = new Dictionary<string, OverlayMonitorPlacement>(
            Settings.OverlayPlacements,
            StringComparer.Ordinal);
        if (mode == PlacementMode.Automatic)
        {
            placements.Remove(monitorId);
        }
        else
        {
            if (!CanPersistPlacement(monitorId))
            {
                return Task.CompletedTask;
            }

            var current = GetOverlayPlacement(monitorId);
            placements[monitorId] = current.Mode == PlacementMode.Custom
                ? current
                : new OverlayMonitorPlacement(PlacementMode.Custom, current.X, current.Y);
        }

        return UpdateSettingsAsync(Settings with { OverlayPlacements = placements }, cancellationToken);
    }

    public bool CanPersistOverlayPlacement(string monitorId)
    {
        var monitor = _monitorLayout.GetMonitors().FirstOrDefault(candidate =>
            string.Equals(candidate.Id, monitorId, StringComparison.Ordinal));
        if (monitor is { IsPersistent: false })
        {
            _logger.LogWarning(
                "Display identity {MonitorId} is a runtime fallback; custom placement edit rejected because the identity is not persistent.",
                monitorId);
            return false;
        }

        return monitor is not null;
    }

    private bool CanPersistPlacement(string monitorId) => CanPersistOverlayPlacement(monitorId);

    public Task ResetOverlayPlacementAsync(
        string monitorId,
        CancellationToken cancellationToken = default)
    {
        var placements = new Dictionary<string, OverlayMonitorPlacement>(
            Settings.OverlayPlacements,
            StringComparer.Ordinal);
        placements.Remove(monitorId);
        return UpdateSettingsAsync(Settings with { OverlayPlacements = placements }, cancellationToken);
    }

    public void RequestOverlayPlacementEdit(string monitorId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(monitorId);
        OverlayPlacementEditRequested?.Invoke(this, monitorId);
    }

    public bool AutoCheckForUpdates => Settings.AutoCheckForUpdates;

    public bool AutoDownloadUpdates => Settings.AutoDownloadUpdates;

    public bool AutoInstallUpdates => Settings.AutoInstallUpdates;

    public UpdateChannel UpdateChannel => Settings.UpdateChannel;

    public AppLanguagePreference Language => Settings.Language;

    public string CurrentVersionText => _updates.CurrentVersion.IsPrerelease
        ? $"{_updates.CurrentVersion.Major}.{_updates.CurrentVersion.Minor}{(_updates.CurrentVersion.Patch == 0 ? string.Empty : $".{_updates.CurrentVersion.Patch}")} Beta{_updates.CurrentVersion.PrereleaseNumber}"
        : _updates.CurrentVersion.ToString();

    public string CurrentVersionDisplayText => _strings.Format("CurrentVersion", CurrentVersionText);

    public UpdateStatusSnapshot UpdateStatus
    {
        get => _updateStatus;
        private set
        {
            var previous = _updateStatus;
            if (!SetProperty(ref _updateStatus, value)) return;

            if (previous.Message != value.Message || previous.MessageIdentity != value.MessageIdentity)
                OnPropertyChanged(nameof(UpdateStatusText));
            if (previous.Progress != value.Progress) OnPropertyChanged(nameof(UpdateProgressText));

            var modeChanged = previous.DeploymentMode != value.DeploymentMode;
            var stateChanged = previous.State != value.State;
            var candidateChanged = (previous.Candidate is null) != (value.Candidate is null);
            if (stateChanged) OnPropertyChanged(nameof(CanCheckForUpdates));
            if (stateChanged || modeChanged || candidateChanged) OnPropertyChanged(nameof(CanDownloadUpdate));
            if (stateChanged || modeChanged)
            {
                OnPropertyChanged(nameof(CanInstallUpdate));
                OnPropertyChanged(nameof(CanOpenUpdateLocation));
            }
            if (candidateChanged) OnPropertyChanged(nameof(CanViewReleaseNotes));
            if (previous.TrustedAutoInstallAvailable != value.TrustedAutoInstallAvailable)
                OnPropertyChanged(nameof(TrustedAutoInstallAvailable));
            if (modeChanged)
            {
                OnPropertyChanged(nameof(CanAutoInstallUpdates));
                OnPropertyChanged(nameof(DeploymentModeText));
            }
        }
    }

    public string UpdateStatusText => string.IsNullOrWhiteSpace(UpdateStatus.Message)
        ? _strings.Get("UpdateNotChecked")
        : UpdateStatus.MessageIdentity?.Render(_strings) ?? UpdateStatus.Message;

    public string UpdateProgressText => UpdateStatus.Progress is { Stage: DropSpace.Core.Downloads.DownloadStage.Queued }
        ? _strings.Get("DownloadStageQueued") : UpdateStatus.Progress is { } progress
        ? _strings.Format("UpdateProgress", progress.Percentage, FormatBytes(progress.BytesReceived), FormatBytes(progress.TotalBytes))
        : string.Empty;

    public bool CanCheckForUpdates => UpdateStatus.State is not UpdateState.Checking and not UpdateState.Downloading and not UpdateState.Installing;

    public bool CanDownloadUpdate => UpdateStatus.Candidate is not null &&
        UpdateStatus.DeploymentMode != DeploymentMode.Packaged &&
        UpdateStatus.State is UpdateState.UpdateAvailable or UpdateState.Failed;

    public bool CanInstallUpdate => UpdateStatus.State == UpdateState.ReadyToInstall &&
        UpdateStatus.DeploymentMode == DeploymentMode.Installer;

    public bool CanOpenUpdateLocation => UpdateStatus.State == UpdateState.ReadyToInstall &&
        UpdateStatus.DeploymentMode == DeploymentMode.Portable;

    public bool CanViewReleaseNotes => UpdateStatus.Candidate is not null;

    public bool TrustedAutoInstallAvailable => UpdateStatus.TrustedAutoInstallAvailable;

    public bool CanAutoInstallUpdates => UpdateStatus.DeploymentMode == DeploymentMode.Installer;

    public string DeploymentModeText => UpdateStatus.DeploymentMode switch
    {
        DeploymentMode.Installer => _strings.Get("DeploymentInstaller"),
        DeploymentMode.Portable => _strings.Get("DeploymentPortable"),
        DeploymentMode.Packaged => _strings.Get("DeploymentPackaged"),
        _ => _strings.Get("DeploymentUnknown"),
    };

    public string LastUpdateCheckText => Settings.LastUpdateCheckUtc is { } value
        ? value.ToLocalTime().ToString(_strings.Get("LastUpdateCheckDateFormat"), _strings.Culture)
        : _strings.Get("UpdateNotChecked");

    public string LastUpdateCheckDisplayText => _strings.Format("LastUpdateCheck", LastUpdateCheckText);

    public bool HasWindowsShareIdentity => _windowsShareIntegration.HasPackageIdentity;

    public string WindowsShareIntegrationStatus => _windowsShareIntegration.StatusText;

    public Task<bool> OpenDropTraySettingsAsync() =>
        _windowsShareIntegration.OpenDropTraySettingsAsync();

    public void CopyDragCompatibilityReport()
    {
        var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
        package.SetText(_dragSessionDetector.CreateCompatibilityReport());
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
        Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
        Status = AppUiMessage.Resource("DragCompatibilityReportCopied");
    }

    public string StoragePath => _storageMetrics.RootPath;

    public string StorageSummary => _storageSummary.Render(_strings);

    private AppUiMessage StorageSummaryMessage
    {
        set
        {
            if (SetProperty(ref _storageSummary, value, nameof(StorageSummary)))
                OnPropertyChanged(nameof(StorageSummaryText));
        }
    }

    public string StorageSummaryText => _strings.Format("StorageSummary", StorageSummary);

    public Task CopyTextAsync(string text, CancellationToken token = default) => _clipboard.CopyTextAsync(text, token);
    public Task CopyAgentInvitationAsync(string text) => _clipboard.CopySensitiveTextAsync(text);

    internal Task UpdateRecovery { get; private set; } = Task.CompletedTask;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        Settings = await _settingsCoordinator.LoadAsync(cancellationToken);
        var migratedSettings = MigrateLegacyOverlayPlacements(Settings);
        if (!ReferenceEquals(migratedSettings, Settings))
        {
            await _settingsCoordinator.SaveAsync(migratedSettings, cancellationToken);
            Settings = migratedSettings;
        }
        await _settingsCoordinator.EnsureStartupStateAsync(Settings, cancellationToken);
        await _repository.InitializeAsync(cancellationToken);
        await _undo.RecoverStaleAsync(cancellationToken);
        await _spaceCountRefresh.RequestAsync(0, cancellationToken);
        await _clipboard.InitializeAsync(cancellationToken);
        ClipboardStatusText = FormatClipboardStatus(_clipboard.Status);
        // A pending installer or portable package may be hundreds of MB.
        // The workspace can load while it is verified. Keep the original
        // ordering for startup into Settings and for update commands.
        UpdateRecovery = RecoverUpdateAsync(cancellationToken);
        TrackBackgroundTask(UpdateRecovery, "pending update recovery");
        // Background work is owned by the ViewModel, even when initialization was
        // called with a non-cancelable startup token. Tie it to the lifetime token so
        // maintenance shutdown cannot wait indefinitely for a storage scan that was
        // started with CancellationToken.None.
        TrackBackgroundTask(RefreshStorageSummaryAsync(_lifetimeCancellation.Token), "storage summary refresh");
        if (Settings.LaunchPage == "Settings") await UpdateRecovery;
        await NavigateAsync(Settings.LaunchPage, cancellationToken);
    }

    private async Task RecoverUpdateAsync(CancellationToken startup)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(startup, _lifetimeCancellation.Token);
        var token = linked.Token;
        await Task.Run(() => _updates.RecoverPendingAsync(token), token);
        if (!_disposed && !token.IsCancellationRequested) UpdateStatus = _updates.Status;
    }

    private AppSettings MigrateLegacyOverlayPlacements(AppSettings settings)
    {
        if (settings.OverlayPlacementMode == PlacementMode.Automatic &&
            settings.CustomOverlayPlacements.Count == 0)
        {
            return settings;
        }

        var placements = new Dictionary<string, OverlayMonitorPlacement>(
            settings.OverlayPlacements,
            StringComparer.Ordinal);
        foreach (var monitor in _monitorLayout.GetMonitors())
        {
            if (!monitor.IsPersistent)
            {
                continue;
            }

            var legacyId = monitor.Handle.ToInt64().ToString("X", System.Globalization.CultureInfo.InvariantCulture);
            if (settings.CustomOverlayPlacements.TryGetValue(legacyId, out var legacyPlacement))
            {
                placements[monitor.Id] = new OverlayMonitorPlacement(
                    PlacementMode.Custom,
                    legacyPlacement.X,
                    legacyPlacement.Y);
            }
        }

        return settings with
        {
            Version = AppSettings.CurrentVersion,
            OverlayPlacementMode = PlacementMode.Automatic,
            CustomOverlayPlacements = [],
            OverlayPlacements = placements,
        };
    }

    public async Task CheckForUpdatesAtStartupAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await UpdateRecovery.WaitAsync(cancellationToken);
            var status = await _updates.CheckAtStartupAsync(Settings, cancellationToken);
            await PersistLastUpdateCheckAsync(status, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "The process-lifetime automatic update check failed safely.");
        }
    }

    public async Task CheckForUpdatesManuallyAsync(CancellationToken cancellationToken = default)
    {
        await UpdateRecovery.WaitAsync(cancellationToken);
        var status = await _updates.CheckManuallyAsync(Settings, cancellationToken);
        await PersistLastUpdateCheckAsync(status, cancellationToken);
    }

    public Task DownloadUpdateAsync(CancellationToken cancellationToken = default) =>
        _updates.DownloadAsync(cancellationToken);

    public Task InstallUpdateAsync(CancellationToken cancellationToken = default) =>
        _updates.InstallAsync(unattended: false, cancellationToken);

    public Task<bool> OpenUpdateLocationAsync(CancellationToken cancellationToken = default)
    {
        var directory = UpdateStatus.Download?.FilePath is { } path ? Path.GetDirectoryName(path) : null;
        return directory is null
            ? Task.FromResult(false)
            : _shell.OpenFolderAsync(directory, cancellationToken);
    }

    public Task<bool> OpenUpdateReleaseNotesAsync(CancellationToken cancellationToken = default) =>
        UpdateStatus.Candidate is { } candidate
            ? _shell.OpenHttpsAsync(candidate.Release.HtmlUri, cancellationToken)
            : Task.FromResult(false);

    public void ShowUpdatedVersion(ReleaseVersion version) =>
        Status = AppUiMessage.Resource("AppUpdated", version);

    public async Task<int> AddPathsAsync(IEnumerable<string> paths, CancellationToken cancellationToken = default)
        => await AddPathsBatchAsync(paths, null, "file-drop", cancellationToken);

    public async Task<int> AddPathsBatchAsync(
        IEnumerable<string> paths,
        long? dropSessionId,
        string acquisitionKind,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentException.ThrowIfNullOrWhiteSpace(acquisitionKind);
        var uniquePaths = paths.Distinct(StringComparer.OrdinalIgnoreCase).Take(MaximumManualBatchItems + 1).ToArray();
        var batchId = Guid.NewGuid();
        var accepted = 0;
        var rejected = Math.Max(0, uniquePaths.Length - MaximumManualBatchItems);
        if (rejected > 0) uniquePaths = uniquePaths[..MaximumManualBatchItems];
        var candidates = await _fileReferences.InspectBatchAsync(uniquePaths, cancellationToken);
        rejected += uniquePaths.Length - candidates.Count;

        try
        {
            await _repository.AddSpaceFilesAsync(candidates, batchId, dropSessionId, acquisitionKind, cancellationToken);
            accepted = candidates.Count;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
        {
            rejected += candidates.Count;
            _logger.LogWarning(exception, "The dropped references could not be stored.");
        }

        Status = rejected == 0
            ? AppUiMessage.Resource("ItemsAdded", accepted)
            : AppUiMessage.Resource("ItemsAddedWithRejected", accepted, rejected);
        await ReloadAsync(cancellationToken);
        await PublishSpaceProjectionChangedAsync(cancellationToken);
        return accepted;
    }

    public async Task<int> AddOwnedPathsBatchAsync(
        IEnumerable<string> stagingPaths,
        long? dropSessionId,
        string acquisitionKind,
        long maximumFileBytes,
        CancellationToken cancellationToken = default,
        StagingLease? ownedLease = null)
    {
        ArgumentNullException.ThrowIfNull(stagingPaths);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumFileBytes);
        var paths = stagingPaths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var result = await _stagedFiles.ImportBatchAsync(paths, dropSessionId, acquisitionKind, maximumFileBytes, cancellationToken, ownedLease);
        var accepted = result.Accepted;
        var rejected = result.Rejected;

        Status = rejected == 0
            ? AppUiMessage.Resource("ItemsAdded", accepted)
            : AppUiMessage.Resource("ItemsAddedWithRejected", accepted, rejected);
        await ReloadAsync(cancellationToken);
        await PublishSpaceProjectionChangedAsync(cancellationToken);
        return accepted;
    }

    public async Task<DropItem> AddTextToSpaceAsync(
        string text,
        string acquisitionKind,
        long? dropSessionId = null,
        CancellationToken cancellationToken = default)
    {
        if (text.Length > Settings.MaxTextCharacters)
        {
            throw new ArgumentOutOfRangeException(nameof(text), "Text exceeds the configured local limit.");
        }

        var metadata = JsonSerializer.Serialize(new DropBatchMetadata(
            Guid.NewGuid(),
            dropSessionId,
            0,
            1,
            acquisitionKind));
        // Classification, hashing and SQLite's synchronous writes can all run
        // inline on an uncontended drop. Keep them off the UI dispatcher.
        var item = await Task.Run(() => _repository.AddSpaceTextAsync(
            DropSpace.Core.Policies.ContentClassifier.CreateTextCandidate(text),
            metadata,
            cancellationToken), cancellationToken);
        await ReloadAsync(cancellationToken);
        await PublishSpaceProjectionChangedAsync(cancellationToken);
        return item;
    }

    public async Task TogglePinAsync(ItemCardViewModel card, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(card);
        var previousState = card.IsPinned;
        var nextState = !previousState;
        var change = await _pinItems.SetAsync([card.Id], nextState, cancellationToken);
        if (change.AffectedCount > 0 && card.Item.Source == ItemSource.Clipboard) NotifyClipboardProjectionChanged();
        var refreshed = await _projection.ReloadCardAsync(card.Item, cancellationToken);
        if (_disposed) return;
        if (refreshed is not null)
        {
            if (!IsProjectedCard(card) && card.TryUpdate(refreshed)) RefreshPrimaryQuickActions(card);
            foreach (var journal in _projectionLoads) journal.RecordPin(refreshed);
            if (ApplyProjectedPin(refreshed)) ApplyProjectionChange();
        }

        if (card.Item.Source == ItemSource.Space)
        {
            await PublishSpaceProjectionChangedAsync(cancellationToken);
        }
    }

    public async Task ToggleBatchPinAsync(ItemCardViewModel card, CancellationToken cancellationToken = default)
    {
        if (card.DropBatchId is not { } batchId)
        {
            await TogglePinAsync(card, cancellationToken);
            return;
        }
        if (card.BatchPinned is not { } displayedState) return;
        var members = await _repository.QueryDropBatchSelectionAsync(batchId, cancellationToken);
        if (members.Ids.Count == 0)
        {
            return;
        }

        // The group may have changed between a click and this read. Never
        // perform the opposite of the action displayed when it was pressed.
        if (members.AllPinned == displayedState)
            await _pinItems.ToggleAsync(members, cancellationToken);
        await ReloadAsync(cancellationToken);
        await PublishSpaceProjectionChangedAsync(cancellationToken);
    }

    public async Task RemoveBatchAsync(ItemCardViewModel card, CancellationToken cancellationToken = default)
    {
        if (card.DropBatchId is not { } batchId)
        {
            await RemoveAsync(card, cancellationToken);
            return;
        }
        var members = await _repository.QueryDropBatchSelectionAsync(batchId, cancellationToken);
        if (members.Ids.Count == 0)
        {
            return;
        }
        await _workspaceMutations.BeginRemovalAsync(
            members.Ids,
            UndoOperationKind.RemoveBatch,
            "UndoRemovedItems",
            cancellationToken);
        await ReloadAsync(cancellationToken);
        await PublishSpaceProjectionChangedAsync(cancellationToken);
    }

    public Task<IReadOnlyList<Windows.Storage.IStorageItem>> GetBatchDragStorageItemsAsync(Guid batchId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var task = ResolveBatchDragStorageItemsAsync(batchId, _lifetimeCancellation.Token);
        TrackBackgroundTask(task, "batch drag preparation");
        return task;
    }

    private async Task<IReadOnlyList<Windows.Storage.IStorageItem>> ResolveBatchDragStorageItemsAsync(
        Guid batchId, CancellationToken cancellationToken)
    {
        // Query the whole persisted batch, including members beyond the visible page.
        var members = await _repository.QueryDropBatchAsync(batchId, cancellationToken).ConfigureAwait(false);
        return await _dragStorageItems.ResolveBatchAsync(members, cancellationToken).ConfigureAwait(false);
    }

    public async Task RemoveAsync(ItemCardViewModel card, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(card);
        var removal = await _workspaceMutations.BeginRemovalAsync(
            [card.Id],
            UndoOperationKind.RemoveItem,
            "UndoRemovedItem",
            cancellationToken);

        // Undo may complete while this operation is waiting to return to the UI.
        // Only the still-current removal may retire rows or mark pending pages.
        if (_disposed || removal is null) return;
        if (card.Item.Source == ItemSource.Clipboard) NotifyClipboardProjectionChanged();
        if (!string.Equals(_undo.State?.Token, removal.Token, StringComparison.Ordinal))
        {
            // A replacement operation may have committed this removal while an
            // unsuccessful Undo suppressed its state-event refresh. Read storage
            // instead of applying this old mutation to a newer projection.
            await RefreshAfterUndoFinalizationAsync(_lifetimeCancellation.Token);
            return;
        }
        foreach (var journal in _projectionLoads) journal.RemovedIds.Add(card.Id);
        card.RetirePresentation();
        CancelMainCardAssets(card);
        if (_projectedCards.GetValueOrDefault(card.Id) is { } projectedCard)
        {
            if (!ReferenceEquals(projectedCard, card)) projectedCard.RetirePresentation();
            RemoveMainProjectionCard(projectedCard);
        }
        ApplyProjectionChange();
        if (card.Item.Source == ItemSource.Space)
        {
            await PublishSpaceProjectionChangedAsync(cancellationToken);
        }

        Status = AppUiMessage.Resource("ItemRemoved");
    }

    internal async Task<IReadOnlyList<ItemCardViewModel>> GetClipboardIslandItemsAsync(CancellationToken token)
    {
        // This list binds only title, preview and pin state. Copy resolves its
        // selected payload on demand, including current file availability.
        var rows = await _projection.LoadCardRowsAsync(new ItemQuery(Source: ItemSource.Clipboard, Limit: 20),
            includeActions: false, token);
        token.ThrowIfCancellationRequested();
        return rows.Select(row => new ItemCardViewModel(row, _strings)).ToArray();
    }

    public async Task<IReadOnlyList<ItemCardViewModel>> GetRecentSpaceItemsAsync(
        int limit,
        CancellationToken cancellationToken = default)
        => await GetRecentSourceItemsAsync(ItemSource.Space, limit, cancellationToken);

    public async Task<IReadOnlyList<ItemCardViewModel>> GetRecentSourceItemsAsync(
        ItemSource source, int limit, CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > 20)
        {
            throw new ArgumentOutOfRangeException(nameof(limit));
        }

        var items = await _projection.LoadCardRowsAsync(
            new ItemQuery(Source: source, Limit: limit), includeActions: true, cancellationToken);
        return await PrepareIslandCardsAsync(items, includeActions: true, cancellationToken);
    }

    private async Task<IReadOnlyList<ItemCardViewModel>> PrepareIslandCardsAsync(
        IReadOnlyList<DropItem> items, bool includeActions, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var cards = new ItemCardViewModel[items.Count];
        IFileAvailabilityChecker? checks = null;
        List<Task>? loads = null;
        for (var i = 0; i < cards.Length; i++)
        {
            var item = items[i];
            var card = cards[i] = new ItemCardViewModel(item, _strings);
            if (includeActions) RefreshPrimaryQuickActions(card);
            if (!NeedsStorageAssets(item) || (!includeActions && item.Status == ItemStatus.Processing)) continue;
            if (item.File is not null) checks ??= _fileReferences.CreateAvailabilityBatch();
            (loads ??= []).Add(LoadThumbnailSafelyAsync(card, cancellationToken, checks));
        }
        if (loads is null) return cards;
        await Task.WhenAll(loads);
        cancellationToken.ThrowIfCancellationRequested();
        return Array.Exists(cards, static card => card.IsPresentationRetired)
            ? Array.FindAll(cards, static card => !card.IsPresentationRetired) : cards;
    }

    public async Task<bool> OpenAsync(ItemCardViewModel card, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(card);
        var item = await RefreshFileAvailabilityAsync(card, cancellationToken);
        return await OpenValidatedAsync(item, cancellationToken);
    }

    internal async Task<bool> OpenValidatedAsync(DropItem? item, CancellationToken cancellationToken)
    {
        if (_disposed || item?.Status != ItemStatus.Available)
        {
            Status = item?.File is null
                ? AppUiMessage.Resource("ItemCannotOpen")
                : AppUiMessage.Resource("FileUnavailableRelocate");
            return false;
        }
        var opened = await _shell.OpenAsync(item, cancellationToken);
        if (opened)
        {
            await _repository.MarkUsedAsync(item.Id, cancellationToken);
        }
        else
        {
            Status = item.File is null
                ? AppUiMessage.Resource("ItemCannotOpen")
                : AppUiMessage.Resource("FileUnavailableRelocate");
        }

        return opened;
    }

    public async Task CopyAsync(ItemCardViewModel card, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(card);
        var item = await RefreshFileAvailabilityAsync(card, cancellationToken);
        await CopyValidatedAsync(card, item, cancellationToken);
    }

    // The Island already validates the selected snapshot for both copy modes.
    // Reuse it only while this exact presentation still owns it.
    internal async Task CopyValidatedAsync(ItemCardViewModel card, DropItem? item,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || card.IsPresentationRetired || !ReferenceEquals(item, card.Item))
            throw new InvalidOperationException("The selected item is no longer available for copying.");
        if (card.HasTextPreviewOnly) item = await ResolveCardContentAsync(card, cancellationToken);
        if (item is null || item.Status != ItemStatus.Available)
            throw new InvalidOperationException("The selected item is no longer available for copying.");
        await _shell.CopyAsync(item, cancellationToken);
        await _repository.MarkUsedAsync(card.Id, cancellationToken);
        Status = AppUiMessage.Resource("ItemCopied");
    }

    public async Task ShowInFolderAsync(ItemCardViewModel card, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(card);
        if (!await _shell.ShowInFolderAsync(card.Item, cancellationToken))
        {
            Status = AppUiMessage.Resource("ItemCannotShowInFolder");
        }
    }

    public async Task ReplaceFileReferenceAsync(
        ItemCardViewModel card,
        string replacementPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(card);
        var item = card.Item;
        var generation = card.PresentationGeneration;
        if (_disposed || !card.IsPresentationCurrent(generation)) return;
        if (item.File is not { } file)
        {
            Status = AppUiMessage.Resource("ActionUnavailable");
            return;
        }
        var candidate = await _fileReferences.InspectAsync(replacementPath, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (_disposed || !card.IsPresentationCurrent(generation)) return;
        // The picker/inspection and SQLite write gate can both outlive this record.
        // Preserve the original revision: even deletion followed by Undo is a new
        // storage lifetime, not permission to replay this earlier Locate request.
        var replaced = await _repository.TryReplaceFileReferenceAsync(item.Id, item.Revision,
            file.NormalizedPath, file.EntryKind, candidate, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (_disposed) return;

        if (replaced && item.Source == ItemSource.Clipboard) NotifyClipboardProjectionChanged();
        var projectedCard = _projectedCards.GetValueOrDefault(item.Id);
        var projectedGeneration = projectedCard?.PresentationGeneration ?? -1;
        var refreshed = await _repository.GetAsync(item.Id, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (_disposed) return;
        var originalStillCurrent = card.IsPresentationCurrent(generation);
        var cardsToLoad = new List<ItemCardViewModel>(2);
        if (originalStillCurrent)
        {
            if (refreshed is null) RetireMissingCard(card);
            else if (card.TryUpdate(refreshed))
            {
                RefreshPrimaryQuickActions(card);
                cardsToLoad.Add(card);
            }
        }
        // A live Main projection may be a different instance from the initiating
        // Island card. Refresh it independently, without reviving a retired caller
        // or applying this read to a projection replaced while the read was pending.
        if (projectedCard is not null && !ReferenceEquals(projectedCard, card) &&
            IsProjectedCard(projectedCard) && projectedCard.IsPresentationCurrent(projectedGeneration))
        {
            if (refreshed is null) RetireMissingCard(projectedCard);
            else if (projectedCard.TryUpdate(refreshed))
            {
                RefreshPrimaryQuickActions(projectedCard);
                cardsToLoad.Add(projectedCard);
            }
        }

        var feedbackGeneration = card.PresentationGeneration;
        if (originalStillCurrent && refreshed is null)
            Status = AppUiMessage.Resource("ActionSourceUnavailable");
        await Task.WhenAll(cardsToLoad.Select(value => IsProjectedCard(value)
            ? LoadMainCardAssetsAsync(value, cancellationToken)
            : LoadThumbnailSafelyAsync(value, cancellationToken)));
        cancellationToken.ThrowIfCancellationRequested();
        if (_disposed) return;
        if (replaced && item.Source == ItemSource.Space)
        {
            await PublishSpaceProjectionChangedAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
        }

        if (!_disposed && originalStillCurrent && card.IsPresentationCurrent(feedbackGeneration))
            Status = AppUiMessage.Resource(replaced ? "FileReferenceUpdated" : "ActionUnavailable");
    }

    public async Task SetClipboardPausedAsync(bool paused, CancellationToken cancellationToken = default)
    {
        await _settingsPublicationGate.WaitAsync(cancellationToken);
        try
        {
            var updated = await _settingsCoordinator.SetClipboardPausedAsync(paused, cancellationToken);
            await _dispatcher.EnqueueAsync(() => { Settings = updated; return Task.CompletedTask; });
        }
        catch
        {
            await _dispatcher.EnqueueAsync(() =>
            {
                // Persistence can fail before the transition, or the follow-up read
                // can fail after it committed. Reflect the capture service's actual
                // state instead of assuming that the requested change was rolled back.
                var isPaused = _clipboard.IsPaused;
                if (Settings.ClipboardPaused != isPaused)
                    Settings = Settings with { ClipboardPaused = isPaused };
                else
                    // A rejected edit still needs to reset the initiating toggle.
                    OnPropertyChanged(nameof(Settings));
                return Task.CompletedTask;
            });
            throw;
        }
        finally { _settingsPublicationGate.Release(); }
    }

    private void OnRelayDirectorySettingsChanged(object? sender, EventArgs args) =>
        TrackBackgroundTask(RefreshRelayPreferencesAsync(_lifetimeCancellation.Token), "relay settings refresh");

    private async Task RefreshRelayPreferencesAsync(CancellationToken token)
    {
        // Directory edits are persisted by the watcher service, including Agent edits.
        // Read after acquiring the UI publication gate so a delayed event cannot undo a newer edit.
        await _settingsPublicationGate.WaitAsync(token);
        try
        {
            var latest = await _settingsCoordinator.LoadAsync(token);
            await _dispatcher.EnqueueAsync(() =>
            {
                Settings = Settings with { RecentFiles = latest.RecentFiles, ShowFileRelaySettingsPage = latest.ShowFileRelaySettingsPage };
                return Task.CompletedTask;
            });
        }
        finally { _settingsPublicationGate.Release(); }
    }

    public async Task UpdateSettingsAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        // Preserve the edit's original baseline, but serialize commit through UI
        // publication so a late callback cannot replace a newer committed snapshot.
        var previous = Settings;
        var previousStatus = Status;
        await _settingsPublicationGate.WaitAsync(cancellationToken);
        try
        {
            var updated = await _settingsCoordinator.UpdateAsync(
                previous,
                settings,
                UiSettingsPreflightAsync,
                cancellationToken);
            await _dispatcher.EnqueueAsync(() =>
            {
                Settings = updated;
                Status = AppUiMessage.Empty;
                return Task.CompletedTask;
            });
        }
        catch
        {
            var recovered = await _settingsCoordinator.RecoverPersistedStateAsync(previous);
            await _dispatcher.EnqueueAsync(() =>
            {
                Settings = recovered;
                Status = previousStatus;
                return Task.CompletedTask;
            });
            throw;
        }
        finally { _settingsPublicationGate.Release(); }
    }

    public async Task<ClearResult> ClearClipboardAsync(ClearRange range, CancellationToken cancellationToken = default)
    {
        var fromUtc = GetClearFromUtc(range);
        var state = await _workspaceMutations.BeginClipboardClearAsync(
            fromUtc,
            includePinned: false,
            "UndoClearedItems",
            cancellationToken);
        if (state is not null) NotifyClipboardProjectionChanged();
        await _clipboard.ResetCaptureSequenceAsync(cancellationToken);
        var result = new ClearResult(state?.ItemCount ?? 0, Array.Empty<string>());

        Status = AppUiMessage.Resource("ItemsCleared", result.RemovedCount);
        // A search includes all sources, even when opened from Space.
        if (state is not null && (CurrentSection is "Clipboard" or "Pinned" || !string.IsNullOrWhiteSpace(SearchText)))
        {
            await ReloadAsync(cancellationToken);
        }

        return result;
    }

    public async Task<bool> UndoAsync(CancellationToken cancellationToken = default)
    {
        _undoRequested = true;
        bool undone;
        try
        {
            undone = await _undo.UndoAsync(cancellationToken);
        }
        finally
        {
            _undoRequested = false;
        }
        if (!undone)
        {
            return false;
        }

        NotifyClipboardProjectionChanged();
        Status = AppUiMessage.Resource("UndoCompleted");
        if (!IsSettingsVisible)
        {
            await ReloadAsync(cancellationToken);
        }

        await PublishSpaceProjectionChangedAsync(cancellationToken);
        return true;
    }

    public async Task<int> GetClearPreviewCountAsync(ClearRange range, CancellationToken cancellationToken = default)
    {
        var fromUtc = GetClearFromUtc(range);
        return await _repository.CountClipboardAsync(fromUtc, includePinned: false, cancellationToken: cancellationToken);
    }

    public async Task ExportImageAsync(
        ItemCardViewModel card,
        string destinationPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(card);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        if (card.Item.Kind != ItemKind.Image || card.Item.Payload is null)
        {
            throw new InvalidOperationException(_strings.Get("ExportOnlyClipboardImages"));
        }

        await _payloadStore.ExportAsync(card.Item.Payload.RelativePath, destinationPath, cancellationToken);
        Status = AppUiMessage.Resource("ImageExported");
    }

    public void Dispose()
    {
        lock (_backgroundTaskGate)
        {
            if (_disposed) return;
            _disposed = true;
        }

        Items.CollectionChanged -= OnProjectionChanged;
        _clipboard.ItemCaptured -= OnItemCaptured;
        _clipboard.ItemImported -= OnItemCaptured;
        _clipboard.HistoryPruned -= OnClipboardHistoryPruned;
        _clipboard.StatusChanged -= OnClipboardStatusChanged;
        _recentItems.DirectorySettingsChanged -= OnRelayDirectorySettingsChanged;
        _updates.StatusChanged -= OnUpdateStatusChanged;
        _undo.StateChanged -= OnUndoStateChanged;
        _spaceCountRefresh.Dispose();
        CancelAllMainCardAssets();
        _lifetimeCancellation.Cancel();
        _clipboardReloadCaptures = null;
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        await _spaceCountRefresh.DisposeAsync().ConfigureAwait(false);

        while (true)
        {
            Task[] tasks;
            lock (_backgroundTaskGate)
            {
                tasks = _backgroundTasks.ToArray();
            }

            if (tasks.Length == 0)
            {
                break;
            }

            try
            {
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // User-requested shutdown cancellation is expected for owned background work.
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Owned MainViewModel background work failed during shutdown.");
            }
        }

        if (Interlocked.Exchange(ref _asyncResourcesDisposed, 1) == 0)
        {
            _lifetimeCancellation.Dispose();
        }
    }

    private void TrackBackgroundTask(Task task, string operation)
    {
        lock (_backgroundTaskGate)
        {
            _backgroundTasks.Add(task);
        }

        task.ContinueWith(
            completed =>
            {
                lock (_backgroundTaskGate)
                {
                    _backgroundTasks.Remove(task);
                }

                if (completed.IsFaulted)
                {
                    _logger.LogWarning(
                        completed.Exception?.GetBaseException(),
                        "Owned MainViewModel {Operation} failed.",
                        operation);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task<DropItem?> RefreshFileAvailabilityAsync(ItemCardViewModel card, CancellationToken cancellationToken,
        IFileAvailabilityChecker? checks = null, bool loadingAssets = false)
    {
        var item = card.Item;
        var generation = card.PresentationGeneration;
        if (_disposed || !card.IsPresentationCurrent(generation)) return null;
        if (item.File is null) return item;

        // A relay candidate becomes usable only after the relay's readability and
        // stability checks. A passive file-exists check cannot promote it.
        var relay = card.IsRelayItem;
        if (relay && item.Status == ItemStatus.Processing) return null;
        if (relay && !loadingAssets)
            return await RefreshRelayFileAsync(card, item, generation, cancellationToken);

        var availability = await (checks ?? _fileReferences).CheckAvailabilityAsync(item.File, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (_disposed || !card.IsPresentationCurrent(generation)) return null;
        if (relay && availability.IsReparsePoint)
            availability = new FileAvailabilityCheck(ItemStatus.Unavailable, "Entry type changed");
        else if (relay && availability.Status == ItemStatus.Available && item.Status != ItemStatus.Available)
            return await RefreshRelayFileAsync(card, item, generation, cancellationToken);
        var expected = item;
        var accepted = true;
        if (availability.Status != item.Status ||
            !string.Equals(availability.Reason, item.File.AvailabilityReason, StringComparison.Ordinal))
        {
            accepted = await _repository.TryUpdateFileStatusAsync(
                item.Id,
                card.Item.Revision,
                item.File.NormalizedPath,
                item.File.EntryKind,
                availability.Status,
                availability.Reason,
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (_disposed || !card.IsPresentationCurrent(generation)) return null;
            expected = item with
            {
                Status = availability.Status,
                File = item.File with { AvailabilityReason = availability.Reason },
            };
        }

        // Main and Island own separate cards. Even an unchanged availability result
        // must reconfirm storage: another card may have relocated or removed this row.
        var current = await _repository.GetAsync(item.Id, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (_disposed || !card.IsPresentationCurrent(generation)) return null;
        if (current is null)
        {
            RetireMissingCard(card);
            return null;
        }
        var previous = card.Item;
        if (card.TryUpdate(current) && !ReferenceEquals(previous, card.Item)) RefreshPrimaryQuickActions(card);
        // Updating the display does not authorize opening a different file. A lost
        // compare-and-swap also needs a fresh user operation, never a blind retry.
        return accepted && ItemCardViewModel.HasSamePresentationContent(expected, card.Item)
            ? card.Item : null;
    }

    private async Task<DropItem?> RefreshRelayFileAsync(ItemCardViewModel card, DropItem requested,
        long generation, CancellationToken cancellationToken)
    {
        var observed = await _recentItems.RefreshAsync(requested.Id, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (_disposed || observed is null || !card.IsPresentationCurrent(generation)) return null;
        var previous = card.Item;
        if (!card.TryUpdate(observed)) return null;
        if (!ReferenceEquals(previous, card.Item)) RefreshPrimaryQuickActions(card);
        return observed.Status == ItemStatus.Available &&
            ItemCardViewModel.HasSamePresentationContent(requested, card.Item) ? card.Item : null;
    }

    private void RetireMissingCard(ItemCardViewModel card)
    {
        card.RetirePresentation();
        // A reload may already have replaced this card (for example after Undo).
        // Retire only the exact presentation whose storage read reported deletion.
        if (!RemoveMainProjectionCard(card)) return;
        ApplyProjectionChange();
    }

    private static bool NeedsStorageAssets(DropItem item) =>
        item.File is not null || (item.Kind == ItemKind.Image && item.Payload is not null);

    private async Task LoadThumbnailSafelyAsync(ItemCardViewModel card, CancellationToken cancellationToken,
        IFileAvailabilityChecker? checks = null)
    {
        try
        {
            if (_disposed || card.IsPresentationRetired || !NeedsStorageAssets(card.Item)) return;
            if (card.Item.File is not null)
            {
                if (await RefreshFileAvailabilityAsync(card, cancellationToken, checks, loadingAssets: true) is null) return;
            }

            var item = card.Item;
            var generation = card.PresentationGeneration;
            if (_disposed || !card.IsPresentationCurrent(generation)) return;
            Windows.Storage.IStorageItem? resolved = null;
            if (item.Status == ItemStatus.Available)
            {
                resolved = await _dragStorageItems.ResolveAsync(item, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (_disposed || !card.IsPresentationCurrent(generation)) return;
                if (resolved is not null) card.DragStorageItem = resolved;
            }

            var thumbnail = await _thumbnails.LoadResolvedAsync(item, resolved, cancellationToken: cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!_disposed && thumbnail is not null && card.IsPresentationCurrent(generation)) card.Thumbnail = thumbnail;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception exception)
        {
            _logger.LogInformation(exception, "Thumbnail load failed for item {ItemId}.", card.Id);
        }
    }

    private Task LoadMainCardAssetsAsync(ItemCardViewModel card, CancellationToken cancellationToken = default,
        IFileAvailabilityChecker? checks = null)
    {
        // Text, links, code and colors do not need an asset worker, native
        // semaphore, cancellation owner or tracked background task.
        card.StorageAssetsDeferred = false;
        if (!NeedsStorageAssets(card.Item)) return Task.CompletedTask;
        ItemReadLifetime owner;
        ItemReadLifetime? previous;
        Task work;
        lock (_backgroundTaskGate)
        {
            if (_disposed) return Task.CompletedTask;
            owner = new ItemReadLifetime(_lifetimeCancellation.Token, cancellationToken);
            _mainCardAssetWork.TryGetValue(card, out previous);
            _mainCardAssetWork[card] = owner;
            work = LoadOwnedMainCardAssetsAsync(card, owner, checks);
            TrackBackgroundTask(work, "thumbnail load");
        }
        previous?.Cancel();
        return work;
    }

    private async Task LoadOwnedMainCardAssetsAsync(ItemCardViewModel card, ItemReadLifetime owner,
        IFileAvailabilityChecker? checks)
    {
        try
        {
            await LoadThumbnailSafelyAsync(card, owner.Token, checks);
        }
        finally
        {
            lock (_backgroundTaskGate)
            {
                // A Locate can replace this card's asset request while the old
                // caller is unwinding. Never remove the replacement's owner.
                if (_mainCardAssetWork.TryGetValue(card, out var current) && ReferenceEquals(current, owner))
                    _mainCardAssetWork.Remove(card);
            }
            owner.Dispose();
        }
    }

    private void CancelMainCardAssets(ItemCardViewModel card)
    {
        ItemReadLifetime? owner;
        lock (_backgroundTaskGate) _mainCardAssetWork.Remove(card, out owner);
        owner?.Cancel();
    }

    private void CancelAllMainCardAssets()
    {
        ItemReadLifetime[] owners;
        lock (_backgroundTaskGate)
        {
            owners = _mainCardAssetWork.Values.ToArray();
            _mainCardAssetWork.Clear();
        }
        foreach (var owner in owners) owner.Cancel();
    }

    private bool RemoveMainProjectionCard(ItemCardViewModel card)
    {
        CancelMainCardAssets(card);
        if (!IsProjectedCard(card)) return false;
        if (!ReferenceEquals(Items[^1], card)) return Items.Remove(card);
        Items.RemoveAt(Items.Count - 1);
        return true;
    }

    // Reserve a revision before reading. A slow older count must never
    // publish after a newer mutation or restore an outdated Island state.
    private Task PublishSpaceProjectionChangedAsync(CancellationToken cancellationToken) =>
        _disposed ? Task.CompletedTask : _spaceCountRefresh.RequestAsync(
            Interlocked.Increment(ref _spaceRequestRevision), cancellationToken);

    private Task ApplySpaceCountAsync(int count, long revision, CancellationToken cancellationToken)
    {
        return _dispatcher.HasThreadAccess ? ApplyAsync() : _dispatcher.EnqueueAsync(ApplyAsync);

        Task ApplyAsync()
        {
            cancellationToken.ThrowIfCancellationRequested();
            SpaceItemCount = count;
            if (revision > 0)
            {
                Interlocked.Exchange(ref _spaceRevision, revision);
                SpaceProjectionChanged?.Invoke(this, new SpaceProjectionChangedEventArgs(revision, count));
            }
            return Task.CompletedTask;
        }
    }

    private void OnItemCaptured(object? sender, DropItem item)
    {
        _dispatcher.TryEnqueue(() => ApplyCapturedItem(item));
    }

    private void ApplyCapturedItem(DropItem item)
    {
        // Unsubscribing cannot revoke a callback already accepted by the dispatcher.
        if (_disposed)
        {
            return;
        }

        if (CurrentSection == "Clipboard" && string.IsNullOrWhiteSpace(SearchText))
        {
            item = ItemProjectionService.ForActionCard(item);
            if (_clipboardReloadCaptures is { } captures)
            {
                if (captures.RemovedIds.Contains(item.Id)) return;
                captures.Captures.RemoveAll(captured => captured.Id == item.Id);
                captures.Captures.Insert(0, item);
                if (captures.Captures.Count > MaximumLiveClipboardItems)
                {
                    captures.CaptureOverflow = true;
                    captures.Captures.RemoveAt(captures.Captures.Count - 1);
                }
            }
            // Keep a live arrival in the new reload's journal without mixing
            // it into an old search page still on screen after clearing the box.
            if (_acceptedProjection is { } accepted && !ProjectionRequestStillCurrent(accepted)) return;
            var existing = _projectedCards.GetValueOrDefault(item.Id);
            if (existing is not null)
            {
                var generation = existing.PresentationGeneration;
                if (!existing.TryUpdate(item)) return;
                RefreshPrimaryQuickActions(existing);
                if (!ReferenceEquals(Items[0], existing)) Items.Move(Items.IndexOf(existing), 0);
                if (!existing.IsPresentationCurrent(generation)) _ = LoadMainCardAssetsAsync(existing);
            }
            else
            {
                var card = new ItemCardViewModel(item, _strings);
                RefreshPrimaryQuickActions(card);
                // Respect already paged history instead of collapsing it back to the live cap.
                var retainedLimit = Math.Max(MaximumLiveClipboardItems, Items.Count);
                Items.Insert(0, card);
                _ = LoadMainCardAssetsAsync(card);
                TrimLiveClipboardProjection(retainedLimit);
            }

            ItemCount = Items.Count;
            IsEmpty = Items.Count == 0;
            QueueBatchProjectionRefresh();
        }
    }

    private void QueueBatchProjectionRefresh()
    {
        if (_batchProjectionRefreshQueued) return;
        _batchProjectionRefreshQueued = true;
        if (!_dispatcher.TryEnqueue(() =>
        {
            _batchProjectionRefreshQueued = false;
            if (!_disposed) ApplyBatchProjectionState();
        })) _batchProjectionRefreshQueued = false;
    }

    private void TrimLiveClipboardProjection(int retainedLimit)
    {
        if (Items.Count <= retainedLimit) return;
        while (Items.Count > retainedLimit) RemoveMainProjectionCard(Items[^1]);
        // Evicted rows still exist in storage. The next page must start after the
        // retained tail rather than skip ahead using the pre-trim cursor.
        var tail = Items[^1].Item;
        _projectionCursor = new ItemQueryCursor(0, tail.CreatedAtUtc, tail.Id);
        HasMoreItems = true;
        // A pending first-page reload merges its capture journal and computes its own tail.
        // Keep that reload alive so initial history and its loading completion are not lost.
        if (_clipboardReloadCaptures is null)
        {
            Interlocked.Increment(ref _reloadRevision);
            _projectionRead?.Cancel();
        }
    }

    private void OnClipboardHistoryPruned(object? sender, IReadOnlyList<Guid> removedIds) =>
        _dispatcher.TryEnqueue(() => ApplyClipboardPruning(removedIds));

    private void ApplyClipboardPruning(IReadOnlyList<Guid> removedIds)
    {
        if (_disposed) return;
        // Retention already knows the committed IDs. Do not replace a scrolled
        // page, or let a query started before the delete reintroduce them.
        foreach (var journal in _projectionLoads) journal.RemovedIds.UnionWith(removedIds);
        HashSet<Guid>? visible = null;
        foreach (var id in removedIds)
            if (_projectedCards.ContainsKey(id)) (visible ??= []).Add(id);
        if (visible is not null)
        {
            // SQLite does not promise deletion order. Remove from the tail
            // so a large cleanup never scans the list once per retired row.
            for (var index = Items.Count - 1; index >= 0 && visible.Count != 0; index--)
            {
                var card = Items[index];
                if (!visible.Remove(card.Id)) continue;
                card.RetirePresentation();
                CancelMainCardAssets(card);
                Items.RemoveAt(index);
            }
            ApplyProjectionChange();
        }
        NotifyClipboardProjectionChanged();
    }

    private void OnClipboardStatusChanged(object? sender, ClipboardCaptureStatus status)
    {
        _dispatcher.TryEnqueue(() => ApplyClipboardStatus(status));
    }

    private void ApplyClipboardStatus(ClipboardCaptureStatus status)
    {
        if (_disposed)
        {
            return;
        }

        ClipboardStatusText = FormatClipboardStatus(status);
        if (!string.IsNullOrWhiteSpace(status.Message))
        {
            Status = status.MessageIdentity ?? AppUiMessage.Literal(status.Message);
        }
    }

    private void OnUpdateStatusChanged(object? sender, UpdateStatusSnapshot status)
    {
        if (_dispatcher.HasThreadAccess)
        {
            if (!_disposed) UpdateStatus = _updates.Status;
            return;
        }

        // Transfers report every buffer. The service publishes Status before
        // notifying, so the queued UI callback can always take the latest snapshot.
        if (Interlocked.Exchange(ref _updateRefreshQueued, 1) == 0 &&
            !_dispatcher.TryEnqueue(RefreshUpdateStatus))
            Volatile.Write(ref _updateRefreshQueued, 0);
    }

    private void RefreshUpdateStatus()
    {
        // Reopen admission before reading Status so a concurrent update is never lost.
        Volatile.Write(ref _updateRefreshQueued, 0);
        if (!_disposed) UpdateStatus = _updates.Status;
    }

    private void OnUndoStateChanged(object? sender, EventArgs args)
    {
        var state = _undo.State;
        var wasRemoval = _lastUndoKind is UndoOperationKind.RemoveItem or
            UndoOperationKind.RemoveBatch or UndoOperationKind.ClearClipboard;
        _lastUndoKind = state?.Kind;

        if (_dispatcher.HasThreadAccess)
        {
            ApplyUndoState(state is null && wasRemoval);
        }
        else
        {
            _dispatcher.TryEnqueue(() => ApplyUndoState(state is null && wasRemoval));
        }
    }

    private void ApplyUndoState(bool removalFinished)
    {
        if (_disposed)
        {
            return;
        }

        OnPropertyChanged(nameof(UndoState));
        OnPropertyChanged(nameof(HasUndo));
        OnPropertyChanged(nameof(UndoMessage));
        if (removalFinished && !_undoRequested)
        {
            TrackBackgroundTask(RefreshAfterUndoFinalizationAsync(_lifetimeCancellation.Token), "undo projection refresh");
        }
    }

    private async Task RefreshAfterUndoFinalizationAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (!IsSettingsVisible)
            {
                await ReloadAsync(cancellationToken);
            }

            await PublishSpaceProjectionChangedAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The owned refresh was superseded or the view model is shutting down.
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "The item projection could not refresh after Undo finalization.");
        }
    }

    public QuickActionPartition EvaluateQuickActions(
        ItemCardViewModel card,
        ItemSelectionSnapshot? selection = null)
    {
        ArgumentNullException.ThrowIfNull(card);
        selection ??= ResolveActionSelection(card);
        return QuickActionPreferencePolicy.Partition(
            _actions.Evaluate(selection),
            selection,
            Settings.QuickActionPreferences);
    }

    public async Task<ItemActionResult> ExecuteQuickActionAsync(
        ItemCardViewModel card,
        ItemActionId actionId,
        CancellationToken cancellationToken = default)
        => await ExecuteQuickActionAsync(
            card,
            actionId,
            actionContext: null,
            selection: null,
            cancellationToken: cancellationToken).ConfigureAwait(false);

    public async Task<ItemActionResult> ExecuteQuickActionAsync(
        ItemCardViewModel card,
        ItemActionId actionId,
        ItemActionContext? actionContext,
        CancellationToken cancellationToken = default)
        => await ExecuteQuickActionAsync(
            card,
            actionId,
            actionContext,
            selection: null,
            cancellationToken: cancellationToken).ConfigureAwait(false);

    public async Task<ItemActionResult> ExecuteQuickActionAsync(
        ItemCardViewModel card,
        ItemActionId actionId,
        ItemActionContext? actionContext,
        ItemSelectionSnapshot? selection,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(card);
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken,
            actionContext?.CancellationToken ?? CancellationToken.None, _lifetimeCancellation.Token);
        cancellationToken = lifetime.Token;
        cancellationToken.ThrowIfCancellationRequested();
        selection ??= ResolveActionSelection(card);
        var capability = _actions.Evaluate(selection)
            .FirstOrDefault(candidate => candidate.Descriptor.Id == actionId && candidate.IsAvailable);
        if (capability is null)
        {
            return ItemActionResult.Failure("action-unavailable", "ActionUnavailable");
        }

        var context = actionContext is null
            ? new ItemActionContext(selection, CancellationToken: cancellationToken)
            : actionContext with
            {
                // The card is the authority for availability; never execute a context for a
                // stale or different selection supplied by a view.
                Selection = selection,
                CancellationToken = cancellationToken,
            };
        var result = await _actions.ExecuteAsync(actionId, context, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (!_disposed && !string.IsNullOrWhiteSpace(result.MessageResourceKey))
        {
            Status = AppUiMessage.Resource(result.MessageResourceKey);
        }

        return result;
    }

    public void RefreshPrimaryQuickActions(ItemCardViewModel card)
    {
        ArgumentNullException.ThrowIfNull(card);
        card.RefreshPrimaryActions(_populateCardActions);
    }

    private void PopulateCardActions(ItemCardViewModel card, ObservableCollection<QuickActionButtonViewModel> buttons)
    {
        var primary = EvaluateQuickActions(card).Primary;
        while (buttons.Count > primary.Count) buttons.RemoveAt(buttons.Count - 1);
        for (var index = 0; index < primary.Count; index++)
        {
            var capability = primary[index];
            if (index < buttons.Count && buttons[index].Matches(capability, _strings.Culture.Name)) continue;
            var button = new QuickActionButtonViewModel(card, capability, _strings);
            if (index < buttons.Count) buttons[index] = button;
            else buttons.Add(button);
        }
    }

    private async Task PersistLastUpdateCheckAsync(
        UpdateStatusSnapshot status,
        CancellationToken cancellationToken)
    {
        if (status.LastCheckedAtUtc is not { } checkedAt)
        {
            return;
        }

        await _settingsPublicationGate.WaitAsync(cancellationToken);
        try
        {
            var updated = await _settingsCoordinator.UpdateLastCheckAsync(Settings, checkedAt, cancellationToken);
            Task ApplyAsync()
            {
                // An update check owns only its monotonic timestamp.
                Settings = SettingsChangePolicy.ApplyLastUpdateCheck(Settings, updated.LastUpdateCheckUtc ?? checkedAt);
                return Task.CompletedTask;
            }
            if (_dispatcher.HasThreadAccess) await ApplyAsync();
            else await _dispatcher.EnqueueAsync(ApplyAsync);
        }
        finally { _settingsPublicationGate.Release(); }
    }

    private string FormatClipboardStatus(ClipboardCaptureStatus status) => status.State switch
    {
        ClipboardRecordingState.Recording => _strings.Format("ClipboardRecording", status.CapturedItems),
        ClipboardRecordingState.Paused => _strings.Get("ClipboardPausedStatus"),
        ClipboardRecordingState.Error => _strings.Get("ClipboardErrorStatus"),
        _ => string.Empty,
    };

    private string FormatBytes(long value) => value switch
    {
        < 1024 => _strings.Format("Bytes", value),
        < 1024 * 1024 => _strings.Format("Kilobytes", value / 1024d),
        < 1024L * 1024 * 1024 => _strings.Format("Megabytes", value / (1024d * 1024)),
        _ => _strings.Format("Gigabytes", value / (1024d * 1024 * 1024)),
    };

    private static DateTimeOffset? GetClearFromUtc(ClearRange range) => range switch
    {
        ClearRange.LastHour => DateTimeOffset.UtcNow.AddHours(-1),
        ClearRange.Today => new DateTimeOffset(
            DateTime.Today,
            TimeZoneInfo.Local.GetUtcOffset(DateTime.Today)).ToUniversalTime(),
        _ => null,
    };

    public async Task RefreshStorageSummaryAsync(CancellationToken cancellationToken)
    {
        if (_disposed) return;
        var request = ++_storageRequest;
        long? bytes;
        try
        {
            bytes = await _storageMetrics.GetByteLengthAsync(cancellationToken);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            bytes = null;
        }

        // A slow startup scan can finish after a refresh from Settings. A
        // cancelled refresh should still allow the earlier scan to populate it.
        if (_disposed || cancellationToken.IsCancellationRequested || request < _publishedStorageRequest) return;
        _publishedStorageRequest = request;
        StorageSummaryMessage = bytes.HasValue ? AppUiMessage.Bytes(bytes.Value) : AppUiMessage.Resource("StorageUnavailable");
    }
}

public sealed record OverlayMonitorChoice(MonitorDescriptor Monitor, string DisplayName)
{
    public string Id => Monitor.Id;
}

public sealed record SpaceProjectionChangedEventArgs(long Revision, int ItemCount);
