using DropSpace.App.Controls;
using System.Diagnostics;
using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using DropSpace.App.Services;
using DropSpace.App.ViewModels;
using DropSpace.Core.Abstractions;
using DropSpace.Core.Actions;
using DropSpace.Core.Compatibility;
using DropSpace.Core.Models;
using DropSpace.Core.Policies;
using DropSpace.Core.Preview;
using DropSpace.Core.Transfer;
using DropSpace.Core.Updates;
using DropSpace.Infrastructure.Actions;
using DropSpace.Infrastructure.Network;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Input;
using Windows.UI.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Data.Pdf;
using Windows.Graphics.Imaging;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using Windows.System;
using WinRT.Interop;

namespace DropSpace.App.Views;

public sealed partial class MainPage : Page
{
    private readonly MainViewModel _viewModel;
    private readonly nint _windowHandle;
    private readonly IAppStringLocalizer _strings;
    private readonly IWindowsCapabilityService _capabilities;
    private readonly QuickPreviewService _previews;
    private readonly IItemActionRegistry _actions;
    private readonly QuickActionDialogService _quickActionDialog;
    private readonly ILogger<MainPage> _logger;
    private readonly DeviceHandoffUseCase _deviceHandoff;
    private readonly CrossDeviceClipboardService _crossDeviceClipboard;
    private readonly DropLinkHost _dropLinkHost;
    private readonly SharingUseCase _sharing;
    private readonly NativeSettingsEditor _settingsEditor;
    private readonly Music.MusicPage _musicPage;
    private readonly ObservableCollection<DeviceDescriptor> _discoveredDevices = [];
    private readonly Dictionary<Guid, PairedPeer> _pairedPeers = [];
    private readonly Dictionary<QuickActionProfile, QuickActionSettingsControls> _quickActionControls = [];
    private readonly SemaphoreSlim _dialogGate = new(1, 1);
    private CancellationTokenSource _dialogLifetime = new();
    private readonly GlobalQuickPanelHotkeyService _hotkey;
    private readonly GlobalMusicWindowHotkeyService _musicHotkey;
    private bool _syncingNavigation;
    private bool _syncingSettings;
    private ItemActionId?[] _quickActionIds = [];
    private bool _subscriptionsAttached;
    private bool _presentationActive;
    private bool _pruningItemSelection;
    private bool _loadingMore;
    internal SearchComposition SearchInput { get; }
    private ItemCardViewModel? _menuCard;
    private MenuFlyout? _itemMenu;
    private long _navigationRevision;

    public MainPage(
        MainViewModel viewModel,
        nint windowHandle,
        IAppStringLocalizer strings,
        IWindowsCapabilityService capabilities,
        QuickPreviewService previews,
        IItemActionRegistry actions,
        QuickActionDialogService quickActionDialog,
        ILogger<MainPage> logger,
        DeviceHandoffUseCase deviceHandoff,
        CrossDeviceClipboardService crossDeviceClipboard,
        DropLinkHost dropLinkHost,
        SharingUseCase sharing,
        NativeSettingsEditor settingsEditor,
        MediaViewModel media,
        Services.Media.WindowsMediaSessionService sessions,
        Services.Media.MediaExperienceService mediaExperience,
        Services.Media.MediaApplicationIconService mediaIcons,
        NeteaseEnhancementViewModel enhancement,
        Services.Dlc.DlcManagerService dlc,
        Services.Dlc.FeatureModuleRuntime modules,
        GlobalQuickPanelHotkeyService hotkey,
        GlobalMusicWindowHotkeyService musicHotkey,
        Services.Media.MusicWindowService musicWindow)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        _viewModel = viewModel;
        _settingsEditor = settingsEditor;
        _windowHandle = windowHandle;
        _strings = strings;
        _capabilities = capabilities;
        _previews = previews;
        _actions = actions;
        _quickActionDialog = quickActionDialog;
        _logger = logger;
        _deviceHandoff = deviceHandoff;
        _crossDeviceClipboard = crossDeviceClipboard;
        _dropLinkHost = dropLinkHost;
        _sharing = sharing;
        _modules = modules;
        _hotkey = hotkey;
        _musicHotkey = musicHotkey;
        try
        {
            InitializeComponent();
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException("Main-page XAML initialization failed.", exception);
        }

        // AutoSuggestBox.TextChanged already coalesces typing. Observe the
        // actual text so the cancellable query owns the only debounce.
        SearchBox.Text = _viewModel.SearchText;
        SearchInput = new SearchComposition(SearchBox, CommitSearch);
        SearchBox.RegisterPropertyChangedCallback(AutoSuggestBox.TextProperty, (_, _) =>
        {
            if (!SearchInput.Active) CommitSearch();
        });
        Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.SetIsTranslationEnabled(ItemsList, true);
        TrackNavigationSymbol(SpaceNavigationItem, "tray", "tray.fill");
        TrackNavigationSymbol(ClipboardNavigationItem, "clipboard", "clipboard.fill");
        TrackNavigationSymbol(PinnedNavigationItem, "pin", "pin.fill");
        TrackNavigationSymbol(SettingsNavigationItem, "gearshape", "gearshape.fill");
        LanguageCombo.Items.Add(new ComboBoxItem { Content = _strings.Get("LanguageSystem.Content"), Tag = AppLanguagePreference.System.ToString() });
        foreach (var language in AppLanguageCatalog.All)
            LanguageCombo.Items.Add(new ComboBoxItem { Content = language.NativeName, Tag = language.Preference.ToString() });
        Language = _strings.Culture.Name;
        ApplySettingsAutomationNames();
        foreach (var slider in new[] { MaxImageMegabytesNumber, MaxImageMegapixelsNumber,
            MaxClipboardFileMegabytesNumber, MaxClipboardFileTotalMegabytesNumber, MaxClipboardFileItemsNumber })
            slider.InteractionCompleted += async (_, _) => await _settingsEditor.FlushEditsAsync();
        DataContext = viewModel;
        _musicPage = new Music.MusicPage(settingsEditor, media, sessions, mediaExperience, mediaIcons, strings, windowHandle, dlc, OpenDlcSettings, musicWindow.Open);
        MusicContent.Content = _musicPage;
        BuildSettingsPages(settingsEditor, dlc, enhancement);
        DiscoveredDevicesList.ItemsSource = _discoveredDevices;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void ApplySettingsAutomationNames()
    {
        AutomationProperties.SetName(PauseToggle, _strings.Get("PauseRecordingTitle.Text"));
        AutomationProperties.SetName(CaptureImagesToggle, _strings.Get("CaptureImagesTitle.Text"));
        AutomationProperties.SetName(MaxImageMegabytesNumber, _strings.Get("MaxImageMegabytesLabel.Text"));
        AutomationProperties.SetName(MaxImageMegapixelsNumber, _strings.Get("MaxImageMegapixelsLabel.Text"));
        AutomationProperties.SetName(CaptureFilesToggle, _strings.Get("CaptureFilesTitle.Text"));
        AutomationProperties.SetName(CaptureFoldersToggle, _strings.Get("CaptureFoldersTitle.Text"));
        AutomationProperties.SetName(MaxClipboardFileItemsNumber, _strings.Get("MaxClipboardFileItemsLabel.Text"));
        AutomationProperties.SetName(MaxClipboardFileMegabytesNumber, _strings.Get("MaxClipboardFileMegabytesLabel.Text"));
        AutomationProperties.SetName(MaxClipboardFileTotalMegabytesNumber, _strings.Get("MaxClipboardFileTotalMegabytesLabel.Text"));
        AutomationProperties.SetName(DeviceHandoffToggle, _strings.Get("DeviceHandoffTitle.Text"));
        AutomationProperties.SetName(CrossDeviceClipboardToggle, _strings.Get("CrossDeviceClipboardTitle.Text"));
        AutomationProperties.SetName(DefaultClipboardSyncModeCombo, _strings.Get("DefaultClipboardSyncModeTitle.Text"));
        AutomationProperties.SetName(NearbySharingToggle, _strings.Get("NearbySharingTitle.Text"));
        AutomationProperties.SetName(InternetSharingToggle, _strings.Get("InternetSharingTitle.Text"));
        AutomationProperties.SetName(RetentionDaysNumber, _strings.Get("RetentionDaysLabel.Text"));
        AutomationProperties.SetName(RetentionCountNumber, _strings.Get("RetentionCountLabel.Text"));
        AutomationProperties.SetName(FileDragWakeModeCombo, _strings.Get("FileDragWakeModeTitle.Text"));
        AutomationProperties.SetName(StartWithWindowsToggle, _strings.Get("StartWithWindowsTitle.Text"));
        AutomationProperties.SetName(LanguageCombo, _strings.Get("LanguageTitle.Text"));
        AutomationProperties.SetName(ThemeCombo, _strings.Get("ThemeTitle.Text"));
        AutomationProperties.SetName(OverlayMotionCombo, _strings.Get("MotionTitle.Text"));
        AutomationProperties.SetName(OverlayMonitorCombo, _strings.Get("MonitorTitle.Text"));
        AutomationProperties.SetName(FloatingVerticalToggle, _strings.Get("FloatingVertical.Text"));
        AutomationProperties.SetName(VerticalTaskbarLyricsToggle, _strings.Get("VerticalTaskbarLyrics.Text"));
        AutomationProperties.SetName(TaskbarCenterToggle, _strings.Get("IslandTaskbarCenter.Text"));
        AutomationProperties.SetName(IslandTaskbarLeftToggle, _strings.Get("IslandTaskbarLeft.Text"));
        AutomationProperties.SetHelpText(IslandTaskbarLeftToggle, _strings.Get("IslandTaskbarLeftDescription.Text"));
        AutomationProperties.SetName(OverlayPlacementModeCombo, _strings.Get("IslandPlacementTitle.Text"));
        AutomationProperties.SetName(OverlayPlacementMonitorCombo, _strings.Get("MonitorTitle.Text"));
        AutomationProperties.SetName(CloseBehaviorCombo, _strings.Get("CloseBehaviorTitle.Text"));
        AutomationProperties.SetName(AutoCheckUpdatesToggle, _strings.Get("AutoCheckUpdatesTitle.Text"));
        AutomationProperties.SetName(AutoDownloadUpdatesToggle, _strings.Get("AutoDownloadUpdatesTitle.Text"));
        AutomationProperties.SetName(AutoInstallUpdatesToggle, _strings.Get("AutoInstallUpdatesTitle.Text"));
        AutomationProperties.SetName(UpdateChannelCombo, _strings.Get("UpdateChannelTitle.Text"));
    }

    public async Task ConfirmClearAsync(ClearRange range)
    {
        await RunAsync(async () =>
        {
            var count = await _viewModel.GetClearPreviewCountAsync(range);
            if (count == 0)
            {
                await ShowMessageAsync(_strings.Get("ClearNothingTitle"), _strings.Get("ClearNothingContent"));
                return;
            }

            var rangeLabel = range switch
            {
                ClearRange.LastHour => _strings.Get("ClearRangeLastHour"),
                ClearRange.Today => _strings.Get("ClearRangeToday"),
                _ => _strings.Get("ClearRangeAll"),
            };
            var result = await ShowConfirmationAsync(
                _strings.Format("ClearConfirmTitle", rangeLabel),
                _strings.Format("ClearConfirmContent", count),
                _strings.Get("ClearConfirmButton"));
            if (result)
            {
                await _viewModel.ClearClipboardAsync(range);
            }
        });
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        if (_dialogLifetime.IsCancellationRequested) { _dialogLifetime.Dispose(); _dialogLifetime = new(); }
        if (!_subscriptionsAttached)
        {
            _dropLinkHost.TransferOffered += OnTransferOfferedAsync;
            _dropLinkHost.PairingOffered += OnPairingOfferedAsync;
            _dropLinkHost.HandoffOffered += OnHandoffOfferedAsync;
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            _viewModel.BatchVisibilityChanged += OnBatchVisibilityChanged;
            _viewModel.ListRows.CollectionChanged += OnVisibleRowsChanged;
            _settingsEditor.PropertyChanged += OnSettingsEditorPropertyChanged;
            _modules.Changed += OnModulesChanged;
            _subscriptionsAttached = true;
        }

        EnsureQuickActionsSettings();
        RefreshModuleNavigation();
        SyncNavigationSelection();
        SyncSettingsControls();
        UpdateSectionChrome();
        PruneHiddenItemSelection();
    }

    private void OnUnloaded(object sender, RoutedEventArgs args) => Retire();

    internal void SetPresentationActive(bool active)
    {
        _presentationActive = active;
        UpdatePresentationActivity();
    }

    private void UpdatePresentationActivity()
    {
        var active = _presentationActive && !_dialogLifetime.IsCancellationRequested;
        _musicPage.SetActive(active && !IsModulePageVisible && _viewModel.IsMusicVisible);
        UpdateSettingsPresentationActivity(active && !IsModulePageVisible && _viewModel.CurrentSection == "Settings");
    }

    internal void Retire()
    {
        _itemMenu?.Hide();
        RetireTransferPresentation();
        SetPresentationActive(false);
        Interlocked.Increment(ref _navigationRevision);
        _dialogLifetime.Cancel();
        ClearExplicitSettingsPages();
        RetireModulePage();
        if (!_subscriptionsAttached)
        {
            return;
        }

        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.BatchVisibilityChanged -= OnBatchVisibilityChanged;
        _viewModel.ListRows.CollectionChanged -= OnVisibleRowsChanged;
        _settingsEditor.PropertyChanged -= OnSettingsEditorPropertyChanged;
        _modules.Changed -= OnModulesChanged;
        _dropLinkHost.TransferOffered -= OnTransferOfferedAsync;
        _dropLinkHost.PairingOffered -= OnPairingOfferedAsync;
        _dropLinkHost.HandoffOffered -= OnHandoffOfferedAsync;
        _subscriptionsAttached = false;
    }

