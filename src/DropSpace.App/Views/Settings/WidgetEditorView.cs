using DropSpace.App.Controls;
using System.ComponentModel;
using DropSpace.App.Services.Widgets;
using DropSpace.App.ViewModels;
using DropSpace.Core.Abstractions;
using DropSpace.Core.Models;
using DropSpace.Core.Widgets;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Windows.UI.Core;

namespace DropSpace.App.Views.Settings;

public sealed partial class WidgetEditorView : UserControl
{
    private const double DragThresholdDips = 6;
    private readonly NativeSettingsEditor _editor;
    private readonly IAppStringLocalizer _strings;
    private readonly Grid _grid = new() { Height = 270, ColumnSpacing = 6, RowSpacing = 6 };
    private readonly Grid _library = new() { ColumnSpacing = 6, RowSpacing = 6, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
    private readonly StackPanel _sizes = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private long _layoutFeedbackRevision;
    private int _layoutEdits;
    private readonly HashSet<NativeWidgetId> _suppressClicks = [];
    private WidgetLayout? _undoLayout;
    private readonly Button _undo = new();
    private readonly Border _dropPreview = new() { IsHitTestVisible = false, BorderThickness = new(2), CornerRadius = WidgetFace.Radius, Visibility = Visibility.Collapsed };
    private readonly StackPanel _expanded = new() { Spacing = 12 };
    private readonly Button _remove;
    private readonly TextBlock _selected;
    private readonly TextBlock _error = new() { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
    private bool _errorAnnouncementPending;
    private bool _errorOwnerUnloaded;
    private NativeWidgetId? _selectedId;
    private NativeWidgetId? _sizeOwner;
    private readonly Dictionary<NativeWidgetId, Button> _placedButtons = [];
    public WidgetEditorView(NativeSettingsEditor editor, IAppStringLocalizer strings)
    {
        _editor = editor; _strings = strings;
        AutomationProperties.SetLiveSetting(_error, AutomationLiveSetting.Polite);
        _error.Loaded += (_, _) => AnnounceErrorIfReady();
        var body = new StackPanel { Spacing = 10 }; Content = body;
        var enabled = new SettingsForm(editor, strings);
        enabled.AddToggle("WidgetsEnabled", s => s.Widgets.Enabled, (s,v) => s with { Widgets = s.Widgets with { Enabled = v } }); body.Children.Add(enabled);
        _selected = SettingsLayout.Heading(strings.Get("WidgetsExpandedMode"));
        _selected.VerticalAlignment = VerticalAlignment.Center;
        _selected.Margin = new(0);
        AutomationProperties.SetLiveSetting(_selected, AutomationLiveSetting.Polite);
        body.Children.Add(new TextBlock { Text = strings.Get("WidgetsEditorHelp"), TextWrapping = TextWrapping.Wrap,
            Style = ThemeStyle("DropSpaceSecondaryTextStyle") });
        for (var i = 0; i < WidgetLayoutPolicy.Columns; i++) _library.ColumnDefinitions.Add(new());
        _grid.SizeChanged += (_, _) => UpdateGridSizes();
        body.Children.Add(_expanded);
        for (var i = 0; i < WidgetLayoutPolicy.Columns; i++) _grid.ColumnDefinitions.Add(new());
        for (var i = 0; i < WidgetLayoutPolicy.Rows; i++) _grid.RowDefinitions.Add(new());
        _expanded.Children.Add(_error);
        var actions = new DownloadActionPanel { MinHeight = 44 };
        actions.Children.Add(_selected);
        _remove = new Button { Content = strings.Get("WidgetRemove") };
        _remove.Click += OnRemove;
        // Drag-back is the primary removal gesture; retain an accessible alternate action.
        actions.Children.Add(_sizes); actions.Children.Add(_remove); _expanded.Children.Add(actions);
        _undo.Content = strings.Get("WidgetUndo"); _undo.IsEnabled = false;
        _undo.Click += async (_, _) =>
        {
            if (_layoutEdits > 0 || _undoLayout is not { } previous) return;
            BeginLayoutIntent();
            ++_layoutEdits; RefreshUndoEnabled();
            try
            {
                if (await editor.UpdateAsync(s => s with { Widgets = s.Widgets with { Layout = previous } }) &&
                    ReferenceEquals(_undoLayout, previous)) _undoLayout = null;
            }
            finally { --_layoutEdits; RefreshUndoEnabled(); }
        };
        actions.Children.Add(_undo);
        _expanded.Children.Add(_grid);
        _expanded.Children.Add(SettingsLayout.Heading(strings.Get("WidgetLibrary"))); _expanded.Children.Add(_library);
        var reset = new Button { Content = strings.Get("WidgetsReset") }; reset.Click += async (_, _) =>
        {
            BeginLayoutIntent();
            await UpdateLayoutAsync(_ => WidgetLayout.Default);
        }; body.Children.Add(reset);
        Loaded += (_, _) =>
        {
            _errorOwnerUnloaded = false;
            editor.PropertyChanged += OnChanged; Rebuild();
            AnnounceErrorIfReady();
        };
        Unloaded += (_, _) =>
        {
            _errorOwnerUnloaded = true;
            _errorAnnouncementPending = false;
            editor.PropertyChanged -= OnChanged;
        };
        Rebuild();
    }
    private void OnChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(NativeSettingsEditor.Settings)) Rebuild();
        if (args.PropertyName == nameof(NativeSettingsEditor.Error)) SetError(_editor.Error);
    }
    private void SetError(string? message)
    {
        var text = message ?? string.Empty;
        var visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        if (_error.Text == text && _error.Visibility == visibility) return;
        _error.Text = text; _error.Visibility = visibility;
        _errorAnnouncementPending = visibility == Visibility.Visible && !_errorOwnerUnloaded;
        AnnounceErrorIfReady();
    }
    private void AnnounceErrorIfReady()
    {
        try
        {
            if (!_errorAnnouncementPending || !IsLoaded || !_error.IsLoaded) return;
            // Consume this transition once. Unloading, clearing, or another error retires it;
            // returning to a hidden settings page must not replay an old announcement.
            _errorAnnouncementPending = false;
            if (string.IsNullOrEmpty(_error.Text)) return;
            for (DependencyObject? node = _error; node is not null; node = VisualTreeHelper.GetParent(node))
                if (node is UIElement element && element.Visibility != Visibility.Visible) return;
            var peer = FrameworkElementAutomationPeer.FromElement(_error)
                ?? FrameworkElementAutomationPeer.CreatePeerForElement(_error);
            peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
        catch (Exception)
        {
            _errorAnnouncementPending = false;
            // Accessibility feedback must not replace the original error.
        }
    }
    private WidgetPlacement[]? _renderedLayout;
    private void Rebuild()
    {
        var placements = _editor.Settings.Widgets.Layout.Expanded;
        if (_renderedLayout is not null && placements.SequenceEqual(_renderedLayout)) return;
        var membershipChanged = _renderedLayout is null || _renderedLayout.Length != placements.Count ||
            placements.Any(p => !_placedButtons.ContainsKey(p.Id));
        _renderedLayout = placements.ToArray();
        if (_grid.Children.Count == 0)
        {
            for (var row = 0; row < WidgetLayoutPolicy.Rows; row++)
            for (var column = 0; column < WidgetLayoutPolicy.Columns; column++)
            {
                var cell = new Border { BorderThickness = new(1), Style = ThemeStyle("DropSpaceWidgetEditorCellStyle"), CornerRadius = WidgetFace.Radius };
                Grid.SetColumn(cell, column); Grid.SetRow(cell, row); _grid.Children.Add(cell);
            }
        }
        if (!_grid.Children.Contains(_dropPreview))
        {
            _dropPreview.Style = ThemeStyle("DropSpaceWidgetEditorDropPreviewStyle");
            Canvas.SetZIndex(_dropPreview, 99);
            _grid.Children.Add(_dropPreview);
        }
        // Occupied cells must not bleed through translucent multi-cell buttons.
        foreach (var cell in _grid.Children.OfType<Border>())
        {
            if (cell == _dropPreview) continue;
            var x = Grid.GetColumn(cell);
            var y = Grid.GetRow(cell);
            cell.Visibility = placements.Any(p => x >= p.Column && x < p.Column + p.ColumnSpan &&
                y >= p.Row && y < p.Row + p.RowSpan) ? Visibility.Collapsed : Visibility.Visible;
        }
        foreach (var id in _placedButtons.Keys.Where(id => !placements.Any(item => item.Id == id)).ToArray())
        {
            _grid.Children.Remove(_placedButtons[id]);
            _placedButtons.Remove(id);
        }
        foreach (var placement in placements)
        {
            // Retain the focused/captured control while moving it. Replacing the
            // grid can move focus and scroll the settings page unexpectedly.
            if (!_placedButtons.TryGetValue(placement.Id, out var button))
            {
                button = CreateDragButton(placement.Id, WidgetName(placement.Id));
                button.HorizontalAlignment = HorizontalAlignment.Stretch; button.VerticalAlignment = VerticalAlignment.Stretch;
                button.Click += (_, _) => { if (_suppressClicks.Remove(placement.Id)) return; _selectedId = placement.Id; RefreshSelection(); };
                var moveHint = _strings.Get("WidgetMove") + " ← ↑ → ↓";
                ToolTipService.SetToolTip(button, WidgetName(placement.Id) + " · " + moveHint);
                AutomationProperties.SetHelpText(button, moveHint);
                button.PreviewKeyDown += async (_, args) =>
                {
                    var (dx, dy) = args.Key switch
                    {
                        VirtualKey.Left => (-1, 0),
                        VirtualKey.Right => (1, 0),
                        VirtualKey.Up => (0, -1),
                        VirtualKey.Down => (0, 1),
                        _ => (0, 0),
                    };
                    static bool Down(VirtualKey key) =>
                        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);
                    if (args.Handled || (dx == 0 && dy == 0) || Down(VirtualKey.Control) ||
                        Down(VirtualKey.Menu) || Down(VirtualKey.Shift) || Down(VirtualKey.LeftWindows) || Down(VirtualKey.RightWindows)) return;
                    args.Handled = true;
                    await MoveByAsync(placement.Id, dx, dy);
                };
                _placedButtons[placement.Id] = button;
                button.Style = ThemeStyle("DropSpaceWidgetEditorButtonStyle");
                _grid.Children.Add(button);
            }
            else if (button.IsLoaded && button.Tag is TileMotion motion && _grid.ActualWidth > 0)
            {
                var dx = Grid.GetColumn(button) - placement.Column;
                var dy = Grid.GetRow(button) - placement.Row;
                if (dx != 0 || dy != 0)
                    motion.Rebase(dx * (_grid.ActualWidth + _grid.ColumnSpacing) / WidgetLayoutPolicy.Columns,
                        dy * (_grid.ActualHeight + _grid.RowSpacing) / WidgetLayoutPolicy.Rows);
            }
            AutomationProperties.SetName(button, $"{WidgetName(placement.Id)}, {_strings.Get("WidgetColumn")} {placement.Column + 1}, {_strings.Get("WidgetRow")} {placement.Row + 1}");
            Grid.SetColumn(button, placement.Column); Grid.SetRow(button, placement.Row); Grid.SetColumnSpan(button, placement.ColumnSpan); Grid.SetRowSpan(button, placement.RowSpan);
        }
        if (membershipChanged) RebuildLibrary(placements);
        UpdateGridSizes();
        RefreshSelection();
    }

