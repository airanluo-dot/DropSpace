using System.ComponentModel;
using DropSpace.App.Services;
using DropSpace.App.ViewModels;
using DropSpace.Core.Abstractions;
using DropSpace.Core.Models;
using DropSpace.Core.Preview;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace DropSpace.App.Views.Island;

public sealed partial class QuickRetrievalView : UserControl
{
    private IslandRetrievalViewModel? _viewModel;
    private Func<bool>? _reducedMotion;
    private IAppStringLocalizer? _strings;
    private bool _composing, _dragging, _active;
    private ItemCardViewModel? _observedCard;
    private CancellationTokenSource? _previewRead;
    private long _previewContentGeneration;
    private bool _resumePreview;
    private long _compositionEndedAt, _previewGeneration;
    private ItemCardViewModel? _pressedSelection;
    public bool IsPreviewOpen => PreviewPanel.Visibility == Visibility.Visible;
    public event EventHandler? PreviewChanged;
    public event EventHandler? BackRequested;
    public event EventHandler? ItemTaken;
    public bool IsComposing => _composing || Environment.TickCount64 - _compositionEndedAt < 80;

    public QuickRetrievalView()
    {
        InitializeComponent();
        Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.SetIsTranslationEnabled(Results, true);
        AddHandler(KeyDownEvent, new KeyEventHandler(OnKeyDown), true);
        Results.AddHandler(PointerPressedEvent, new PointerEventHandler((_, _) => _pressedSelection = _viewModel?.SelectedItem), true);
        Unloaded += (_, _) => SetActive(false);
    }

