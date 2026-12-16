using System.Collections.ObjectModel;
using System.Collections.Specialized;
using DropSpace.Core.Abstractions;
using DropSpace.Core.Actions;
using DropSpace.Core.Preview;

namespace DropSpace.App.ViewModels;

public sealed partial class MainViewModel
{
    internal event EventHandler? BatchVisibilityChanged;

    private readonly Dictionary<Guid, ItemCardViewModel> _projectedCards = [];
    private readonly Dictionary<Guid, List<ItemCardViewModel>> _projectedBatches = [];
    private readonly HashSet<Guid> _changedBatches = [];

    // Keep a bounded number of native slots for short disclosures. Opening a
    // larger group may reuse the same budget for its leading rows. The rest
    // of the group stays out of the list altogether when folded.
    internal const int FoldedSlotBudget = 16;
    private const int LargestInlineBatch = 64;
    private readonly HashSet<ItemCardViewModel> _foldedSlots = [];
    internal static bool CanKeepBatchSlot(ItemCardViewModel card) =>
        card.BatchMetadata is { ItemCount: > 1 and <= LargestInlineBatch };
    internal bool KeepsBatchSlot(ItemCardViewModel card) => _foldedSlots.Contains(card);
    private bool IncludeRow(ItemCardViewModel card) => card.IsBatchMemberVisible || KeepsBatchSlot(card);

    private void ReserveSlots(List<ItemCardViewModel> members, ItemCardViewModel? header, bool expanded)
    {
        var remaining = FoldedSlotBudget - _foldedSlots.Count;
        if (remaining < 2 || members.Count > LargestInlineBatch ||
            (members.Count > remaining && (!expanded || members.Count <= FoldedSlotBudget))) return;
        // A later page can supersede a provisional header. Only retain slots
        // for a complete group whose containers all support visibility binding.
        if (header?.BatchMetadata is not { ItemIndex: 0 }) return;
        foreach (var member in members)
            if (member.BatchMetadata?.ItemCount != members.Count) return;
        _foldedSlots.Add(header);
        foreach (var member in members)
        {
            if (_foldedSlots.Count == FoldedSlotBudget) break;
            _foldedSlots.Add(member);
        }
    }

    private readonly CardRows _rows = [];
    public ObservableCollection<ItemCardViewModel> ListRows => _rows;
    private int _publishedCount;
    private bool _appendOnly = true;

    // Items stays in query/cursor order (newest first). A batch is written
    // in drop order, so using that order directly places its header last.
    // Only arrange the projected members, never the full folded payload.
    private IEnumerable<ItemCardViewModel> DisplayRows()
    {
        foreach (var card in Items)
        {
            if (card.BatchMetadata is not { ItemCount: > 1 } batch)
            {
                yield return card;
                continue;
            }
            if (!card.IsBatchHeader) continue;
            yield return card;
            if (!card.IsBatchExpanded && !KeepsBatchSlot(card)) continue;
            var group = _projectedBatches[batch.DropBatchId];
            foreach (var member in group.Where(IncludeRow).OrderBy(row => row.BatchMetadata!.ItemIndex))
                if (!ReferenceEquals(member, card)) yield return member;
        }
    }

    private void PublishRows(bool replace = false)
    {
        if (replace)
        {
            _rows.ReplacePage(_projectedBatches.Count == 0 ? Items : DisplayRows());
        }
        else if (_appendOnly && _changedBatches.Count == 0)
        {
            for (var i = _publishedCount; i < Items.Count; i++) _rows.Add(Items[i]);
        }
        else
        {
            // Remove retired and unreserved hidden rows from the tail. Insertions then
            // preserve the selection and scroll anchor of every surviving item.
            for (var i = _rows.Count - 1; i >= 0; i--)
                if (!IsProjectedCard(_rows[i]) || !IncludeRow(_rows[i]))
                    _rows.RemoveAt(i);
            var index = 0;
            HashSet<ItemCardViewModel>? retained = null;
            foreach (var card in DisplayRows())
            {
                if (index == _rows.Count) _rows.Add(card);
                else if (!ReferenceEquals(_rows[index], card))
                {
                    // A later page can replace a provisional header while its
                    // old card survives. Move that card instead of duplicating it.
                    if (_changedBatches.Count > 0) retained ??= new(_rows, ReferenceEqualityComparer.Instance);
                    if (retained?.Contains(card) == true) _rows.Move(_rows.IndexOf(card), index);
                    else _rows.Insert(index, card);
                }
                index++;
            }
        }
        _publishedCount = Items.Count;
        _appendOnly = true;
    }