    private void RebuildLibrary(IReadOnlyList<WidgetPlacement> placements)
    {
        _library.Children.Clear();
        _library.RowDefinitions.Clear();
        var available = Enum.GetValues<NativeWidgetId>().Where(id => !placements.Any(item => item.Id == id)).ToArray();
        var cells = new HashSet<(int Column, int Row)>();
        var previews = new List<(NativeWidgetId Id, WidgetPlacement Placement)>();
        var rows = 1;
        foreach (var id in available)
        {
            var size = WidgetCatalog.DefaultPlacement(id);
            var row = 0; var column = 0;
            while (true)
            {
                var fits = column + size.ColumnSpan <= WidgetLayoutPolicy.Columns;
                for (var y = row; fits && y < row + size.RowSpan; y++)
                for (var x = column; fits && x < column + size.ColumnSpan; x++) fits &= !cells.Contains((x,y));
                if (fits) break;
                column++; if (column >= WidgetLayoutPolicy.Columns) { column = 0; row++; }
            }
            for (var y = row; y < row + size.RowSpan; y++)
            for (var x = column; x < column + size.ColumnSpan; x++) cells.Add((x,y));
            rows = Math.Max(rows, row + size.RowSpan);
            previews.Add((id, size with { Column = column, Row = row }));
        }
        for (var row = 0; row < rows; row++)
        {
            _library.RowDefinitions.Add(new());
            for (var column = 0; column < WidgetLayoutPolicy.Columns; column++)
            {
                if (cells.Contains((column, row))) continue;
                var cell = new Border { BorderThickness = new(1), Style = ThemeStyle("DropSpaceWidgetEditorCellStyle"), CornerRadius = WidgetFace.Radius, IsHitTestVisible = false };
                Grid.SetColumn(cell,column); Grid.SetRow(cell,row); _library.Children.Add(cell);
            }
        }
        foreach (var (id, placement) in previews)
        {
            var button = CreateDragButton(id, WidgetName(id));
            button.Click += async (_, _) => { if (_suppressClicks.Remove(id)) return; await PlaceAsync(id, 0, 0, exactPosition: false); };
            button.HorizontalAlignment = HorizontalAlignment.Stretch; button.VerticalAlignment = VerticalAlignment.Stretch;
            Grid.SetColumn(button,placement.Column); Grid.SetRow(button,placement.Row);
            Grid.SetColumnSpan(button,placement.ColumnSpan); Grid.SetRowSpan(button,placement.RowSpan);
            _library.Children.Add(button);
        }
    }
    private Button CreateDragButton(NativeWidgetId id, string label)
    {
        var caption = id switch
        {
            NativeWidgetId.Settings => _strings.Get("PageTitleSettings"),
            NativeWidgetId.ClipboardPause => _strings.Get("PageTitleClipboard"),
            NativeWidgetId.PinnedItems => _strings.Get("PageTitlePinned"),
            NativeWidgetId.MusicWindow => _strings.Get("PageTitleMusic"),
            _ => label,
        };
        var content = new WidgetFace(new TextBlock { Text = caption, FontSize = 12 }, captionBelow: true);
        content.SetPrimary(new DropSpaceSymbol { SymbolKey = NativeWidgetIcons.SymbolKey(id), IconSize = WidgetFace.ShortcutIconSize,
            HorizontalAlignment = HorizontalAlignment.Center });
        var button = new Button { Content = content, CornerRadius = WidgetFace.Radius, VerticalContentAlignment = VerticalAlignment.Stretch, MinWidth = 0, MinHeight = 0, HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(4), ManipulationMode = ManipulationModes.None };
        var motion = new TileMotion(button, _motionSettings);
        var dragTransform = motion.Offset;
        button.RenderTransform = dragTransform;
        button.Tag = motion;
        ToolTipService.SetToolTip(button, label);
        AutomationProperties.SetName(button, label);
        Windows.Foundation.Point? pressedAt = null;
        uint? pointerId = null;
        var dragging = false;
        WidgetLayout? previewLayout = null;
        (int Column, int Row) cell = default;

        void Cancel()
        {
            if (pointerId is not null)
            {
                _suppressClicks.Remove(id);
                _dropPreview.Visibility = Visibility.Collapsed;
            }
            pointerId = null;
            pressedAt = null;
            dragging = false;
            button.Opacity = 1;
            motion.Reset();
        }

        button.Unloaded += (_, _) => Cancel();
        button.AddHandler(PointerPressedEvent, new PointerEventHandler((_, args) =>
        {
            var point = args.GetCurrentPoint(_grid);
            if (!point.Properties.IsLeftButtonPressed || pointerId is not null) return;
            pointerId = args.Pointer.PointerId;
            previewLayout = null;
            pressedAt = point.Position;
            motion.Begin();
            button.CapturePointer(args.Pointer);
        }), true);
        button.AddHandler(PointerReleasedEvent, new PointerEventHandler(async (_, args) =>
        {
            if (pointerId != args.Pointer.PointerId || pressedAt is not { } origin) return;
            var shouldPlace = dragging;
            var revision = motion.Revision;
            pointerId = null;
            pressedAt = null;
            dragging = false;
            motion.Release();
            _dropPreview.Visibility = Visibility.Collapsed;
            button.Opacity = 1;
            button.ReleasePointerCapture(args.Pointer);
            if (!shouldPlace) { motion.Settle(); return; }
            args.Handled = true;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (pointerId is null) _suppressClicks.Remove(id);
            });
            try
            {
                var libraryPoint = args.GetCurrentPoint(_library).Position;
                if (libraryPoint.X >= 0 && libraryPoint.Y >= 0 && libraryPoint.X < _library.ActualWidth && libraryPoint.Y < _library.ActualHeight)
                {
                    await RemoveAsync(id);
                    return;
                }
                var target = args.GetCurrentPoint(_grid).Position;
                if (target.X < 0 || target.Y < 0 || target.X >= _grid.ActualWidth || target.Y >= _grid.ActualHeight) return;
                motion.Move(target.X - origin.X, target.Y - origin.Y);
                var (column, row) = DropCell(target, _editor.Settings.Widgets.Layout);
                await PlaceAsync(id, column, row);
            }
            catch (Exception) { SetError(_strings.Get("WidgetDropFailed")); }
            finally
            {
                // A saved move was already rebased by Rebuild. An older save
                // must not reset a new gesture on the same retained button.
                if (motion.Revision == revision) motion.Settle();
            }
        }), true);
        button.AddHandler(PointerCanceledEvent, new PointerEventHandler((_, args) =>
        {
            if (pointerId == args.Pointer.PointerId) Cancel();
        }), true);
        button.AddHandler(PointerCaptureLostEvent, new PointerEventHandler((_, args) =>
        {
            // Normal Button release can drop capture before PointerReleased.
            if (pointerId == args.Pointer.PointerId && args.GetCurrentPoint(_grid).Properties.IsLeftButtonPressed) Cancel();
        }), true);
        (int Column, int Row) DropCell(Windows.Foundation.Point position, WidgetLayout layout)
        {
            var old = layout.Expanded.FirstOrDefault(p => p.Id == id);
            var width = (_grid.ActualWidth + _grid.ColumnSpacing) / WidgetLayoutPolicy.Columns;
            var height = (_grid.ActualHeight + _grid.RowSpacing) / WidgetLayoutPolicy.Rows;
            if (width <= 0 || height <= 0) return (-1, -1);
            return old is null
                ? ((int)Math.Floor(position.X / width), (int)Math.Floor(position.Y / height))
                : (old.Column + (int)Math.Round(dragTransform.X / width), old.Row + (int)Math.Round(dragTransform.Y / height));
        }
        button.AddHandler(PointerMovedEvent, new PointerEventHandler((sender, args) =>
        {
            if (pointerId != args.Pointer.PointerId || pressedAt is not { } origin) return;
            var point = args.GetCurrentPoint(_grid);
            if (!point.Properties.IsLeftButtonPressed) return;
            var dx = point.Position.X - origin.X;
            var dy = point.Position.Y - origin.Y;
            if (!dragging)
            {
                if (Math.Abs(dx) < DragThresholdDips && Math.Abs(dy) < DragThresholdDips) return;
                dragging = true;
                _suppressClicks.Add(id);
                _selectedId = id;
                RefreshSelection();
                Canvas.SetZIndex(button, 100);
                button.Opacity = .78;
            }
            motion.Move(dx, dy);
            var layout = _editor.Settings.Widgets.Layout;
            var next = DropCell(point.Position, layout);
            if (ReferenceEquals(layout, previewLayout) && next == cell) return;
            previewLayout = layout;
            cell = next;
            var (column, row) = next;
            var old = layout.Expanded.FirstOrDefault(p => p.Id == id);
            var size = old ?? WidgetCatalog.DefaultPlacement(id);
            var inside = column >= 0 && row >= 0 && column + size.ColumnSpan <= WidgetLayoutPolicy.Columns && row + size.RowSpan <= WidgetLayoutPolicy.Rows;
            var valid = inside && (old is null
                ? WidgetLayoutPolicy.TryAdd(layout, id, column, row, out _, exactPosition: true)
                : WidgetLayoutPolicy.TryMoveOrResize(layout, size with { Column = column, Row = row }, out _));
            _dropPreview.Visibility = valid ? Visibility.Visible : Visibility.Collapsed;
            if (!valid) return;
            Grid.SetColumn(_dropPreview, column);
            Grid.SetRow(_dropPreview, row);
            Grid.SetColumnSpan(_dropPreview, size.ColumnSpan);
            Grid.SetRowSpan(_dropPreview, size.RowSpan);
        }), true);
        return button;
    }
    private void RefreshSelection()
    {
        foreach (var (id, button) in _placedButtons)
        {
            var selected = id == _selectedId;
            button.BorderThickness = new Thickness(selected ? 3 : 1);
            button.Style = ThemeStyle(selected ? "DropSpaceWidgetEditorSelectedButtonStyle" : "DropSpaceWidgetEditorButtonStyle");
            AutomationProperties.SetItemStatus(button, selected ? _strings.Get("WidgetSelected") : string.Empty);
            if (button.Content is WidgetFace face)
                face.Caption.FontWeight = selected ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
        }
        var placement = _editor.Settings.Widgets.Layout.Expanded.FirstOrDefault(item => item.Id == _selectedId);
        _remove.Visibility = placement is null ? Visibility.Collapsed : Visibility.Visible;
        _selected.Text = placement is null ? _strings.Get("WidgetsExpandedMode") : WidgetName(placement.Id);
        if (_sizeOwner != placement?.Id)
        {
            _sizes.Children.Clear();
            _sizeOwner = placement?.Id;
            if (placement is { Id: var id })
            {
                foreach (var size in WidgetCatalog.Sizes(id))
                {
                    var shape = new Border { Width = size.Columns * 12, Height = size.Rows * 12,
                        CornerRadius = new(3), BorderThickness = new(1) };
                    var choose = new Button { Content = shape, Tag = size, Width = 40, Height = 40, Padding = new(5) };
                    var label = _strings.Get("WidgetSize") + $" {size.Columns} × {size.Rows}";
                    AutomationProperties.SetName(choose, label);
                    ToolTipService.SetToolTip(choose, label);
                    choose.Click += async (_, _) =>
                    {
                        var current = _editor.Settings.Widgets.Layout.Expanded.FirstOrDefault(p => p.Id == id);
                        if (current is not null) await ResizeAsync(current, size);
                    };
                    _sizes.Children.Add(choose);
                }
            }
        }
        // Reuse the current buttons on resize so the keyboard focus stays put.
        foreach (var choose in _sizes.Children.OfType<Button>())
        {
            var size = (WidgetSize)choose.Tag;
            var active = placement?.ColumnSpan == size.Columns && placement.RowSpan == size.Rows;
            ((Border)choose.Content).Style = ThemeStyle(active ? "DropSpaceWidgetEditorSelectedSizeStyle" : "DropSpaceWidgetEditorSizeStyle");
            choose.BorderThickness = new(active ? 2 : 1);
            AutomationProperties.SetItemStatus(choose, active ? _strings.Get("WidgetSelected") : string.Empty);
        }
        _sizes.Visibility = _sizes.Children.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
    }
    private void UpdateGridSizes()
    {
        var width = _grid.ActualWidth;
        if (width <= 0) return;
        var cell = Math.Max(24,(width - (WidgetLayoutPolicy.Columns - 1) * _grid.ColumnSpacing) / WidgetLayoutPolicy.Columns);
        var height = cell * WidgetLayoutPolicy.Rows + (WidgetLayoutPolicy.Rows - 1) * _grid.RowSpacing;
        if (Math.Abs(_grid.Height-height)>0.5) _grid.Height=height;
        foreach (var row in _library.RowDefinitions) row.Height = new GridLength(cell);
    }
    private async void OnRemove(object sender, RoutedEventArgs args)
    {
        if (_selectedId is { } id) await RemoveAsync(id);
    }
    private string WidgetName(NativeWidgetId id) => _strings.Get(id == NativeWidgetId.Settings ? "WidgetSettingsName" : "Widget" + id + ".Text");
    private static Style ThemeStyle(string key) => (Style)Application.Current.Resources[key];
}
