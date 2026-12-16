using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using DropSpace.App.Services;
using DropSpace.Core.Abstractions;
using DropSpace.Core.Models;
using DropSpace.Core.Preview;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;

namespace DropSpace.App.ViewModels;

/// <summary>A query projection of existing content; it never owns island activation.</summary>
public sealed class IslandRetrievalViewModel : ObservableObject, IDisposable
{
    private readonly MainViewModel _main;
    private readonly IRecentItemsService _recent;
    private readonly ClipboardCaptureService _clipboard;
    private readonly QuickPreviewService _previews;
    private readonly ReferenceWindowService _reference;
    private readonly IAppStringLocalizer _strings;
    private readonly DispatcherQueue _dispatcher;
    private readonly ILogger<IslandRetrievalViewModel> _logger;
    private readonly HashSet<object> _owners = [];
    private CancellationTokenSource? _read;
    private bool _disposed, _pending, _resetPending, _debouncing;
    private int _interactions;
    private long _revision;
    private string _query = string.Empty;
    private int _filter;
    private ItemCardViewModel? _selected;
    private AppUiMessage _status = AppUiMessage.Empty;
    private bool _statusFromRefresh;

    public IslandRetrievalViewModel(MainViewModel main, IRecentItemsService recent,
        ClipboardCaptureService clipboard, QuickPreviewService previews, ReferenceWindowService reference,
        IAppStringLocalizer strings, DispatcherQueue dispatcher, ILogger<IslandRetrievalViewModel> logger)
    {
        _main = main; _recent = recent; _clipboard = clipboard; _previews = previews;
        _reference = reference; _strings = strings; _dispatcher = dispatcher; _logger = logger;
        _recent.Changed += OnRecentChanged;
        _clipboard.ItemCaptured += OnCaptured;
        _clipboard.ItemImported += OnCaptured;
        _main.SpaceProjectionChanged += OnSpaceChanged;
        _main.ClipboardProjectionChanged += OnClipboardChanged;
        _main.PropertyChanged += OnMainChanged;
    }

    private readonly CardRows _rows = [];
    public ObservableCollection<ItemCardViewModel> Items => _rows;
    public string Status => _status.Render(_strings);
    // Keep the rows still during composition and debounce, but never
    // announce a miss or act on the last query on the user's behalf.
    public bool ResultsCurrent { get; private set; }
    public bool Empty => ResultsCurrent && Items.Count == 0;
    public bool HasSelection => ResultsCurrent && SelectedItem is not null;
    public bool CanReference => ResultsCurrent && SelectedItem is { } selected && ReferenceWindowService.CanOpen(selected.Item);
    public bool CanKeep => ResultsCurrent && SelectedItem?.Item.Source == ItemSource.Recent;
    public bool CanCopyPath => ResultsCurrent && SelectedItem?.Item.File is not null;
    public string Query
    {
        get => _query;
        set { if (SetProperty(ref _query, value)) RequestRefresh(reset: true); }
    }
    public int Filter
    {
        get => _filter;
        set { if (SetProperty(ref _filter, value)) RequestRefresh(reset: true); }
    }
    public ItemCardViewModel? SelectedItem
    {
        get => _selected;
        set
        {
            if (SetProperty(ref _selected, value)) NotifyActions();
        }
    }

