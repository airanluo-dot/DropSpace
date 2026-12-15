using DropSpace.Core.Models;
using DropSpace.App.Controls;
using Microsoft.UI.Xaml.Automation;
using DropSpace.App.Services;
using DropSpace.App.ViewModels;
using DropSpace.App.Views.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using DropSpace.Core.SystemActivities;
using Microsoft.Extensions.Logging;

namespace DropSpace.App.Views;

public sealed partial class MainPage
{
    private Action? _openDlcSettings;
    private DlcPage? _dlcSettingsPage;
    private DownloadPanel? _downloadSettingsPanel;
    private FeatureModuleInventoryView? _moduleInventory;
    private string _selectedSettingsPage = "General";
    private NavigationView? _settingsNavigation;
    private ComboBox? _materialChoice;
    private readonly List<NavigationViewItem> _settingsPageOrder = [];
    // During a hidden-to-hidden transition both items remain in the menu until selection moves.
    private readonly HashSet<NavigationViewItem> _explicitSettingsItems = [];

    internal async Task<bool> ConfirmAgentOperationAsync(string operation, string details, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _dialogLifetime.Token);
        lifetime.Token.ThrowIfCancellationRequested();
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot ?? throw new InvalidOperationException("The main window is not ready."),
            Title = _strings.Get("AgentConfirmTitle"),
            Content = new ScrollViewer { MaxHeight = 320, Content = new TextBlock
            { Text = operation[..Math.Min(operation.Length, 128)] + "\n\n" + details[..Math.Min(details.Length, 4000)], TextWrapping = TextWrapping.Wrap } },
            PrimaryButtonText = _strings.Get("AgentConfirmAllow"), CloseButtonText = _strings.Get("Cancel"),
            DefaultButton = ContentDialogButton.Close,
        };
        return await ContentDialogLifetime.ShowAsync(dialog, lifetime.Token) == ContentDialogResult.Primary;
    }

    internal async Task RetireSettingsAsync()
    {
        try
        {
            if (_downloadSettingsPanel is { } panel) await panel.SaveDirectoryAsync();
        }
        finally { await _settingsEditor.DisposeAsync(); }
    }

    internal async Task OpenSettingsPageAsync(string key)
    {
        var item = _settingsPageOrder.FirstOrDefault(item => Equals(item.Tag, key))
            ?? throw new ArgumentException("Unknown settings page.", nameof(key));
        var ownerToken = _dialogLifetime.Token;
        var ownership = await SelectSectionAsync("Settings");
        if (ownership is not { } current || !OwnsNavigation(current, ownerToken) ||
            _viewModel.CurrentSection != "Settings" || _settingsNavigation is not { } navigation) return;

        if (!navigation.MenuItems.Contains(item))
        {
            _explicitSettingsItems.Add(item);
            SyncSettingsNavigation(_settingsEditor.Settings);
        }
        navigation.SelectedItem = item;
    }

    private void OpenDlcSettings() => _openDlcSettings?.Invoke();

    private sealed class SettingsNavigationHost : Grid
    {
        private readonly NavigationView _navigation;
        private bool? _docked;

        public SettingsNavigationHost(NavigationView navigation)
        {
            _navigation = navigation;
            Children.Add(navigation);
        }

        protected override Windows.Foundation.Size MeasureOverride(Windows.Foundation.Size availableSize)
        {
            // Configure the pane before the child template measures its content.
            // Loaded and SizeChanged can arrive after the first frame has already
            // displayed a left-aligned page without room for its navigation.
            if (double.IsFinite(availableSize.Width) && availableSize.Width > 0)
            {
                var docked = availableSize.Width >= 712;
                if (_docked != docked)
                {
                    _docked = docked;
                    _navigation.PaneDisplayMode = docked ? NavigationViewPaneDisplayMode.Left : NavigationViewPaneDisplayMode.Top;
                    _navigation.IsPaneOpen = docked;
                    _navigation.OpenPaneLength = docked ? 194 : 320;
                }
            }
            return base.MeasureOverride(availableSize);
        }
    }

    private void BuildSettingsPages(NativeSettingsEditor editor, Services.Dlc.DlcManagerService dlc, NeteaseEnhancementViewModel enhancement)
    {
        var categories = new (string Key, string Label, string Icon)[]
        {
            ("General", "SettingsPageGeneral", "gearshape"),
            ("Clipboard", "PageTitleClipboard", "clipboard"),
            ("Island", "SettingsPageIsland", "disc.grooves"),
            ("Widgets", "SettingsPageWidgets", "calendar.day.timeline.left"),
            ("Actions", "QuickActionsSection", "square.and.pencil"),
            ("Shortcuts", "SettingsPageShortcuts", "curlybraces"),
            ("SystemActivities", "SettingsPageSystemActivities", "bell.fill"),
            ("Downloads", "SettingsPageDownloads", "arrow.down.circle"),
            ("DLC", "SettingsPageDlc", "puzzlepiece.extension"),
            ("Relay", "RelayTitle", "tray.and.arrow.down"),
            ("Devices", "SettingsPageDevices", "network"),
            ("Agents", "AgentConnectionsTitle", "link"),
            ("Updates", "SettingsPageUpdates", "arrow.clockwise"),
            ("About", "SettingsPageAbout", "ellipsis.circle"),
        };
        var groups = categories.ToDictionary(c => c.Key, _ => new StackPanel { Spacing = 12, MaxWidth = 780 });
        SettingsSources.Children.Clear();
        AutomationProperties.SetName(SmartDragExclusionsText, _strings.Get("SmartDragExclusionsTitle.Text"));
        void Section(string page, string heading, StackPanel rows)
        {
            groups[page].Children.Add(SettingsLayout.Heading(_strings.Get(heading)));
            groups[page].Children.Add(SettingsLayout.Card(rows));
        }
        foreach (var panel in new[] { WindowRows, ClipboardRows, ImageRows, FileRows, FileLimitRows,
            RetentionRows, DeviceRows, MotionRows, PlacementRows, DragRows, UpdateRows })
        {
            panel.Spacing = 0;
            foreach (var row in panel.Children.OfType<Grid>()) SettingsLayout.Row(row);
        }
        Section("General", "AppearanceSection.Text", WindowRows);
        var pageVisibility = new SettingsForm(editor, _strings);
        pageVisibility.AddHeading("SettingsNavigation");
        pageVisibility.AddToggle("ShowFileRelaySettingsPage", s => s.ShowFileRelaySettingsPage,
            (s, show) => s with { ShowFileRelaySettingsPage = show },
            isEnabled: s => !s.RecentFiles.HasEnabledDirectories());
        pageVisibility.AddToggle("ShowDeviceSharingSettingsPage", s => s.ShowDeviceSharingSettingsPage,
            (s, show) => s with { ShowDeviceSharingSettingsPage = show },
            isEnabled: s => !s.HasEnabledSharing());
        groups["General"].Children.Add(pageVisibility);
        DataRows.Padding = new(0, 10, 0, 10);
        DataRows.Spacing = 10;
        Section("General", "LocalDataSection.Text", DataRows);
        Section("Clipboard", "ClipboardPrivacySection.Text", ClipboardRows);
        groups["Clipboard"].Children.Add(SettingsLayout.Details(_strings.Get("ImageLimits"), ImageRows));
        groups["Clipboard"].Children.Add(SettingsLayout.Card(FileRows));
        groups["Clipboard"].Children.Add(SettingsLayout.Details(_strings.Get("FileLimits"), FileLimitRows));
        groups["Clipboard"].Children.Add(PrivacyNotes);
        Section("Clipboard", "RetentionSection.Text", RetentionRows);
        Section("Devices", "DevicesSharingSection.Text", DeviceRows);
        groups["Updates"].Children.Add(SettingsLayout.Heading(_strings.Get("UpdatesSection.Text")));
        var updateStatus = UpdateRows.Children[0];
        UpdateRows.Children.RemoveAt(0);
        groups["Updates"].Children.Add(updateStatus);
        groups["Updates"].Children.Add(SettingsLayout.Card(UpdateRows));
        groups["Actions"].Children.Add(QuickActionsSettingsPanel);
        BuildKeyboardShortcutsPage(groups["Shortcuts"]);
        groups["Relay"].Children.Add(new FileRelayPanel(editor, _strings, _windowHandle));
        groups["Agents"].Children.Add(new AgentConnectionsPanel(editor.Agents.Value, editor.AgentSkill, _strings, _viewModel.CopyAgentInvitationAsync));
        var island = new SettingsForm(editor, _strings);
        island.AddHeading("IslandVisibility");
        island.AddChoice("IslandContentPriority", new[]
        {
            (IslandContentPriority.Music, _strings.Get("IslandContentPriorityMusic")),
            (IslandContentPriority.TemporarySpace, _strings.Get("IslandContentPriorityTemporarySpace")),
        }, s => s.IslandContentPriority, (s, v) => s with { IslandContentPriority = v });
        island.AddChoice("IslandIdleDisplay", new[]
        {
            (IslandIdleDisplay.None, _strings.Get("WidgetNone")),
            (IslandIdleDisplay.Logo, _strings.Get("IslandIdleLogo")),
            (IslandIdleDisplay.Time, _strings.Get("IslandIdleTime")),
        }, s => s.IslandAppearance.IdleDisplay,
            (s, v) => s with { IslandAppearance = s.IslandAppearance with { IdleDisplay = v } });
        island.AddToggle("IslandResident", s => s.IslandAppearance.Resident,
            (s, v) => s with { IslandAppearance = s.IslandAppearance with { Resident = v } });
        island.AddToggle("IslandHideWhileMusicWindowVisible",
            s => s.IslandAppearance.HideWhileMusicWindowVisible,
            (s, v) => s with { IslandAppearance = s.IslandAppearance with { HideWhileMusicWindowVisible = v } });
        var forceFullscreen = island.AddToggle("IslandForceShowOverFullscreen",
            s => s.IslandAppearance.ForceShowOverFullscreen,
            (s, v) => s with { IslandAppearance = s.IslandAppearance with { ForceShowOverFullscreen = v } });
        var fullscreenDescription = _strings.Get("IslandForceShowOverFullscreenDescription");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(forceFullscreen, fullscreenDescription);
        island.Rows.Children.Add(new TextBlock
        {
            Text = fullscreenDescription, TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 8), FontSize = 12,
            Style = (Style)Application.Current.Resources["DropSpaceSecondaryTextStyle"],
        });
        island.AddSlider("IslandHideDelay", 0, 10, 1, s => s.IslandAppearance.HideDelayMilliseconds / 1000d,
            (s, v) => s with { IslandAppearance = s.IslandAppearance with { HideDelayMilliseconds = (int)v * 1000 } },
            v => _strings.Format("IslandDelaySeconds", v.ToString("0", _strings.Culture)));
        island.AddHeading("IslandSizing");
        island.AddSlider("IslandCompactScale", 0.5, 2, 0.1, s => s.IslandAppearance.CompactScale,
            (s, v) => s with { IslandAppearance = s.IslandAppearance with { CompactScale = v } }, v => v.ToString("0.0#", _strings.Culture) + "×");
        island.AddSlider("IslandExpandedScale", 0.5, 2, 0.1, s => s.IslandAppearance.ExpandedScale,
            (s, v) => s with { IslandAppearance = s.IslandAppearance with { ExpandedScale = v } }, v => v.ToString("0.0#", _strings.Culture) + "×");
        island.AddToggle("IslandRightHoldMove", s => s.IslandAppearance.RightClickHoldToMove, (s,v) => s with { IslandAppearance = s.IslandAppearance with { RightClickHoldToMove = v } });
        island.Rows.Children.Add(MotionRows);
        groups["Island"].Children.Add(island);
        var material = new SettingsForm(editor, _strings);
        _materialChoice = material.AddChoice("IslandMaterialStyle", new[]
        {
            (IslandMaterialStyle.Acrylic, _strings.Get("IslandMaterialAcrylic")),
            (IslandMaterialStyle.LiquidGlass, _strings.Get("IslandMaterialLiquidGlass")),
        }, s => s.IslandAppearance.MaterialStyle,
            (s, v) => s with { IslandAppearance = s.IslandAppearance with { MaterialStyle = v } });
        var glassSettings = new SettingsForm(editor, _strings);
        glassSettings.AddSlider("IslandGlassBlur", 0, 30, 1, s => s.IslandAppearance.LiquidGlassBlur,
            (s, v) => s with { IslandAppearance = s.IslandAppearance with { LiquidGlassBlur = v } }, v => v.ToString("0", _strings.Culture));
        glassSettings.AddSlider("IslandGlassRefraction", 0, 400, 10, s => s.IslandAppearance.LiquidGlassRefraction,
            (s, v) => s with { IslandAppearance = s.IslandAppearance with { LiquidGlassRefraction = v } }, v => v.ToString("0", _strings.Culture) + "%");
        glassSettings.AddSlider("IslandGlassRefractionWidth", 25, 150, 5, s => s.IslandAppearance.LiquidGlassRefractionWidth / 2,
            (s, v) => s with { IslandAppearance = s.IslandAppearance with { LiquidGlassRefractionWidth = v * 2 } }, v => v.ToString("0", _strings.Culture) + "%");
        glassSettings.AddSlider("IslandGlassDispersion", 0, 100, 5, s => s.IslandAppearance.LiquidGlassDispersion,
            (s, v) => s with { IslandAppearance = s.IslandAppearance with { LiquidGlassDispersion = v } }, v => v.ToString("0", _strings.Culture));
        glassSettings.AddSlider("IslandGlassDarkOverlay", 0, 200, 10, s => s.IslandAppearance.LiquidGlassDarkOverlay,
            (s, v) => s with { IslandAppearance = s.IslandAppearance with { LiquidGlassDarkOverlay = v } }, v => v.ToString("0", _strings.Culture) + "%");
        glassSettings.AddChoice("IslandGlassRefreshRate", new[]
        {
            (IslandGlassRefreshRate.Standard, _strings.Get("IslandGlassRefreshStandard")),
            (IslandGlassRefreshRate.High, _strings.Get("IslandGlassRefreshHigh")),
            (IslandGlassRefreshRate.VeryHigh, _strings.Get("IslandGlassRefreshVeryHigh")),
            (IslandGlassRefreshRate.Ultra, _strings.Get("IslandGlassRefreshUltra")),
        }, s => s.IslandAppearance.LiquidGlassRefreshRate,
            (s, v) => s with { IslandAppearance = s.IslandAppearance with { LiquidGlassRefreshRate = v } });
        material.AddChoice<string>("IslandAppearance", s => s.IslandAppearance.MaterialStyle == IslandMaterialStyle.LiquidGlass
            ? new[] { ("Ink", _strings.Get("IslandGlassBlackGradient")),
                ("InkReversed", _strings.Get("IslandGlassInkReversed")), ("Clear", _strings.Get("IslandAppearanceClearGlass")) }
            : new[]
        {
            ("System", _strings.Get("IslandAppearanceFollow")),
            ("Light", _strings.Get("IslandAppearanceLight")),
            ("Dark", _strings.Get("IslandAppearanceDark")),
        }, s => s.IslandAppearance.MaterialStyle == IslandMaterialStyle.LiquidGlass
            ? s.IslandAppearance.GlassTint.ToString() : s.IslandAppearance.Theme.ToString(),
            (s, v) => s.IslandAppearance.MaterialStyle == IslandMaterialStyle.LiquidGlass
                ? s with { IslandAppearance = s.IslandAppearance with { GlassTint = Enum.Parse<IslandGlassTint>(v) } }
                : s with { IslandAppearance = s.IslandAppearance with { Theme = Enum.Parse<ThemePreference>(v) } });
        material.AddConditionalContent(SettingsLayout.Details(_strings.Get("GlassControls"), glassSettings),
            s => s.IslandAppearance.MaterialStyle == IslandMaterialStyle.LiquidGlass);
        groups["Island"].Children.Add(material);
        PlacementRows.Spacing = 8;
        groups["Island"].Children.Add(PlacementRows);
        groups["Island"].Children.Add(SettingsLayout.Details(_strings.Get("DragControls"), DragRows));
        groups["Widgets"].Children.Add(new WidgetEditorView(editor, _strings));
        _dlcSettingsPage = new DlcPage(dlc, _strings, editor, enhancement, _modules.RefreshCatalogAsync);
        _downloadSettingsPanel = new DownloadPanel(editor, _strings, _windowHandle);
        groups["DLC"].Children.Add(_dlcSettingsPage);
        _moduleInventory = new FeatureModuleInventoryView(_modules, _strings,
            manifest =>
            {
                // This user entry bypasses SelectSectionAsync but still retires pending navigation.
                Interlocked.Increment(ref _navigationRevision);
                _viewModel.ReserveNavigation();
                ShowModulePage(null, manifest, null);
            });
        groups["DLC"].Children.Add(_moduleInventory);
        groups["Downloads"].Children.Add(_downloadSettingsPanel);
        var activities = new SettingsForm(editor, _strings);
        activities.AddToggle("ActivitiesNotifications", s => s.SystemActivities.ShowWindowsNotifications, (s,v) => s with { SystemActivities = s.SystemActivities with { ShowWindowsNotifications = v } }, editor.CheckNotificationAccessAsync);
        activities.AddToggle("ActivitiesVolume", s => s.SystemActivities.ShowVolumeChanges, (s,v) => s with { SystemActivities = s.SystemActivities with { ShowVolumeChanges = v } });
        groups["SystemActivities"].Children.Add(activities);
        var about = groups["About"];
        about.HorizontalAlignment = HorizontalAlignment.Center;
        about.Spacing = 12;
        about.Margin = new(0, 32, 0, 32);
        var logo = new Image
        {
            Width = 112, Height = 112, Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        logo.Loaded += OnAboutLogoLoaded;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAccessibilityView(logo, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        var hint = _strings.Get("AboutReleaseHistoryHint");
        var logoButton = new Button { Content = logo, Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            HorizontalAlignment = HorizontalAlignment.Center, CornerRadius = new(16) };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(logoButton, hint);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(logoButton, "AboutReleaseHistory");
        logoButton.Click += (_, _) => _viewModel.OpenReleaseHistory();
        about.Children.Add(logoButton);
        var version = new TextBlock { FontSize = 28, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Center };
        version.SetBinding(TextBlock.TextProperty, new Binding { Source = _viewModel, Path = new PropertyPath(nameof(MainViewModel.CurrentVersionDisplayText)) });
        groups["About"].Children.Add(version);
        var instruction = new TextBlock { Text = hint, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center, Style = (Style)Application.Current.Resources["DropSpaceSecondaryTextStyle"] };
        about.Children.Add(instruction);
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new(20, 0, 20, 0), Visibility = Visibility.Collapsed };
        error.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) =>
            error.Visibility = string.IsNullOrWhiteSpace(error.Text) ? Visibility.Collapsed : Visibility.Visible);
        AutomationProperties.SetLiveSetting(error, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        error.SetBinding(TextBlock.TextProperty, new Binding { Source = editor, Path = new PropertyPath(nameof(NativeSettingsEditor.Error)) });
        var navigation = new NavigationView
        {
            PaneDisplayMode = NavigationViewPaneDisplayMode.Left, IsPaneOpen = true, OpenPaneLength = 194,
            IsPaneToggleButtonVisible = false, IsSettingsVisible = false,
            IsBackButtonVisible = NavigationViewBackButtonVisible.Collapsed,
            IsTitleBarAutoPaddingEnabled = false,
        };
        _settingsNavigation = navigation;
        var pageHost = new ContentControl
        {
            IsTabStop = false,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
        };
        // A ContentThemeTransition can briefly leave the entire pane blank,
        // especially when the next selection arrives during its initial reveal.
        // Keep a single, always legible host. The header and navigation never move.
        ElementCompositionPreview.SetIsTranslationEnabled(pageHost, true);
        void RevealSettingsPane()
        {
            if (!_presentationActive || !_viewModel.IsSettingsVisible || IsModulePageVisible ||
                _dialogLifetime.IsCancellationRequested) return;
            CardListMotion.RevealPane(pageHost, !_motionPreferences.AnimationsEnabled);
        }
        void OnFirstPaneLoaded(object sender, RoutedEventArgs args)
        {
            pageHost.Loaded -= OnFirstPaneLoaded;
            RevealSettingsPane();
        }
        // Reparenting the host at a width breakpoint is not a page change.
        pageHost.Loaded += OnFirstPaneLoaded;
        var body = new Grid(); body.RowDefinitions.Add(new() { Height = GridLength.Auto }); body.RowDefinitions.Add(new());
        body.Children.Add(error); Grid.SetRow(pageHost, 1); body.Children.Add(pageHost); navigation.Content = body;
        // Keep the scroll extent as wide as its viewport. Only the inner
        // column has a reading-width limit. Otherwise WinUI can offset a
        // narrow page twice, clipping the rightmost controls after resize.
        var pages = groups.ToDictionary(pair => pair.Key, pair => new ScrollViewer
        {
            Content = new Grid { Children = { pair.Value } },
            Padding = new(20, 10, 20, 24),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        });
        pages["About"].VerticalContentAlignment = VerticalAlignment.Center;
        foreach (var page in pages.Values) SettingsEditBehavior.Attach(page, this);
        foreach (var (key, label, icon) in categories)
        {
            if (key == "SystemActivities" && !SystemActivityPolicy.IsAvailable) continue;
            var name = _strings.Get(label);
            var item = new NavigationViewItem { Content = name, Tag = key, Icon = new DropSpaceSymbol { SymbolKey = icon, IconSize = 18 } };
            ToolTipService.SetToolTip(item, name);
            _settingsPageOrder.Add(item);
        }
        ConfigureSettingsSearch(groups, pages);
        SyncSettingsNavigation(editor.Settings);
        navigation.SelectionChanged += (sender, args) =>
        {
            if (args.SelectedItem is not NavigationViewItem { Tag: string key } item ||
                !Equals(navigation.SelectedItem, item)) return;
            _selectedSettingsPage = key;
            if (!ReferenceEquals(pageHost.Content, pages[key]))
            {
                pageHost.Content = pages[key];
                if (pageHost.IsLoaded) RevealSettingsPane();
            }
            if (_explicitSettingsItems.RemoveWhere(previous => !Equals(previous, item)) != 0)
                SyncSettingsNavigation(editor.Settings);
            if (key == "Shortcuts") RefreshKeyboardShortcuts();
            if (key == "General") _ = _viewModel.RefreshStorageSummaryAsync(_dialogLifetime.Token);
            UpdatePresentationActivity();
        };
        navigation.SelectedItem = navigation.MenuItems[0]; pageHost.Content = pages["General"];
        _openDlcSettings = async () =>
        {
            var ownerToken = _dialogLifetime.Token;
            var ownership = await SelectSectionAsync("Settings");
            if (ownership is not { } current || !OwnsNavigation(current, ownerToken) ||
                _viewModel.CurrentSection != "Settings") return;
            navigation.SelectedItem = navigation.MenuItems.OfType<NavigationViewItem>().Single(item => Equals(item.Tag, "DLC"));
        };
        SettingsPages.Content = new SettingsNavigationHost(navigation);
    }

    private void SyncSettingsNavigation(AppSettings settings)
    {
        if (_settingsNavigation is not { } navigation) return;
        var position = 0;
        foreach (var item in _settingsPageOrder)
        {
            var visible = item.Tag switch
            {
                "Devices" => settings.ShowDeviceSharingSettingsPage,
                "Relay" => settings.ShowFileRelaySettingsPage,
                _ => true,
            };
            if (visible) _explicitSettingsItems.Remove(item);
            if (visible || _explicitSettingsItems.Contains(item))
            {
                if (!navigation.MenuItems.Contains(item)) navigation.MenuItems.Insert(position, item);
                position++;
            }
            else if (navigation.MenuItems.Contains(item))
            {
                if (Equals(navigation.SelectedItem, item)) navigation.SelectedItem = _settingsPageOrder[0];
                navigation.MenuItems.Remove(item);
            }
        }
    }

    private async void OnAboutLogoLoaded(object sender, RoutedEventArgs args)
    {
        if (sender is not Image { Source: null } logo) return;
        try
        {
            // Read embedded bytes in both packaged and single-file deployments.
            using var resource = typeof(MainPage).Assembly.GetManifestResourceStream("DropSpace.Brand.AboutLogo.png")
                ?? throw new InvalidDataException("Embedded About logo is missing.");
            var bytes = new byte[checked((int)resource.Length)];
            resource.ReadExactly(bytes);
            using var stream = await NativeBufferStream.CreateAsync(bytes);
            var image = new BitmapImage();
            await image.SetSourceAsync(stream);
            if (logo.IsLoaded && !_dialogLifetime.IsCancellationRequested) logo.Source = image;
        }
        catch (Exception error) { _logger.LogWarning("About logo decode failed ({Category}).", error.GetType().Name); }
    }
    private void ClearExplicitSettingsPages()
    {
        if (_explicitSettingsItems.Count == 0) return;
        _explicitSettingsItems.Clear();
        SyncSettingsNavigation(_settingsEditor.Settings);
    }

    private void UpdateSettingsPresentationActivity(bool active)
    {
        if (_viewModel.CurrentSection != "Settings" || IsModulePageVisible) ClearExplicitSettingsPages();
        _dlcSettingsPage?.SetActive(active && _selectedSettingsPage == "DLC");
        _moduleInventory?.SetActive(active && _selectedSettingsPage == "DLC");
        _downloadSettingsPanel?.SetActive(active && _selectedSettingsPage == "Downloads");
    }
}
