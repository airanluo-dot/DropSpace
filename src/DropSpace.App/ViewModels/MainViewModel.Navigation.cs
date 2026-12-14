using DropSpace.App.Services;
using DropSpace.Core.Abstractions;
using DropSpace.Core.Models;
using Microsoft.Extensions.Logging;

namespace DropSpace.App.ViewModels;

public sealed partial class MainViewModel
{
    private long _navigationOwnershipRevision;
    private ItemProjectionRequest? _acceptedProjection;

    internal long NavigationRevision => Volatile.Read(ref _navigationOwnershipRevision);

    // Reserve before asynchronous navigation preflight. Reload/search revisions belong to
    // collection queries and must not retire a navigation's later focus or error feedback.
    internal long ReserveNavigation() => Interlocked.Increment(ref _navigationOwnershipRevision);

    internal bool IsNavigationCurrent(long revision) => !_disposed && revision == NavigationRevision;

    public Task NavigateAsync(string section, CancellationToken cancellationToken = default) =>
        NavigateAsync(section, ReserveNavigation(), cancellationToken);

    internal async Task NavigateAsync(string section, long navigationRevision, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsNavigationCurrent(navigationRevision)) return;
        cancellationToken.ThrowIfCancellationRequested();
        section = section is "Clipboard" or "Pinned" or "Settings" or "Music" ? section : "Space";
        var destinationChanged = !string.Equals(section, CurrentSection, StringComparison.Ordinal);
        SupersedeProjection();
        if (destinationChanged)
        {
            // The previous collection cannot supply rows or a paging boundary for this destination.
            // A same-section refresh keeps its accepted cards and their asset work until replacement.
            _projectionCursor = null;
            HasMoreItems = false;
            SelectedItem = null;
            ClearMainProjection();
            ItemCount = 0;
            // No successful query has confirmed that the new destination is empty yet.
            IsEmpty = false;
            Status = AppUiMessage.Empty;
        }
        CurrentSection = section;
        IsSettingsVisible = string.Equals(section, "Settings", StringComparison.Ordinal);
        switch (section)
        {
            case "Clipboard":
                PageTitle = _strings.Get("PageTitleClipboard");
                PageDescription = _strings.Get("PageDescriptionClipboard");
                break;
            case "Pinned":
                PageTitle = _strings.Get("PageTitlePinned");
                PageDescription = _strings.Get("PageDescriptionPinned");
                break;
            case "Settings":
                PageTitle = _strings.Get("PageTitleSettings");
                PageDescription = _strings.Get("PageDescriptionSettings");
                IsBusy = false;
                ClearMainProjection();
                _projectionCursor = null;
                HasMoreItems = false;
                ItemCount = 0;
                IsEmpty = true;
                return;
            case "Music":
                PageTitle = _strings.Get("PageTitleMusic");
                PageDescription = _strings.Get("PageDescriptionMusic");
                IsBusy = false; ClearMainProjection(); _projectionCursor = null;
                HasMoreItems = false; ItemCount = 0; IsEmpty = true;
                return;
            default:
                CurrentSection = "Space";
                PageTitle = _strings.Get("PageTitleSpace");
                PageDescription = _strings.Get("PageDescriptionSpace");
                break;
        }

