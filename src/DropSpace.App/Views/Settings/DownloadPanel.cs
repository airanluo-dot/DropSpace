using System.ComponentModel;
using System.Collections.ObjectModel;
using DropSpace.App.ViewModels;
using DropSpace.Core.Abstractions;
using DropSpace.Core.Downloads;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace DropSpace.App.Views.Settings;

/// <summary>Only owns presentation. Task lifetime and debounced settings saves belong to app services.</summary>
public sealed class DownloadPanel : UserControl
{
    private readonly NativeSettingsEditor _editor;
    private readonly IAppStringLocalizer _strings;
    private readonly nint _window;
    private readonly TextBox _url = new();
    private readonly TextBox _directory = new();
    private readonly TextBox _name = new();
    private readonly TextBox _defaultDirectory = new();
    private readonly TextBlock _error = new() { TextWrapping = TextWrapping.Wrap };
    private readonly ListView _tasks;
    private readonly ObservableCollection<TaskRow> _rows = [];
    private readonly Dictionary<Guid, TaskRow> _rowsById = [];
    private readonly Button _moreHistory;
    private int _historyLimit = 50;
    private readonly ToggleSwitch _automaticConnections = new() { MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
    private readonly Grid _manualConnections;
    private readonly TextBlock _connectionsHint = new() { TextWrapping = TextWrapping.Wrap, Opacity = .72 };
    private readonly Slider _connections = new() { Minimum = 1, Maximum = 256, StepFrequency = 1, SmallChange = 1 };
    private readonly NumberBox _connectionsNumber = new() { Minimum = 1, Maximum = 256, SmallChange = 1, Width = 100, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
    private readonly Slider _speed = new() { Minimum = 0, Maximum = 1024, StepFrequency = 1, SmallChange = 1 };
    private readonly NumberBox _speedNumber = new() { Minimum = 0, Maximum = 1024, SmallChange = 1, Width = 100, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
    private readonly TextBlock _speedLabel = new() { TextWrapping = TextWrapping.Wrap };
    private readonly ComboBox _concurrentDownloads = new() { ItemsSource = new[] { 1, 2, 3 }, MinWidth = 100, HorizontalAlignment = HorizontalAlignment.Left };
    private bool _syncing;
    private volatile bool _loaded;
    private volatile bool _active;
    private bool CanRefresh => _loaded && _active;
    private readonly HashSet<uint> _limitPointers = [];
    private string _lastDefaultDirectory;
    private bool _defaultDirectoryDirty;
    private int _defaultDirectoryEditVersion;
    private int _savingDirectories;
    private int _savingDirectoryVersion = -1;
    private Task _directorySave = Task.CompletedTask;

    public DownloadPanel(NativeSettingsEditor editor, IAppStringLocalizer strings, nint windowHandle)
    {
        _editor = editor; _strings = strings; _window = windowHandle;
        _tasks = new ListView { SelectionMode = ListViewSelectionMode.None, MaxHeight = 600, IsItemClickEnabled = false };
        _tasks.ItemTemplate = (DataTemplate)Microsoft.UI.Xaml.Markup.XamlReader.Load(
            "<DataTemplate xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\"><Grid /></DataTemplate>");
        _tasks.ContainerContentChanging += (_, args) =>
        {
            if (args.ItemContainer.ContentTemplateRoot is not Grid host) return;
            var card = host.Children.OfType<TaskCard>().FirstOrDefault();
            if (args.InRecycleQueue) { card?.Unbind(); return; }
            if (args.Item is not TaskRow row) return;
            if (card is null) { card = new TaskCard(this, row.Snapshot); host.Children.Add(card); }
            card.Bind(row);
            args.ItemContainer.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            args.Handled = true;
        };
        _lastDefaultDirectory = editor.DefaultDownloadDirectory;
        var body = new StackPanel { Spacing = 18 };
        var form = new StackPanel { Spacing = 12 };
        form.Children.Add(Heading("DownloadCustom"));
        form.Children.Add(Row("DownloadUrl", _url));
        form.Children.Add(Row("DownloadSaveTo", FolderRow(_directory, false)));
        form.Children.Add(Row("DownloadFileName", _name));
        _name.PlaceholderText = strings.Get("DownloadAutoName");
        var buttons = new DownloadActionPanel();
        var start = Button("DownloadStart", async () =>
        {
            var url = _url.Text;
            var directory = _directory.Text;
            var name = _name.Text;
            await editor.Downloads.EnqueueAsync(url, directory, name);
            if (_url.Text == url && _directory.Text == directory && _name.Text == name)
            {
                _url.Text = "";
                _name.Text = "";
                _directory.Text = editor.DefaultDownloadDirectory;
            }
            Render();
        });
        buttons.Children.Add(start);
        buttons.Children.Add(Button("DownloadOpenFolder", () => { editor.OpenDownloadFolder(_directory.Text); return Task.CompletedTask; }));
        form.Children.Add(buttons); form.Children.Add(_error); form.Children.Add(_tasks);
        _tasks.ItemsSource = _rows;
        _moreHistory = Button("DownloadMoreHistory", () => { _historyLimit += 50; Render(); return Task.CompletedTask; });
        _moreHistory.Visibility = Visibility.Collapsed;
        form.Children.Add(_moreHistory);
        body.Children.Add(Card(form));
        var settings = new StackPanel { Spacing = 12 };
        settings.Children.Add(Heading("DownloadSettings"));
        settings.Children.Add(Row("DownloadConcurrentCount", _concurrentDownloads));
        var connectionHeader = new Grid { ColumnSpacing = 12 };
        connectionHeader.ColumnDefinitions.Add(new());
        connectionHeader.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        connectionHeader.Children.Add(new TextBlock
        {
            Text = strings.Get("DownloadConnections"), TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        });
        var automaticLabel = strings.Get("DownloadConnectionsAutomatic");
        _automaticConnections.OnContent = _automaticConnections.OffContent = automaticLabel;
        AutomationProperties.SetName(_automaticConnections, strings.Get("DownloadConnections") + " · " + automaticLabel);
        AutomationProperties.SetAutomationId(_automaticConnections, "DownloadConnectionsAutomatic");
        Grid.SetColumn(_automaticConnections, 1);
        connectionHeader.Children.Add(_automaticConnections);
        settings.Children.Add(connectionHeader);
        _manualConnections = SliderRow(_connections, _connectionsNumber);
        settings.Children.Add(_manualConnections);
        settings.Children.Add(_connectionsHint);
        settings.Children.Add(Row("DownloadSpeed", SliderRow(_speed, _speedNumber)));
        settings.Children.Add(_speedLabel);
        settings.Children.Add(Row("DownloadDefaultDirectory", FolderRow(_defaultDirectory, true)));
        body.Children.Add(Card(settings)); Content = body;
        NameControl(_url, "DownloadUrl"); NameControl(_directory, "DownloadSaveTo"); NameControl(_name, "DownloadFileName");
        NameControl(_defaultDirectory, "DownloadDefaultDirectory");
        NameControl(_concurrentDownloads, "DownloadConcurrentCount");
        NameControl(_connections, "DownloadConnections"); NameControl(_connectionsNumber, "DownloadConnections");
        NameControl(_speed, "DownloadSpeed"); NameControl(_speedNumber, "DownloadSpeed");
        _directory.Text = editor.DefaultDownloadDirectory;
        RefreshSettings(force: true);
        _concurrentDownloads.SelectionChanged += (_, _) =>
        {
            if (_concurrentDownloads.SelectedIndex >= 0)
                LimitsChanged(null, null, _concurrentDownloads.SelectedIndex + 1);
        };
        _automaticConnections.Toggled += async (_, _) =>
        {
            if (_syncing) return;
            UpdateConnectionMode();
            editor.QueueDownloadLimits(null, null, null, automatic: _automaticConnections.IsOn);
            await editor.FlushDownloadLimitsAsync();
        };
        _connections.ValueChanged += (_, args) => LimitsChanged(args.NewValue, null);
        _speed.ValueChanged += (_, args) => LimitsChanged(null, args.NewValue);
        _connectionsNumber.ValueChanged += (_, args) => LimitsChanged(args.NewValue, null);
        _speedNumber.ValueChanged += (_, args) => LimitsChanged(null, args.NewValue);
        foreach (var slider in new[] { _connections, _speed })
        {
            slider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, args) =>
            {
                var point = args.GetCurrentPoint(slider);
                if (point.IsInContact || point.Properties.IsLeftButtonPressed) _limitPointers.Add(args.Pointer.PointerId);
            }), true);
            slider.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(FinishLimitPointer), true);
            slider.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(FinishLimitPointer), true);
            slider.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(FinishLimitPointer), true);
            slider.LostFocus += async (_, _) => { if (_limitPointers.Count == 0) await editor.FlushDownloadLimitsAsync(); };
        }
        _connectionsNumber.LostFocus += async (_, _) => await editor.FlushDownloadLimitsAsync();
        _speedNumber.LostFocus += async (_, _) => await editor.FlushDownloadLimitsAsync();
        _defaultDirectory.TextChanged += (_, _) =>
        {
            if (_syncing) return;
            _defaultDirectoryDirty = true;
            ++_defaultDirectoryEditVersion;
        };
        _defaultDirectory.LostFocus += async (_, _) => await SaveDirectoryAsync();
        Loaded += (_, _) =>
        {
            if (_loaded) return; _loaded = true;
            editor.PropertyChanged += SettingsChanged; editor.Downloads.Changed += DownloadsChanged;
            editor.Downloads.TaskChanged += TaskChanged;
            if (CanRefresh) { RefreshSettings(); Render(); }
        };
        Unloaded += async (_, _) =>
        {
            _limitPointers.Clear();
            _loaded = false; editor.PropertyChanged -= SettingsChanged;
            editor.Downloads.Changed -= DownloadsChanged; editor.Downloads.TaskChanged -= TaskChanged;
            await editor.FlushDownloadLimitsAsync();
            await SaveDirectoryAsync();
        };
    }
    internal void SetActive(bool active)
    {
        if (_active == active) return;
        _active = active;
        if (CanRefresh) { RefreshSettings(); Render(); }
    }
    private async void FinishLimitPointer(object sender, PointerRoutedEventArgs args)
    {
        if (!_limitPointers.Remove(args.Pointer.PointerId)) return;
        await _editor.FlushDownloadLimitsAsync();
        RefreshSettings();
    }
    private FrameworkElement FolderRow(TextBox input, bool saveDefault)
    {
        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new()); grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        grid.Children.Add(input);
        var select = Button("DownloadChoose", async () =>
        {
            if (await _editor.PickDownloadFolderAsync(_window) is { } path)
            { input.Text = path; if (saveDefault) await SaveDirectoryAsync(); }
        });
        Grid.SetColumn(select, 1); grid.Children.Add(select); return grid;
    }
    internal Task SaveDirectoryAsync()
    {
        if (_syncing) return _directorySave;
        if (!_defaultDirectoryDirty) { RefreshSettings(); return _directorySave; }
        if (_savingDirectoryVersion == _defaultDirectoryEditVersion) return _directorySave;
        var value = _defaultDirectory.Text.Trim();
        if (_savingDirectories == 0 && value == _editor.DefaultDownloadDirectory)
        {
            _defaultDirectoryDirty = false;
            RefreshSettings();
            return Task.CompletedTask;
        }
        _savingDirectoryVersion = _defaultDirectoryEditVersion;
        return _directorySave = SaveDirectoryCoreAsync(value, _savingDirectoryVersion);
    }

    private async Task SaveDirectoryCoreAsync(string value, int editVersion)
    {
        ++_savingDirectories;
        try { await _editor.UpdateAsync(settings => settings with { DefaultDownloadDirectory = value }); }
        finally
        {
            --_savingDirectories;
            if (editVersion == _defaultDirectoryEditVersion) _defaultDirectoryDirty = false;
            RefreshSettings();
        }
    }
    private void LimitsChanged(double? connections, double? speed, int? concurrentDownloads = null)
    {
        if (_syncing || connections is { } c && !double.IsFinite(c) || speed is { } s && !double.IsFinite(s)) return;
        _syncing = true;
        if (connections is { } count) _connections.Value = _connectionsNumber.Value = Math.Clamp(Math.Round(count), 1, 256);
        if (speed is { } rate) _speed.Value = _speedNumber.Value = Math.Clamp(Math.Round(rate), 0, 1024);
        if (concurrentDownloads is { } tasks) _concurrentDownloads.SelectedIndex = Math.Clamp(tasks, 1, 3) - 1;
        UpdateSpeedLabel();
        _syncing = false;
        // Integer MiB/s throughout: zero = unlimited, one step = 1,048,576 bytes/s.
        _editor.QueueDownloadLimits(connections is not null ? (int)_connections.Value : null,
            speed is not null ? (long)_speed.Value * 1_048_576 : null,
            concurrentDownloads is not null ? _concurrentDownloads.SelectedIndex + 1 : null);
    }
    private void SettingsChanged(object? sender, PropertyChangedEventArgs args)
    { if (args.PropertyName == nameof(NativeSettingsEditor.Settings)) RefreshSettings(); }
    private void RefreshSettings(bool force = false)
    {
        if (!force && !CanRefresh) return;
        _syncing = true;
        var directory = _editor.DefaultDownloadDirectory;
        if (_directory.Text == _lastDefaultDirectory) _directory.Text = directory;
        _lastDefaultDirectory = directory;
        if (_limitPointers.Count == 0 && !_editor.HasPendingDownloadLimits)
        {
            _connections.Value = _connectionsNumber.Value = _editor.Settings.MaxDownloadConnections;
            _automaticConnections.IsOn = _editor.Settings.AutomaticDownloadConnections;
            UpdateConnectionMode();
            _concurrentDownloads.SelectedIndex = _editor.Settings.MaxConcurrentDownloads - 1;
            _speed.Value = _speedNumber.Value = _editor.Settings.DownloadSpeedLimitBytesPerSecond / 1_048_576d;
        }
        if (!_defaultDirectoryDirty && _savingDirectories == 0 && _defaultDirectory.FocusState == FocusState.Unfocused)
            _defaultDirectory.Text = directory;
        UpdateSpeedLabel(); _syncing = false;
    }
    private void UpdateConnectionMode()
    {
        var automatic = _automaticConnections.IsOn;
        _manualConnections.Visibility = automatic ? Visibility.Collapsed : Visibility.Visible;
        _connectionsHint.Text = _strings.Get(automatic ? "DownloadConnectionsAutomaticHint" : "DownloadConnectionsHint");
    }
    private void UpdateSpeedLabel() => _speedLabel.Text = _speed.Value == 0 ? _strings.Get("DownloadUnlimited") : string.Create(_strings.Culture, $"{_speed.Value:0} MiB/s");
    private void Render()
    {
        if (!CanRefresh) return;
        var tasks = _editor.Downloads.GetVisibleTasks(_historyLimit, out var hasMore);
        _moreHistory.Visibility = hasMore ? Visibility.Visible : Visibility.Collapsed;
        _tasks.Visibility = tasks.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        var first = 0;
        while (first < tasks.Count && first < _rows.Count && _rows[first].Snapshot.Id == tasks[first].Id)
        {
            _rows[first].Update(tasks[first]);
            first++;
        }

        // Remove obsolete history before positioning survivors. Removing the
        // first task should generate one list removal and keep the other cards.
        if (first < _rows.Count)
        {
            var keep = new HashSet<Guid>(tasks.Count - first);
            for (var i = first; i < tasks.Count; i++) keep.Add(tasks[i].Id);
            for (var i = _rows.Count - 1; i >= first; i--)
            {
                var id = _rows[i].Snapshot.Id;
                if (keep.Contains(id)) continue;
                _rowsById.Remove(id);
                _rows.RemoveAt(i);
            }
        }
        for (var index = first; index < tasks.Count; index++)
        {
            var item = tasks[index];
            if (_rowsById.TryGetValue(item.Id, out var row))
            {
                row.Update(item);
                if (!ReferenceEquals(_rows[index], row)) _rows.Move(_rows.IndexOf(row), index);
            }
            else
            {
                row = new TaskRow(item);
                _rowsById.Add(item.Id, row);
                _rows.Insert(index, row);
            }
        }
        if (_editor.Downloads.RecoveryError is not null) _error.Text = _strings.Get("DownloadRecoveryWarning");
        else if (_error.Text == _strings.Get("DownloadRecoveryWarning")) _error.Text = "";
    }
    private void DownloadsChanged(object? sender, EventArgs args)
    {
        if (!CanRefresh) return;
        DispatcherQueue.TryEnqueue(() => { if (CanRefresh) Render(); });
    }
    private void TaskChanged(object? sender, DownloadTaskSnapshot item)
    {
        if (!CanRefresh) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!CanRefresh) return;
            // An earlier progress callback can reach the dispatcher after
            // completion. Read the current run even if the wall clock moved.
            var current = _editor.Downloads.FindTask(item.Id);
            if (current is null || !_rowsById.TryGetValue(item.Id, out var row) || row.Snapshot.State != current.State) Render();
            else row.Update(current);
        });
    }
    private sealed class TaskRow(DownloadTaskSnapshot snapshot)
    {
        public DownloadTaskSnapshot Snapshot { get; private set; } = snapshot;
        public event Action<DownloadTaskSnapshot>? Changed;
        public void Update(DownloadTaskSnapshot item)
        {
            if (item.RunId < Snapshot.RunId || item == Snapshot) return;
            Snapshot = item; Changed?.Invoke(item);
        }
    }
    private TextBlock Heading(string key) => new() { Text = _strings.Get(key), FontSize = 18, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    private void NameControl(DependencyObject control, string key) { AutomationProperties.SetName(control, _strings.Get(key)); AutomationProperties.SetAutomationId(control, key); }
    private Button Button(string key, Func<Task> action, params string[] alternateKeys)
    {
        var button = DownloadActionPanel.Create(_strings.Get(key), ActionSymbol(key),
            alternateKeys.Select(_strings.Get).ToArray()); NameControl(button, key);
        button.Click += async (_, _) =>
        {
            button.IsEnabled = false; _error.Text = "";
            try { await action(); }
            catch (Exception error) when (error is not OutOfMemoryException)
            { _error.Text = _strings.Get("DownloadError"); }
            finally { button.IsEnabled = true; }
        };
        return button;
    }
    private static string ActionSymbol(string key) => key switch
    {
        "DownloadStart" => "arrow.down.circle",
        "DownloadOpenFolder" or "DownloadChoose" => "folder",
        "DownloadPause" => "pause",
        "DownloadResume" => "play",
        "DownloadCancel" => "xmark.circle",
        "DownloadRetry" => "arrow.clockwise",
        "DownloadRemoveHistory" => "trash",
        "DownloadMoreHistory" => "chevron.down",
        _ => "ellipsis.circle",
    };
    private FrameworkElement Row(string key, FrameworkElement control)
    {
        var row = new StackPanel { Spacing = 4 };
        row.Children.Add(new TextBlock { Text = _strings.Get(key), TextWrapping = TextWrapping.Wrap }); row.Children.Add(control); return row;
    }
    private static Grid SliderRow(Slider slider, NumberBox number)
    {
        var grid = new Grid { ColumnSpacing = 12 }; grid.ColumnDefinitions.Add(new()); grid.ColumnDefinitions.Add(new() { Width = new GridLength(100) });
        grid.Children.Add(slider); Grid.SetColumn(number, 1); grid.Children.Add(number); return grid;
    }
    private static Border Card(UIElement body) => new()
    {
        Padding = new(16), CornerRadius = new(8), BorderThickness = new(1),
        Style = (Style)Application.Current.Resources["DropSpaceCardStyle"],
        Child = body,
    };
    private sealed class TaskCard : UserControl
    {
        private readonly DownloadPanel _owner;
        private readonly TextBlock _name = new() { TextWrapping = TextWrapping.Wrap, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        private readonly TextBlock _detail = new() { TextWrapping = TextWrapping.Wrap };
        private readonly ProgressBar _progress = new() { Minimum = 0, Maximum = 100 };
        private readonly Button _primary, _secondary;
        private DownloadTaskState? _renderedState;
        private TaskRow? _row;
        private DownloadTaskSnapshot _item;
        public TaskCard(DownloadPanel owner, DownloadTaskSnapshot item)
        {
            _owner = owner; _item = item;
            var body = new StackPanel { Spacing = 8 }; body.Children.Add(_name); body.Children.Add(_detail); body.Children.Add(_progress);
            // A wrapping panel keeps actions reachable at large text scales and compact widths.
            var actions = new DownloadActionPanel();
            _primary = owner.Button("DownloadPause", () => _item.State switch
                {
                    DownloadTaskState.Queued or DownloadTaskState.DownloadingFile => owner._editor.Downloads.PauseAsync(_item.Id),
                    DownloadTaskState.Paused or DownloadTaskState.Failed => owner._editor.Downloads.ResumeAsync(_item.Id),
                    _ => Task.CompletedTask,
                },
                "DownloadPause", "DownloadResume", "DownloadRetry");
            _secondary = owner.Button("DownloadCancel", () => _item.State is DownloadTaskState.Completed or DownloadTaskState.Cancelled
                ? owner._editor.Downloads.RemoveHistoryAsync(_item.Id) : owner._editor.Downloads.CancelAsync(_item.Id),
                "DownloadCancel", "DownloadRemoveHistory");
            actions.Children.Add(_primary); actions.Children.Add(_secondary);
            actions.Children.Add(owner.Button("DownloadOpenFolder", () =>
                { owner._editor.OpenDownloadFolder(Path.GetDirectoryName(_item.OutputPath)!); return Task.CompletedTask; }));
            body.Children.Add(actions); Content = Card(body);
        }
        private void SetAction(Button button, string key)
        {
            DownloadActionPanel.SetContent(button, _owner._strings.Get(key), ActionSymbol(key));
            _owner.NameControl(button, key);
        }
        public void Unbind() { if (_row is not null) _row.Changed -= Update; _row = null; }
        public void Bind(TaskRow row) { Unbind(); _row = row; row.Changed += Update; Update(row.Snapshot); }
        public void Update(DownloadTaskSnapshot item)
        {
            if (_renderedState is null || _item.OutputPath != item.OutputPath)
            {
                var name = Path.GetFileName(item.OutputPath);
                _name.Text = name;
                AutomationProperties.SetName(_progress, name);
            }
            _item = item;
            var total = item.TotalBytes is { } size ? string.Create(_owner._strings.Culture, $"{size / 1_048_576d:0.00} MiB") : _owner._strings.Get("DownloadUnknownSize");
            _detail.Text = _owner._strings.Get("DownloadState" + item.State) + " · " +
                string.Create(_owner._strings.Culture, $"{item.DownloadedBytes / 1_048_576d:0.00} / {total} · {item.BytesPerSecond / 1_048_576d:0.00} MiB/s · ") +
                _owner._strings.Format("DownloadActiveConnections", item.ActiveConnections);
            _progress.IsIndeterminate = item.TotalBytes is null && item.State is DownloadTaskState.Queued or DownloadTaskState.DownloadingFile;
            _progress.Value = item.State == DownloadTaskState.Completed ? 100 :
                item.TotalBytes is > 0 ? Math.Clamp(item.DownloadedBytes * 100d / item.TotalBytes.Value, 0, 100) : 0;
            if (_renderedState != item.State)
            {
                _renderedState = item.State;
                var primaryKey = item.State == DownloadTaskState.Paused ? "DownloadResume" :
                    item.State == DownloadTaskState.Failed ? "DownloadRetry" : "DownloadPause";
                var terminal = item.State is DownloadTaskState.Completed or DownloadTaskState.Cancelled;
                _primary.Visibility = item.State is DownloadTaskState.Queued or DownloadTaskState.DownloadingFile or
                    DownloadTaskState.Paused or DownloadTaskState.Failed ? Visibility.Visible : Visibility.Collapsed;
                SetAction(_primary, primaryKey);
                SetAction(_secondary, terminal ? "DownloadRemoveHistory" : "DownloadCancel");
            }
            if (item.State == DownloadTaskState.Failed && item.ErrorCode is not null)
                _detail.Text += " · " + _owner._strings.Get("DownloadError");
        }
    }
}