    private async void OnItemsContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue)
        {
            if (_menuCard is not null && ReferenceEquals(args.Item, _menuCard))
                _itemMenu?.Hide();
            args.ItemContainer.ClearValue(UIElement.VisibilityProperty);
            return;
        }

        if (args.Item is ItemCardViewModel card && MainViewModel.CanKeepBatchSlot(card))
        {
            args.ItemContainer.SetBinding(UIElement.VisibilityProperty, new Microsoft.UI.Xaml.Data.Binding
            {
                Source = card,
                Path = new PropertyPath(nameof(ItemCardViewModel.IsBatchMemberVisible)),
                Converter = (Microsoft.UI.Xaml.Data.IValueConverter)Application.Current.Resources["BoolToVisibilityConverter"],
            });
        }

        if (!_viewModel.HasMoreItems || args.ItemIndex + 40 < sender.Items.Count || _loadingMore) return;
        _loadingMore = true;
        try
        {
            // A page can consist entirely of hidden members of a large batch.
            // There is then no newly realized row to request its successor.
            var visible = sender.Items.Count;
            int loaded;
            do
            {
                loaded = _viewModel.Items.Count;
                await _viewModel.LoadMoreItemsAsync(_dialogLifetime.Token);
            }
            while (_viewModel.HasMoreItems && _viewModel.Items.Count > loaded &&
                   sender.Items.Count <= visible && !_dialogLifetime.IsCancellationRequested);
        }
        catch (OperationCanceledException)
        {
            // A newer navigation/search projection superseded this incremental request.
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Incremental item projection failed; the current page remains usable.");
        }
        finally { _loadingMore = false; }
    }

    private static void TrackNavigationSymbol(NavigationViewItem item, string normal, string selected)
    {
        void Update(NavigationViewItem target) =>
            ((DropSpaceSymbol)target.Icon).SymbolKey = target.IsSelected ? selected : normal;

        Update(item);
        item.RegisterPropertyChangedCallback(NavigationViewItemBase.IsSelectedProperty,
            (sender, _) => Update((NavigationViewItem)sender));
    }

    private async void OnNavigationSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_syncingNavigation || args.SelectedItemContainer?.Tag is not string section)
        {
            return;
        }

        await SelectSectionAsync(section);
    }

    private readonly record struct NavigationOwnership(long PageRevision, long SharedRevision);

    private bool OwnsNavigation(NavigationOwnership ownership, CancellationToken ownerToken) =>
        !ownerToken.IsCancellationRequested &&
        ownership.PageRevision == Volatile.Read(ref _navigationRevision) &&
        _viewModel.IsNavigationCurrent(ownership.SharedRevision);

    private async Task<NavigationOwnership?> SelectSectionAsync(string section)
    {
        var ownership = new NavigationOwnership(
            Interlocked.Increment(ref _navigationRevision), _viewModel.ReserveNavigation());
        var ownerToken = _dialogLifetime.Token;
        NavigationOwnership? completed = null;
        await RunAsync(async () =>
        {
            try
            {
                await _settingsEditor.FlushEditsAsync();
                if (!OwnsNavigation(ownership, ownerToken)) return;
                await _settingsEditor.FlushDownloadLimitsAsync();
                // Main-window and Island requests share this reservation, including requests
                // that leave a section and return while settings are still being saved.
                if (!OwnsNavigation(ownership, ownerToken)) return;
                if (_moduleNavigation.TryGetValue(section, out var module))
                {
                    ShowModulePage(section, module.Manifest, module.Page);
                    if (OwnsNavigation(ownership, ownerToken)) completed = ownership;
                    return;
                }
                RetireModulePage();
                _syncingNavigation = true;
                try
                {
                    Navigation.SelectedItem = GetNavigationItem(section);
                }
                finally
                {
                    _syncingNavigation = false;
                }

                await _viewModel.NavigateAsync(section, ownership.SharedRevision);
                if (!OwnsNavigation(ownership, ownerToken)) return;
                UpdateSectionChrome();
                completed = ownership;
            }
            catch (Exception exception) when (!OwnsNavigation(ownership, ownerToken))
            {
                // Includes preflight failures: the newer request owns visible feedback.
                _logger.LogWarning(exception, "A retired main-page navigation failed.");
            }
        }, () => OwnsNavigation(ownership, ownerToken));
        return completed;
    }

    private void CommitSearch()
    {
        if (!_dialogLifetime.IsCancellationRequested)
            _viewModel.SearchText = SearchBox.Text;
    }

    private readonly Windows.UI.ViewManagement.UISettings _motionPreferences = new();

    private void OnVisibleRowsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs args)
    {
        if (_menuCard is not null && !IsActionableItem(_menuCard)) _itemMenu?.Hide();
        if (args.Action != System.Collections.Specialized.NotifyCollectionChangedAction.Reset ||
            _viewModel.ListRows.Count == 0 || !ItemsList.IsLoaded || !_presentationActive) return;
        CardListMotion.Reveal(ItemsList, !_motionPreferences.AnimationsEnabled);
    }

    private void OnSearchKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Escape && !SearchInput.Active)
        {
            if (!string.IsNullOrEmpty(SearchBox.Text)) SearchBox.Text = string.Empty;
            else if (!ItemsList.Focus(FocusState.Keyboard))
                GetNavigationItem(_viewModel.CurrentSection).Focus(FocusState.Keyboard);
            args.Handled = true;
        }
    }

    private async void OnAddFilesClicked(object sender, RoutedEventArgs args)
    {
        await RunAsync(async () =>
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, _windowHandle);
            var files = await picker.PickMultipleFilesAsync();
            if (files.Count > 0)
            {
                await _viewModel.AddPathsAsync(files.Select(file => file.Path));
            }
        });
    }

    private async void OnAddFolderClicked(object sender, RoutedEventArgs args)
    {
        await RunAsync(async () =>
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, _windowHandle);
            var folder = await picker.PickSingleFolderAsync();
            if (folder is not null)
            {
                await _viewModel.AddPathsAsync([folder.Path]);
            }
        });
    }

    private async void OnAddTextUrlClicked(object sender, RoutedEventArgs args)
    {
        await RunAsync(async () =>
        {
            var editor = new TextBox
            {
                AcceptsReturn = true,
                MinWidth = 420,
                MinHeight = 140,
                TextWrapping = TextWrapping.Wrap,
                PlaceholderText = _strings.Get("AddTextUrlPlaceholder"),
            };
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = _strings.Get("AddTextUrlTitle"),
                Content = editor,
                PrimaryButtonText = _strings.Get("AddTextUrlConfirm"),
                CloseButtonText = _strings.Get("Cancel"),
                DefaultButton = ContentDialogButton.Primary,
            };
            if (await ShowOwnedDialogAsync(dialog) == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(editor.Text))
                await _viewModel.AddTextToSpaceAsync(editor.Text, "manual-text-url");
        });
    }

    private void OnDragEnter(object sender, DragEventArgs args) => SetDropHint(args, entering: true);

    private void OnDragLeave(object sender, DragEventArgs args) => DropHint.Visibility = Visibility.Collapsed;

    private void OnDragOver(object sender, DragEventArgs args) => SetDropHint(args, entering: false);

    private async void OnDrop(object sender, DragEventArgs args)
    {
        DropHint.Visibility = Visibility.Collapsed;
        var deferral = args.GetDeferral();
        try
        {
            await RunAsync(async () =>
            {
                if (args.DataView.Contains(StandardDataFormats.StorageItems))
                {
                    var paths = await OleFileDataClassifier.ReadDropPathsAsync(args.DataView,
                        MainViewModel.MaximumManualBatchItems + 1);
                    await _viewModel.AddPathsBatchAsync(paths, null, "main-window-drop");
                    return;
                }

                if (args.DataView.Contains(StandardDataFormats.WebLink))
                {
                    await _viewModel.AddTextToSpaceAsync(
                        (await args.DataView.GetWebLinkAsync()).AbsoluteUri,
                        "main-window-url-drop");
                }
                else if (args.DataView.Contains(StandardDataFormats.Text))
                {
                    await _viewModel.AddTextToSpaceAsync(
                        await args.DataView.GetTextAsync(),
                        "main-window-text-drop");
                }
            });
        }
        finally { deferral.Complete(); }
    }

    private void OnDragItemsStarting(object sender, DragItemsStartingEventArgs args)
    {
        var cards = args.Items.OfType<ItemCardViewModel>().Where(IsActionableItem).ToArray();
        if (cards.Length == 0)
        {
            args.Cancel = true;
            return;
        }
        if (cards.Length == 1 && cards[0].IsGrouped && cards[0].DropBatchId is { } batchId)
        {
            args.Data.SetDataProvider(StandardDataFormats.StorageItems, async request =>
            {
                try
                {
                    var deferral = request.GetDeferral();
                    try
                    {
                        var batchItems = await _viewModel.GetBatchDragStorageItemsAsync(batchId);
                        if (batchItems.Count > 0) request.SetData(batchItems);
                    }
                    finally { deferral.Complete(); }
                }
                catch (OperationCanceledException) { }
                catch (Exception exception)
                {
                    _logger.LogInformation(exception, "Batch drag preparation failed.");
                }
            });
            args.Data.RequestedOperation = DataPackageOperation.Copy;
            return;
        }
        var storageItems = cards
            .Select(card => card.DragStorageItem)
            .Where(item => item is not null)
            .Cast<IStorageItem>()
            .ToArray();
        if (storageItems.Length > 0)
        {
            args.Data.SetStorageItems(storageItems, readOnly: true);
        }
        else if (cards.Length == 1 && cards[0].Item.Text?.InlineText is { } text)
        {
            if (cards[0].HasTextPreviewOnly)
                CardTextDrag.SetDeferredText(args.Data, cards[0].Item, _viewModel.ReadDragTextAsync);
            else args.Data.SetText(text);
            if (cards[0].Item.Url is { NormalizedUrl: var url } && Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                args.Data.SetWebLink(uri);
            }
        }
        else
        {
            args.Cancel = true;
            return;
        }

        args.Data.RequestedOperation = DataPackageOperation.Copy;
    }

    private Microsoft.UI.Xaml.Media.Animation.TransitionCollection? _foldTransitions;

    private void OnToggleBatchClicked(object sender, RoutedEventArgs args)
    {
        if (GetCard(sender) is not { } card) return;
        if (!_viewModel.KeepsBatchSlot(card))
        {
            _viewModel.ToggleBatchExpanded(card);
            return;
        }

        // The disclosure's own pressed state stays under the pointer. Use the
        // native visibility transition for a short group. With an off-screen
        // tail, retain native reorder without replaying a page entrance.
        var prior = ItemsList.ItemContainerTransitions;
        try
        {
            if (card.BatchMetadata?.ItemCount <= MainViewModel.FoldedSlotBudget)
                ItemsList.ClearValue(ItemsControl.ItemContainerTransitionsProperty);
            else
                ItemsList.ItemContainerTransitions = _foldTransitions ??= new()
                {
                    new Microsoft.UI.Xaml.Media.Animation.ReorderThemeTransition()
                };
            _viewModel.ToggleBatchExpanded(card);
            ItemsList.UpdateLayout();
        }
        finally { ItemsList.ItemContainerTransitions = prior; }
    }

    private async void OnPinBatchClicked(object sender, RoutedEventArgs args)
    {
        if (GetCard(sender) is { BatchPinReady: true } card)
        {
            await RunAsync(() => _viewModel.ToggleBatchPinAsync(card));
        }
    }

    private async void OnRemoveBatchClicked(object sender, RoutedEventArgs args)
    {
        if (GetCard(sender) is { } card)
        {
            await RunAsync(() => _viewModel.RemoveBatchAsync(card));
        }
    }

    internal ItemCardViewModel? RowAt(DependencyObject? source)
    {
        for (var node = source; node is not null && node != ItemsList; node = VisualTreeHelper.GetParent(node))
        {
            // Double-tapping a quick action or the scrollbar cannot open the
            // last selected file. Extended selection need not identify this row.
            if (node is Microsoft.UI.Xaml.Controls.Primitives.ButtonBase) return null;
            if (node is ListViewItem row) return ItemsList.ItemFromContainer(row) as ItemCardViewModel;
        }
        return null;
    }

    private async void OnItemDoubleTapped(object sender, DoubleTappedRoutedEventArgs args)
    {
        if (RowAt(args.OriginalSource as DependencyObject) is { CanOpen: true } card && IsActionableItem(card))
        {
            args.Handled = true;
            await RunAsync(() => _viewModel.OpenAsync(card));
        }
    }

    private async void OnItemsListKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (ItemsList.SelectedItem is not ItemCardViewModel card || !IsActionableItem(card))
        {
            return;
        }

        if (args.Key == VirtualKey.Enter && card.CanOpen)
        {
            args.Handled = true;
            await RunAsync(() => _viewModel.OpenAsync(card));
        }
        else if (args.Key == VirtualKey.Delete)
        {
            args.Handled = true;
            await ConfirmRemoveAsync(card);
        }
    }

    private async void OnUndoClicked(object sender, RoutedEventArgs args) =>
        await RunAsync(() => _viewModel.UndoAsync());

    private async void OnPrimaryQuickActionClicked(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement { Tag: QuickActionButtonViewModel quickAction } ||
            !IsActionableItem(quickAction.Card))
        {
            return;
        }

        await RunAsync(async () =>
        {
            if (XamlRoot is not { } xamlRoot)
            {
                _logger.LogWarning("Main-page quick action could not open its parameter surface because XamlRoot is unavailable.");
                return;
            }

            var selection = ResolveActionSelection(quickAction.Card);
            var context = await _quickActionDialog.RequestAsync(
                selection,
                quickAction.ActionId,
                xamlRoot,
                _windowHandle, _dialogLifetime.Token);
            if (context is null)
            {
                return;
            }

            var result = await _viewModel.ExecuteQuickActionAsync(quickAction.Card, quickAction.ActionId, context, selection);
            await ShowActionResultAsync(result);
        });
    }

    private async void OnOpenItemClicked(object sender, RoutedEventArgs args)
    {
        if (GetCard(sender) is { } card)
        {
            await RunAsync(() => _viewModel.OpenAsync(card));
        }
    }

    private async void OnDeviceHandoffToggled(object sender, RoutedEventArgs args)
    {
        if (!_syncingSettings)
        {
            await ApplySettingChangeAsync(
                settings => settings with
                {
                    EnableDeviceHandoff = DeviceHandoffToggle.IsOn,
                    EnableCrossDeviceClipboard = DeviceHandoffToggle.IsOn && settings.EnableCrossDeviceClipboard,
                });
            UpdateDeviceStatus();
        }
    }

    private async void OnCrossDeviceClipboardToggled(object sender, RoutedEventArgs args)
    {
        if (!_syncingSettings)
        {
            await ApplySettingChangeAsync(
                settings => settings with
                {
                    EnableCrossDeviceClipboard = CrossDeviceClipboardToggle.IsOn,
                    EnableDeviceHandoff = CrossDeviceClipboardToggle.IsOn || settings.EnableDeviceHandoff,
                });
        }
    }

    private async void OnNearbySharingToggled(object sender, RoutedEventArgs args)
    {
        if (!_syncingSettings)
        {
            await ApplySettingChangeAsync(
                settings => settings with { EnableNearbySharing = NearbySharingToggle.IsOn });
        }
    }

    private async void OnInternetSharingToggled(object sender, RoutedEventArgs args)
    {
        if (!_syncingSettings)
        {
            await ApplySettingChangeAsync(
                settings => settings with { EnableInternetSharing = InternetSharingToggle.IsOn });
            UpdateDeviceStatus();
        }
    }

    private async void OnDefaultClipboardSyncModeChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_syncingSettings && DefaultClipboardSyncModeCombo.SelectedItem is ComboBoxItem { Tag: string value } &&
            Enum.TryParse<ClipboardSyncMode>(value, out var mode))
        {
            await ApplySettingChangeAsync(
                settings => settings with { DefaultClipboardSyncMode = mode });
        }
    }

    private async void OnRefreshDevicesClicked(object sender, RoutedEventArgs args)
    {
        await RunAsync(async () =>
        {
            if (!_viewModel.EnableDeviceHandoff)
            {
                await ShowMessageAsync(_strings.Get("DevicesDisabledTitle"), _strings.Get("DevicesDisabledContent"));
                return;
            }

            var devices = await _deviceHandoff.DiscoverAsync(TimeSpan.FromSeconds(3));
            _discoveredDevices.Clear();
            foreach (var device in devices) _discoveredDevices.Add(device);
            DeviceStatusText.Text = devices.Count == 0
                ? _strings.Get("NoDevicesFound")
                : _strings.Format("DevicesFound", devices.Count);
        });
    }

    private async void OnPairDeviceClicked(object sender, RoutedEventArgs args)
    {
        if (DiscoveredDevicesList.SelectedItem is not DeviceDescriptor descriptor) return;
        await RunAsync(async () =>
        {
            var peer = await _deviceHandoff.PairAsync(descriptor, (sas, token) => ConfirmPairingSasAsync(descriptor.DisplayName, sas, token));
            await _crossDeviceClipboard.ConfigurePeerAsync(peer, descriptor.Endpoint, _viewModel.DefaultClipboardSyncMode);
            _pairedPeers[peer.Id] = new PairedPeer(peer, descriptor.Endpoint);
            DeviceStatusText.Text = _strings.Format("PairedDevice", peer.DisplayName);
        });
    }

    private Task<bool> OnPairingOfferedAsync(IncomingPairingOffer offer, CancellationToken cancellationToken) =>
        EnqueueDialogAsync(() => ConfirmPairingSasAsync(offer.RemoteHello.DisplayName, offer.Sas, cancellationToken), cancellationToken);

    private async Task<bool> ConfirmPairingSasAsync(string remoteName, int sas, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = _strings.Format("PairingSasTitleWithDevice", remoteName),
            Content = _strings.Format("PairingSasContent", sas.ToString("D6", System.Globalization.CultureInfo.InvariantCulture)),
            PrimaryButtonText = _strings.Get("PairingSasConfirm"),
            CloseButtonText = _strings.Get("CommonCancel"),
            DefaultButton = ContentDialogButton.Primary,
        };
        return await ShowOwnedDialogAsync(dialog, cancellationToken) == ContentDialogResult.Primary;
    }

    private async Task<bool> OnHandoffOfferedAsync(IncomingHandoffOffer offer, CancellationToken cancellationToken)
    {
        return await EnqueueDialogAsync(async () =>
        {
            var message = offer.Message;
            var preview = message.Utf8Payload.Length > 600 ? string.Concat(message.Utf8Payload[..600], "…") : message.Utf8Payload;
            var content = _strings.Format(
                "IncomingHandoffContent",
                message.SenderDisplayName,
                message.Kind == HandoffMessageKind.Url ? _strings.Get("HandoffUrlKind") : _strings.Get("HandoffTextKind"),
                preview,
                message.ByteLength);
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = _strings.Get("IncomingHandoffTitle"),
                Content = new ScrollViewer
                {
                    MaxHeight = 420,
                    Content = new TextBlock { Text = content, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true },
                },
                PrimaryButtonText = _strings.Get("IncomingTransferAccept"),
                CloseButtonText = _strings.Get("IncomingTransferReject"),
                DefaultButton = ContentDialogButton.Primary,
            };
            if (await ShowOwnedDialogAsync(dialog, cancellationToken) != ContentDialogResult.Primary) return false;

            // Explicit handoff is committed to Temporary Space only. It deliberately
            // does not call ClipboardCaptureService or mutate the Windows clipboard.
            await _viewModel.AddTextToSpaceAsync(message.Utf8Payload, "device-handoff", cancellationToken: cancellationToken);
            return true;
        }, cancellationToken);
    }

    private Task<T> EnqueueDialogAsync<T>(Func<Task<T>> callback, CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(async () =>
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    completion.TrySetResult(await callback().ConfigureAwait(true));
                }
                catch (Exception exception)
                { completion.TrySetException(exception); }
            }))
        {
            completion.TrySetException(new InvalidOperationException("The DropSpace UI dispatcher is unavailable."));
        }

        return completion.Task.WaitAsync(cancellationToken);
    }

    private Task OnTransferOfferedAsync(IncomingTransferOffer offer, CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(async () =>
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var accepted = await ShowIncomingTransferDialogAsync(offer, cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    await _deviceHandoff.ApproveIncomingTransferAsync(offer.SessionId, accepted);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    completion.TrySetCanceled(cancellationToken);
                }
                catch (Exception exception)
                {
                    _logger.LogWarning(
                        exception,
                        "Incoming DropLink transfer notification failed for session {SessionId}; attempting rejection.",
                        offer.SessionId);
                    try
                    {
                        await _deviceHandoff.ApproveIncomingTransferAsync(offer.SessionId, false);
                    }
                    catch (Exception rejectionException)
                    {
                        _logger.LogWarning(
                            rejectionException,
                            "Incoming DropLink transfer rejection could not be sent for session {SessionId}.",
                            offer.SessionId);
                    }
                }
                finally
                {
                    completion.TrySetResult();
                }
            }))
        {
            completion.TrySetException(new InvalidOperationException("The DropSpace UI dispatcher is unavailable."));
        }

        return completion.Task.WaitAsync(cancellationToken);
    }

    private async Task<bool> ShowIncomingTransferDialogAsync(IncomingTransferOffer offer, CancellationToken cancellationToken)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = _strings.Get("IncomingTransferTitle"),
            Content = _strings.Format("IncomingTransferContent", offer.Manifest.Items.Count, offer.Manifest.TotalBytes),
            PrimaryButtonText = _strings.Get("IncomingTransferAccept"),
            CloseButtonText = _strings.Get("IncomingTransferReject"),
            DefaultButton = ContentDialogButton.Primary,
        };
        return await ShowOwnedDialogAsync(dialog, cancellationToken) == ContentDialogResult.Primary;
    }

    private async void OnPreviewItemClicked(object sender, RoutedEventArgs args)
    {
        if (GetCard(sender) is not { } card || !IsActionableItem(card)) return;
        await RunAsync(() => ShowPreviewAsync(card));
    }

    private async Task ShowPreviewAsync(ItemCardViewModel card)
    {
        var title = card.Title;
        var pageToken = _dialogLifetime.Token;
        var item = await _viewModel.ResolveCardContentAsync(card, pageToken);
        UIElement? content = null;
        try
        {
            var descriptor = await _previews.LoadAsync(item, inline: false, cancellationToken: pageToken);
            pageToken.ThrowIfCancellationRequested();
            content = await CreatePreviewContentAsync(descriptor, item, pageToken);
            pageToken.ThrowIfCancellationRequested();
            if (XamlRoot is not { } xamlRoot)
            {
                throw new InvalidOperationException("The preview dialog has no XamlRoot.");
            }

            var dialog = new ContentDialog
            {
                XamlRoot = xamlRoot,
                Title = title,
                Content = content,
                CloseButtonText = _strings.Get("CommonClose"),
            };
            await ShowOwnedDialogAsync(dialog, pageToken);
        }
        finally
        {
            if (content is IDisposable disposable) disposable.Dispose();
        }
    }

    private async Task<UIElement> CreatePreviewContentAsync(PreviewDescriptor descriptor, DropItem item, CancellationToken pageToken)
    {
        pageToken.ThrowIfCancellationRequested();
        if (descriptor.Bytes is { Length: > 0 } bytes && descriptor.Kind == PreviewKind.Image)
        {
            try { return await CreateImageElementAsync(bytes, 640, 520); }
            catch (Exception exception) when (exception is InvalidDataException or IOException or COMException or ArgumentException)
            { return CreateUnavailablePreviewContent(descriptor); }
        }

        if (descriptor.Bytes is { Length: > 0 } pdfBytes && descriptor.Kind == PreviewKind.Pdf)
        {
            if (!_capabilities.IsAvailable(WindowsCapability.PdfPreview))
            {
                return CreateUnavailablePreviewContent(descriptor);
            }

            try
            {
                return await CreatePdfPreviewHostAsync(pdfBytes, _strings, pageToken);
            }
            catch (OperationCanceledException) when (pageToken.IsCancellationRequested) { throw; }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogDebug("PDF preview initialization failed ({Category}).", exception.GetType().Name);
                // Keep the metadata fallback visible for a PDF that the platform renderer cannot decode.
            }
        }

        if (descriptor.Kind is PreviewKind.Audio or PreviewKind.Video &&
            _previews.ResolveSourcePath(item) is { } mediaPath && File.Exists(mediaPath))
        {
            if (!_capabilities.IsAvailable(WindowsCapability.MediaPreview))
            {
                return CreateUnavailablePreviewContent(descriptor);
            }

            try
            {
                return await CreateMediaElementAsync(mediaPath);
            }
            catch (Exception exception) when (exception is FileNotFoundException or IOException or UnauthorizedAccessException or ArgumentException)
            {
                // Keep the bounded metadata fallback visible when a media source disappears.
            }
        }

        if (descriptor.Text is { } text)
        {
            return new ScrollViewer
            {
                MaxHeight = 520,
                Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true },
            };
        }

        return CreateUnavailablePreviewContent(descriptor);
    }

    private TextBlock CreateUnavailablePreviewContent(PreviewDescriptor descriptor)
    {
        return new TextBlock
        {
            Text = descriptor.Metadata.Count == 0
                ? _strings.Get("PreviewUnavailable")
                : string.Join(Environment.NewLine, descriptor.Metadata.Select(pair => string.Concat(pair.Key, ": ", pair.Value))),
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
        };
    }

    private async Task<Image> CreateImageElementAsync(byte[] bytes, double maxWidth, double maxHeight)
    {
        using var stream = await NativeBufferStream.CreateAsync(bytes);
        await ImageDecoderPreflight.ValidateAsync(stream, _viewModel.Settings.MaxImageBytes, _viewModel.Settings.MaxImagePixels);
        stream.Seek(0);
        var bitmap = new BitmapImage { DecodePixelWidth = checked((int)Math.Ceiling(maxWidth)) };
        await bitmap.SetSourceAsync(stream);
        return new Image
        {
            Source = bitmap,
            MaxWidth = maxWidth,
            MaxHeight = maxHeight,
            Stretch = Stretch.Uniform,
        };
    }

    private async Task<PdfPreviewHost> CreatePdfPreviewHostAsync(byte[] bytes, IAppStringLocalizer strings,
        CancellationToken pageToken)
    {
        var host = new PdfPreviewHost(bytes, strings, pageToken, _logger);
        try
        {
            await host.InitializeAsync();
            return host;
        }
        catch
        {
            host.Dispose();
            throw;
        }
    }

    private static async Task<BitmapImage> RenderPdfPageAsync(
        PdfDocument document,
        int pageNumber,
        double maxWidth,
        double maxHeight,
        CancellationToken cancellationToken,
        Func<Action, Task> cancelXaml)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (document.PageCount == 0) throw new InvalidDataException("The PDF has no pages.");
        using var page = document.GetPage((uint)Math.Clamp(pageNumber - 1, 0, (int)document.PageCount - 1));
        await NativeAsyncLifetime.AwaitAsync(page.PreparePageAsync(), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var size = page.Size;
        if (size.Width <= 0 || size.Height <= 0) throw new InvalidDataException("The PDF page dimensions are invalid.");
        const double maximumPixels = 4_000_000;
        var scale = Math.Min(maxWidth / size.Width, maxHeight / size.Height);
        scale = Math.Min(scale, Math.Sqrt(maximumPixels / (size.Width * size.Height)));
        var width = (uint)Math.Clamp(Math.Round(size.Width * scale), 1, 4096);
        var height = (uint)Math.Clamp(Math.Round(size.Height * scale), 1, 4096);
        using var output = new InMemoryRandomAccessStream();
        var options = new PdfPageRenderOptions
        {
            DestinationWidth = width,
            DestinationHeight = height,
            BitmapEncoderId = BitmapEncoder.PngEncoderId,
        };
        cancellationToken.ThrowIfCancellationRequested();
        await NativeAsyncLifetime.AwaitAsync(page.RenderToStreamAsync(output, options), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (output.Size is <= 0 or > 16L * 1024 * 1024) throw new InvalidDataException("The rendered PDF page exceeds the preview bound.");
        output.Seek(0);
        var bitmap = new BitmapImage();
        await NativeAsyncLifetime.AwaitAsync(bitmap.SetSourceAsync(output), cancellationToken, cancelXaml);
        cancellationToken.ThrowIfCancellationRequested();
        return bitmap;
    }

    private sealed class PdfPreviewHost : Grid, IDisposable
    {
        private byte[] _bytes;
        private readonly IAppStringLocalizer _strings;
        private readonly ILogger _logger;
        private readonly CancellationToken _pageToken;
        private readonly PdfPreviewLifetime _lifetime;
        private readonly Func<Action, Task> _cancelXaml;
        private readonly Image _image = new() { MaxWidth = 640, MaxHeight = 520, Stretch = Stretch.Uniform };
        private readonly Button _previous = new();
        private readonly Button _next = new();
        private readonly TextBlock _pageLabel = new();
        private readonly ProgressRing _progress = new() { Width = 20, Height = 20, IsActive = false, Visibility = Visibility.Collapsed };
        private InMemoryRandomAccessStream? _input;
        private PdfDocument? _document;
        // Retain just the last page of this document for back-and-forth
        // navigation. Both bitmaps have the same bounded 640 x 520 target.
        private BitmapImage? _lastBitmap;
        private int _lastPage;
        private int _page = 1;
        private int _disposed;
        private bool _busy;

        public PdfPreviewHost(byte[] bytes, IAppStringLocalizer strings, CancellationToken pageToken, ILogger logger)
        {
            _bytes = bytes;
            _strings = strings;
            _logger = logger;
            _pageToken = pageToken;
            // Keep SetSourceAsync cancellation on the XAML owner's dispatcher.
            // PDF/writer cancellation stays off-thread;
            // native work starts and final resource cleanup remain on the UI context.
            var dispatcher = DispatcherQueue;
            _cancelXaml = action => dispatcher.EnqueueAsync(() =>
            {
                action();
                return Task.CompletedTask;
            });
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            var navigation = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Spacing = 8 };
            _previous.Content = _strings.Get("PdfPreviousPage");
            _next.Content = _strings.Get("PdfNextPage");
            _previous.IsEnabled = false;
            _next.IsEnabled = false;
            _previous.Click += OnPreviousClicked;
            _next.Click += OnNextClicked;
            AutomationProperties.SetName(_progress, _strings.Get("PreviewItemMenuItem.Text"));
            navigation.Children.Add(_previous);
            navigation.Children.Add(_pageLabel);
            navigation.Children.Add(_next);
            navigation.Children.Add(_progress);
            Children.Add(navigation);
            Grid.SetRow(navigation, 0);
            Children.Add(_image);
            Grid.SetRow(_image, 1);
            if (!PdfPreviewLifetime.TryAcquire(pageToken, () => dispatcher.EnqueueAsync(() =>
                {
                    // PdfDocument has no Close/Dispose projection in this SDK.
                    // Its last reference and backing stream outlive every render.
                    _document = null;
                    _input?.Dispose();
                    _input = null;
                    _bytes = [];
                    return Task.CompletedTask;
                }), logger, out var lifetime))
                throw new IOException("Previous PDF previews are still retiring.");
            _lifetime = lifetime!;
        }

        private bool IsActive => Volatile.Read(ref _disposed) == 0 && !_pageToken.IsCancellationRequested;

        public async Task InitializeAsync()
        {
            if (!_lifetime.TryRun(async token =>
                {
                    _input = await NativeBufferStream.CreateAsync(_bytes, token);
                    _bytes = [];
                    token.ThrowIfCancellationRequested();
                    _document = await NativeAsyncLifetime.AwaitAsync(PdfDocument.LoadFromStreamAsync(_input), token);
                    token.ThrowIfCancellationRequested();
                    if (_document.PageCount == 0) throw new InvalidDataException("The PDF has no pages.");
                    await LoadPageOwnedAsync(1, token);
                }, out var completion))
            {
                _pageToken.ThrowIfCancellationRequested();
                throw new IOException("The PDF preview is unavailable.");
            }
            // Presentation may leave immediately; the lifetime retains the actual
            // native owner and its input until completion and Cancel have drained.
            try
            {
                await completion.WaitAsync(_pageToken);
                _pageToken.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (_pageToken.IsCancellationRequested)
            {
                _ = ObserveAbandonedInitializationAsync(completion);
                throw;
            }
        }

        private async Task ObserveAbandonedInitializationAsync(Task completion)
        {
            try { await completion; }
            catch (OperationCanceledException) { }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogDebug("Retired PDF initialization failed ({Category}).", exception.GetType().Name);
            }
        }

        private async void OnPreviousClicked(object sender, RoutedEventArgs args) => await NavigateAsync(_page - 1);

        private async void OnNextClicked(object sender, RoutedEventArgs args) => await NavigateAsync(_page + 1);

        private async Task NavigateAsync(int page)
        {
            if (!IsActive || _document is null || _document.PageCount == 0 || _busy) return;
            var target = Math.Clamp(page, 1, (int)_document.PageCount);
            if (!_lifetime.TryRun(token => LoadPageOwnedAsync(target, token), out var completion)) return;
            try { await completion; }
            catch (OperationCanceledException) when (!IsActive) { }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogDebug("PDF page preview failed ({Category}).", exception.GetType().Name);
                if (IsActive) _pageLabel.Text = _strings.Get("PreviewUnavailable");
            }
        }

        private async Task LoadPageOwnedAsync(int page, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!IsActive || _document is null) return;
            _busy = true;
            UpdateNavigation();
            try
            {
                var bitmap = page == _lastPage && _lastBitmap is { } retained
                    ? retained : await RenderPdfPageAsync(_document, page, 640, 520, token, _cancelXaml);
                token.ThrowIfCancellationRequested();
                if (!IsActive) return;
                _lastPage = _page;
                _lastBitmap = _image.Source as BitmapImage;
                _image.Source = bitmap;
                _page = page;
                _pageLabel.Text = _strings.Format("PdfPageIndicator", page, _document.PageCount);
            }
            finally
            {
                _busy = false;
                if (IsActive) UpdateNavigation();
            }
        }

        private void UpdateNavigation()
        {
            _previous.IsEnabled = !_busy && _page > 1;
            _next.IsEnabled = !_busy && _document is not null && _page < _document.PageCount;
            _progress.IsActive = _busy;
            _progress.Visibility = _busy ? Visibility.Visible : Visibility.Collapsed;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _previous.Click -= OnPreviousClicked;
            _next.Click -= OnNextClicked;
            _previous.IsEnabled = false;
            _next.IsEnabled = false;
            _progress.IsActive = false;
            _progress.Visibility = Visibility.Collapsed;
            _image.Source = null;
            _lastBitmap = null;
            // The owner logs cleanup failures and retains its global slot. Observe
            // the terminal fault without blocking closure or releasing resources.
            _ = _lifetime.RetireAsync().ContinueWith(static failed => { _ = failed.Exception; },
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private async Task<MediaPreviewHost> CreateMediaElementAsync(string path)
    {
        var file = await StorageFile.GetFileFromPathAsync(path);
        var player = new MediaPlayer { AutoPlay = false };
        try
        {
            player.Source = MediaSource.CreateFromStorageFile(file);
            var element = new MediaPlayerElement
            {
                AutoPlay = false,
                AreTransportControlsEnabled = true,
                MaxWidth = 640,
                MaxHeight = 520,
            };
            element.SetMediaPlayer(player);
            return new MediaPreviewHost(element, player, _strings.Get("PreviewUnavailable"));
        }
        catch
        {
            player.Dispose();
            throw;
        }
    }

    private async void OnQuickActionClicked(object sender, RoutedEventArgs args)
    {
        if (sender is not MenuFlyoutItem menu || menu.CommandParameter is not string actionText || GetCard(menu) is not { } card) return;
        if (!IsActionableItem(card)) return;
        if (!Enum.TryParse<ItemActionId>(actionText, out var action)) return;
        await RunAsync(async () =>
        {
            if (action == ItemActionId.SendToDevice)
            {
                await SendToDeviceAsync(await _viewModel.ResolveCardContentAsync(card, _dialogLifetime.Token));
                return;
            }
            if (action is ItemActionId.CreateNearbyLink or ItemActionId.CreateSecureInternetLink)
            {
                var pageToken = _dialogLifetime.Token;
                var item = await _viewModel.ResolveCardContentAsync(card, pageToken);
                var descriptor = action == ItemActionId.CreateNearbyLink
                    ? await _sharing.CreateNearbyAsync([item], _viewModel.Settings, pageToken)
                    : await _sharing.CreateInternetAsync([item], _viewModel.Settings, cancellationToken: pageToken);
                pageToken.ThrowIfCancellationRequested();
                await ShowShareDescriptorAsync(descriptor, pageToken);
                return;
            }
            if (XamlRoot is not { } xamlRoot)
            {
                _logger.LogWarning("Main-page More action could not open its parameter surface because XamlRoot is unavailable.");
                return;
            }

            var selection = ResolveActionSelection(card);
            var context = await _quickActionDialog.RequestAsync(
                selection,
                action,
                xamlRoot,
                _windowHandle, _dialogLifetime.Token);
            if (context is null)
            {
                return;
            }

            var result = await _viewModel.ExecuteQuickActionAsync(card, action, context, selection);
            await ShowActionResultAsync(result);
        });
    }

    private void OnMoreItemClicked(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: ItemCardViewModel card } button || !IsActionableItem(card)) return;
        // Bind a single page-owned native menu before WinUI measures the popup.
        // A recycled row must never retarget a command already on screen.
        var flyout = _itemMenu ??= (MenuFlyout)Resources["ItemActionsMenu"];
        _menuCard = card;
        var more = _viewModel.EvaluateQuickActions(card, ResolveActionSelection(card)).More;
        foreach (var menu in flyout.Items.OfType<MenuFlyoutItem>())
        {
            menu.Tag = card;
            if (XamlResourceOverride.GetUid(menu) == "ShowInFolderMenuItem")
                menu.IsEnabled = card.Item.File is not null && !card.IsMissing;
            if (menu.CommandParameter is not string actionText ||
                !Enum.TryParse<ItemActionId>(actionText, out var action)) continue;

            var available = action switch
            {
                ItemActionId.SendToDevice => _viewModel.EnableDeviceHandoff,
                ItemActionId.CreateNearbyLink => _viewModel.EnableNearbySharing,
                ItemActionId.CreateSecureInternetLink => _viewModel.EnableInternetSharing && _sharing.IsInternetConfigured,
                _ => more.Any(option => option.Descriptor.Id == action),
            };
            var networkAction = action is ItemActionId.SendToDevice or ItemActionId.CreateNearbyLink or ItemActionId.CreateSecureInternetLink;
            menu.Visibility = available || networkAction ? Visibility.Visible : Visibility.Collapsed;
            menu.IsEnabled = available;
            if (networkAction)
                ToolTipService.SetToolTip(menu, available ? null : _strings.Get("NetworkActionSetupRequired"));
        }
        flyout.ShowAt(button);
    }

    private void OnMoreItemMenuClosed(object sender, object args)
    {
        if (sender is not MenuFlyout flyout || flyout.IsOpen) return;
        _menuCard = null;
        foreach (var menu in flyout.Items.OfType<MenuFlyoutItem>()) menu.Tag = null;
    }

    private async Task SendToDeviceAsync(DropItem item)
    {
        if (!_viewModel.EnableDeviceHandoff)
        {
            await ShowMessageAsync(_strings.Get("DevicesDisabledTitle"), _strings.Get("DevicesDisabledContent"));
            return;
        }

        var peer = await SelectPairedPeerAsync();
        if (peer is null) return;
        if (item.File?.OriginalPath is { } path)
        {
            StartTrackedFileTransfer(peer, path, item.Title);
            return;
        }

        if (item.Text is not null || item.Url is not null || item.Image is not null)
        {
            if (item.Url?.NormalizedUrl is { } normalizedUrl)
            {
                var handoffResponse = await _deviceHandoff.SendTextOrUrlAsync(peer.Peer, peer.Endpoint, HandoffMessageKind.Url, normalizedUrl, item.Title);
                await ShowMessageAsync(
                    handoffResponse.Accepted ? _strings.Get("TransferSentTitle") : _strings.Get("TransferUnavailableTitle"),
                    handoffResponse.Accepted ? _strings.Get("TransferSentContent") : handoffResponse.ErrorCategory ?? _strings.Get("ActionUnavailable"));
                return;
            }

            if (item.Text?.InlineText is { } inlineText)
            {
                var handoffResponse = await _deviceHandoff.SendTextOrUrlAsync(peer.Peer, peer.Endpoint, HandoffMessageKind.Text, inlineText, item.Title);
                await ShowMessageAsync(
                    handoffResponse.Accepted ? _strings.Get("TransferSentTitle") : _strings.Get("TransferUnavailableTitle"),
                    handoffResponse.Accepted ? _strings.Get("TransferSentContent") : handoffResponse.ErrorCategory ?? _strings.Get("ActionUnavailable"));
                return;
            }

            var clipboardResponse = await _crossDeviceClipboard.SendManualAsync(peer.Peer, peer.Endpoint, item);
            await ShowMessageAsync(
                clipboardResponse.Accepted ? _strings.Get("TransferSentTitle") : _strings.Get("TransferUnavailableTitle"),
                clipboardResponse.Accepted ? _strings.Get("TransferSentContent") : clipboardResponse.ErrorCategory ?? _strings.Get("ActionUnavailable"));
            return;
        }

        await ShowMessageAsync(_strings.Get("TransferUnavailableTitle"), _strings.Get("ActionUnavailable"));
    }

    private async Task<PairedPeer?> SelectPairedPeerAsync()
    {
        // Resolve fresh endpoints against persisted, fingerprint-pinned trust rather
        // than relying on this page having initiated the original pairing.
        var reachable = await _deviceHandoff.DiscoverTrustedPeersAsync(TimeSpan.FromSeconds(3), _dialogLifetime.Token);
        _pairedPeers.Clear();
        foreach (var peer in reachable) _pairedPeers[peer.Peer.Id] = new PairedPeer(peer.Peer, peer.Endpoint);
        if (_pairedPeers.Count == 0)
        {
            await ShowMessageAsync(_strings.Get("NoPairedDevicesTitle"), _strings.Get("NoPairedDevicesContent"));
            return null;
        }

        var combo = new ComboBox
        {
            ItemsSource = _pairedPeers.Values.Select(value => value.Peer).ToArray(),
            DisplayMemberPath = nameof(PeerDevice.DisplayName),
            SelectedIndex = 0,
            MinWidth = 280,
        };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = _strings.Get("SelectDeviceTitle"),
            Content = combo,
            PrimaryButtonText = _strings.Get("SendToDeviceAction.Text"),
            CloseButtonText = _strings.Get("CommonCancel"),
            DefaultButton = ContentDialogButton.Primary,
        };
        if (await ShowOwnedDialogAsync(dialog) != ContentDialogResult.Primary || combo.SelectedItem is not PeerDevice selected)
        {
            return null;
        }
        return _pairedPeers.GetValueOrDefault(selected.Id);
    }

    private sealed record PairedPeer(PeerDevice Peer, Uri Endpoint);

    private sealed class MediaPreviewHost : Grid, IDisposable
    {
        private readonly MediaPlayer _player;
        private int _disposed;
        private readonly string _fallback;

        public MediaPreviewHost(MediaPlayerElement element, MediaPlayer player, string fallback)
        {
            _player = player;
            _fallback = fallback;
            Children.Add(element);
            _player.MediaFailed += OnMediaFailed;
        }

        private void OnMediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (Volatile.Read(ref _disposed) != 0) return;
                _player.Source = null;
                Children.Clear();
                Children.Add(new TextBlock { Text = _fallback, TextWrapping = TextWrapping.Wrap });
            });
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _player.MediaFailed -= OnMediaFailed;
            _player.Pause();
            _player.Source = null;
            _player.Dispose();
        }
    }

    private async void OnCopyItemClicked(object sender, RoutedEventArgs args)
    {
        if (GetCard(sender) is { } card)
        {
            await RunAsync(() => _viewModel.CopyAsync(card));
        }
    }

    private async void OnPinItemClicked(object sender, RoutedEventArgs args)
    {
        if (GetCard(sender) is { } card)
        {
            await RunAsync(() => _viewModel.TogglePinAsync(card));
        }
    }

    private async void OnShowInFolderClicked(object sender, RoutedEventArgs args)
    {
        if (GetCard(sender) is { } card && IsActionableItem(card))
        {
            await RunAsync(() => _viewModel.ShowInFolderAsync(card));
        }
    }

    private async void OnRemoveItemClicked(object sender, RoutedEventArgs args)
    {
        if (GetCard(sender) is { } card && IsActionableItem(card))
        {
            await ConfirmRemoveAsync(card);
        }
    }

    private async Task ConfirmRemoveAsync(ItemCardViewModel card)
    {
        await RunAsync(async () =>
        {
            var confirmed = await ShowConfirmationAsync(
                _strings.Get("RemoveConfirmTitle"),
                card.IsFileReference && card.Item.Payload is null
                    ? _strings.Format("RemoveFileReferenceContent", card.Title)
                    : _strings.Format("RemoveStoredItemContent", card.Title),
                _strings.Get("RemoveConfirmButton"));
            if (confirmed)
            {
                await _viewModel.RemoveAsync(card);
            }
        });
    }

    private async void OnLocateItemClicked(object sender, RoutedEventArgs args)
    {
        if (GetCard(sender) is not { } card || card.Item.File is null)
        {
            return;
        }

        await RunAsync(async () =>
        {
            string? path;
            if (card.Item.File.EntryKind == FileEntryKind.Folder)
            {
                var picker = new FolderPicker();
                picker.FileTypeFilter.Add("*");
                InitializeWithWindow.Initialize(picker, _windowHandle);
                path = (await picker.PickSingleFolderAsync())?.Path;
            }
            else
            {
                var picker = new FileOpenPicker();
                picker.FileTypeFilter.Add("*");
                InitializeWithWindow.Initialize(picker, _windowHandle);
                path = (await picker.PickSingleFileAsync())?.Path;
            }

            if (!string.IsNullOrWhiteSpace(path))
            {
                await _viewModel.ReplaceFileReferenceAsync(card, path);
            }
        });
    }

    private async void OnExportItemClicked(object sender, RoutedEventArgs args)
    {
        if (GetCard(sender) is not { } card)
        {
            return;
        }

        await RunAsync(async () =>
        {
            var extension = card.Item.Image?.MimeType.Equals("image/jpeg", StringComparison.OrdinalIgnoreCase) == true
                ? ".jpg"
                : ".png";
            var picker = new FileSavePicker
            {
                SuggestedFileName = $"DropSpace-{DateTime.Now:yyyyMMdd-HHmmss}",
            };
            picker.FileTypeChoices.Add(
                extension == ".jpg" ? _strings.Get("ExportJpegImage") : _strings.Get("ExportPngImage"),
                [extension]);
            InitializeWithWindow.Initialize(picker, _windowHandle);
            var file = await picker.PickSaveFileAsync();
            if (file is not null)
            {
                await _viewModel.ExportImageAsync(card, file.Path);
            }
        });
    }

    private async void OnPauseToggled(object sender, RoutedEventArgs args)
    {
        if (!_syncingSettings)
        {
            await RunAsync(() => _viewModel.SetClipboardPausedAsync(PauseToggle.IsOn));
        }
    }

    private async void OnCaptureImagesToggled(object sender, RoutedEventArgs args)
    {
        if (!_syncingSettings)
        {
            await RunAsync(() => _viewModel.UpdateSettingsAsync(
                _viewModel.Settings with { CaptureImages = CaptureImagesToggle.IsOn }));
        }
    }

    private async void OnCaptureFilesToggled(object sender, RoutedEventArgs args)
    {
        if (!_syncingSettings)
        {
            await RunAsync(() => _viewModel.UpdateSettingsAsync(
                _viewModel.Settings with { CaptureFiles = CaptureFilesToggle.IsOn }));
        }
    }

    private async void OnCaptureFoldersToggled(object sender, RoutedEventArgs args)
    {
        if (!_syncingSettings)
        {
            await RunAsync(() => _viewModel.UpdateSettingsAsync(
                _viewModel.Settings with { CaptureFolders = CaptureFoldersToggle.IsOn }));
        }
    }

    private async void OnStartWithWindowsToggled(object sender, RoutedEventArgs args)
    {
        if (!_syncingSettings)
        {
            await RunAsync(() => _viewModel.UpdateSettingsAsync(
                _viewModel.Settings with { StartWithWindows = StartWithWindowsToggle.IsOn }));
        }
    }

    private async void OnAutoCheckUpdatesToggled(object sender, RoutedEventArgs args)
    {
        if (!_syncingSettings)
        {
            await RunAsync(() => _viewModel.UpdateSettingsAsync(
                _viewModel.Settings with { AutoCheckForUpdates = AutoCheckUpdatesToggle.IsOn }));
        }
    }

    private async void OnAutoDownloadUpdatesToggled(object sender, RoutedEventArgs args)
    {
        if (!_syncingSettings)
        {
            await RunAsync(() => _viewModel.UpdateSettingsAsync(
                _viewModel.Settings with { AutoDownloadUpdates = AutoDownloadUpdatesToggle.IsOn }));
        }
    }

    private async void OnAutoInstallUpdatesToggled(object sender, RoutedEventArgs args)
    {
        if (!_syncingSettings)
        {
            await RunAsync(() => _viewModel.UpdateSettingsAsync(
                _viewModel.Settings with { AutoInstallUpdates = AutoInstallUpdatesToggle.IsOn }));
        }
    }

    private async void OnUpdateChannelChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_syncingSettings && UpdateChannelCombo.SelectedItem is ComboBoxItem { Tag: string value } &&
            Enum.TryParse<UpdateChannel>(value, out var channel))
        {
            await RunAsync(() => _viewModel.UpdateSettingsAsync(
                _viewModel.Settings with { UpdateChannel = channel }));
        }
    }

    private async void OnCheckForUpdatesClicked(object sender, RoutedEventArgs args) =>
        await RunAsync(() => _viewModel.CheckForUpdatesManuallyAsync());

    private async void OnDownloadUpdateClicked(object sender, RoutedEventArgs args) =>
        await RunAsync(() => _viewModel.DownloadUpdateAsync());

    private async void OnInstallUpdateClicked(object sender, RoutedEventArgs args) =>
        await RunAsync(() => _viewModel.InstallUpdateAsync());

    private async void OnOpenUpdateLocationClicked(object sender, RoutedEventArgs args) =>
        await RunAsync(async () => _ = await _viewModel.OpenUpdateLocationAsync());

    private async void OnViewReleaseNotesClicked(object sender, RoutedEventArgs args) =>
        await RunAsync(async () => _ = await _viewModel.OpenUpdateReleaseNotesAsync());

    private async void OnCopyDragCompatibilityReportClicked(object sender, RoutedEventArgs args) =>
        await RunAsync(() => { _viewModel.CopyDragCompatibilityReport(); return Task.CompletedTask; });

    private async void OnClipboardLimitsChanged(object sender, double valueChanged)
    {
        if (_syncingSettings ||
            double.IsNaN(MaxImageMegabytesNumber.Value) ||
            double.IsNaN(MaxImageMegapixelsNumber.Value) ||
            double.IsNaN(MaxClipboardFileMegabytesNumber.Value) ||
            double.IsNaN(MaxClipboardFileTotalMegabytesNumber.Value) ||
            double.IsNaN(MaxClipboardFileItemsNumber.Value))
        {
            return;
        }

        var singleFileMegabytes = (long)Math.Round(MaxClipboardFileMegabytesNumber.Value);
        var totalFileMegabytes = (long)Math.Round(MaxClipboardFileTotalMegabytesNumber.Value);
        if (totalFileMegabytes < singleFileMegabytes)
        {
            await ShowMessageAsync(_strings.Get("ClipboardLimitInvalidTitle"), _strings.Get("ClipboardLimitInvalidContent"));
            SyncSettingsControls();
            return;
        }

        var imageBytes = checked((long)Math.Round(MaxImageMegabytesNumber.Value * 1024 * 1024));
        var pixels = checked((long)Math.Round(MaxImageMegapixelsNumber.Value * 1_000_000));
        var items = (int)Math.Round(MaxClipboardFileItemsNumber.Value);
        if (sender is not DropSpace.App.Views.Settings.SettingsValueSlider control) return;
        var name = control.Name;
        _settingsEditor.QueueEdit("ImportLimits:" + name, settings => name switch
        {
            "MaxImageMegabytesNumber" => settings with { MaxImageBytes = imageBytes },
            "MaxImageMegapixelsNumber" => settings with { MaxImagePixels = pixels },
            "MaxClipboardFileMegabytesNumber" => settings with { MaxClipboardFileBytes = checked(singleFileMegabytes * 1024 * 1024) },
            "MaxClipboardFileTotalMegabytesNumber" => settings with { MaxClipboardFileTotalBytes = checked(totalFileMegabytes * 1024 * 1024) },
            "MaxClipboardFileItemsNumber" => settings with { MaxClipboardFileItems = items },
            _ => settings,
        });
    }

    private async void OnRetentionChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_syncingSettings || double.IsNaN(RetentionDaysNumber.Value) || double.IsNaN(RetentionCountNumber.Value))
        {
            return;
        }

        var days = (int)Math.Round(RetentionDaysNumber.Value);
        var count = (int)Math.Round(RetentionCountNumber.Value);
        if (days is >= 1 and <= 3650 && count is >= 10 and <= 100_000)
        {
            await RunAsync(() => _viewModel.UpdateSettingsAsync(
                _viewModel.Settings with { RetentionDays = days, RetentionItemCount = count }));
        }
    }

    private async void OnThemeChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_syncingSettings && ThemeCombo.SelectedItem is ComboBoxItem { Tag: string value } &&
            Enum.TryParse<ThemePreference>(value, out var theme))
        {
            await RunAsync(() => _viewModel.UpdateSettingsAsync(_viewModel.Settings with { Theme = theme }));
        }
    }

    private async void OnLanguageChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_syncingSettings && LanguageCombo.SelectedItem is ComboBoxItem { Tag: string value } &&
            Enum.TryParse<AppLanguagePreference>(value, out var language))
        {
            await RunAsync(() => _viewModel.UpdateSettingsAsync(
                _viewModel.Settings with { Language = language }));
        }
    }

    private async void OnCloseBehaviorChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_syncingSettings && CloseBehaviorCombo.SelectedItem is ComboBoxItem { Tag: string value } &&
            Enum.TryParse<CloseBehavior>(value, out var closeBehavior))
        {
            await RunAsync(() => _viewModel.UpdateSettingsAsync(
                _viewModel.Settings with { CloseBehavior = closeBehavior }));
        }
    }

    private async void OnOverlayMotionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_syncingSettings && OverlayMotionCombo.SelectedItem is ComboBoxItem { Tag: string value } &&
            Enum.TryParse<OverlayMotionPreference>(value, out var motion))
        {
            await RunAsync(() => _viewModel.UpdateSettingsAsync(
                _viewModel.Settings with { OverlayMotion = motion }));
        }
    }

    private async void OnOverlayMonitorChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_syncingSettings && OverlayMonitorCombo.SelectedItem is ComboBoxItem { Tag: string value } &&
            Enum.TryParse<OverlayMonitorPreference>(value, out var monitor))
        {
            await RunAsync(() => _viewModel.UpdateSettingsAsync(
                _viewModel.Settings with { OverlayMonitor = monitor }));
        }
    }

    private async void OnFileDragWakeModeChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_syncingSettings && FileDragWakeModeCombo.SelectedItem is ComboBoxItem { Tag: string value } &&
            Enum.TryParse<FileDragWakeMode>(value, out var mode))
        {
            await RunAsync(() => _viewModel.UpdateSettingsAsync(
                _viewModel.Settings with { FileDragWakeMode = mode }));
        }
    }

    private async void OnFloatingVerticalToggled(object sender, RoutedEventArgs args)
    {
        if (_syncingSettings || !FloatingVerticalToggle.IsEnabled) return;
        var enabled = FloatingVerticalToggle.IsOn;
        await _settingsEditor.UpdateAsync(s => s with
        {
            IslandAppearance = s.IslandAppearance with { FloatingVertical = enabled && !s.IslandAppearance.TaskbarLeft },
        });
    }

    private async void OnVerticalTaskbarLyricsToggled(object sender, RoutedEventArgs args)
    {
        if (_syncingSettings) return;
        var enabled = VerticalTaskbarLyricsToggle.IsOn;
        await _settingsEditor.UpdateAsync(s => s with { IslandAppearance = s.IslandAppearance with { ShowVerticalTaskbarLyrics = enabled } });
    }

    private async void OnTaskbarCenterToggled(object sender, RoutedEventArgs args)
    {
        if (_syncingSettings) return;
        var center = TaskbarCenterToggle.IsOn;
        await _settingsEditor.UpdateAsync(s => s with { IslandAppearance = s.IslandAppearance with { CenterOnLeftAlignedTaskbar = center } });
    }

    private async void OnIslandTaskbarLeftToggled(object sender, RoutedEventArgs args)
    {
        if (_syncingSettings) return;
        var docked = IslandTaskbarLeftToggle.IsOn;
        await _settingsEditor.UpdateAsync(settings => settings with
        {
            IslandAppearance = settings.IslandAppearance with
            {
                TaskbarLeft = docked, FloatingVertical = !docked && settings.IslandAppearance.FloatingVertical,
            },
        });
    }

    private async void OnOverlayPlacementModeChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_syncingSettings && OverlayPlacementModeCombo.SelectedItem is ComboBoxItem { Tag: string value } &&
            OverlayPlacementMonitorCombo.SelectedValue is string monitorId &&
            Enum.TryParse<OverlayPlacementMode>(value, out var mode))
        {
            if (mode == OverlayPlacementMode.Custom && !_viewModel.CanPersistOverlayPlacement(monitorId))
            {
                SyncPlacementCoordinates();
                return;
            }
            await RunAsync(() => _viewModel.SetOverlayPlacementModeAsync(monitorId, mode));
        }
    }

    private void OnOverlayPlacementMonitorChanged(object sender, SelectionChangedEventArgs args) =>
        SyncPlacementCoordinates();

    private async void OnApplyIslandPlacementClicked(object sender, RoutedEventArgs args)
    {
        if (OverlayPlacementMonitorCombo.SelectedValue is string monitorId &&
            _viewModel.CanPersistOverlayPlacement(monitorId) &&
            !double.IsNaN(OverlayPlacementXNumber.Value) &&
            !double.IsNaN(OverlayPlacementYNumber.Value))
        {
            await RunAsync(() => _viewModel.SetCustomOverlayPlacementAsync(
                monitorId,
                OverlayPlacementXNumber.Value,
                OverlayPlacementYNumber.Value));
        }
    }

    private async void OnResetIslandPlacementClicked(object sender, RoutedEventArgs args)
    {
        if (OverlayPlacementMonitorCombo.SelectedValue is string monitorId)
        {
            await RunAsync(() => _viewModel.ResetOverlayPlacementAsync(monitorId));
            SyncPlacementCoordinates();
        }
    }

    private void OnAdjustIslandPlacementClicked(object sender, RoutedEventArgs args)
    {
        if (OverlayPlacementMonitorCombo.SelectedValue is string monitorId &&
            _viewModel.CanPersistOverlayPlacement(monitorId))
        {
            _viewModel.RequestOverlayPlacementEdit(monitorId);
        }
    }

    private void OnPlacementNumberKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Escape)
        {
            SyncPlacementCoordinates();
            Focus(FocusState.Programmatic);
            args.Handled = true;
            return;
        }
        if (args.Key == VirtualKey.Enter)
        {
            if (Settings.SettingsEditBehavior.IsComposing(XamlRoot)) return;
            if (!CommitPlacementNumber(OverlayPlacementXNumber) || !CommitPlacementNumber(OverlayPlacementYNumber)) return;
            Focus(FocusState.Programmatic);
            OnApplyIslandPlacementClicked(sender, args);
            args.Handled = true;
            return;
        }
        var shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
            .HasFlag(CoreVirtualKeyStates.Down);
        if (shift && sender is NumberBox box && args.Key is VirtualKey.Up or VirtualKey.Down or VirtualKey.Left or VirtualKey.Right)
        {
            var direction = args.Key is VirtualKey.Up or VirtualKey.Right ? 1 : -1;
            box.Value = (double.IsNaN(box.Value) ? 0 : box.Value) + direction * 10;
            args.Handled = true;
        }
    }

    private bool CommitPlacementNumber(NumberBox box)
    {
        if (!double.TryParse(box.Text, System.Globalization.NumberStyles.Float, _strings.Culture, out var value) ||
            !double.IsFinite(value) || value < box.Minimum || value > box.Maximum) return false;
        box.Value = value; return true;
    }

    private async void OnSmartDragExclusionsTextChanged(object sender, TextChangedEventArgs args)
    {
        if (_syncingSettings)
        {
            return;
        }
        var exclusions = SmartDragExclusionsText.Text
            .Split([',', ';', '\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(value => Path.GetFileNameWithoutExtension(value) ?? string.Empty)
            .Where(value => value.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        await RunAsync(() => _viewModel.UpdateSettingsAsync(
            _viewModel.Settings with { SmartDragExcludedProcesses = exclusions }));
    }

    private async void OnClearLastHourClicked(object sender, RoutedEventArgs args) => await ConfirmClearAsync(ClearRange.LastHour);

    private async void OnClearTodayClicked(object sender, RoutedEventArgs args) => await ConfirmClearAsync(ClearRange.Today);

    private async void OnClearAllClicked(object sender, RoutedEventArgs args) => await ConfirmClearAsync(ClearRange.All);

    private async void OnSpaceAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        await SelectSectionAsync("Space");
    }

    private async void OnClipboardAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        await SelectSectionAsync("Clipboard");
    }

    private async void OnPinnedAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        await SelectSectionAsync("Pinned");
    }

    private async void OnSearchAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (!IsModulePageVisible && _viewModel.IsSettingsVisible)
        {
            SettingsFind.Focus(FocusState.Keyboard);
            return;
        }
        var ownerToken = _dialogLifetime.Token;
        NavigationOwnership? ownership = new NavigationOwnership(
            Volatile.Read(ref _navigationRevision), _viewModel.NavigationRevision);
        if (IsModulePageVisible || !_viewModel.IsCollectionVisible)
        {
            var section = _viewModel.IsCollectionVisible ? _viewModel.CurrentSection : "Space";
            ownership = await SelectSectionAsync(section);
        }

        // A newer request from any surface owns focus, even if it returns to this section.
        if (ownership is { } current && OwnsNavigation(current, ownerToken) &&
            !IsModulePageVisible && _viewModel.IsCollectionVisible)
            SearchBox.Focus(FocusState.Keyboard);
    }

    private async void OnSettingsAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        await SelectSectionAsync("Settings");
    }

    private async void OnUndoAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        // Editing a query or a settings field must not consume the workspace undo slot.
        if (sender.Key == VirtualKey.Z && sender.Modifiers == VirtualKeyModifiers.Control &&
            FocusManager.GetFocusedElement(XamlRoot) is TextBox or RichEditBox or PasswordBox or AutoSuggestBox) return;
        args.Handled = true;
        await RunAsync(() => _viewModel.UndoAsync());
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => OnViewModelPropertyChanged(sender, args));
            return;
        }
        // NativeSettingsEditor forwards settings changes, including rollbacks.
        // Do not rebuild these controls again for the underlying notification.
        if (args.PropertyName == nameof(MainViewModel.CurrentSection))
        {
            _itemMenu?.Hide();
            RetireModulePage();
            SyncNavigationSelection();
            UpdateSectionChrome();
        }
        else if (args.PropertyName is nameof(MainViewModel.IsEmpty) or nameof(MainViewModel.IsBusy) or nameof(MainViewModel.SearchText) ||
            _viewModel.IsEmpty && _viewModel.CurrentSection == "Clipboard" &&
            args.PropertyName is nameof(MainViewModel.IsClipboardPaused) or nameof(MainViewModel.ClipboardStatusText))
        {
            UpdateEmptyState();
        }
    }

    private void SyncNavigationSelection()
    {
        _syncingNavigation = true;
        try
        {
            Navigation.SelectedItem = _selectedModuleKey is { } key && _moduleNavigation.TryGetValue(key, out var module)
                ? module.Item : GetNavigationItem(_viewModel.CurrentSection);
        }
        finally
        {
            _syncingNavigation = false;
        }
    }

    private void EnsureQuickActionsSettings()
    {
        if (_quickActionIds.Length != 0)
        {
            return;
        }

        QuickActionsSettingsPanel.Children.Clear();
        QuickActionsSettingsPanel.Children.Add(new TextBlock
        {
            Text = _strings.Get("QuickActionsSection"),
            FontSize = 16,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        });
        QuickActionsSettingsPanel.Children.Add(new TextBlock
        {
            Text = _strings.Get("QuickActionsDescription"),
            Style = (Style)Application.Current.Resources["DropSpaceSecondaryTextStyle"],
            TextWrapping = TextWrapping.Wrap,
        });

        // The registry order is fixed for this page. Share labels across
        // all twelve pickers and let each native ComboBox realize its own
        // containers. Map by ID and index, never by the translated label.
        var actions = _actions.Actions;
        var labels = new string[actions.Count + 1];
        labels[0] = _strings.Get("QuickActionNone");
        var ids = new ItemActionId?[labels.Length];
        for (var i = 0; i < actions.Count; i++)
        {
            var descriptor = actions[i].Descriptor;
            labels[i + 1] = _strings.Get(descriptor.LabelResourceKey);
            ids[i + 1] = descriptor.Id;
        }

        // Measure one multiline sample on first layout. Make room for
        // each picker's padding and chevron before laying out three columns.
        // Choosing a different action must not shift the other hit targets.
        double? inlineWidth = null;
        double MeasureInlineWidth(ComboBox slot)
        {
            var sample = new TextBlock
            {
                FontFamily = slot.FontFamily, FontSize = slot.FontSize,
                Text = string.Join(Environment.NewLine, labels),
            };
            sample.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            var count = QuickActionPreferencePolicy.MaximumPrimaryActions;
            return Math.Max(500, (Math.Ceiling(sample.DesiredSize.Width) + 48) * count + 8 * (count - 1));
        }

        foreach (var profile in Enum.GetValues<QuickActionProfile>())
        {
            var group = new StackPanel { Spacing = 6 };
            var automaticToggle = new ToggleSwitch
            {
                Header = _strings.Get("QuickActionAutomatic"),
                Tag = profile,
            };
            AutomationProperties.SetName(automaticToggle, GetQuickActionProfileLabel(profile) + " · " + _strings.Get("QuickActionAutomatic"));
            automaticToggle.Toggled += OnQuickActionAutomaticToggled;
            group.Children.Add(automaticToggle);

            var slotsGrid = new Grid { ColumnSpacing = 8 };
            var slots = new ComboBox[QuickActionPreferencePolicy.MaximumPrimaryActions];
            for (var index = 0; index < slots.Length; index++)
            {
                slotsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var slot = new ComboBox
                {
                    Header = _strings.Format("QuickActionSlot", index + 1),
                    Tag = new QuickActionSlotContext(profile, index),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    ItemsSource = labels,
                };

                slot.SelectionChanged += OnQuickActionSlotChanged;
                Grid.SetColumn(slot, index);
                slotsGrid.Children.Add(slot);
                slots[index] = slot;
            }

            slotsGrid.SizeChanged += (_, e) =>
            {
                if (e.NewSize.Width <= 0) return;
                var stacked = e.NewSize.Width < (inlineWidth ??= MeasureInlineWidth(slots[0]));
                if (stacked == (slotsGrid.RowDefinitions.Count > 0)) return;
                slotsGrid.RowDefinitions.Clear();
                slotsGrid.RowSpacing = 6;
                for (var i = 0; i < slots.Length; i++)
                {
                    if (stacked) slotsGrid.RowDefinitions.Add(new() { Height = GridLength.Auto });
                    Grid.SetColumn(slots[i], stacked ? 0 : i);
                    Grid.SetColumnSpan(slots[i], stacked ? slots.Length : 1);
                    Grid.SetRow(slots[i], stacked ? i : 0);
                }
            };
            group.Children.Add(slotsGrid);
            var resetButton = new Button
            {
                Content = _strings.Get("ResetQuickActions"),
                Tag = profile,
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            resetButton.Click += OnResetQuickActionsClicked;
            group.Children.Add(resetButton);
            QuickActionsSettingsPanel.Children.Add(Settings.SettingsLayout.Details(GetQuickActionProfileLabel(profile), group));
            _quickActionControls[profile] = new QuickActionSettingsControls(automaticToggle, slots);
        }

        var resetAllButton = new Button
        {
            Content = _strings.Get("ResetAllQuickActions"),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        resetAllButton.Click += OnResetAllQuickActionsClicked;
        QuickActionsSettingsPanel.Children.Add(resetAllButton);
        _quickActionIds = ids;
    }

    private async void OnQuickActionAutomaticToggled(object sender, RoutedEventArgs args)
    {
        if (!_syncingSettings)
        {
            await SaveQuickActionSettingsAsync();
        }
    }

    private async void OnQuickActionSlotChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_syncingSettings || sender is not ComboBox changed ||
            changed.Tag is not QuickActionSlotContext context)
        {
            return;
        }

        var selected = GetSelectedQuickAction(changed);
        var controls = _quickActionControls[context.Profile];
        if (selected is { } selectedId && controls.Slots.Any(slot => !ReferenceEquals(slot, changed) && GetSelectedQuickAction(slot) == selectedId))
        {
            _syncingSettings = true;
            try
            {
                SelectQuickAction(changed, null);
            }
            finally
            {
                _syncingSettings = false;
            }

            return;
        }

        await SaveQuickActionSettingsAsync();
    }

    private async Task SaveQuickActionSettingsAsync()
    {
        await RunAsync(async () =>
        {
            var preferences = QuickActionPreferencePolicy.CreateAutomaticPreferences();
            foreach (var (profile, controls) in _quickActionControls)
            {
                if (controls.AutomaticToggle.IsOn)
                {
                    continue;
                }

                var slots = controls.Slots.Select(GetSelectedQuickAction).ToArray();
                preferences[profile] = new QuickActionPreference(false, slots[0], slots[1], slots[2]);
            }

            try
            {
                await _viewModel.UpdateSettingsAsync(_viewModel.Settings with
                {
                    QuickActionPreferences = preferences,
                });
            }
            catch
            {
                SyncSettingsControls();
                throw;
            }
        });
    }

    private async void OnResetQuickActionsClicked(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement { Tag: QuickActionProfile profile })
        {
            return;
        }

        await ApplySettingChangeAsync(settings => settings with
        {
            QuickActionPreferences = new QuickActionPreferenceCollection(
                settings.QuickActionPreferences)
            {
                [profile] = QuickActionPreference.Automatic,
            },
        });
    }

    private async void OnResetAllQuickActionsClicked(object sender, RoutedEventArgs args)
    {
        await ApplySettingChangeAsync(settings => settings with
        {
            QuickActionPreferences = QuickActionPreferencePolicy.CreateAutomaticPreferences(),
        });
    }

    private void SyncQuickActionsSettings()
    {
        EnsureQuickActionsSettings();
        foreach (var (profile, controls) in _quickActionControls)
        {
            var preference = _viewModel.Settings.QuickActionPreferences.TryGetValue(profile, out var configured)
                ? configured
                : QuickActionPreference.Automatic;
            controls.AutomaticToggle.IsOn = preference.IsAutomatic;
            var slots = preference.Slots;
            for (var index = 0; index < controls.Slots.Length; index++)
            {
                SelectQuickAction(controls.Slots[index], slots[index]);
                controls.Slots[index].IsEnabled = !preference.IsAutomatic;
            }
        }
    }

    private ItemActionId? GetSelectedQuickAction(ComboBox comboBox)
    {
        var index = comboBox.SelectedIndex;
        return (uint)index < (uint)_quickActionIds.Length ? _quickActionIds[index] : null;
    }

    private void SelectQuickAction(ComboBox comboBox, ItemActionId? action)
    {
        var index = Array.IndexOf(_quickActionIds, action);
        if (comboBox.SelectedIndex != index) comboBox.SelectedIndex = index;
    }

    private string GetQuickActionProfileLabel(QuickActionProfile profile) => profile switch
    {
        QuickActionProfile.File => _strings.Get("QuickActionFiles"),
        QuickActionProfile.Image => _strings.Get("QuickActionImages"),
        QuickActionProfile.Text => _strings.Get("QuickActionText"),
        QuickActionProfile.Url => _strings.Get("QuickActionUrls"),
        _ => profile.ToString(),
    };

    private NavigationViewItem GetNavigationItem(string section) => section switch
    {
        "Clipboard" => ClipboardNavigationItem,
        "Pinned" => PinnedNavigationItem,
        "Settings" => SettingsNavigationItem,
        "Music" => MusicNavigationItem,
        _ => SpaceNavigationItem,
    };

    private void OnSettingsEditorPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => OnSettingsEditorPropertyChanged(sender, args)); return;
        }
        if (args.PropertyName == nameof(NativeSettingsEditor.Settings)) SyncSettingsControls();
    }

    private void SyncSettingsControls()
    {
        _syncingSettings = true;
        try
        {
            PauseToggle.IsOn = _viewModel.IsClipboardPaused;
            CaptureImagesToggle.IsOn = _viewModel.CaptureImages;
            CaptureFilesToggle.IsOn = _viewModel.CaptureFiles;
            CaptureFoldersToggle.IsOn = _viewModel.CaptureFolders;
            SyncSettingsNavigation(_settingsEditor.Settings);
            SyncFileTransferVisibility();
            DeviceHandoffToggle.IsOn = _viewModel.EnableDeviceHandoff;
            CrossDeviceClipboardToggle.IsOn = _viewModel.EnableCrossDeviceClipboard;
            NearbySharingToggle.IsOn = _viewModel.EnableNearbySharing;
            InternetSharingToggle.IsOn = _viewModel.EnableInternetSharing;
            SelectComboItem(DefaultClipboardSyncModeCombo, _viewModel.DefaultClipboardSyncMode.ToString());
            StartWithWindowsToggle.IsOn = _viewModel.StartWithWindows;
            AutoCheckUpdatesToggle.IsOn = _viewModel.AutoCheckForUpdates;
            AutoDownloadUpdatesToggle.IsOn = _viewModel.AutoDownloadUpdates;
            AutoInstallUpdatesToggle.IsOn = _viewModel.AutoInstallUpdates;
            if (!MaxImageMegabytesNumber.IsInteracting && !_settingsEditor.HasPendingEdit("ImportLimits:MaxImageMegabytesNumber")) MaxImageMegabytesNumber.Value = _viewModel.MaxImageMegabytes;
            if (!MaxImageMegapixelsNumber.IsInteracting && !_settingsEditor.HasPendingEdit("ImportLimits:MaxImageMegapixelsNumber")) MaxImageMegapixelsNumber.Value = _viewModel.MaxImageMegapixels;
            if (!MaxClipboardFileMegabytesNumber.IsInteracting && !_settingsEditor.HasPendingEdit("ImportLimits:MaxClipboardFileMegabytesNumber")) MaxClipboardFileMegabytesNumber.Value = _viewModel.MaxClipboardFileMegabytes;
            if (!MaxClipboardFileTotalMegabytesNumber.IsInteracting && !_settingsEditor.HasPendingEdit("ImportLimits:MaxClipboardFileTotalMegabytesNumber")) MaxClipboardFileTotalMegabytesNumber.Value = _viewModel.MaxClipboardFileTotalMegabytes;
            if (!MaxClipboardFileItemsNumber.IsInteracting && !_settingsEditor.HasPendingEdit("ImportLimits:MaxClipboardFileItemsNumber")) MaxClipboardFileItemsNumber.Value = _viewModel.MaxClipboardFileItems;
            RetentionDaysNumber.Value = _viewModel.RetentionDays;
            RetentionCountNumber.Value = _viewModel.RetentionItemCount;
            SelectComboItem(ThemeCombo, _viewModel.Theme.ToString());
            SelectComboItem(LanguageCombo, _viewModel.Language.ToString());
            SelectComboItem(CloseBehaviorCombo, _viewModel.CloseBehavior.ToString());
            SelectComboItem(OverlayMotionCombo, _viewModel.OverlayMotion.ToString());
            var taskbarLeft = _viewModel.Settings.IslandAppearance.TaskbarLeft;
            var supportsTaskbarLeft = WindowsCompatibilityPolicy.IsWindows11OrLater(_capabilities.Snapshot.OperatingSystem.Build);
            FloatingVerticalToggle.IsEnabled = !taskbarLeft;
            FloatingVerticalToggle.IsOn = !taskbarLeft && _viewModel.Settings.IslandAppearance.FloatingVertical;
            FloatingVerticalLabel.Style = taskbarLeft
                ? (Style)Application.Current.Resources["DropSpaceDisabledTextStyle"] : null;
            VerticalTaskbarLyricsToggle.IsOn = _viewModel.Settings.IslandAppearance.ShowVerticalTaskbarLyrics;
            VerticalTaskbarLyricsRow.Visibility = supportsTaskbarLeft && taskbarLeft ? Visibility.Visible : Visibility.Collapsed;
            TaskbarCenterToggle.IsOn = _viewModel.Settings.IslandAppearance.CenterOnLeftAlignedTaskbar;
            TaskbarCenterRow.Visibility = supportsTaskbarLeft && taskbarLeft ? Visibility.Visible : Visibility.Collapsed;
            IslandTaskbarLeftToggle.IsOn = taskbarLeft;
            IslandTaskbarLeftToggle.IsEnabled = supportsTaskbarLeft || taskbarLeft;
            FloatingPlacementControls.Visibility = supportsTaskbarLeft && taskbarLeft ? Visibility.Collapsed : Visibility.Visible;
            SelectComboItem(OverlayMonitorCombo, _viewModel.OverlayMonitor.ToString());
            SelectComboItem(FileDragWakeModeCombo, _viewModel.FileDragWakeMode.ToString());
            IReadOnlyList<OverlayMonitorChoice> availableOverlayMonitors;
            try
            {
                availableOverlayMonitors = _viewModel.AvailableOverlayMonitors;
            }
            catch (InvalidOperationException exception) when (
                exception.Message.Contains("active display", StringComparison.OrdinalIgnoreCase))
            {
                // Display enumeration can briefly return no monitors during a headless or display
                // reconnecting session. Keep the settings page usable; the overlay service will
                // retry on its next topology refresh.
                availableOverlayMonitors = Array.Empty<OverlayMonitorChoice>();
            }

            if (OverlayPlacementMonitorCombo.ItemsSource is not IReadOnlyList<OverlayMonitorChoice> previous ||
                !previous.SequenceEqual(availableOverlayMonitors))
            {
                var selected = OverlayPlacementMonitorCombo.SelectedValue as string;
                OverlayPlacementMonitorCombo.ItemsSource = availableOverlayMonitors;
                OverlayPlacementMonitorCombo.SelectedItem =
                    availableOverlayMonitors.FirstOrDefault(choice => choice.Id == selected) ??
                    availableOverlayMonitors.FirstOrDefault();
            }
            RefreshKeyboardShortcuts();
            if (SmartDragExclusionsText.FocusState == FocusState.Unfocused) SmartDragExclusionsText.Text = _viewModel.SmartDragExcludedProcessesText;
            SyncQuickActionsSettings();
            SyncPlacementCoordinates();
            SelectComboItem(UpdateChannelCombo, _viewModel.UpdateChannel.ToString());
            UpdateDeviceStatus();
        }
        finally
        {
            _syncingSettings = false;
        }
    }

    private void SyncPlacementCoordinates()
    {
        if (OverlayPlacementMonitorCombo.SelectedItem is not OverlayMonitorChoice choice) return;
        var placement = _viewModel.GetOverlayPlacement(choice.Monitor);
        var canPersist = choice.Monitor.IsPersistent;
        SelectComboItem(OverlayPlacementModeCombo, placement.Mode.ToString());
        OverlayPlacementCustomItem.IsEnabled = canPersist;
        OverlayPlacementXNumber.Value = placement.X;
        OverlayPlacementYNumber.Value = placement.Y;
        OverlayPlacementXNumber.IsEnabled = canPersist;
        OverlayPlacementYNumber.IsEnabled = canPersist;
        AdjustIslandPlacementButton.IsEnabled = canPersist;
        ApplyIslandPlacementButton.IsEnabled = canPersist;
        OverlayPlacementPersistenceWarningText.Visibility = canPersist
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void UpdateSectionChrome()
    {
        UpdatePresentationActivity();
        var section = _viewModel.CurrentSection;
        var settings = section == "Settings";
        HeaderDescription.Visibility = settings || section == "Music" ? Visibility.Collapsed : Visibility.Visible;
        HeaderActions.Visibility = settings ? Visibility.Collapsed : Visibility.Visible;
        HeaderText.Visibility = settings ? Visibility.Collapsed : Visibility.Visible;
        SettingsHeader.Visibility = settings ? Visibility.Visible : Visibility.Collapsed;
        if (!settings)
        {
            var hint = _strings.Get(section switch
            {
                "Clipboard" => "ClipboardPrivacySection.Text",
                "Music" => "MusicPreferences",
                _ => "QuickActionsSection",
            });
            AutomationProperties.SetName(SectionPreferences, hint);
            ToolTipService.SetToolTip(SectionPreferences, hint);
        }
        AddButton.Visibility = section == "Space" ? Visibility.Visible : Visibility.Collapsed;
        SearchBox.Visibility = section is "Settings" or "Music" ? Visibility.Collapsed : Visibility.Visible;
        ClipboardStatusText.Visibility = section == "Clipboard" ? Visibility.Visible : Visibility.Collapsed;
        UpdateEmptyState();
    }

    private void UpdateEmptyState()
    {
        if (!_viewModel.HasCurrentEmptyProjection)
        {
            if (EmptyPanel.Visibility != Visibility.Collapsed) EmptyPanel.Visibility = Visibility.Collapsed;
            return;
        }
        var filtered = !string.IsNullOrWhiteSpace(_viewModel.SearchText);
        EmptyDescription.Visibility = filtered ? Visibility.Collapsed : Visibility.Visible;
        switch (_viewModel.CurrentSection)
        {
            case var _ when filtered:
                EmptySymbol.SymbolKey = "magnifyingglass";
                EmptyTitle.Text = _strings.Get("SearchNoMatches");
                EmptyDescription.Text = string.Empty;
                break;
            case "Clipboard":
                EmptySymbol.SymbolKey = "clipboard";
                EmptyTitle.Text = _strings.Get("EmptyClipboardTitle");
                EmptyDescription.Text = _viewModel.ClipboardEmptyMessage(compact: false);
                break;
            case "Pinned":
                EmptySymbol.SymbolKey = "pin";
                EmptyTitle.Text = _strings.Get("EmptyPinnedTitle");
                EmptyDescription.Text = _strings.Get("EmptyPinnedDescription");
                break;
            default:
                EmptySymbol.SymbolKey = "tray";
                EmptyTitle.Text = _strings.Get("EmptySpaceTitle");
                EmptyDescription.Text = _strings.Get("EmptySpaceDescription");
                break;
        }
        EmptyPanel.Visibility = Visibility.Visible;
    }

    private void UpdateDeviceStatus()
    {
        if (!_viewModel.EnableDeviceHandoff)
        {
            DeviceStatusText.Text = _strings.Get("DevicesDisabledContent");
        }
        else if (_deviceHandoff.UnavailableReason is { Length: > 0 } reason)
        {
            DeviceStatusText.Text = _strings.Format("DeviceServiceUnavailable", reason);
        }
        else if (_deviceHandoff.FirewallStatus is { } firewall)
        {
            DeviceStatusText.Text = firewall.CanReceive
                ? _strings.Get("DeviceServiceReady")
                : _strings.Format("DeviceServiceBlocked", firewall.Reason ?? string.Empty);
        }
        else
        {
            DeviceStatusText.Text = _strings.Get("DeviceServiceStarting");
        }
    }

    private void SetDropHint(DragEventArgs args, bool entering)
    {
        var acceptedPreview = !entering && DropHint.Visibility == Visibility.Visible &&
            (args.AllowedOperations & DataPackageOperation.Copy) != 0;
        var acceptsItems = acceptedPreview || args.DataView.Contains(StandardDataFormats.StorageItems) ||
                           args.DataView.Contains(StandardDataFormats.Text) ||
                           args.DataView.Contains(StandardDataFormats.WebLink);
        args.AcceptedOperation = acceptsItems ? DataPackageOperation.Copy : DataPackageOperation.None;
        var visibility = acceptsItems ? Visibility.Visible : Visibility.Collapsed;
        if (DropHint.Visibility != visibility) DropHint.Visibility = visibility;
        if (acceptsItems)
        {
            args.DragUIOverride.Caption = _strings.Get("DragCaptionAddToDropSpace");
            args.DragUIOverride.IsCaptionVisible = true;
        }
    }

    private static ItemCardViewModel? GetCard(object sender) => sender switch
    {
        FrameworkElement { Tag: ItemCardViewModel card } => card,
        FrameworkElement { DataContext: ItemCardViewModel card } => card,
        _ => null,
    };

    private ItemSelectionSnapshot ResolveActionSelection(ItemCardViewModel clickedCard)
    {
        ArgumentNullException.ThrowIfNull(clickedCard);
        return _viewModel.ResolveActionSelection(
            clickedCard,
            ItemsList.SelectedItems.OfType<ItemCardViewModel>());
    }

    private bool IsActionableItem(ItemCardViewModel card) =>
        !IsModulePageVisible && _viewModel.IsCurrentVisibleItem(card);

    private void OnItemsSelectionChanged(object sender, SelectionChangedEventArgs args) =>
        PruneHiddenItemSelection();

    private void OnBatchVisibilityChanged(object? sender, EventArgs args)
    {
        if (_menuCard is not null && !IsActionableItem(_menuCard)) _itemMenu?.Hide();
        PruneHiddenItemSelection();
    }

    private void PruneHiddenItemSelection()
    {
        if (_pruningItemSelection) return;
        _pruningItemSelection = true;
        try
        {
            foreach (var card in ItemsList.SelectedItems.OfType<ItemCardViewModel>()
                         .Where(card => !IsActionableItem(card)).ToArray())
                ItemsList.SelectedItems.Remove(card);
        }
        finally { _pruningItemSelection = false; }
    }

    private sealed record QuickActionSlotContext(QuickActionProfile Profile, int Index);

    private sealed record QuickActionSettingsControls(
        ToggleSwitch AutomaticToggle,
        ComboBox[] Slots);

    private static void SelectComboItem(ComboBox comboBox, string tag)
    {
        comboBox.SelectedItem = comboBox.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(item => string.Equals(item.Tag as string, tag, StringComparison.Ordinal));
    }

    private async Task<ContentDialogResult> ShowOwnedDialogAsync(ContentDialog dialog, CancellationToken token = default)
    {
        using var owner = CancellationTokenSource.CreateLinkedTokenSource(token, _dialogLifetime.Token);
        return await ContentDialogLifetime.ShowAsync(dialog, owner.Token);
    }

    private async Task<bool> ShowConfirmationAsync(string title, string content, string primaryText)
    {
        await _dialogGate.WaitAsync(_dialogLifetime.Token);
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = title,
                Content = content,
                PrimaryButtonText = primaryText,
                CloseButtonText = _strings.Get("CommonCancel"),
                DefaultButton = ContentDialogButton.Close,
            };
            return await ShowOwnedDialogAsync(dialog) == ContentDialogResult.Primary;
        }
        finally
        {
            _dialogGate.Release();
        }
    }

    private async Task ShowMessageAsync(string title, string content, Func<bool>? canPresent = null)
    {
        var entered = false;
        try
        {
            await _dialogGate.WaitAsync(_dialogLifetime.Token); entered = true;
            // Navigation can retire while another dialog owns the presentation gate.
            if (canPresent is not null && !canPresent()) return;
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = title,
                Content = content,
                CloseButtonText = _strings.Get("CommonAcknowledge"),
            };
            await ShowOwnedDialogAsync(dialog);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { _logger.LogDebug("Error dialog unavailable ({Category}).", error.GetType().Name); }
        finally
        {
            if (entered) _dialogGate.Release();
        }
    }

    private Task ShowActionResultAsync(ItemActionResult result) =>
        _quickActionDialog.ShowResultAsync(result, XamlRoot, _dialogLifetime.Token);

    private async Task ApplySettingChangeAsync(
        Func<AppSettings, AppSettings> update,
        Action? rollback = null)
    {
        await RunAsync(async () =>
        {
            try
            {
                await _viewModel.UpdateSettingsAsync(update(_viewModel.Settings));
            }
            catch
            {
                SyncSettingsControls();
                rollback?.Invoke();
                throw;
            }
        });
    }

    private async Task RunAsync(Func<Task> operation, Func<bool>? canPresentError = null)
    {
        try
        {
            await operation();
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "A main-page operation failed.");
            if (_dialogLifetime.IsCancellationRequested || XamlRoot is null ||
                (canPresentError is not null && !canPresentError())) return;
            if (exception is HandoffSendUnavailableException handoffFailure)
            {
                var (title, content) = handoffFailure.Reason switch
                {
                    HandoffSendUnavailableReason.Disabled => ("DevicesDisabledTitle", "DevicesDisabledContent"),
                    HandoffSendUnavailableReason.Busy => ("TransferUnavailableTitle", "TransferBusyContent"),
                    _ => ("OperationIncompleteTitle", "OperationIncompleteContent"),
                };
                await ShowMessageAsync(_strings.Get(title), _strings.Get(content), canPresentError);
                return;
            }
            if (exception is TransferPreparationLimitException)
            {
                await ShowMessageAsync(_strings.Get("TransferUnavailableTitle"),
                    _strings.Get("TransferPreparationLimitContent"), canPresentError);
                return;
            }
            if (exception is SettingsUpdateException settingsFailure)
            {
                SyncSettingsControls();
                await ShowMessageAsync(_strings.Get("OperationIncompleteTitle"),
                    _strings.Format(settingsFailure.StageResourceKey == "SettingsStageRecovery" ? "SettingsRecoveryFailed" : "SettingsUpdateFailed",
                        _strings.Get(settingsFailure.StageResourceKey), settingsFailure.OperationId), canPresentError);
                return;
            }
            await ShowMessageAsync(
                _strings.Get("OperationIncompleteTitle"),
                _strings.Get("OperationIncompleteContent"), canPresentError);
        }
    }

    public void VerifyLocalizedResources()
    {
        VerifyResourceValue(SpaceNavigationItem.Content, "NavSpace.Content");
        VerifyResourceValue(ClipboardNavigationItem.Content, "NavClipboard.Content");
        VerifyResourceValue(PinnedNavigationItem.Content, "NavPinned.Content");
        VerifyResourceValue(SettingsNavigationItem.Content, "NavSettings.Content");
        VerifyResourceValue(SearchBox.PlaceholderText, "SearchBox.PlaceholderText");
        VerifyResourceValue(AddButton.Content, "AddButton.Content");
        VerifyResourceValue(Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(PauseToggle)?.GetName(), "PauseRecordingTitle.Text");
        VerifyResourceValue(Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(CaptureImagesToggle)?.GetName(), "CaptureImagesTitle.Text");
        VerifyResourceValue(Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(MaxImageMegabytesNumber)?.GetName(), "MaxImageMegabytesLabel.Text");
        VerifyResourceValue(Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(MaxImageMegapixelsNumber)?.GetName(), "MaxImageMegapixelsLabel.Text");
        VerifyResourceValue(Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(CaptureFilesToggle)?.GetName(), "CaptureFilesTitle.Text");
        VerifyResourceValue(Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(CaptureFoldersToggle)?.GetName(), "CaptureFoldersTitle.Text");
        VerifyResourceValue(Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(MaxClipboardFileItemsNumber)?.GetName(), "MaxClipboardFileItemsLabel.Text");
        VerifyResourceValue(Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(MaxClipboardFileMegabytesNumber)?.GetName(), "MaxClipboardFileMegabytesLabel.Text");
        VerifyResourceValue(Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(MaxClipboardFileTotalMegabytesNumber)?.GetName(), "MaxClipboardFileTotalMegabytesLabel.Text");
        VerifyResourceValue(Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(DeviceHandoffToggle)?.GetName(), "DeviceHandoffTitle.Text");
        VerifyResourceValue(Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(CrossDeviceClipboardToggle)?.GetName(), "CrossDeviceClipboardTitle.Text");
        VerifyResourceValue(Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(DefaultClipboardSyncModeCombo)?.GetName(), "DefaultClipboardSyncModeTitle.Text");
        VerifyResourceValue(Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(NearbySharingToggle)?.GetName(), "NearbySharingTitle.Text");
        VerifyResourceValue(Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(InternetSharingToggle)?.GetName(), "InternetSharingTitle.Text");
        VerifyResourceValue(Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(RetentionDaysNumber)?.GetName(), "RetentionDaysLabel.Text");
        VerifyResourceValue(Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(RetentionCountNumber)?.GetName(), "RetentionCountLabel.Text");
        VerifyResourceValue(Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(FileDragWakeModeCombo)?.GetName(), "FileDragWakeModeTitle.Text");
        VerifyResourceValue(Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(StartWithWindowsToggle)?.GetName(), "StartWithWindowsTitle.Text");
        VerifyResourceValue(Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(LanguageCombo)?.GetName(), "LanguageTitle.Text");
        VerifyResourceValue(Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(ThemeCombo)?.GetName(), "ThemeTitle.Text");
        VerifyResourceValue(Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(OverlayMotionCombo)?.GetName(), "MotionTitle.Text");
        VerifyResourceValue(Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(OverlayMonitorCombo)?.GetName(), "MonitorTitle.Text");
        VerifyResourceValue(Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(OverlayPlacementModeCombo)?.GetName(), "IslandPlacementTitle.Text");
        VerifyResourceValue(Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(OverlayPlacementMonitorCombo)?.GetName(), "MonitorTitle.Text");
        VerifyResourceValue(Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(CloseBehaviorCombo)?.GetName(), "CloseBehaviorTitle.Text");
        VerifyResourceValue(Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(AutoCheckUpdatesToggle)?.GetName(), "AutoCheckUpdatesTitle.Text");
        VerifyResourceValue(Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(AutoDownloadUpdatesToggle)?.GetName(), "AutoDownloadUpdatesTitle.Text");
        VerifyResourceValue(Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(AutoInstallUpdatesToggle)?.GetName(), "AutoInstallUpdatesTitle.Text");
        VerifyResourceValue(Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(UpdateChannelCombo)?.GetName(), "UpdateChannelTitle.Text");
    }

    private void VerifyResourceValue(object? actual, string key)
    {
        var expected = _strings.Get(key);
        if (!string.Equals(actual as string, expected, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Localized XAML resource '{key}' did not resolve.");
        }
    }
}