    // IDs survive pin/status edits, but a removed card must stop being
    // actionable even if its ID is reloaded.
    private void OnProjectionChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        if (args.Action != NotifyCollectionChangedAction.Add || args.NewStartingIndex != Items.Count - 1)
            _appendOnly = false;
        if (args.Action == NotifyCollectionChangedAction.Move && args.NewItems?[0] is ItemCardViewModel moved)
        {
            // Live clipboard recaptures move a single item to the front.
            var old = _rows.IndexOf(moved);
            if (old > 0) _rows.Move(old, 0);
        }
        if (args.Action == NotifyCollectionChangedAction.Reset)
        {
            _projectedCards.Clear();
            _projectedBatches.Clear();
            _foldedSlots.Clear();
            _changedBatches.Clear();
            return;
        }

        if (args.OldItems?[0] is ItemCardViewModel previous)
        {
            _projectedCards.Remove(previous.Id);
            _foldedSlots.Remove(previous);
            if (previous.BatchMetadata is { ItemCount: > 1 } batch &&
                _projectedBatches.TryGetValue(batch.DropBatchId, out var members))
            {
                members.Remove(previous);
                if (members.Count == 0) _projectedBatches.Remove(batch.DropBatchId);
                _changedBatches.Add(batch.DropBatchId);
            }
        }