    public void Initialize(IslandRetrievalViewModel viewModel, IAppStringLocalizer strings, Func<bool> reducedMotion)
    {
        _reducedMotion = reducedMotion;
        _viewModel = viewModel; _strings = strings; DataContext = viewModel;
        viewModel.PropertyChanged += OnViewModelChanged;
        ObserveSelectedCard(); RefreshLanguage();
    }
    public void RefreshLanguage() => XamlResourceOverride.ApplyTree(this);
    public void SetActive(bool active)
    {
        if (_active == active) return;
        _active = active;
        if (!active)
        {
            _resumePreview |= _previewRead is not null && IsPreviewOpen;
            CancelPreviewRead();
            if (_composing) { _composing = false; _viewModel?.EndInteraction(); }
            // A native drag retains its freeze until DragItemsCompleted.
        }
        if (_viewModel is { } view)
        {
            if (active) view.Items.CollectionChanged += OnResultsChanged;
            else view.Items.CollectionChanged -= OnResultsChanged;
            view.SetVisible(this, active);
        }
        if (active && _resumePreview && IsPreviewOpen) OnPreview(this, new RoutedEventArgs());
    }
    private void OnResultsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs args)
    {
        if (args.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset &&
            _active && !IsPreviewOpen && Results.IsLoaded && _viewModel?.Items.Count > 0)
            CardListMotion.Reveal(Results, _reducedMotion?.Invoke() ?? true);
    }
    public bool FocusSearch() => QueryBox.Focus(FocusState.Keyboard);
    internal TextBox DiagnosticSearchBox => QueryBox;
    internal ListView DiagnosticResults => Results;
    internal void DiagnosticSetComposition(bool composing)
    {
        if (composing) BeginComposition(); else EndComposition();
    }
    internal void DiagnosticMoveSelection(int delta) { if (!IsComposing) MoveSelection(delta); }
    internal Task DiagnosticCopyAsync() => CopyAsync(false);
    internal Task DiagnosticPreviewAsync() => OpenPreviewAsync();
    internal DataPackage? DiagnosticBuildDragData()
    {
        var data = new DataPackage();
        return _viewModel?.SelectedItem is { } selected && TryPopulateDragData(data, [selected]) ? data : null;
    }
    private void CancelPreviewRead()
    {
        ++_previewGeneration;
        var pending = _previewRead;
        _previewRead = null;
        pending?.Cancel();
    }
    public void ResetPreview()
    {
        _resumePreview = false;
        CancelPreviewRead();
        var wasOpen = IsPreviewOpen;
        PreviewPanel.Visibility = Visibility.Collapsed; ResultsPanel.Visibility = Visibility.Visible;
        PreviewImage.Source = null; PreviewText.Text = string.Empty;
        if (wasOpen) PreviewChanged?.Invoke(this, EventArgs.Empty);
    }
    private void ShowPreview()
    {
        var wasOpen = IsPreviewOpen;
        ResultsPanel.Visibility = Visibility.Collapsed; PreviewPanel.Visibility = Visibility.Visible;
        if (!wasOpen) PreviewChanged?.Invoke(this, EventArgs.Empty);
    }
    private void OnClearSelection(object sender, RoutedEventArgs args)
    { if (_viewModel is { } view) view.SelectedItem = null; FocusSearch(); }
    private void OnResultClick(object sender, ItemClickEventArgs args)
    {
        if (args.ClickedItem is ItemCardViewModel clicked && ReferenceEquals(clicked, _pressedSelection))
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_active && !_dragging && _viewModel is { } view && ReferenceEquals(view.SelectedItem, clicked))
                    view.SelectedItem = null;
            });
        _pressedSelection = null;
    }
    private void OnBackgroundTapped(object sender, TappedRoutedEventArgs args)
    {
        if (IsPreviewOpen || args.OriginalSource is not Grid) return;
        var element = args.OriginalSource as DependencyObject;
        while (element is not null)
        {
            if (element is ListViewItem or ButtonBase or TextBox) return;
            element = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(element);
        }
        if (_viewModel is { } view) view.SelectedItem = null;
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(IslandRetrievalViewModel.Query) or nameof(IslandRetrievalViewModel.Filter))
        { ResetPreview(); return; }
        if (args.PropertyName != nameof(IslandRetrievalViewModel.SelectedItem)) return;
        ResetPreview(); ObserveSelectedCard();
    }
    private void ObserveSelectedCard()
    {
        if (_observedCard is not null) _observedCard.PropertyChanged -= OnCardChanged;
        _observedCard = _viewModel?.SelectedItem;
        if (_observedCard is not null) _observedCard.PropertyChanged += OnCardChanged;
    }
    private void OnCardChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(ItemCardViewModel.Item) || !IsPreviewOpen ||
            _observedCard is not { } card || card.PresentationGeneration == _previewContentGeneration) return;
        // Pin, usage and last-check changes do not invalidate an open image.
        if (_active) OnPreview(this, new RoutedEventArgs());
        else _resumePreview = true;
    }
    public void Shutdown()
    {
        SetActive(false);
        if (_viewModel is not null) _viewModel.PropertyChanged -= OnViewModelChanged;
        if (_observedCard is not null) _observedCard.PropertyChanged -= OnCardChanged;
        _observedCard = null;
    }

    private void OnCompositionStarted(TextBox sender, TextCompositionStartedEventArgs args)
        => BeginComposition();
    private void OnCompositionEnded(TextBox sender, TextCompositionEndedEventArgs args)
        => EndComposition();
    private void BeginComposition()
    {
        if (_composing) return;
        _composing = true;
        _viewModel?.BeginInteraction();
    }
    private void EndComposition()
    {
        // Deactivation may already have released the IME hold. A delayed
        // completion must not release a simultaneous native drag.
        if (!_composing) return;
        _composing = false;
        _compositionEndedAt = Environment.TickCount64;
        _viewModel?.EndInteraction();
    }
    private async void OnKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (!_active || IsComposing || _viewModel is not { } view) return;
        if (args.Key == VirtualKey.Escape)
        {
            args.Handled = true;
            if (PreviewPanel.Visibility == Visibility.Visible) ResetPreview();
            else if (view.SelectedItem is not null) { view.SelectedItem = null; FocusSearch(); }
            else if (QueryBox.Text.Length > 0) QueryBox.Text = string.Empty;
            else BackRequested?.Invoke(this, EventArgs.Empty);
        }
        else if (args.Key is VirtualKey.Up or VirtualKey.Down &&
                 (ReferenceEquals(FocusManager.GetFocusedElement(XamlRoot), QueryBox) || IsResultsFocused()))
        {
            // A focused ListView already owns arrow navigation. Observe handled
            // events for TextBox/IME only; never advance a list selection twice.
            if (args.Handled && IsResultsFocused()) return;
            args.Handled = true;
            MoveSelection(args.Key == VirtualKey.Down ? 1 : -1);
        }
        else if (args.Key == VirtualKey.Enter &&
                 (ReferenceEquals(FocusManager.GetFocusedElement(XamlRoot), QueryBox) || IsResultsFocused()))
        { args.Handled = true; await CopyAsync(false); }
    }
    private void MoveSelection(int delta)
    {
        if (_viewModel is not { ResultsCurrent: true } view || view.Items.Count == 0) return;
        var current = view.SelectedItem is { } selected ? view.Items.IndexOf(selected) : -1;
        view.SelectedItem = view.Items[Math.Clamp(current + delta, 0, view.Items.Count - 1)];
        Results.ScrollIntoView(view.SelectedItem);
    }
    private bool IsResultsFocused()
    {
        var current = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
        while (current is not null)
        { if (ReferenceEquals(current, Results)) return true; current = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(current); }
        return false;
    }
    private void OnBack(object sender, RoutedEventArgs args)
    { if (PreviewPanel.Visibility == Visibility.Visible) ResetPreview(); else BackRequested?.Invoke(this, EventArgs.Empty); }
    private void SelectFilter(int filter)
    {
        ResetPreview();
        AllFilter.IsChecked = filter == 0; RecentFilter.IsChecked = filter == 1; PinnedFilter.IsChecked = filter == 2;
        if (_viewModel is not null) _viewModel.Filter = filter;
    }
    private void OnAll(object sender, RoutedEventArgs args) => SelectFilter(0);
    private void OnRecent(object sender, RoutedEventArgs args) => SelectFilter(1);
    private void OnPinned(object sender, RoutedEventArgs args) => SelectFilter(2);
    private async Task CopyAsync(bool pathOnly)
    {
        if (_viewModel is not { } view) return;
        var generation = _previewGeneration;
        var selectedId = view.SelectedItem?.Id;
        if (await view.CopyAsync(pathOnly) && _active && generation == _previewGeneration && selectedId == view.SelectedItem?.Id)
            ItemTaken?.Invoke(this, EventArgs.Empty);
    }
    private async void OnCopy(object sender, RoutedEventArgs args) => await CopyAsync(false);
    private async void OnCopyPath(object sender, RoutedEventArgs args) => await CopyAsync(true);
    private async void OnKeep(object sender, RoutedEventArgs args) { if (_viewModel is { } view) await view.KeepAsync(); }
    private async void OnRemove(object sender, RoutedEventArgs args) { ResetPreview(); if (_viewModel is { } view) await view.RemoveAsync(); }
    private async void OnReference(object sender, RoutedEventArgs args) { if (_viewModel is { } view) await view.OpenReferenceAsync(); }
    private async void OnPreview(object sender, RoutedEventArgs args) => await OpenPreviewAsync();
    private async Task OpenPreviewAsync()
    {
        if (!_active || _viewModel is not { ResultsCurrent: true, SelectedItem: { } card } view) return;
        CancelPreviewRead();
        using var request = new CancellationTokenSource();
        _previewRead = request;
        _previewContentGeneration = card.PresentationGeneration;
        _resumePreview = false;
        var token = request.Token;
        bool IsCurrent() => _previewRead == request && view.SelectedItem == card;

        PreviewImage.Source = null;
        PreviewText.Text = string.Empty;
        PreviewTextScroll.Visibility = Visibility.Visible;
        ShowPreview();
        try
        {
            var descriptor = await view.PreviewAsync(token);
            if (!IsCurrent()) return;
            if (descriptor is null)
            {
                PreviewText.Text = _strings?.Get("RetrievalUnavailable") ?? string.Empty;
                return;
            }

            PreviewText.Text = descriptor.Text ?? _strings?.Get("PreviewUnavailable") ?? string.Empty;
            if (descriptor.Kind != PreviewKind.Image || descriptor.Bytes is not { Length: > 0 } bytes) return;
            using var stream = await NativeBufferStream.CreateAsync(bytes, token);
            token.ThrowIfCancellationRequested();
            var bitmap = new BitmapImage();
            await NativeAsyncLifetime.AwaitAsync(bitmap.SetSourceAsync(stream), token);
            if (!IsCurrent()) return;
            PreviewImage.Source = bitmap;
            PreviewText.Text = string.Empty;
            PreviewTextScroll.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception) when (exception is IOException or InvalidDataException or
            System.Runtime.InteropServices.COMException or ArgumentException)
        {
            if (IsCurrent()) PreviewText.Text = _strings?.Get("PreviewUnavailable") ?? string.Empty;
        }
        finally
        {
            if (_previewRead == request) _previewRead = null;
        }
    }
    private void OnDragStarting(object sender, DragItemsStartingEventArgs args)
    {
        if (_viewModel is not { } view) { args.Cancel = true; return; }
        var cards = args.Items.OfType<ItemCardViewModel>().ToArray();
        if (!TryPopulateDragData(args.Data, cards)) { args.Cancel = true; return; }
        _dragging = true; view.BeginInteraction();
    }
    private bool TryPopulateDragData(DataPackage data, IReadOnlyList<ItemCardViewModel> cards)
    {
        if (_viewModel?.ResultsCurrent != true || cards.Count != 1 || cards[0].Item.Status != ItemStatus.Available) return false;
        var card = cards[0];
        // Recheck the exact snapshot at the gesture. A metadata-only existence
        // check would allow a still-open writer or an overwrite before its FSW event.
        // This short read lease denies concurrent writers; it never mutates the file.
        if (card.Item.File is { } file && !CanDragCurrentFile(file, card.IsRelayItem))
        { _viewModel?.RequestRefresh(); return false; }
        if (card.DragStorageItem is { } storage) data.SetStorageItems([storage], readOnly: true);
        else if (card.HasTextPreviewOnly)
        {
            if (_viewModel is not { } view) return false;
            CardTextDrag.SetDeferredText(data, card.Item, view.ReadDragTextAsync);
        }
        else if (card.Item.Text?.InlineText is { } text) data.SetText(text);
        else return false;
        data.RequestedOperation = DataPackageOperation.Copy;
        return true;
    }
    private static bool CanDragCurrentFile(FileReference file, bool relay)
    {
        try
        {
            if (relay && (File.GetAttributes(file.OriginalPath) & FileAttributes.ReparsePoint) != 0) return false;
            if (file.EntryKind == FileEntryKind.Folder) return Directory.Exists(file.OriginalPath);
            using var lease = File.OpenHandle(file.OriginalPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            return (file.KnownSize is null || RandomAccess.GetLength(lease) == file.KnownSize) &&
                (file.KnownModifiedAtUtc is null || File.GetLastWriteTimeUtc(lease) == file.KnownModifiedAtUtc.Value.UtcDateTime);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        { return false; }
    }
    private void OnDragCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
    { if (_dragging) { _dragging = false; _viewModel?.EndInteraction(); } }
}