    private void NotifyActions()
    {
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(CanReference)); OnPropertyChanged(nameof(CanKeep)); OnPropertyChanged(nameof(CanCopyPath));
    }

    private void SetResultsCurrent(bool current)
    {
        if (ResultsCurrent == current) return;
        ResultsCurrent = current;
        OnPropertyChanged(nameof(ResultsCurrent));
        OnPropertyChanged(nameof(Empty));
        NotifyActions();
    }

    public void SetVisible(object owner, bool visible)
    {
        if (_disposed) return;
        var opening = visible && _owners.Count == 0;
        if (visible) _owners.Add(owner); else _owners.Remove(owner);
        if (visible) RequestRefresh(reset: false, immediate: opening);
        if (_owners.Count == 0) { ++_revision; _read?.Cancel(); }
    }

    // No collection edits or card retirement during native drag or IME composition.
    public void BeginInteraction() { _interactions++; ++_revision; _read?.Cancel(); _pending = true; }
    public void EndInteraction()
    {
        _interactions = Math.Max(0, _interactions - 1);
        if (_interactions == 0 && _pending) RequestRefresh(_resetPending);
    }

    public void RequestRefresh(bool reset = false) => RequestRefresh(reset, immediate: false);

    private void RequestRefresh(bool reset, bool immediate)
    {
        if (!_dispatcher.HasThreadAccess) { _dispatcher.TryEnqueue(() => RequestRefresh(reset, immediate)); return; }
        if (_disposed) return;
        if (reset || immediate && Items.Count == 0) SetResultsCurrent(false);
        _resetPending |= reset;
        if (_owners.Count == 0 || _interactions > 0) { _pending = true; return; }
        // A passive arrival before the query starts will already be included.
        // Only new input should restart the debounce interval.
        if (!reset && _debouncing && _read is { IsCancellationRequested: false }) return;
        _read?.Cancel(); _read?.Dispose();
        _read = new CancellationTokenSource();
        _pending = false;
        // First reveal and clearing the query do not compete with more typing.
        // Keep passive changes coalesced without delaying an active query.
        var wait = immediate || (_resetPending && Query.Length == 0) ? 0 : _resetPending ? 85 : 180;
        _debouncing = wait != 0;
        _ = RefreshAsync(++_revision, _resetPending, wait, _read.Token);
    }

    private async Task RefreshAsync(long revision, bool reset, int wait, CancellationToken token)
    {
        try
        {
            if (wait > 0) await Task.Delay(wait, token);
            if (_disposed || token.IsCancellationRequested || revision != _revision) return;
            _debouncing = false;
            var items = await _main.QueryRetrievalItemsAsync(Query,
                Filter == 1 ? ItemSource.Recent : null, Filter == 2, token);
            if (_disposed || token.IsCancellationRequested || revision != _revision) return;
            var selectedReadId = SelectedItem?.Id;
            // A passive arrival can push the selected row beyond the bounded
            // query's newest 100. Confirm its identity separately and retain it.
            if (!reset && SelectedItem is { } selected && !items.Any(card => card.Id == selected.Id) &&
                await _main.ReadRetrievalItemAsync(selected.Item, token) is { } retained &&
                SelectedItem?.Id == retained.Id && (Filter != 1 || retained.Item.Source == ItemSource.Recent) &&
                (Filter != 2 || retained.IsPinned))
                items = [.. items, retained];
            if (_disposed || token.IsCancellationRequested || revision != _revision || _interactions > 0 || _owners.Count == 0) return;
            if (!reset && SelectedItem is { } latestSelected && !items.Any(card => card.Id == latestSelected.Id) &&
                Items.Contains(latestSelected) && latestSelected.Id != selectedReadId)
            {
                // Selection moved while its overflow identity was being checked.
                // Retry the passive read instead of publishing a different choice.
                RequestRefresh(); return;
            }
            ApplyResults(items, reset);
            // An interrupted search (drag, IME, hide or passive arrival)
            // must still replace the previous order on its next successful read.
            if (revision != _revision) return;
            _resetPending = false;
            // Only this query's previous failure is repaired by a successful read.
            // Passive arrivals must not erase copy/validation/action feedback.
            if (_statusFromRefresh)
            {
                _statusFromRefresh = false;
                _status = AppUiMessage.Empty;
                OnPropertyChanged(nameof(Status));
            }
            if (!ResultsCurrent) SetResultsCurrent(true);
            else
            {
                OnPropertyChanged(nameof(Empty));
                NotifyActions();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Island retrieval query failed.");
            if (revision == _revision)
            {
                if (Items.Count == 0) SetResultsCurrent(false);
                SetStatus("SearchUnavailable", fromRefresh: true);
            }
        }
    }

    private void ApplyResults(IReadOnlyList<ItemCardViewModel> items, bool reset)
    {
        var selectedId = SelectedItem?.Id;
        var byId = new Dictionary<Guid, (ItemCardViewModel Card, bool InList)>(items.Count);
        foreach (var incoming in items) byId.Add(incoming.Id, (incoming, false));
        for (var index = Items.Count - 1; index >= 0; index--)
        {
            var existing = Items[index];
            if (byId.TryGetValue(existing.Id, out var incoming))
            {
                // A newer live projection wins over a late read. A retired
                // card may return only via a newer revision (for example Undo).
                if (existing.TryMergePresentation(incoming.Card) || !existing.IsPresentationRetired)
                {
                    byId[existing.Id] = (existing, true);
                    continue;
                }
                byId.Remove(existing.Id);
            }
            if (!existing.IsPresentationRetired) existing.RetirePresentation();
            if (!reset) Items.RemoveAt(index);
        }

        if (reset)
        {
            // A search can replace every row. Publishing dozens of removals
            // and moves lets recycled containers cross other, already live
            // results. Merge surviving identities and publish one new order.
            var page = new List<ItemCardViewModel>(byId.Count);
            foreach (var incoming in items)
                if (byId.TryGetValue(incoming.Id, out var row)) page.Add(row.Card);
            if (!Items.SequenceEqual(page)) _rows.ReplacePage(page);
        }
        else
        {
            foreach (var incoming in items)
                if (byId.TryGetValue(incoming.Id, out var row) && !row.InList) Items.Add(row.Card);
        }
        // Also preserve a deliberate lack of selection.
        SelectedItem = selectedId is { } id && byId.TryGetValue(id, out var selected) ? selected.Card : null;
    }

    public async Task<bool> CopyAsync(bool pathOnly = false)
    {
        if (!ResultsCurrent || SelectedItem is not { } card) return false;
        try
        {
            var item = await ValidateAsync(card);
            if (item is null) return false;
            if (pathOnly && item.File is { } file) await _clipboard.CopyTextAsync(file.OriginalPath);
            else await _main.CopyValidatedAsync(card, item);
            SetStatus("ItemCopied"); return true;
        }
        catch (Exception exception) { ReportFailure(exception); return false; }
    }

    public async Task<PreviewDescriptor?> PreviewAsync(CancellationToken cancellationToken = default)
    {
        if (!ResultsCurrent || SelectedItem is not { } card) return null;
        try
        {
            var item = await ValidateAsync(card, cancellationToken);
            if (item is null || SelectedItem != card) return null;
            if (card.HasTextPreviewOnly)
            {
                item = await _main.ResolveCardContentAsync(card, cancellationToken);
                if (SelectedItem != card) return null;
            }
            return await _previews.LoadAsync(item, inline: false, cancellationToken: cancellationToken);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (!cancellationToken.IsCancellationRequested) ReportFailure(exception);
            return null;
        }
    }

    internal Task<string?> ReadDragTextAsync(DropItem snapshot) => _main.ReadDragTextAsync(snapshot);

    public async Task OpenReferenceAsync()
    {
        if (!ResultsCurrent || SelectedItem is not { } card) return;
        try { if (await ValidateAsync(card) is { } item) await _reference.OpenAsync(item); }
        catch (Exception exception) { ReportFailure(exception); }
    }

    public async Task KeepAsync()
    {
        if (!ResultsCurrent || SelectedItem is not { } card || card.Item.Source != ItemSource.Recent) return;
        try { await _recent.RetainAsync(card.Id); await _main.RefreshRetainedRetrievalAsync(); RequestRefresh(); }
        catch (Exception exception) { ReportFailure(exception); }
    }

    public async Task RemoveAsync()
    {
        if (!ResultsCurrent || SelectedItem is not { } card) return;
        try
        {
            if (card.Item.Source == ItemSource.Recent) await _recent.RemoveAsync(card.Id);
            else await _main.RemoveAsync(card);
            RequestRefresh();
        }
        catch (Exception exception) { ReportFailure(exception); }
    }

    private async Task<DropItem?> ValidateAsync(ItemCardViewModel card, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (card.Item.Status == ItemStatus.Processing)
        { SetStatus("RetrievalUnavailable"); return null; }
        var item = await _main.ValidateRetrievalItemAsync(card, token);
        token.ThrowIfCancellationRequested();
        if (item is null || item.Status != ItemStatus.Available)
        { SetStatus("RetrievalUnavailable"); RequestRefresh(); return null; }
        return item;
    }

    private void ReportFailure(Exception exception)
    { _logger.LogWarning(exception, "Island retrieval action failed."); SetStatus("ClipboardIslandActionFailed"); }
    private void SetStatus(string key, bool fromRefresh = false)
    { _statusFromRefresh = fromRefresh; _status = AppUiMessage.Resource(key); OnPropertyChanged(nameof(Status)); }
    private void OnRecentChanged(object? sender, EventArgs args) => RequestRefresh();
    private void OnCaptured(object? sender, DropItem item) => OnClipboardChanged(sender, EventArgs.Empty);
    private void OnClipboardChanged(object? sender, EventArgs args)
    {
        if (Filter != 1) RequestRefresh();
    }
    private void OnSpaceChanged(object? sender, SpaceProjectionChangedEventArgs args) => RequestRefresh();
    private void OnMainChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(MainViewModel.Language) or nameof(MainViewModel.Settings))
            _dispatcher.TryEnqueue(() => { foreach (var item in Items) item.RefreshLanguage(); OnPropertyChanged(string.Empty); });
    }
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true; ++_revision; _read?.Cancel(); _read?.Dispose();
        _recent.Changed -= OnRecentChanged; _clipboard.ItemCaptured -= OnCaptured;
        _clipboard.ItemImported -= OnCaptured; _main.SpaceProjectionChanged -= OnSpaceChanged;
        _main.ClipboardProjectionChanged -= OnClipboardChanged;
        _main.PropertyChanged -= OnMainChanged; _owners.Clear();
    }
}