        if (args.NewItems?[0] is ItemCardViewModel current)
        {
            _projectedCards.Add(current.Id, current);
            if (current.BatchMetadata is not { ItemCount: > 1 } batch) return;
            if (!_projectedBatches.TryGetValue(batch.DropBatchId, out var members))
                _projectedBatches.Add(batch.DropBatchId, members = []);
            // Pages append. Live clipboard additions and recaptures go to the front.
            if (args.NewStartingIndex == 0) members.Insert(0, current);
            else members.Add(current);
            _changedBatches.Add(batch.DropBatchId);
        }
    }

    public void ToggleBatchExpanded(ItemCardViewModel card)
    {
        if (!IsProjectedCard(card) || card.DropBatchId is not { } batchId ||
            !_projectedBatches.TryGetValue(batchId, out var members)) return;
        IFileAvailabilityChecker? checks = null;
        var inPlace = members.Count <= _foldedSlots.Count && members.TrueForAll(KeepsBatchSlot);
        var expanded = !card.IsBatchExpanded;
        if (!inPlace && expanded) ReserveSlots(members, card, expanded);
        if (expanded) _batchExpansion[batchId] = true;
        else _batchExpansion.Remove(batchId);
        foreach (var member in members)
        {
            member.IsBatchExpanded = expanded;
            SetMemberVisibility(member, member.IsBatchHeader || expanded, ref checks);
        }
        if (!inPlace)
        {
            _appendOnly = false;
            PublishRows();
        }
        BatchVisibilityChanged?.Invoke(this, EventArgs.Empty);
    }

    private void SetMemberVisibility(ItemCardViewModel card, bool visible, ref IFileAvailabilityChecker? checks)
    {
        card.IsBatchMemberVisible = visible;
        if (!visible || !card.StorageAssetsDeferred) return;
        if (card.Item.File is not null) checks ??= _fileReferences.CreateAvailabilityBatch();
        _ = LoadMainCardAssetsAsync(card, checks: checks);
    }

    private void ApplyBatchProjectionState(bool replace = false)
    {
        IFileAvailabilityChecker? checks = null;
        foreach (var id in _changedBatches)
        {
            if (!_projectedBatches.TryGetValue(id, out var group)) continue;
            // Reconsider the complete affected group when a later page supplies
            // its real header or removal retires its current provisional header.
            var header = group.FirstOrDefault(item => item.BatchMetadata?.ItemIndex == 0)
                ?? group.MinBy(item => item.BatchMetadata?.ItemIndex ?? int.MaxValue);
            var expanded = _batchExpansion.GetValueOrDefault(id);
            if (header is not null) header.CanExpandBatch = group.Count > 1;
            ReserveSlots(group, header, expanded);
            foreach (var card in group)
            {
                var isHeader = ReferenceEquals(card, header);
                card.IsBatchHeader = isHeader;
                card.IsBatchExpanded = expanded;
                SetMemberVisibility(card, isHeader || expanded, ref checks);
            }
        }
        RefreshBatchPinActions(_changedBatches);
        PublishRows(replace);
        _changedBatches.Clear();
        BatchVisibilityChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RefreshBatchPinActions(IReadOnlyCollection<Guid> ids)
    {
        if (_disposed || ids.Count == 0) return;
        Dictionary<Guid, (ItemCardViewModel Header, int Revision)>? pending = null;
        foreach (var id in ids)
        {
            if (!_projectedBatches.TryGetValue(id, out var group) ||
                group.Find(card => card.IsBatchHeader) is not { } header) continue;
            // Any unpinned member proves Pin. Only a complete projection
            // proves Unpin, especially in search results and on Pinned.
            if (!group.TrueForAll(card => card.IsPinned)) header.SetBatchPinState(false);
            else if (group.Count == header.BatchMetadata?.ItemCount) header.SetBatchPinState(true);
            else
            {
                header.SetBatchPinState(null);
                (pending ??= [])[id] = (header, header.BatchPinRevision);
            }
        }
        if (pending is not null)
            TrackBackgroundTask(ResolveAsync(pending, _lifetimeCancellation.Token), "group pin labels");

        async Task ResolveAsync(Dictionary<Guid, (ItemCardViewModel Header, int Revision)> requests, CancellationToken token)
        {
            IReadOnlySet<Guid>? pinned = null;
            try { pinned = await _repository.QueryFullyPinnedBatchesAsync(requests.Keys, token); }
            finally
            {
                // A failed read must not leave the action permanently disabled.
                // Pin is safe because a click rechecks the entire group first.
                if (!_disposed && !token.IsCancellationRequested)
                    foreach (var (id, (header, revision)) in requests)
                        if (header.BatchPinRevision == revision && header.IsBatchHeader && IsProjectedCard(header))
                            header.SetBatchPinState(pinned?.Contains(id) == true);
            }
        }
    }

    public ItemSelectionSnapshot ResolveActionSelection(
        ItemCardViewModel card,
        IEnumerable<ItemCardViewModel>? selectedCards = null)
    {
        ArgumentNullException.ThrowIfNull(card);
        var clicked = DropItemSnapshot.FromItem(card.Item);
        var selected = selectedCards?
            .Where(IsCurrentVisibleItem)
            .Select(candidate => DropItemSnapshot.FromItem(candidate.Item));
        return ItemSelectionResolver.ForClickedItem(clicked, selected);
    }

    private bool IsProjectedCard(ItemCardViewModel card) =>
        ReferenceEquals(_projectedCards.GetValueOrDefault(card.Id), card);

    internal bool IsCurrentVisibleItem(ItemCardViewModel card) =>
        IsCollectionVisible && card.IsBatchMemberVisible && !card.IsPresentationRetired && IsProjectedCard(card);
}
