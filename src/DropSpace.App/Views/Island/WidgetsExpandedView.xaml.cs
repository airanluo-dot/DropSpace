using DropSpace.App.Controls;
using System.ComponentModel;
using DropSpace.App.Services;
using DropSpace.App.Services.Dlc;
using DropSpace.App.Services.Widgets;
using DropSpace.Core.Abstractions;
using DropSpace.Core.Dlc;
using System.Text.Json;
using DropSpace.App.ViewModels;
using DropSpace.Core.Widgets;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace DropSpace.App.Views.Island;

public sealed partial class WidgetsExpandedView : UserControl
{
    private WidgetViewModel? _view;
    private readonly Dictionary<NativeWidgetId, TextBlock> _values = [];
    private readonly Dictionary<NativeWidgetId, WidgetPlacement> _placements = [];
    private readonly Dictionary<NativeWidgetId, Button> _timerButtons = [];
    private readonly Dictionary<NativeWidgetId, bool> _actionStates = [];
    private readonly Dictionary<NativeWidgetId, Button> _timerValueButtons = [];
    private readonly List<MenuFlyout> _timerFlyouts = [];
    private Button? _stopwatchButton, _clipboardButton;
    private DropSpaceSymbol? _clipboardAction;
    private bool _active;
    private bool _subscribed;
    private WidgetLayout? _layout;
    private bool _structureDirty = true;
    private bool _dataDirty = true;
    private CancellationTokenSource? _nativeActionRequests;
    private FeatureModuleRuntime? _modules;
    private IAppStringLocalizer? _moduleStrings;
    private CancellationTokenSource? _moduleRequests;
    private readonly List<Flyout> _moduleFlyouts = [];
    private IReadOnlyList<(string Id, ModuleManifest Manifest, ModuleIslandContent Content)> _renderedModules = [];
    private string? _moduleLanguage;
    private bool _modulesDirty = true;
    public event EventHandler? SettingsRequested;
    public event EventHandler? PinnedRequested;
    public event EventHandler? MusicWindowRequested;
    public WidgetsExpandedView()
    {
        InitializeComponent();
        for (var i = 0; i < WidgetLayoutPolicy.Columns; i++) Tiles.ColumnDefinitions.Add(new());
        for (var i = 0; i < WidgetLayoutPolicy.Rows; i++) Tiles.RowDefinitions.Add(new());
        Loaded += OnLoaded; Unloaded += OnUnloaded;
    }
    public WidgetViewModel? ViewModel
    {
        get => _view;
        set
        {
            if (ReferenceEquals(_view, value)) return;
            RetireNativeActions();
            CloseTimerMenus();
            Unsubscribe();
            _view?.SetVisible(this, false);
            _view = value;
            if (IsLoaded) Subscribe();
            _view?.SetVisible(this, _active && IsLoaded);
            _structureDirty = true;
            RenderPending();
        }
    }
    public void RefreshLanguage()
    {
        _structureDirty = true;
        _dataDirty = true;
        _modulesDirty = true;
        RenderPending();
    }
    public void SetActive(bool active)
    {
        if (!active && !_active) return;
        _active = active;
        if (!active) { RetireNativeActions(); CloseTimerMenus(); RetireModuleContent(); }
        _view?.SetVisible(this, active && IsLoaded);
        RenderPending();
    }
    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        Subscribe();
        _view?.SetVisible(this, _active);
        // Settings may have changed while the unloaded view was unsubscribed.
        _structureDirty = true;
        RenderPending();
    }
    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        RetireNativeActions();
        Unsubscribe();
        CloseTimerMenus();
        _view?.SetVisible(this, false);
        _structureDirty = true;
        _dataDirty = true;
        RetireModuleContent();
    }
    private void Subscribe()
    {
        if (_subscribed || _view is null) return;
        _view.PropertyChanged += OnChanged;
        _subscribed = true;
    }
    private void Unsubscribe()
    {
        if (_subscribed && _view is not null) _view.PropertyChanged -= OnChanged;
        _subscribed = false;
    }
    private void OnChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(WidgetViewModel.Layout) or nameof(WidgetViewModel.Enabled) &&
            Equals(_layout, _view is { Enabled: true } ? _view.Layout : null)) return;
        if (args.PropertyName is nameof(WidgetViewModel.Snapshot) or nameof(WidgetViewModel.StopwatchText) or nameof(WidgetViewModel.ClipboardPauseLabel))
            _dataDirty = true;
        else
            _structureDirty = true;
        RenderPending();
    }
    private void RenderPending()
    {
        // Collapsing the native host or an ancestor does not unload this view.
        // Retain invalidation until this particular host presents Widgets again.
        if (!_active || !IsLoaded) return;
        if (_structureDirty)
        {
            Rebuild();
            _structureDirty = false;
            _dataDirty = false;
        }
        else if (_dataDirty)
        {
            RenderData();
            _dataDirty = false;
        }
        if (_modulesDirty) RenderModules();
    }

    public void SetModuleRuntime(FeatureModuleRuntime? modules, IAppStringLocalizer strings)
    {
        RetireModuleContent(); _modules = modules; _moduleStrings = strings; _modulesDirty = true;
        RenderPending();
    }
    public void RefreshModules()
    {
        var contents = _modules?.IslandContents ?? [];
        if (_moduleLanguage == _moduleStrings?.Culture.Name && (ReferenceEquals(contents, _renderedModules) ||
            contents.Count == _renderedModules.Count && contents.Zip(_renderedModules).All(pair =>
                ReferenceEquals(pair.First.Manifest, pair.Second.Manifest) && ReferenceEquals(pair.First.Content, pair.Second.Content)))) return;
        _modulesDirty = true; RenderPending();
    }
    private void RetireModuleContent()
    {
        foreach (var flyout in _moduleFlyouts) flyout.Hide();
        _moduleFlyouts.Clear();
        _renderedModules = [];
        _moduleRequests?.Cancel(); _moduleRequests?.Dispose(); _moduleRequests = null;
        ModuleCards.Children.Clear(); ModuleStrip.Visibility = Visibility.Collapsed; _modulesDirty = true;
    }
    private void RenderModules()
    {
        RetireModuleContent(); _modulesDirty = false;
        if (_modules is null || _moduleStrings is null) return;
        var contents = _modules.IslandContents;
        _renderedModules = contents; _moduleLanguage = _moduleStrings.Culture.Name;
        if (contents.Count == 0) return;
        _moduleRequests = new();
        var owner = _moduleRequests; var token = owner.Token;
        foreach (var (id, manifest, content) in contents)
        {
            string Text(ModuleText text) => ModuleContract.Text(manifest, text, _moduleStrings.Culture.Name);
            var expanded = new StackPanel { Spacing = 10, MaxWidth = 360 };
            expanded.Children.Add(new TextBlock { Text = Text(manifest.Name), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            expanded.Children.Add(new TextBlock { Text = Text(content.Expanded), TextWrapping = TextWrapping.Wrap });
            var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed }; expanded.Children.Add(error);
            var flyout = new Flyout { Content = expanded }; _moduleFlyouts.Add(flyout);
            foreach (var action in content.Actions)
            {
                var button = new Button { Content = new TextBlock { Text = Text(action.Label), TextWrapping = TextWrapping.Wrap }, HorizontalAlignment = HorizontalAlignment.Left };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, Text(action.Label));
                button.Click += async (_, _) =>
                {
                    if (token.IsCancellationRequested || _modules is null || content.ExpiresAt <= DateTimeOffset.UtcNow ||
                        !_modules.IslandContents.Any(item => item.Id == id && ReferenceEquals(item.Content, content))) return;
                    button.IsEnabled = false;
                    try { await _modules.InvokeAsync(manifest, action.Id, JsonSerializer.SerializeToElement(new { }), token); }
                    catch (OperationCanceledException) { }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        System.Diagnostics.Debug.WriteLine("Module Island action failed: " + exception.GetType().Name);
                        if (!token.IsCancellationRequested) { error.Text = _moduleStrings.Get("DlcOperationFailed"); error.Visibility = Visibility.Visible; }
                    }
                    finally { if (!token.IsCancellationRequested) button.IsEnabled = true; }
                };
                expanded.Children.Add(button);
            }
            var chip = new Button
            {
                Content = new TextBlock { Text = Text(content.Expanded), TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1 },
                Flyout = flyout, MaxWidth = 300, MinHeight = 0, Padding = new(6, 1, 6, 1), FontSize = 11,
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(chip, Text(manifest.Name) + ": " + Text(content.Expanded));
            ModuleCards.Children.Add(chip);
        }
        ModuleStrip.Visibility = Visibility.Visible;
    }
    private void Rebuild()
    {
        RetireNativeActions();
        CloseTimerMenus();
        _timerFlyouts.Clear(); _timerValueButtons.Clear(); _actionStates.Clear();
        Tiles.Children.Clear(); _timerButtons.Clear(); _values.Clear(); _placements.Clear(); _stopwatchButton = null; _clipboardButton = null; _clipboardAction = null;
        if (_view is null) return;
        _layout = _view.Enabled ? _view.Layout : null;
        EmptyText.Visibility = !_view.Enabled || _view.Layout.Expanded.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!_view.Enabled) return;
        foreach (var placement in _view.Layout.Expanded)
        {
            _placements[placement.Id] = placement;
            var title = new TextBlock { FontSize = 11, Opacity = 0.78 };
            XamlResourceOverride.Apply(title, "Widget" + placement.Id);
            var value = new TextBlock
            {
                FontSize = placement.ColumnSpan == 1 ? 13 : placement.RowSpan == 1 ? 14 : placement.Id == NativeWidgetId.Clock ? 26 : 16,
                TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            var launch = placement.Id is NativeWidgetId.Calculator or NativeWidgetId.PinnedItems or NativeWidgetId.MusicWindow;
            var shortcut = launch || placement.Id is NativeWidgetId.Settings or NativeWidgetId.ClipboardPause;
            var small = placement.ColumnSpan == 1;
            var content = new WidgetFace(title, captionBelow: shortcut,
                compactIcon: shortcut ? null : NativeWidgetIcons.SymbolKey(placement.Id));
            FrameworkElement tile;
            if (launch)
            {
                var view = _view;
                var busy = false;
                var button = new Button { Content = content, MinWidth = 0, MinHeight = 0, Padding = new(4), HorizontalContentAlignment = HorizontalAlignment.Stretch, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };
                AutomationProperties.SetName(button, view.Text("Widget" + placement.Id + ".Text"));
                var icon = new DropSpaceSymbol { SymbolKey = NativeWidgetIcons.SymbolKey(placement.Id), IconSize = WidgetFace.ShortcutIconSize };
                AutomationProperties.SetLiveSetting(value, AutomationLiveSetting.Polite);
                if (placement.Id == NativeWidgetId.PinnedItems) title.Text = view.Text("PageTitlePinned");
                if (placement.Id == NativeWidgetId.MusicWindow) title.Text = view.Text("PageTitleMusic");
                var artwork = new Viewbox { Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, Child = icon, HorizontalAlignment = HorizontalAlignment.Stretch };
                content.SetPrimary(artwork);
                Action? pendingFailureAnnouncement = null;
                void AnnounceFailureIfReady()
                {
                    try
                    {
                        if (!value.IsLoaded || pendingFailureAnnouncement is not { } announce) return;
                        pendingFailureAnnouncement = null;
                        announce();
                    }
                    catch (Exception)
                    {
                        pendingFailureAnnouncement = null;
                        // Accessibility feedback must not replace the launch error.
                    }
                }
                value.Loaded += (_, _) => AnnounceFailureIfReady();
                value.Unloaded += (_, _) => pendingFailureAnnouncement = null;
                void ShowLaunchFailure(Func<bool> isCurrent)
                {
                    if (!isCurrent()) return;
                    var message = view.Text("WidgetLaunchFailed");
                    var changed = !ReferenceEquals(artwork.Child, value) || value.Text != message;
                    value.Text = message;
                    artwork.Child = value;
                    AutomationProperties.SetHelpText(button, message);
                    if (!changed) return;
                    pendingFailureAnnouncement = () =>
                    {
                        if (!isCurrent() || !ReferenceEquals(artwork.Child, value) || value.Text != message) return;
                        for (DependencyObject? node = value; node is not null; node = VisualTreeHelper.GetParent(node))
                            if (node is UIElement element && element.Visibility != Visibility.Visible) return;
                        var peer = FrameworkElementAutomationPeer.FromElement(value)
                            ?? FrameworkElementAutomationPeer.CreatePeerForElement(value);
                        peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
                    };
                    AnnounceFailureIfReady();
                }
                bool OwnsTile() => IsLoaded && ReferenceEquals(_view, view) && Tiles.Children.Contains(button);
                button.Click += async (_, _) =>
                {
                    if (busy || !_active || !OwnsTile()) return;
                    var token = (_nativeActionRequests ??= new()).Token;
                    var navigationRevision = placement.Id == NativeWidgetId.PinnedItems
                        ? view.ReserveMainNavigation() : (long?)null;
                    bool IsCurrent() => !token.IsCancellationRequested && _active && OwnsTile() &&
                        (navigationRevision is not { } revision || view.IsMainNavigationCurrent(revision));
                    busy = true;
                    button.IsEnabled = false;
                    try
                    {
                        pendingFailureAnnouncement = null;
                        artwork.Child = icon;
                        AutomationProperties.SetHelpText(button, string.Empty);
                        if (placement.Id == NativeWidgetId.Calculator)
                        {
                            // Windows owns an accepted launch; retirement only suppresses
                            // this tile's late result and must not claim to cancel that launch.
                            var launched = await Windows.System.Launcher.LaunchUriAsync(new Uri("calculator:"));
                            if (IsCurrent() && !launched)
                                ShowLaunchFailure(IsCurrent);
                        }
                        else if (placement.Id == NativeWidgetId.MusicWindow && IsCurrent())
                            MusicWindowRequested?.Invoke(this, EventArgs.Empty);
                        else if (navigationRevision is { } revision &&
                            await view.OpenPinnedAsync(revision, token) && IsCurrent())
                            PinnedRequested?.Invoke(this, EventArgs.Empty);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                    catch (Exception) { if (IsCurrent()) ShowLaunchFailure(IsCurrent); }
                    finally
                    {
                        busy = false;
                        // A hidden host can retain this same tile. Restore its button
                        // even when the request was retired, without touching a replacement.
                        if (OwnsTile()) button.IsEnabled = true;
                    }
                };
                tile = button;
            }
            else if (placement.Id == NativeWidgetId.Settings)
            {
                var icon = new DropSpaceSymbol { SymbolKey = NativeWidgetIcons.SymbolKey(placement.Id), IconSize = WidgetFace.ShortcutIconSize };
                title.Text = _view.Text("PageTitleSettings");
                icon.HorizontalAlignment = HorizontalAlignment.Center;
                content.SetPrimary(icon);
                var button = new Button { Content = content, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };
                XamlResourceOverride.Apply(button, "WidgetSettingsAction");
                button.Click += (_, _) => SettingsRequested?.Invoke(this, EventArgs.Empty); tile = button;
            }
            else
            {
                if (placement.Id != NativeWidgetId.ClipboardPause) _values[placement.Id] = value;
                if (placement.Id is NativeWidgetId.FocusTimer or NativeWidgetId.Countdown)
                {
                    var view = _view;
                    var timerButton = new Button
                    {
                        Content = new DropSpaceSymbol(),
                        Style = (Style)Application.Current.Resources["DropSpaceIconButtonStyle"], Width = 36, MinHeight = 32, Height = 32, Padding = new(6),
                    };
                    timerButton.Click += (_, _) => view.ToggleTimer(placement.Id);
                    _timerButtons[placement.Id] = timerButton;
                    var menu = new MenuFlyout();
                    var duration = new MenuFlyoutSubItem { Text = view.Text("WidgetTimerDuration") };
                    var choices = new List<(int Minutes, ToggleMenuFlyoutItem Item)>();
                    foreach (var minutes in new[] { 1, 5, 10, 15, 25, 45, 60 })
                    {
                        var choice = new ToggleMenuFlyoutItem { Text = view.TimerDurationLabel(minutes) };
                        choice.Click += (_, _) =>
                        {
                            if (_active && IsLoaded && ReferenceEquals(_view, view))
                                view.SetTimerDuration(placement.Id, minutes);
                        };
                        duration.Items.Add(choice); choices.Add((minutes, choice));
                    }
                    menu.Opening += (_, _) =>
                    {
                        var timer = placement.Id == NativeWidgetId.FocusTimer ? view.FocusTimer : view.Countdown;
                        foreach (var choice in choices) choice.Item.IsChecked = timer.Duration == TimeSpan.FromMinutes(choice.Minutes);
                    };
                    menu.Items.Add(duration);
                    menu.Items.Add(new MenuFlyoutSeparator());
                    var reset = new MenuFlyoutItem();
                    XamlResourceOverride.Apply(reset, "WidgetTimerReset");
                    reset.Click += (_, _) =>
                    {
                        if (_active && IsLoaded && ReferenceEquals(_view, view)) view.ResetTimer(placement.Id);
                    };
                    menu.Items.Add(reset); content.ContextFlyout = menu;
                    _timerFlyouts.Add(menu);
                    value.TextWrapping = TextWrapping.NoWrap;
                    value.TextTrimming = TextTrimming.CharacterEllipsis;
                    value.TextAlignment = TextAlignment.Center;
                    var durationButton = new Button
                    {
                        Content = FitReading(value), Flyout = menu, Padding = new(4, 1, 4, 1), MinWidth = 0,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    };
                    Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(durationButton, view.Text("WidgetTimerDurationHelp"));
                    ToolTipService.SetToolTip(durationButton, view.Text("WidgetTimerDuration") + "\n" + view.Text("WidgetTimerDurationHelp"));
                    _timerValueButtons[placement.Id] = durationButton;
                    if (small)
                    {
                        durationButton.MinHeight = 0;
                        durationButton.Height = 24;
                        durationButton.Padding = new Thickness(1, 0, 1, 0);
                    }
                    content.SetPrimary(TimerControls(durationButton, timerButton, small));
                }
                if (placement.Id == NativeWidgetId.Stopwatch)
                {
                    value.VerticalAlignment = VerticalAlignment.Center;
                    _stopwatchButton = new Button { Command = _view.StopwatchToggleCommand,
                        Content = new DropSpaceSymbol(), Style = (Style)Application.Current.Resources["DropSpaceIconButtonStyle"],
                        MinHeight = 32, Height = 32, Padding = new(6) };
                    content.SetPrimary(TimerControls(FitReading(value), _stopwatchButton, small));
                    var menu = new MenuFlyout(); var reset = new MenuFlyoutItem { Command = _view.StopwatchResetCommand };
                    XamlResourceOverride.Apply(reset, "StopwatchReset"); menu.Items.Add(reset); content.ContextFlyout = menu;
                }
                if (placement.Id == NativeWidgetId.ClipboardPause)
                {
                    _clipboardAction = new DropSpaceSymbol
                    {
                        IconSize = 14, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
                        Style = (Style)Application.Current.Resources["ClipboardActionSymbolStyle"],
                    };
                    var symbols = new Grid { Width = 29, Height = 29, IsHitTestVisible = false };
                    symbols.Children.Add(new DropSpaceSymbol
                    {
                        SymbolKey = "clipboard.badged", IconSize = 23,
                        HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                    });
                    symbols.Children.Add(_clipboardAction);
                    title.Text = _view.Text("PageTitleClipboard");
                    symbols.HorizontalAlignment = HorizontalAlignment.Center;
                    content.SetPrimary(symbols);
                    _clipboardButton = new Button
                    {
                        Command = _view.ClipboardPauseCommand, Content = content, Padding = new(4),
                        HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
                    };
                    tile = _clipboardButton;
                }
                else
                {
                    if (placement.Id is not (NativeWidgetId.FocusTimer or NativeWidgetId.Countdown or NativeWidgetId.Stopwatch))
                        content.SetPrimary(FitReading(value));
                    tile = new Border { CornerRadius = WidgetFace.Radius, Padding = new(4, 3, 4, 3),
                        Style = (Style)Application.Current.Resources["DropSpaceOverlayWidgetTileStyle"], Child = content };
                }
            }
            if (tile is Button action)
            {
                action.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                action.VerticalContentAlignment = VerticalAlignment.Stretch;
                action.CornerRadius = WidgetFace.Radius;
                action.MinWidth = action.MinHeight = 0;
                action.Padding = new(4);
            }
            ToolTipService.SetToolTip(tile, _view.Text(placement.Id == NativeWidgetId.Settings ? "WidgetSettingsName" : "Widget" + placement.Id + ".Text"));
            Grid.SetColumn(tile, placement.Column); Grid.SetRow(tile, placement.Row);
            Grid.SetColumnSpan(tile, placement.ColumnSpan); Grid.SetRowSpan(tile, placement.RowSpan);
            Tiles.Children.Add(tile);
        }
        RenderData();
    }
    private static Grid TimerControls(FrameworkElement reading, Button action, bool small)
    {
        var controls = new Grid();
        if (small)
        {
            // A single tile has 54 DIPs inside its padding. Keep both hit
            // targets intact, including the duration menu above the action.
            controls.RowSpacing = 2;
            controls.RowDefinitions.Add(new() { Height = new GridLength(24) });
            controls.RowDefinitions.Add(new() { Height = new GridLength(28) });
            action.MinHeight = action.Height = 28;
            action.Width = double.NaN;
            action.HorizontalAlignment = HorizontalAlignment.Stretch;
            action.Padding = new Thickness(4);
            Grid.SetRow(action, 1);
        }
        else
        {
            controls.ColumnSpacing = 4;
            controls.ColumnDefinitions.Add(new());
            controls.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            Grid.SetColumn(action, 1);
        }
        controls.Children.Add(reading);
        controls.Children.Add(action);
        return controls;
    }

    private static Viewbox FitReading(TextBlock value) => new()
    {
        Child = value, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
    };

    private bool ActionChanged(NativeWidgetId id, bool value)
    {
        if (_actionStates.TryGetValue(id, out var previous) && previous == value) return false;
        _actionStates[id] = value;
        return true;
    }

    private void RenderData()
    {
        var data = _view?.Snapshot;
        if (_view is null) return;
        foreach (var (id, button) in _timerButtons)
        {
            var timer = id == NativeWidgetId.FocusTimer ? _view.FocusTimer : _view.Countdown;
            var running = timer.IsRunning;
            if (!ActionChanged(id, running)) continue;
            var action = _view.TimerActionLabel(id);
            ((DropSpaceSymbol)button.Content).SymbolKey = running ? "pause.fill" : "play.fill";
            AutomationProperties.SetName(button, _view.Text("Widget" + id + ".Text") + ": " + action);
            ToolTipService.SetToolTip(button, action);
        }
        if (_stopwatchButton is not null && ActionChanged(NativeWidgetId.Stopwatch, _view.StopwatchRunning) &&
            _stopwatchButton.Content is DropSpaceSymbol stopwatch)
        {
            stopwatch.SymbolKey = _view.StopwatchRunning ? "pause.fill" : "play.fill";
            AutomationProperties.SetName(_stopwatchButton, _view.StopwatchActionLabel);
            ToolTipService.SetToolTip(_stopwatchButton, _view.StopwatchActionLabel);
        }
        if (_clipboardButton is not null && _clipboardAction is not null && ActionChanged(NativeWidgetId.ClipboardPause, _view.ClipboardPaused))
        {
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_clipboardButton, _view.ClipboardPauseLabel);
            ToolTipService.SetToolTip(_clipboardButton, _view.ClipboardPauseLabel);
            _clipboardAction.SymbolKey = _view.ClipboardPaused ? "play.circle.fill" : "pause.circle.fill";
        }
        foreach (var (id, text) in _values)
        {
            var reading = id switch
            {
                NativeWidgetId.FocusTimer => TimerText(_view.FocusTimer),
                NativeWidgetId.Countdown => TimerText(_view.Countdown),
                NativeWidgetId.Stopwatch => _view.StopwatchText,
                _ when data is null => "—",
                NativeWidgetId.UtcClock => data.LocalTime.UtcDateTime.ToString("HH:mm", _view.Culture),
                NativeWidgetId.DiskSpace => data.DiskFreeBytes is { } free ? $"{free / 1073741824d:0.0} GB" : "—",
                NativeWidgetId.NetworkStatus => data.NetworkAvailable is { } available ? _view.Text(available ? "WidgetNetworkConnected" : "WidgetNetworkDisconnected") : "—",
                NativeWidgetId.WeekProgress => $"{System.Globalization.ISOWeek.GetWeekOfYear(data.LocalTime.DateTime)} · {(int)((((int)data.LocalTime.DayOfWeek + 6) % 7 + data.LocalTime.TimeOfDay.TotalDays) / 7 * 100)}%",
                NativeWidgetId.Clock => data.LocalTime.ToString("t", _view.Culture),
                NativeWidgetId.Calendar => _placements[id].ColumnSpan == 1 ? data.LocalTime.ToString("dd", _view.Culture) : data.LocalTime.ToString("dddd", _view.Culture) + "\n" + data.LocalTime.ToString("M", _view.Culture),
                NativeWidgetId.ResourceUsage => $"CPU {Percent(data.CpuPercent)}\nRAM {Percent(data.MemoryPercent)}",
                NativeWidgetId.Battery => data.BatteryPercent is { } battery ? $"{battery}%" : data.OnAcPower == true ? "AC" : "—",
                NativeWidgetId.Uptime => $"{(int)data.Uptime.TotalHours}h {data.Uptime.Minutes}m",
                _ => string.Empty,
            };
            if (text.Text == reading) continue;
            text.Text = reading;
            if (_timerValueButtons.TryGetValue(id, out var button))
            {
                var duration = _view.Text("WidgetTimerDuration");
                AutomationProperties.SetName(button, _view.Text("Widget" + id + ".Text") + ": " + duration + ", " + reading);
                ToolTipService.SetToolTip(button, duration + ": " + reading + "\n" + _view.Text("WidgetTimerDurationHelp"));
            }
            else ToolTipService.SetToolTip(text, _view.Text("Widget" + id + ".Text") + "\n" + reading);
        }
    }
    private void CloseTimerMenus()
    {
        foreach (var menu in _timerFlyouts) menu.Hide();
    }
    private void RetireNativeActions()
    {
        var requests = _nativeActionRequests;
        _nativeActionRequests = null;
        try { requests?.Cancel(); }
        finally { requests?.Dispose(); }
    }
    private string TimerText(WidgetCountdown timer)
    {
        var seconds = timer.RemainingSeconds;
        return (seconds / 60).ToString("00", _view?.Culture) + ":" + (seconds % 60).ToString("00", _view?.Culture);
    }
    private static string Percent(double? value) => value is { } number ? $"{number:0}%" : "—";
}
