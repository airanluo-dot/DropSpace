using System.ComponentModel;
using System.Threading.Channels;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DropSpace.Core.Abstractions;
using Microsoft.Extensions.Logging;
using DropSpace.App.Services;
using DropSpace.App.Services.Widgets;
using DropSpace.Core.Widgets;
using Microsoft.UI.Dispatching;

namespace DropSpace.App.ViewModels;

/// <summary>Reference-counted visible surfaces own sampling; widget data never requests presence.</summary>
public sealed class WidgetViewModel : ObservableObject, IAsyncDisposable
{
    private readonly MainViewModel _main;
    private readonly NativeWidgetDataService _data;
    private readonly DispatcherQueue _dispatcher;
    private readonly HashSet<object> _visibleOwners = [];
    private readonly Channel<bool> _visibility = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
    private readonly Task _worker;
    private WidgetDataSnapshot? _snapshot;
    private WidgetLayout _lastLayout;
    private bool _lastEnabled, _lastClipboardPaused;
    private bool _disposed;
    private readonly System.Diagnostics.Stopwatch _stopwatch = new();
    private readonly IAppStringLocalizer _strings;
    public WidgetCountdown FocusTimer { get; } = new(TimeSpan.FromMinutes(25));
    public WidgetCountdown Countdown { get; } = new(TimeSpan.FromMinutes(5));
    public void ToggleTimer(NativeWidgetId id)
    {
        (id == NativeWidgetId.FocusTimer ? FocusTimer : Countdown).Toggle();
        OnPropertyChanged(nameof(StopwatchText));
    }
    public void ResetTimer(NativeWidgetId id)
    {
        (id == NativeWidgetId.FocusTimer ? FocusTimer : Countdown).Reset();
        OnPropertyChanged(nameof(StopwatchText));
    }
    public string TimerActionLabel(NativeWidgetId id) => _strings.Get(
        (id == NativeWidgetId.FocusTimer ? FocusTimer : Countdown).IsRunning ? "StopwatchPause" : "StopwatchStart");
    public void SetTimerDuration(NativeWidgetId id, int minutes)
    {
        (id == NativeWidgetId.FocusTimer ? FocusTimer : Countdown).SetDuration(TimeSpan.FromMinutes(minutes));
        OnPropertyChanged(nameof(StopwatchText));
    }
    public string TimerDurationLabel(int minutes) => _strings.Format("WidgetTimerMinutesFormat", minutes);
    public string Text(string key) => _strings.Get(key);
    internal long ReserveMainNavigation() => _main.ReserveNavigation();
    internal bool IsMainNavigationCurrent(long revision) => !_disposed && _main.IsNavigationCurrent(revision);

