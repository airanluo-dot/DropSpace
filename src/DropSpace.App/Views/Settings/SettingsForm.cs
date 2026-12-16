using System.ComponentModel;
using DropSpace.App.ViewModels;
using DropSpace.Core.Abstractions;
using DropSpace.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace DropSpace.App.Views.Settings;

/// <summary>Native, localized settings rows with live transaction rollback refresh.</summary>
public sealed class SettingsForm : UserControl
{
    private readonly NativeSettingsEditor _editor;
    private readonly IAppStringLocalizer _strings;
    private readonly List<Action> _refresh = [];
    private bool _syncing;
    private readonly StackPanel _sections = new() { Spacing = 10 };
    public StackPanel Rows { get; private set; } = new();
    public SettingsForm(NativeSettingsEditor editor, IAppStringLocalizer strings)
    {
        _editor = editor; _strings = strings; Content = _sections;
        Loaded += (_, _) => { _editor.PropertyChanged += OnChanged; Refresh(); };
        Unloaded += async (_, _) => { _editor.PropertyChanged -= OnChanged; await _editor.FlushEditsAsync(); };
    }
    public void AddHeading(string key)
    {
        _sections.Children.Add(SettingsLayout.Heading(_strings.Get(key)));
        Rows = new();
    }

    private void AddSetting(FrameworkElement row)
    {
        if (Rows.Children.Count == 0) _sections.Children.Add(SettingsLayout.Card(Rows));
        Rows.Children.Add(row);
    }

    public void AddConditionalContent(FrameworkElement content, Func<AppSettings, bool> visible)
    {
        _sections.Children.Add(content);
        Rows = new();
        _refresh.Add(() => content.Visibility = visible(_editor.Settings) ? Visibility.Visible : Visibility.Collapsed);
    }
    public ToggleSwitch AddToggle(string key, Func<AppSettings, bool> read, Func<AppSettings, bool, AppSettings> write, Func<bool, Task<bool>>? beforeChange = null, Func<AppSettings, bool>? isEnabled = null,
        string? descriptionKey = null, Func<AppSettings, bool>? showDescription = null)
    {
        var toggle = new ToggleSwitch(); AddRow(key, toggle, descriptionKey, showDescription);
        _refresh.Add(() =>
        {
            toggle.IsOn = read(_editor.Settings);
            toggle.IsEnabled = isEnabled?.Invoke(_editor.Settings) ?? true;
        });
        var revision = 0L;
        toggle.Toggled += async (_, _) =>
        {
            if (_syncing) return;
            var changeRevision = ++revision;
            var value = toggle.IsOn;
            var allowed = beforeChange is null || await beforeChange(value);
            if (changeRevision != revision) return;
            if (!allowed) { Refresh(); return; }
            await _editor.UpdateAsync(settings => write(settings, value));
        };
        return toggle;
    }
    public ComboBox AddChoice<T>(string key, IEnumerable<(T Value, string Label)> choices, Func<AppSettings, T> read, Func<AppSettings, T, AppSettings> write)
    {
        var options = choices.ToArray();
        return AddChoice(key, _ => options, read, write);
    }

