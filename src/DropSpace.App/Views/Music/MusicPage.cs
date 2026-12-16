using DropSpace.App.Controls;
using System.ComponentModel;
using DropSpace.Core.Lyrics;
using DropSpace.App.Services.Media;
using DropSpace.App.ViewModels;
using DropSpace.App.Views.Island;
using DropSpace.App.Views.Settings;
using DropSpace.Core.Abstractions;
using DropSpace.Core.Media;
using DropSpace.Core.Models;
using DropSpace.Core.Policies;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Text;
using System.Diagnostics;
using Windows.Foundation;

namespace DropSpace.App.Views.Music;

public sealed class MusicPage : UserControl
{
    private readonly NativeSettingsEditor _editor;
    private readonly MediaViewModel _media;
    private readonly WindowsMediaSessionService _sessions;
    private readonly MediaApplicationIconService _icons;
    private readonly IAppStringLocalizer _strings;
    private readonly MediaExperienceService _experience;
    private readonly Button _refreshMusic;
    private readonly TextBlock _restartStatus = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private CancellationTokenSource? _pageStop;
    private long _pageGeneration;
    private Task _restartWait = Task.CompletedTask;
    private readonly StackPanel _body = new() { Spacing = 16, MaxWidth = 780, HorizontalAlignment = HorizontalAlignment.Center };
    internal StackPanel Preferences { get; } = new() { Spacing = 12 };
    private readonly ComboBox _lyricsMode;
    private readonly AiLyricsSettingsCard _aiPreferences;
    internal FrameworkElement ResolvePreference(FrameworkElement target)
    {
        var id = AutomationProperties.GetAutomationId(target);
        var local = _editor.Settings.Lyrics.Mode == LyricsMode.LocalLrc;
        var builtIn = _editor.Settings.Lyrics.TranslationSource == LyricsTranslationSource.BuiltIn;
        if (id == "TranslationProfile") return builtIn ? _aiPreferences.SourceSelector : _aiPreferences.ProfileControl;
        if (!builtIn && id is ("AiLyricsModel" or "AiLyricsGpuAcceleration" or "AiLyricsGpuBackend"))
            return _aiPreferences.SourceSelector;
        return (local && id is "LyricsProvider" or "LyricsBackupProvider" or "LyricsSearchRemainingProviders") ||
            (!local && id == "LyricsFolder") ? _lyricsMode : target;
    }

    internal ScrollViewer Scroller => (ScrollViewer)Content;
    private readonly Border _lyricsCard;
    private readonly List<(string Title, FrameworkElement Target)> _preferenceGroups = [];
    internal void ShowPreferences() => SettingsLayout.Reveal(Scroller, _preferenceGroups[0].Target);