    public async Task<bool> OpenPinnedAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_disposed) return false;
        return await OpenPinnedAsync(ReserveMainNavigation(), cancellationToken);
    }

    internal async Task<bool> OpenPinnedAsync(long navigationRevision, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsMainNavigationCurrent(navigationRevision)) return false;
        // Navigation publishes its destination before loading the shared collection.
        // Let that load finish; retiring this temporary view cancels only its result presentation.
        await _main.NavigateAsync("Pinned", navigationRevision);
        cancellationToken.ThrowIfCancellationRequested();
        return IsMainNavigationCurrent(navigationRevision) && _main.CurrentSection == "Pinned";
    }
    public System.Globalization.CultureInfo Culture => _strings.Culture;
    public WidgetViewModel(MainViewModel main, NativeWidgetDataService data, DispatcherQueue dispatcher, IAppStringLocalizer strings, ILogger<WidgetViewModel> logger)
    {
        _main = main; _data = data; _dispatcher = dispatcher;
        _strings = strings;
        _lastLayout = Layout;
        _lastEnabled = Enabled;
        _lastClipboardPaused = ClipboardPaused;
        StopwatchToggleCommand = new RelayCommand(() => { if (_stopwatch.IsRunning) _stopwatch.Stop(); else _stopwatch.Start(); OnPropertyChanged(nameof(StopwatchText)); });
        StopwatchResetCommand = new RelayCommand(() => { _stopwatch.Reset(); OnPropertyChanged(nameof(StopwatchText)); });
        ClipboardPauseCommand = new AsyncRelayCommand(async () =>
        {
            try { await _main.SetClipboardPausedAsync(!_main.IsClipboardPaused); }
            catch (Exception exception) { logger.LogWarning("Widget clipboard action failed ({Category}).", exception.GetType().Name); }
        });
        main.PropertyChanged += OnSettingsChanged; data.Changed += OnDataChanged;
        _worker = RunAsync();
    }
    public WidgetLayout Layout => _main.Settings.Widgets.Layout;
    public bool Enabled => _main.Settings.Widgets.Enabled;
    public string StopwatchText
    {
        get
        {
            var elapsed = _stopwatch.Elapsed;
            return $"{(int)elapsed.TotalMinutes:00}:{elapsed.Seconds:00}";
        }
    }
    public bool StopwatchRunning => _stopwatch.IsRunning;
    public string StopwatchActionLabel => _strings.Get(_stopwatch.IsRunning ? "StopwatchPause" : "StopwatchStart");
    public string ClipboardPauseLabel => _strings.Get(_main.IsClipboardPaused ? "ClipboardIslandResume" : "ClipboardIslandPause");
    public bool ClipboardPaused => _main.IsClipboardPaused;
    public IRelayCommand StopwatchToggleCommand { get; }
    public IRelayCommand StopwatchResetCommand { get; }
    public IAsyncRelayCommand ClipboardPauseCommand { get; }
    public Task OpenSettingsAsync() => _main.NavigateAsync("Settings");
    public WidgetDataSnapshot? Snapshot { get => _snapshot; private set => SetProperty(ref _snapshot, value); }
    public void SetVisible(object owner, bool visible)
    {
        if (_disposed) return;
        if (!(visible ? _visibleOwners.Add(owner) : _visibleOwners.Remove(owner))) return;
        _visibility.Writer.TryWrite(Enabled && _visibleOwners.Count > 0);
    }
    private async Task RunAsync()
    {
        await foreach (var visible in _visibility.Reader.ReadAllAsync().ConfigureAwait(false))
            await _data.SetVisibleAsync(visible).ConfigureAwait(false);
    }
    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(MainViewModel.Settings)) return;
        var layout = Layout;
        // Settings normalization can return a fresh list for unrelated edits.
        // Do not destroy a live timer popup or restart sampling in that case.
        if (_lastLayout.Compact != layout.Compact || !_lastLayout.Expanded.SequenceEqual(layout.Expanded))
            OnPropertyChanged(nameof(Layout));
        _lastLayout = layout;
        if (_lastEnabled != Enabled)
        {
            _lastEnabled = Enabled;
            OnPropertyChanged(nameof(Enabled));
            _visibility.Writer.TryWrite(Enabled && _visibleOwners.Count > 0);
        }
        if (_lastClipboardPaused != ClipboardPaused)
        {
            _lastClipboardPaused = ClipboardPaused;
            OnPropertyChanged(nameof(ClipboardPauseLabel));
        }
    }
    // The view reads elapsed time together with each sample. Stopwatch commands
    // still notify immediately, independently of the one-second sample clock.
    private void OnDataChanged(object? sender, WidgetDataSnapshot snapshot) =>
        _dispatcher.TryEnqueue(() => { if (!_disposed) Snapshot = snapshot; });
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true; _main.PropertyChanged -= OnSettingsChanged; _data.Changed -= OnDataChanged;
        _visibility.Writer.TryComplete(); await _worker.ConfigureAwait(false);
        await _data.SetVisibleAsync(false).ConfigureAwait(false);
    }
}