    public ComboBox AddChoice<T>(string key, Func<AppSettings, IEnumerable<(T Value, string Label)>> choices, Func<AppSettings, T> read, Func<AppSettings, T, AppSettings> write)
    {
        var combo = new ComboBox();
        (T Value, string Label)[]? previous = null;
        AddRow(key, combo);
        _refresh.Add(() =>
        {
            var source = choices(_editor.Settings);
            var options = source as (T Value, string Label)[] ?? source.ToArray();
            if (previous is null || !ReferenceEquals(previous, options) && !previous.SequenceEqual(options))
            {
                previous = options;
                combo.Items.Clear();
                foreach (var (value, label) in options) combo.Items.Add(new ComboBoxItem { Content = label, Tag = value });
            }
            var selected = read(_editor.Settings);
            combo.SelectedIndex = Array.FindIndex(options, item => EqualityComparer<T>.Default.Equals(item.Value, selected));
        });
        combo.SelectionChanged += async (_, _) => { if (!_syncing && combo.SelectedItem is ComboBoxItem item) { var value = (T)item.Tag; await _editor.UpdateAsync(settings => write(settings, value)); } };
        return combo;
    }
    public NumberBox AddNumber(string key, double minimum, double maximum, double step, Func<AppSettings, double> read, Func<AppSettings, double, AppSettings> write)
    {
        var number = new NumberBox { Minimum = minimum, Maximum = maximum, SmallChange = step, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact, Width = 150 };
        AddRow(key, number);
        _refresh.Add(() => number.Value = read(_editor.Settings));
        number.ValueChanged += async (_, args) => { if (!_syncing && double.IsFinite(args.NewValue)) { var value = args.NewValue; await _editor.UpdateAsync(settings => write(settings, value)); } };
        return number;
    }
    public Slider AddSlider(string key, double minimum, double maximum, double step, Func<AppSettings, double> read,
        Func<AppSettings, double, AppSettings> write, Func<double, string> format, UIElement? footer = null)
    {
        var slider = new Slider { Minimum = minimum, Maximum = maximum, StepFrequency = step, SmallChange = step,
            LargeChange = step, HorizontalAlignment = HorizontalAlignment.Stretch };
        var label = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        var panel = new Grid { ColumnSpacing = 12, HorizontalAlignment = HorizontalAlignment.Stretch };
        panel.ColumnDefinitions.Add(new()); panel.ColumnDefinitions.Add(new() { Width = new GridLength(120) });
        uint? pointer = null;
        var readout = SettingsLayout.SliderReadout(slider, label, () => pointer.HasValue, out var highlight);
        panel.Children.Add(slider); Grid.SetColumn(readout, 1); panel.Children.Add(readout);
        AutomationProperties.SetName(slider, _strings.Get(key)); AutomationProperties.SetAutomationId(slider, key);
        // Give the full available row to precision-sensitive ranges. A fixed
        // readout column keeps signs, digit counts and unlimited/off wording
        // from changing either rail endpoint while the thumb is captured.
        var body = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Stretch };
        body.Children.Add(new TextBlock { Text = _strings.Get(key), TextWrapping = TextWrapping.Wrap });
        body.Children.Add(panel);
        if (footer is not null) body.Children.Add(footer);
        body.Padding = new(0, 10, 0, 10);
        AddSetting(body);
        double? presented = null;
        void Present(double value)
        {
            if (presented == value) return;
            presented = value;
            var text = format(value);
            label.Text = text;
            ToolTipService.SetToolTip(label, text);
            AutomationProperties.SetHelpText(slider, text);
        }
        _refresh.Add(() =>
        {
            if (pointer is not null || _editor.HasPendingEdit(key)) return;
            var value = read(_editor.Settings);
            if (slider.Value != value) slider.Value = value;
            Present(value);
        });
        slider.ValueChanged += (_, args) =>
        {
            if (_syncing || !double.IsFinite(args.NewValue)) return;
            var value = Math.Clamp(Math.Round(args.NewValue / step, MidpointRounding.AwayFromZero) * step, minimum, maximum);
            if (presented == value) return;
            Present(value);
            _editor.QueueEdit(key, settings => write(settings, value));
        };
        slider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, args) =>
        {
            var point = args.GetCurrentPoint(slider);
            if (point.IsInContact || point.Properties.IsLeftButtonPressed)
            {
                pointer = args.Pointer.PointerId;
                highlight();
            }
        }), true);
        async void FinishPointer(object sender, PointerRoutedEventArgs args)
        {
            if (pointer != args.Pointer.PointerId) return;
            pointer = null;
            highlight();
            await _editor.FlushEditsAsync(); Refresh();
        }
        slider.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(FinishPointer), true);
        slider.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(FinishPointer), true);
        slider.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(FinishPointer), true);
        slider.LostFocus += async (_, _) => { if (pointer is null) { await _editor.FlushEditsAsync(); Refresh(); } };
        return slider;
    }
    public void AddRow(string key, FrameworkElement control, string? descriptionKey = null,
        Func<AppSettings, bool>? showDescription = null)
    {
        control.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(control, _strings.Get(key)); AutomationProperties.SetAutomationId(control, key);
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new()); grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var text = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = _strings.Get(key), TextWrapping = TextWrapping.Wrap });
        if (descriptionKey is not null)
        {
            var help = new TextBlock { Text = _strings.Get(descriptionKey), TextWrapping = TextWrapping.Wrap, Opacity = 0.72, FontSize = 12 };
            text.Children.Add(help);
            if (showDescription is not null)
                _refresh.Add(() => help.Visibility = showDescription(_editor.Settings) ? Visibility.Visible : Visibility.Collapsed);
        }
        grid.Children.Add(text);
        Grid.SetColumn(control, 1); grid.Children.Add(control);
        AddSetting(SettingsLayout.Row(grid));
    }
    private void OnChanged(object? sender, PropertyChangedEventArgs args) { if (args.PropertyName == nameof(NativeSettingsEditor.Settings)) Refresh(); }
    private void Refresh() { _syncing = true; try { foreach (var refresh in _refresh) refresh(); } finally { _syncing = false; } }
}