    internal void OpenPreferencesMenu(Button anchor)
    {
        var menu = new MenuFlyout();
        foreach (var (title, target) in _preferenceGroups)
        {
            var entry = new MenuFlyoutItem { Text = title };
            entry.Click += (_, _) =>
            {
                if (target is Expander expander) expander.IsExpanded = true;
                UpdateLayout();
                SettingsLayout.Reveal(Scroller, target);
            };
            menu.Items.Add(entry);
        }
        menu.ShowAt(anchor, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight });
    }
    private readonly StackPanel _applications = new() { Spacing = 8 };
    private readonly TextBlock _folder = new() { TextWrapping = TextWrapping.Wrap };
    private readonly ItemsRepeater _lyricsRows = new()
    {
        Layout = new StackLayout { Spacing = 8 },
        ItemTemplate = (DataTemplate)Application.Current.Resources["MusicPageLyricsRow"],
    };
    private readonly ScrollViewer _lyricsScroll;
    private readonly TextBlock _lyricsStatus = new() { TextWrapping = TextWrapping.Wrap, Opacity = 0.72 };
    private readonly MediaExpandedView _nowPlaying;
    private readonly TextBlock _emptyPlayback = new()
    {
        TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
        HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(28, 24, 28, 24),
    };
    private CancellationTokenSource? _iconStop;
    private Task _iconJob = Task.CompletedTask;
    private readonly List<CheckBox> _sourceChecks = [];
    private SourceList? _sourceList;
    private sealed record SourceList(IReadOnlyList<string> Available, string[] Allowed, bool Restricted,
        string Language, string[] Displayed);
    private readonly Dictionary<int, StackPanel> _realizedLyrics = [];
    private IReadOnlyList<LyricsLine> _displayedLines = [];
    private LyricsRowOptions _rowOptions;
    private readonly MediaRenderQueue _refreshQueue;
    private bool _presentationActive;
    private long _lyricsTrackRevision = -1;
    private int _lastHighlightedLyric = -1;
    private int _lastCenteredLyric = -1;
    public MusicPage(NativeSettingsEditor editor, MediaViewModel media, WindowsMediaSessionService sessions,
        MediaExperienceService experience, MediaApplicationIconService icons, IAppStringLocalizer strings, nint windowHandle,
        Services.Dlc.DlcManagerService dlc, Action openDlc, Action? openMusicWindow = null)
    {
        _refreshQueue = new(() => CanRefresh, Refresh);
        _editor = editor; _media = media; _sessions = sessions; _icons = icons; _strings = strings;
        _experience = experience;
        _nowPlaying = new MediaExpandedView { ViewModel = media, MinHeight = 280, Height = 380 };
        _nowPlaying.SetActive(false);
        // This action belongs only to the main Music page, never the shared island player.
        _refreshMusic = new Button
        {
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 8,
                Children =
                {
                    new DropSpaceSymbol { SymbolKey = "arrow.clockwise" },
                    new TextBlock { Text = strings.Get("MusicRefresh"), VerticalAlignment = VerticalAlignment.Center },
                },
            },
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
        };
        AutomationProperties.SetName(_refreshMusic, strings.Get("MusicRefresh"));
        AutomationProperties.SetAutomationId(_refreshMusic, "MusicRefresh");
        ToolTipService.SetToolTip(_refreshMusic, strings.Get("MusicRefreshHelp"));
        AutomationProperties.SetLiveSetting(_restartStatus, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        _refreshMusic.Click += OnRefreshMusic;
        var musicActions = new Grid { ColumnSpacing = 12, Margin = new Thickness(12, 12, 12, 0) };
        musicActions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        musicActions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        musicActions.Children.Add(_restartStatus);
        var openWindow = new Button
        {
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 8,
                Children =
                {
                    new DropSpaceSymbol { SymbolKey = "arrow.up.forward.square" },
                    new TextBlock { Text = strings.Get("MusicWindowOpen"), VerticalAlignment = VerticalAlignment.Center },
                },
            },
            IsEnabled = openMusicWindow is not null,
        };
        AutomationProperties.SetName(openWindow, strings.Get("MusicWindowOpen"));
        AutomationProperties.SetAutomationId(openWindow, "MusicWindowOpen");
        openWindow.Click += (_, _) => openMusicWindow?.Invoke();
        var actionButtons = new DownloadActionPanel { VerticalAlignment = VerticalAlignment.Center };
        actionButtons.Children.Add(openWindow); actionButtons.Children.Add(_refreshMusic);
        Grid.SetColumn(actionButtons, 1); musicActions.Children.Add(actionButtons);
        SettingsLayout.Row(musicActions);
        var playback = new StackPanel();
        playback.Children.Add(musicActions);
        // The main page owns its centered empty state; the shared island player stays unchanged.
        var playbackSurface = new Grid();
        playbackSurface.Children.Add(_nowPlaying); playbackSurface.Children.Add(_emptyPlayback);
        playback.Children.Add(playbackSurface);
        _body.Children.Add(CreateCard(playback, new Thickness(0)));
        _lyricsRows.ElementPrepared += (_, args) =>
        {
            var row = (StackPanel)args.Element;
            row.Tag = args.Index;
            _realizedLyrics[args.Index] = row;
            UpdateLyricRow(row, _displayedLines[args.Index]);
            SetLyricActive(row, args.Index == _lastHighlightedLyric);
        };
        _lyricsRows.ElementClearing += (_, args) =>
        {
            if (args.Element is StackPanel { Tag: int index }) _realizedLyrics.Remove(index);
        };
        _lyricsScroll = new ScrollViewer
        {
            Content = _lyricsRows,
            MaxHeight = 360,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new(4, 2, 4, 8),
        };
        // The lyrics viewport is an intentional wheel-input safe zone. Let the
        // ScrollViewer consume the wheel first, then stop any remaining routed
        // event from moving the outer page at the same time or at a boundary.
        _lyricsScroll.AddHandler(
            UIElement.PointerWheelChangedEvent,
            new PointerEventHandler(OnLyricsPointerWheelChanged),
            handledEventsToo: true);
        AutomationProperties.SetName(_lyricsScroll, strings.Get("MusicLyricsSection"));
        _lyricsScroll.SizeChanged += OnLyricLayoutChanged;
        var lyricsPanel = new StackPanel { Spacing = 8 };
        lyricsPanel.Children.Add(new TextBlock
        {
            Text = strings.Get("MusicLyricsSection"),
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
        });
        lyricsPanel.Children.Add(_lyricsStatus);
        lyricsPanel.Children.Add(_lyricsScroll);
        _lyricsCard = CreateCard(lyricsPanel, new Thickness(16));
        _body.Children.Add(_lyricsCard);
        _body.Children.Add(Preferences);
        var form = new SettingsForm(editor, strings);
        Preferences.Children.Add(form);
        form.AddHeading("MusicPlaybackSection");
        var playbackToggle = form.AddToggle("MusicEnabled", s => s.IslandActivity.EnableMediaActivity, (s,v) => s with { IslandActivity = s.IslandActivity with { EnableMediaActivity = v } });
        form.AddToggle("MusicArtwork", s => s.IslandActivity.ShowArtwork, (s,v) => s with { IslandActivity = s.IslandActivity with { ShowArtwork = v } });
        form.AddToggle("MusicSpectrum", s => s.IslandActivity.ShowSpectrum, (s,v) => s with { IslandActivity = s.IslandActivity with { ShowSpectrum = v } });
        var spectrumColor = form.AddToggle("MusicArtworkSpectrumColor", s => s.IslandActivity.UseArtworkSpectrumColor,
            (s, enabled) => s with { IslandActivity = s.IslandActivity with { UseArtworkSpectrumColor = enabled } },
            isEnabled: s => s.IslandActivity.ShowSpectrum);
        spectrumColor.OnContent = spectrumColor.OffContent = string.Empty;
        form.AddToggle("MusicDynamicWidth", s => s.IslandActivity.CompactDynamicWidth, (s,v) => s with { IslandActivity = s.IslandActivity with { CompactDynamicWidth = v } });
        form.AddToggle("MusicProgress", s => s.IslandActivity.ShowProgress, (s,v) => s with { IslandActivity = s.IslandActivity with { ShowProgress = v } });
        form.AddHeading("LyricsSources");
        var lyricsToggle = form.AddToggle("LyricsEnabled", s => s.Lyrics.Enabled, (s,v) => s with { Lyrics = s.Lyrics with { Enabled = v } });
        _lyricsMode = form.AddChoice("LyricsMode", new[] { (LyricsMode.Online, strings.Get("LyricsOnline")), (LyricsMode.LocalLrc, strings.Get("LyricsLocal")) }, s => s.Lyrics.Mode, (s,v) => s with { Lyrics = s.Lyrics with { Mode = v } });
        var online = new SettingsForm(editor, strings);
        var onlineProviders = Enum.GetValues<LyricsProviderKind>().Where(value => value != LyricsProviderKind.LocalLrc).ToArray();
        online.AddChoice("LyricsProvider", onlineProviders.Select(value => (value, strings.Get("LyricsProvider" + value))),
            s => s.Lyrics.Provider,
            (s,v) => s with { Lyrics = s.Lyrics with { Provider = v, BackupProvider = s.Lyrics.BackupProvider == v ? null : s.Lyrics.BackupProvider } });
        online.AddChoice<ProviderChoice>("LyricsBackupProvider", settings =>
            new[] { (new ProviderChoice(null), strings.Get("LyricsBackupProviderNone")) }
                .Concat(onlineProviders.Where(value => value != settings.Lyrics.Provider)
                    .Select(value => (new ProviderChoice(value), strings.Get("LyricsProvider" + value)))),
            s => new ProviderChoice(s.Lyrics.BackupProvider),
            (s,v) => s with { Lyrics = s.Lyrics with { BackupProvider = v.Value == s.Lyrics.Provider ? null : v.Value } });
        online.AddToggle("LyricsSearchRemainingProviders", s => s.Lyrics.SearchRemainingProviders,
            (s,v) => s with { Lyrics = s.Lyrics with { SearchRemainingProviders = v } });
        form.AddConditionalContent(online, s => s.Lyrics.Mode == LyricsMode.Online);
        var local = new SettingsForm(editor, strings);
        var folderButton = new Button { Content = strings.Get("ChooseFolder") };
        folderButton.Click += async (_, _) => await editor.PickLyricsFolderAsync(windowHandle);
        local.AddRow("LyricsFolder", folderButton); local.Rows.Children.Add(_folder);
        form.AddConditionalContent(local, s => s.Lyrics.Mode == LyricsMode.LocalLrc);
        form.AddHeading("LyricsDisplay");
        var languageTarget = form.AddChoice("LyricsTranslationTargetTitle", new[]
        {
            (LyricsTranslationTarget.SimplifiedChinese, AppLanguageCatalog.All.Single(language => language.Preference == AppLanguagePreference.SimplifiedChinese).NativeName),
            (LyricsTranslationTarget.English, AppLanguageCatalog.All.Single(language => language.Preference == AppLanguagePreference.English).NativeName),
        }, s => s.LyricsTranslationTarget,
            (s,v) => s with { LyricsTranslationTarget = v, LyricsTranslationTargetExplicit = true });
        AutomationProperties.SetAutomationId(languageTarget, "LyricsTranslationTarget");
        form.AddToggle("LyricsCompact", s => s.IslandActivity.ShowLyricsInCompact, (s,v) => s with { IslandActivity = s.IslandActivity with { ShowLyricsInCompact = v } });
        form.AddToggle("VerticalTaskbarLyrics.Text", s => s.IslandAppearance.ShowVerticalTaskbarLyrics,
            (s, enabled) => s with { IslandAppearance = s.IslandAppearance with { ShowVerticalTaskbarLyrics = enabled } });
        form.AddToggle("MusicWindowNextLyricSetting", s => s.Lyrics.ShowMusicWindowNextLyric,
            (s, enabled) => s with { Lyrics = s.Lyrics with { ShowMusicWindowNextLyric = enabled } });
        form.AddToggle("LyricsShowAiLabel", s => s.Lyrics.ShowAiLyricsLabel, (s,v) => s with { Lyrics = s.Lyrics with { ShowAiLyricsLabel = v } });
        form.AddToggle("LyricsSecondary", s => s.Lyrics.SecondaryLyrics, (s,v) => s with { Lyrics = s.Lyrics with { SecondaryLyrics = v } });
        form.Rows.Children.Add(new LyricsFontSizeControl(editor, strings));
        form.AddToggle("LyricsWords", s => s.Lyrics.WordSyncedHighlighting, (s,v) => s with { Lyrics = s.Lyrics with { WordSyncedHighlighting = v } });
        form.AddSlider("LyricsDelay", -30000, 30000, 100, s => s.Lyrics.DelayMilliseconds, (s,v) => s with { Lyrics = s.Lyrics with { DelayMilliseconds = (int)v } }, v => v.ToString("+0;-0;0", strings.Culture) + " ms");
        form.AddToggle("LyricsScrolling", s => s.Lyrics.Scrolling, (s,v) => s with { Lyrics = s.Lyrics with { Scrolling = v } });
        form.AddSlider("LyricsWidth", 80, 610, 10,
            s => s.Lyrics.UnlimitedScrollingWidth ? 610 : s.Lyrics.ScrollingMaxWidth,
            (s,v) => s with { Lyrics = s.Lyrics with { UnlimitedScrollingWidth = v == 610,
                ScrollingMaxWidth = v == 610 ? s.Lyrics.ScrollingMaxWidth : (int)v } },
            v => v == 610 ? strings.Get("LyricsWidthUnlimited") : v.ToString("0", strings.Culture));
        form.AddSlider("LyricsCacheSize", 0, 10, 1,
            s => s.Lyrics.CacheMaximumBytes / 1_000_000_000d,
            (s,v) => s with { Lyrics = s.Lyrics with { CacheMaximumBytes = (long)v * 1_000_000_000 } },
            v => v == 0 ? strings.Get("LyricsCacheDisabled") : v.ToString("0.#########", strings.Culture) + " GB",
            footer: CreateLyricsCacheActions());
        var ai = _aiPreferences = new AiLyricsSettingsCard(editor, experience.AiLyrics, strings, dlc, openDlc);
        Preferences.Children.Add(ai);
        var applications = new SettingsForm(editor, strings);
        Preferences.Children.Add(applications);
        applications.AddHeading("MusicApplications");
        var sourceToggle = applications.AddToggle("MusicAllApplications", s => !s.IslandActivity.UseMediaSourceAllowList && s.IslandActivity.AllowedMediaSourceAppIds.Length == 0,
            (s,v) => s with { IslandActivity = s.IslandActivity with { UseMediaSourceAllowList = !v, AllowedMediaSourceAppIds = v ? [] : sessions.AvailableSources.ToArray() } });
        applications.Rows.Children.Add(_applications);
        var enhancementEntry = new Button
        {
            Content = new TextBlock { Text = strings.Get("DlcManage"), TextWrapping = TextWrapping.Wrap },
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        AutomationProperties.SetAutomationId(enhancementEntry, "NeteaseEnhancementOpenDlc");
        AutomationProperties.SetName(enhancementEntry, strings.Get("NeteaseEnhancementTitle") + " · " + strings.Get("DlcManage"));
        enhancementEntry.Click += (_, _) => openDlc();
        applications.AddRow("NeteaseEnhancementTitle", enhancementEntry, "NeteaseEnhancementEntryDescription");
        _preferenceGroups.AddRange([
            (strings.Get("MusicPlaybackSection"), playbackToggle),
            (strings.Get("LyricsSources"), lyricsToggle),
            (strings.Get("LyricsDisplay"), languageTarget),
            (strings.Get("LyricsGlowTitle"), ai.GlowControl),
            (strings.Get("AiLyricsTitle"), ai.Options),
            (strings.Get("MusicApplications"), sourceToggle),
        ]);
        var scroll = new ScrollViewer { Content = _body, Padding = new(24, 0, 24, 24), HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        scroll.SizeChanged += (_, _) => _body.Width = Math.Clamp(scroll.ActualWidth - 48, 0, 780);
        IsTabStop = true;
        SettingsEditBehavior.Attach(scroll, this);
        Content = scroll;
        Loaded += OnLoaded; Unloaded += OnUnloaded;
        RegisterPropertyChangedCallback(VisibilityProperty, OnVisibilityChanged);
    }
    private StackPanel CreateLyricsCacheActions()
    {
        var clear = new Button { Content = _strings.Get("ClearLyricsCache"), HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetAutomationId(clear, "AiLyricsClearCache");
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        AutomationProperties.SetLiveSetting(status, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        clear.Click += async (_, _) =>
        {
            if (_pageStop is null) return;
            var token = _pageStop.Token;
            clear.IsEnabled = false;
            try
            {
                var dialog = new ContentDialog
                {
                    XamlRoot = XamlRoot,
                    Title = _strings.Get("ClearLyricsCache"),
                    Content = _strings.Get("AiLyricsClearCacheConfirm"),
                    PrimaryButtonText = _strings.Get("AiLyricsClearCache"),
                    CloseButtonText = _strings.Get("CommonCancel"),
                    DefaultButton = ContentDialogButton.Close,
                };
                if (await ContentDialogLifetime.ShowAsync(dialog, token) != ContentDialogResult.Primary) return;
                status.Text = _strings.Get("AiLyricsClearingCache");
                status.Visibility = Visibility.Visible;
                await _experience.ClearLyricsCacheAsync(token);
                status.Text = _strings.Get("AiLyricsCacheCleared");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { status.Visibility = Visibility.Collapsed; }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                status.Text = _strings.Get("LyricsCacheClearFailed");
                status.Visibility = Visibility.Visible;
            }
            finally { clear.IsEnabled = true; }
        };
        return new StackPanel { Spacing = 4, Children = { clear, status } };
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        if (_pageStop is not null) return;
        _pageStop = new(); ++_pageGeneration;
        _nowPlaying.SetActive(_presentationActive && Visibility == Visibility.Visible);
        _refreshMusic.IsEnabled = true;
        _restartStatus.Text = string.Empty;
        _editor.PropertyChanged += OnSettings;
        _media.PropertyChanged += OnMedia;
        _sessions.Changed += OnSessionObserved;
        RequestRefresh();
    }
    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        CancelRefresh();
        _nowPlaying.SetActive(false);
        var pageStop = _pageStop;
        _pageStop = null; ++_pageGeneration;
        pageStop?.Cancel();
        _ = ObserveIconShutdownAsync(_restartWait, pageStop);
        _editor.PropertyChanged -= OnSettings;
        _media.PropertyChanged -= OnMedia;
        _sessions.Changed -= OnSessionObserved;
        var stop = Interlocked.Exchange(ref _iconStop, null);
        stop?.Cancel();
        var job = _iconJob;
        _iconJob = Task.CompletedTask;
        _ = ObserveIconShutdownAsync(job, stop);
        Volatile.Write(ref _sourceList, null);
    }
    private async void OnRefreshMusic(object sender, RoutedEventArgs args)
    {
        if (_pageStop is null || !_refreshMusic.IsEnabled) return;
        _restartWait = RefreshMusicAsync(_pageGeneration, _pageStop.Token);
        await _restartWait;
    }

    private async Task RefreshMusicAsync(long generation, CancellationToken token)
    {
        _refreshMusic.IsEnabled = false;
        _restartStatus.Text = _strings.Get("MusicReconnecting");
        try
        {
            await _experience.RestartAsync(token);
            if (IsCurrentPage(generation)) _restartStatus.Text = _strings.Get("MusicReconnected");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Debug.WriteLine(exception.GetType().Name);
            if (IsCurrentPage(generation)) _restartStatus.Text = _strings.Get("MusicReconnectFailed");
        }
        finally
        {
            if (IsCurrentPage(generation)) _refreshMusic.IsEnabled = true;
        }
    }

    private bool IsCurrentPage(long generation) =>
        generation == _pageGeneration && _pageStop is { IsCancellationRequested: false };

    private void OnSettings(object? sender, PropertyChangedEventArgs args) { if (args.PropertyName == nameof(NativeSettingsEditor.Settings)) RequestRefresh(); }
    private void OnSessionObserved(object? sender, MediaSessionSnapshot snapshot)
    {
        // The allow-list can filter out every player. The active session then
        // stays Empty, even as players are discovered or closed.
        if (Volatile.Read(ref _presentationActive) &&
            !ReferenceEquals(Volatile.Read(ref _sourceList)?.Available, _sessions.AvailableSources))
            DispatcherQueue.TryEnqueue(RequestRefresh);
    }
    private void OnMedia(object? sender, PropertyChangedEventArgs args)
    {
        if (string.IsNullOrEmpty(args.PropertyName) || args.PropertyName is nameof(MediaViewModel.Title) or nameof(MediaViewModel.LyricsLines) or
            nameof(MediaViewModel.CurrentLyricIndex) or nameof(MediaViewModel.LyricsStatusText) or nameof(MediaViewModel.Settings))
        {
            RequestRefresh();
        }
    }
    internal void SetActive(bool active)
    {
        if (_presentationActive == active) return;
        _presentationActive = active;
        _nowPlaying.SetActive(active && Visibility == Visibility.Visible);
        if (CanRefresh) RequestRefresh(); else CancelRefresh();
    }
    private bool CanRefresh => _presentationActive && IsLoaded && _pageStop is not null && Visibility == Visibility.Visible;
    private void RequestRefresh() => _refreshQueue.Request();
    private void CancelRefresh() => _refreshQueue.Cancel();

    private void OnVisibilityChanged(DependencyObject sender, DependencyProperty property)
    {
        _nowPlaying.SetActive(_presentationActive && Visibility == Visibility.Visible);
        if (CanRefresh) RequestRefresh(); else CancelRefresh();
    }
    private void Refresh()
    {
        _folder.Text = _editor.Settings.Lyrics.LocalLrcDirectory;
        var hasTrack = !string.IsNullOrWhiteSpace(_media.Title);
        _lyricsCard.Visibility = hasTrack ? Visibility.Visible : Visibility.Collapsed;
        _nowPlaying.Visibility = hasTrack ? Visibility.Visible : Visibility.Collapsed;
        _emptyPlayback.Visibility = hasTrack ? Visibility.Collapsed : Visibility.Visible;
        _emptyPlayback.Text = _strings.Get("MediaNoSession.Text");
        _nowPlaying.Height = 380;
        RefreshLyrics();
        RefreshSources();
    }

    private void RefreshSources()
    {
        var settings = _editor.Settings.IslandActivity;
        var available = _sessions.AvailableSources;
        var allowed = settings.AllowedMediaSourceAppIds;
        var restricted = settings.UseMediaSourceAllowList || allowed.Length > 0;
        var language = _strings.Culture.Name;
        var previousList = _sourceList;
        if (previousList is not null && ReferenceEquals(previousList.Available, available) &&
            previousList.Restricted == restricted && previousList.Language == language &&
            previousList.Allowed.AsSpan().SequenceEqual(allowed)) return;

        var sources = available.Concat(allowed).Distinct(StringComparer.OrdinalIgnoreCase).Take(512).ToArray();
        Volatile.Write(ref _sourceList, new(available, allowed.ToArray(), restricted, language, sources));
        var selectedIds = restricted ? allowed.ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
        if (previousList?.Language == language && previousList.Displayed.AsSpan().SequenceEqual(sources))
        {
            // Allow-list edits generally only affect checks. Keep keyboard focus,
            // existing images and any in-flight icon reads for the same list.
            for (var i = 0; i < sources.Length; i++)
                _sourceChecks[i].IsChecked = selectedIds?.Contains(sources[i]) ?? true;
            return;
        }

        _iconStop?.Cancel();
        _applications.Children.Clear();
        _sourceChecks.Clear();
        var images = new List<(string Source, Image Image)>(sources.Length);
        foreach (var source in sources)
        {
            var check = new CheckBox { IsChecked = selectedIds?.Contains(source) ?? true };
            _sourceChecks.Add(check);
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
            var icon = new Image { Width = 28, Height = 28 }; images.Add((source, icon)); row.Children.Add(icon);
            var name = WindowsMediaSessionService.FriendlyName(source, _strings);
            var labels = new StackPanel(); labels.Children.Add(new TextBlock { Text = name });
            labels.Children.Add(new TextBlock { Text = source, FontSize = 11, Opacity = 0.6, TextWrapping = TextWrapping.Wrap }); row.Children.Add(labels); check.Content = row;
            AutomationProperties.SetName(check, name);
            check.Click += async (_, _) =>
            {
                var selected = check.IsChecked == true;
                var saved = await _editor.UpdateAsync(s =>
                {
                    var values = s.IslandActivity.UseMediaSourceAllowList || s.IslandActivity.AllowedMediaSourceAppIds.Length > 0
                        ? s.IslandActivity.AllowedMediaSourceAppIds : sources;
                    var list = values.Where(value => !value.Equals(source, StringComparison.OrdinalIgnoreCase)).ToList();
                    if (selected) list.Add(source);
                    return s with { IslandActivity = s.IslandActivity with { UseMediaSourceAllowList = true, AllowedMediaSourceAppIds = list.ToArray() } };
                });
                if (!saved)
                {
                    var current = _editor.Settings.IslandActivity;
                    check.IsChecked = (!current.UseMediaSourceAllowList && current.AllowedMediaSourceAppIds.Length == 0)
                        || current.AllowedMediaSourceAppIds.Contains(source, StringComparer.OrdinalIgnoreCase);
                }
            };
            _applications.Children.Add(check);
        }
        if (sources.Length == 0) _applications.Children.Add(new TextBlock { Text = _strings.Get("MusicApplicationsEmpty"), TextWrapping = TextWrapping.Wrap });
        var previous = _iconJob; var oldStop = _iconStop; _iconStop = new();
        _iconJob = LoadIconsAsync(previous, oldStop, images, _iconStop.Token);
    }

    private static void OnLyricsPointerWheelChanged(object sender, PointerRoutedEventArgs args) =>
        args.Handled = true;

    private sealed record ProviderChoice(LyricsProviderKind? Value);

    private static Border CreateCard(UIElement content, Thickness padding) => new()
    {
        Padding = padding,
        CornerRadius = new CornerRadius(8),
        Style = (Style)Application.Current.Resources["DropSpaceCardStyle"],
        BorderThickness = new Thickness(1),
        Child = content,
    };

    private void RefreshLyrics()
    {
        var hasTrack = !string.IsNullOrWhiteSpace(_media.Title);
        var lines = _media.LyricsLines;
        var lyricsEnabled = _media.Settings.Lyrics.Enabled;
        _lyricsStatus.Text = hasTrack && lyricsEnabled ? _media.LyricsStatusText : string.Empty;
        _lyricsStatus.Visibility = string.IsNullOrWhiteSpace(_lyricsStatus.Text) ? Visibility.Collapsed : Visibility.Visible;
        _lyricsScroll.Visibility = hasTrack && lyricsEnabled && lines.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        var trackChanged = _lyricsTrackRevision != _media.TrackRevision;
        var current = _media.CurrentLyricIndex;
        var previous = _lastHighlightedLyric;
        _lastHighlightedLyric = current;
        var options = LyricsRowOptions.From(_media.Settings);
        var countChanged = lines.Count != _displayedLines.Count;
        var changed = trackChanged || !ReferenceEquals(lines, _displayedLines) || options != _rowOptions;
        _lyricsTrackRevision = _media.TrackRevision;
        _displayedLines = lines;
        _rowOptions = options;

        // Keep indices stable through incremental translations. Only the viewport and
        // its small scroll buffer get native controls, even for a multi-hour recording.
        if (countChanged)
        {
            _lyricsRows.ItemsSource = lines.Count == 0 ? null : Enumerable.Range(0, lines.Count).ToList();
        }
        else if (changed)
        {
            foreach (var (index, row) in _realizedLyrics)
                UpdateLyricRow(row, lines[index]);
        }
        if (previous != current)
        {
            if (_realizedLyrics.TryGetValue(previous, out var oldRow)) SetLyricActive(oldRow, false);
            if (_realizedLyrics.TryGetValue(current, out var newRow)) SetLyricActive(newRow, true);
        }
        if (trackChanged || countChanged || current < 0 || (changed && _realizedLyrics.ContainsKey(current)))
            _lastCenteredLyric = -1;
        if (_lyricsScroll.Visibility != Visibility.Visible || !_lyricsScroll.IsLoaded) return;
        if (current < 0 || current >= lines.Count)
        {
            if (trackChanged || countChanged) _lyricsScroll.ChangeView(null, 0, null, true);
            return;
        }
        if (current == _lastCenteredLyric || _lyricsScroll.ViewportHeight <= 0) return;

        try
        {
            // GetOrCreateElement establishes a layout anchor after an external seek.
            // Scope positioning to the inner viewer so playback never moves settings.
            var realized = _realizedLyrics.TryGetValue(current, out var row);
            row ??= (StackPanel)_lyricsRows.GetOrCreateElement(current);
            if (!realized || changed || row.ActualHeight <= 0) _lyricsRows.UpdateLayout();
            if (row.ActualHeight <= 0) return;
            var point = row.TransformToVisual(_lyricsScroll).TransformPoint(new Point(0, 0));
            var target = Math.Max(0, _lyricsScroll.VerticalOffset + point.Y - _lyricsScroll.Padding.Top -
                Math.Max(0, (_lyricsScroll.ViewportHeight - row.ActualHeight) / 2));
            if (Math.Abs(target - _lyricsScroll.VerticalOffset) > 0.25)
                _lyricsScroll.ChangeView(null, target, null, _media.IsReducedMotion);
            _lastCenteredLyric = current;
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
        {
            Debug.WriteLine($"DropSpace lyrics scroll positioning failed: {exception.GetType().Name}");
        }
    }
    private void OnLyricLayoutChanged(object sender, SizeChangedEventArgs args)
    {
        _lastCenteredLyric = -1;
        RequestRefresh();
    }

    private void UpdateLyricRow(StackPanel row, LyricsLine line)
    {
        var original = (TextBlock)row.Children[0];
        if (original.Text != line.Text) original.Text = line.Text;
        if (original.FontSize != _media.Settings.Lyrics.OriginalFontSize)
            original.FontSize = _media.Settings.Lyrics.OriginalFontSize;
        var secondary = LyricsDisplayPolicy.SecondaryPresentation(line, LyricsTranslationTargetPolicy.ToLanguageTag(_media.Settings.LyricsTranslationTarget),
            _media.Settings.Lyrics.Enabled && _media.Settings.Lyrics.SecondaryLyrics, _media.Settings.Lyrics.ShowAiLyricsLabel);
        if (row.Children.Count == 1 && !string.IsNullOrEmpty(secondary))
            row.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.72 });
        if (row.Children.Count > 1)
        {
            var translation = (TextBlock)row.Children[1];
            var text = secondary ?? string.Empty;
            if (translation.Text != text) translation.Text = text;
            if (translation.FontSize != _media.Settings.Lyrics.TranslationFontSize)
                translation.FontSize = _media.Settings.Lyrics.TranslationFontSize;
            translation.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    private static void SetLyricActive(StackPanel row, bool active)
    {
        ((TextBlock)row.Children[0]).FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        row.Opacity = active ? 1 : 0.58;
    }

    private async Task LoadIconsAsync(Task previous, CancellationTokenSource? oldStop, List<(string Source, Image Image)> images, CancellationToken token)
    {
        try
        {
            try
            {
                await previous.ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                // A superseded icon job must not poison the replacement job.
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                Debug.WriteLine($"DropSpace media icon job predecessor failed: {exception.GetType().Name}");
            }

            foreach (var (source, image) in images)
            {
                if (token.IsCancellationRequested) break;
                try
                {
                    var icon = await _icons.LoadAsync(source, token).ConfigureAwait(true);
                    if (!token.IsCancellationRequested) image.Source = icon;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    Debug.WriteLine($"DropSpace media icon load failed for {source}: {exception.GetType().Name}");
                }
            }
        }
        finally
        {
            oldStop?.Dispose();
        }
    }

    private static async Task ObserveIconShutdownAsync(Task job, CancellationTokenSource? stop)
    {
        try
        {
            await job.ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Debug.WriteLine($"DropSpace media icon shutdown failed: {exception.GetType().Name}");
        }
        finally
        {
            stop?.Dispose();
        }
    }
}