        await ReloadProjectionAsync(navigationRevision, reportNavigationFailure: destinationChanged, cancellationToken);
    }

    public Task ReloadAsync(CancellationToken cancellationToken = default) =>
        ReloadProjectionAsync(NavigationRevision, reportNavigationFailure: false, cancellationToken);

    private async Task ReloadProjectionAsync(long navigationRevision, bool reportNavigationFailure,
        CancellationToken cancellationToken, bool reportSearchFailure = false)
    {
        if (!IsCollectionVisible) return;
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsNavigationCurrent(navigationRevision)) return;
        cancellationToken.ThrowIfCancellationRequested();
        var revision = SupersedeProjection();
        var request = new ItemProjectionRequest(CurrentSection, SearchText);
        // Captures arriving after the query snapshot must survive replacement of the first page.
        // This journal belongs only to this reload and is bounded by the live projection cap.
        var journal = new ProjectionLoadJournal();
        var captureClipboard = request.Section == "Clipboard" && string.IsNullOrWhiteSpace(request.SearchText);
        _clipboardReloadCaptures = captureClipboard ? journal : null;
        _projectionLoads.Add(journal);
        IsBusy = true;
        try
        {
            var page = await ReadProjectionPageAsync(navigationRevision, request, null, journal, cancellationToken);
            if (page is null || !IsNavigationCurrent(navigationRevision) || revision != Volatile.Read(ref _reloadRevision) || IsSettingsVisible ||
                !ProjectionRequestStillCurrent(request))
            {
                return;
            }

            IReadOnlyList<DropItem> projectedItems = journal.RemovedIds.Count == 0
                ? page.Items
                : page.Items.Where(item => !journal.RemovedIds.Contains(item.Id)).ToArray();
            var liveOverflow = journal.CaptureOverflow;
            if (journal.Captures.Count > 0)
            {
                var captures = journal.Captures.Where(item => !journal.RemovedIds.Contains(item.Id)).ToArray();
                var capturedIds = captures.Select(item => item.Id).ToHashSet();
                var merged = captures.Concat(projectedItems.Where(item => !capturedIds.Contains(item.Id))).ToArray();
                liveOverflow |= merged.Length > MaximumLiveClipboardItems;
                projectedItems = merged.Take(MaximumLiveClipboardItems).ToArray();
            }

            ClearMainProjection(replacing: true);
            AppendProjectionItems(projectedItems);
            _acceptedProjection = request;
            _projectionCursor = page.NextCursor;
            HasMoreItems = page.HasMore;
            ApplyPendingPins(journal);
            ApplyBatchProjectionState(replace: true);
            if (liveOverflow)
            {
                // If removal filtered every visible row, the journal still owns the
                // old retained boundary from which evicted persisted rows can be read.
                var tail = Items.LastOrDefault()?.Item ?? journal.Captures.Last();
                _projectionCursor = new ItemQueryCursor(0, tail.CreatedAtUtc, tail.Id);
                HasMoreItems = true;
            }
            ItemCount = Items.Count;
            IsEmpty = Items.Count == 0;

            Status = !string.IsNullOrWhiteSpace(request.SearchText) && Items.Count == 0
                ? AppUiMessage.Resource("SearchNoMatches")
                : AppUiMessage.Empty;
        }
        catch (Exception exception) when (reportNavigationFailure || reportSearchFailure)
        {
            // Search and navigation failures belong to the same request revision as
            // successful pages. A cancelled search cannot publish a late provider error.
            if (IsNavigationCurrent(navigationRevision) && revision == Volatile.Read(ref _reloadRevision) &&
                ProjectionRequestStillCurrent(request) && (!reportSearchFailure ||
                    !cancellationToken.IsCancellationRequested && exception is not OperationCanceledException))
            {
                Status = AppUiMessage.Resource(reportSearchFailure ? "SearchUnavailable" :
                    exception is OperationCanceledException ? "ActionCancelled" : "OperationIncompleteContent");
            }
            throw;
        }
        finally
        {
            _projectionLoads.Remove(journal);
            if (ReferenceEquals(_clipboardReloadCaptures, journal)) _clipboardReloadCaptures = null;
            if (revision == Volatile.Read(ref _reloadRevision))
            {
                IsBusy = false;
            }
        }
    }

    private void ApplyPendingPins(ProjectionLoadJournal journal)
    {
        if (journal.Pins is not { } updates) return;
        foreach (var item in updates.Values)
            if (!journal.RemovedIds.Contains(item.Id)) ApplyProjectedPin(item);
    }

    private bool ApplyProjectedPin(DropItem item)
    {
        // A search from Pinned still spans every source. Only the unfiltered
        // Pinned page changes membership when a pin is toggled.
        var pinnedOnly = _acceptedProjection is { Section: "Pinned" } request &&
            string.IsNullOrWhiteSpace(request.SearchText);
        if (_projectedCards.TryGetValue(item.Id, out var current))
        {
            if (!current.TryUpdate(item)) return false;
            RefreshPrimaryQuickActions(current);
            return pinnedOnly && !current.IsPinned && RemoveMainProjectionCard(current);
        }
        if (!pinnedOnly || !item.IsPinned) return false;
        if (HasMoreItems && _projectionCursor is { } cursor &&
            CompareTimeline(item, cursor.CreatedAtUtc, cursor.Id) > 0) return false;

        // A pin from another window can join an already loaded page. Leave
        // older records for the next cursor read and preserve surviving cards.
        var low = 0;
        var high = Items.Count;
        while (low < high)
        {
            var mid = low + (high - low) / 2;
            if (CompareTimeline(Items[mid].Item, item.CreatedAtUtc, item.Id) < 0) low = mid + 1;
            else high = mid;
        }
        var card = new ItemCardViewModel(item, _strings);
        RefreshPrimaryQuickActions(card);
        Items.Insert(low, card);
        _ = LoadMainCardAssetsAsync(card);
        return true;
    }

    private static int CompareTimeline(DropItem row, DateTimeOffset timestamp, Guid id)
    {
        var order = timestamp.CompareTo(row.CreatedAtUtc);
        if (order != 0) return order;
        // SQLite orders equal timestamps by the stored 16-byte BLOB, descending.
        Span<byte> left = stackalloc byte[16];
        Span<byte> right = stackalloc byte[16];
        row.Id.TryWriteBytes(left);
        id.TryWriteBytes(right);
        return right.SequenceCompareTo(left);
    }

    private void ApplyProjectionChange()
    {
        ApplyBatchProjectionState();
        ItemCount = Items.Count;
        IsEmpty = Items.Count == 0;
        // An empty ListView cannot realize another container to request the
        // next page. Keep the current query cursor and its navigation guards.
        if (IsEmpty && HasMoreItems && !_disposed)
            TrackBackgroundTask(LoadMoreItemsAsync(_lifetimeCancellation.Token), "next page after removal");
    }

    public async Task LoadMoreItemsAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        // During debounce (and after a failed replacement), the visible page
        // may still belong to another search. Its cursor is valid only there.
        if (IsBusy || !HasMoreItems || !IsCollectionVisible || _projectionCursor is null ||
            _acceptedProjection is not { } request || !ProjectionRequestStillCurrent(request))
        {
            return;
        }

        var navigationRevision = NavigationRevision;
        if (!await _projectionLoadGate.WaitAsync(0, cancellationToken))
        {
            return;
        }

        var journal = new ProjectionLoadJournal();
        _projectionLoads.Add(journal);
        try
        {
            var revision = Volatile.Read(ref _reloadRevision);
            var cursor = _projectionCursor;
            if (cursor is null) return;

            var page = await ReadProjectionPageAsync(navigationRevision, request, cursor, journal, cancellationToken);
            if (page is null || !IsNavigationCurrent(navigationRevision) || revision != Volatile.Read(ref _reloadRevision) || IsSettingsVisible ||
                !ProjectionRequestStillCurrent(request))
            {
                return;
            }

            AppendProjectionItems(page.Items.Where(item => !journal.RemovedIds.Contains(item.Id)));
            _projectionCursor = page.NextCursor;
            HasMoreItems = page.HasMore;
            ApplyPendingPins(journal);
            ApplyBatchProjectionState();
            ItemCount = Items.Count;
            IsEmpty = Items.Count == 0;
        }
        finally
        {
            _projectionLoads.Remove(journal);
            _projectionLoadGate.Release();
        }
    }

    private long SupersedeProjection()
    {
        // Invalidate before cancellation, which can run continuations inline.
        // An immediate refresh also owns any still-debouncing search text.
        var revision = Interlocked.Increment(ref _reloadRevision);
        _clipboardReloadCaptures = null;
        var pending = _pendingSearch;
        var read = _projectionRead;
        _pendingSearch = null;
        _projectionRead = null;
        pending?.Cancel();
        read?.Cancel();
        return revision;
    }

    private async Task<ItemQueryPage?> ReadProjectionPageAsync(
        long navigationRevision, ItemProjectionRequest request, ItemQueryCursor? cursor, ProjectionLoadJournal journal,
        CancellationToken cancellationToken)
    {
        using var read = new ItemReadLifetime(_lifetimeCancellation.Token, cancellationToken);
        _projectionRead = read;
        try
        {
            while (true)
            {
                var page = await _projection.LoadPageAsync(request, cursor, read.Token);
                cancellationToken.ThrowIfCancellationRequested();
                // A navigation can own the view before its asynchronous preflight
                // changes CurrentSection. Do not chase further pages for its predecessor.
                if (read.Token.IsCancellationRequested || !IsNavigationCurrent(navigationRevision)) return null;
                // Retention or removals may have consumed the complete snapshot.
                // Advance past it while we still own the query and its read gate.
                if (!page.HasMore || page.NextCursor is not { } next || next == cursor ||
                    journal.RemovedIds.Count < page.Items.Count ||
                    page.Items.Any(item => !journal.RemovedIds.Contains(item.Id))) return page;
                cursor = next;
            }
        }
        catch (OperationCanceledException) when (read.Token.IsCancellationRequested)
        {
            // Retiring a view must not cancel the mutation that asked for a
            // refresh. Propagate cancellation requested by that caller only.
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
        finally
        {
            if (ReferenceEquals(_projectionRead, read)) _projectionRead = null;
        }
    }

    private bool ProjectionRequestStillCurrent(ItemProjectionRequest request) =>
        string.Equals(request.Section, CurrentSection, StringComparison.Ordinal) &&
        string.Equals(request.SearchText, SearchText, StringComparison.Ordinal);

    private void AppendProjectionItems(IEnumerable<DropItem> items)
    {
        IFileAvailabilityChecker? checks = null;
        foreach (var item in items)
        {
            if (_projectedCards.ContainsKey(item.Id)) continue;
            var card = new ItemCardViewModel(item, _strings);
            RefreshPrimaryQuickActions(card);
            Items.Add(card);
            if (card.IsGrouped && NeedsStorageAssets(item))
            {
                // Wait until the complete page has elected a header. A large
                // folded batch should resolve one thumbnail, not every file.
                card.StorageAssetsDeferred = true;
                continue;
            }
            if (item.File is not null) checks ??= _fileReferences.CreateAvailabilityBatch();
            _ = LoadMainCardAssetsAsync(card, checks: checks);
        }
    }

    private void ClearMainProjection(bool replacing = false)
    {
        // Retire accepted cards when a replacement page arrives or the destination changes.
        // Failed/stale same-section refreshes retain the visible cards and their work.
        CancelAllMainCardAssets();
        _acceptedProjection = null;
        if (Items.Count != 0) Items.Clear();
        if (!replacing && _rows.Count != 0) _rows.Clear();
        _publishedCount = 0;
    }

    // Each pending page owns only mutations that can invalidate its snapshot.
    // Undo starts a new reload, so its fresh page has no predecessor's tombstones.
    private sealed class ProjectionLoadJournal
    {
        public List<DropItem> Captures { get; } = [];
        public HashSet<Guid> RemovedIds { get; } = [];
        public bool CaptureOverflow { get; set; }
        public Dictionary<Guid, DropItem>? Pins { get; private set; }

        public void RecordPin(DropItem item)
        {
            Pins ??= [];
            if (!Pins.TryGetValue(item.Id, out var last) || item.Revision > last.Revision)
                Pins[item.Id] = item;
        }
    }

    private async Task DebouncedReloadAsync()
    {
        var navigationRevision = NavigationRevision;
        using var pending = new ItemReadLifetime(_lifetimeCancellation.Token);
        _pendingSearch = pending;
        var token = pending.Token;
        try
        {
            // A cleared search restores the page immediately. Coalesce a short
            // typing burst without making a completed query wait another 220 ms.
            if (!string.IsNullOrWhiteSpace(SearchText)) await Task.Delay(85, token);
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(_pendingSearch, pending)) return;
            _pendingSearch = null;
            if (!IsNavigationCurrent(navigationRevision))
            {
                // SupersedeProjection retired the previous busy owner when the
                // user typed. A new preflight can still be waiting to start its page.
                if (!_disposed) IsBusy = false;
                return;
            }
            if (IsCollectionVisible)
                await ReloadProjectionAsync(navigationRevision, reportNavigationFailure: false, token, reportSearchFailure: true);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Search refresh failed.");
        }
        finally
        {
            if (ReferenceEquals(_pendingSearch, pending)) _pendingSearch = null;
        }
    }
}
