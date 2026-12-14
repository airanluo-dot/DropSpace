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

    // The complete query page owns cursors, assets, and batch actions. WinUI
    // receives only visible rows, so a collapsed batch has one container
    // regardless of its size. Keep surviving row identities on incremental edits.
    private readonly CardRows _rows = [];
    public ObservableCollection<ItemCardViewModel> VisibleItems => _rows;
    private int _publishedCount;
    private bool _appendOnly = true;

    private void PublishRows(bool replace = false)
    {
        if (replace)
        {
            _rows.ReplacePage(Items.Where(static card => card.IsBatchMemberVisible));
        }
        else if (_appendOnly && _changedBatches.Count == 0)
        {
            for (var i = _publishedCount; i < Items.Count; i++) _rows.Add(Items[i]);
        }
        else
        {
            // Remove retired and hidden rows from the tail. Insertions then
            // preserve the selection and scroll anchor of every surviving item.
            for (var i = _rows.Count - 1; i >= 0; i--)
                if (!IsProjectedCard(_rows[i]) || !_rows[i].IsBatchMemberVisible)
                    _rows.RemoveAt(i);
            var index = 0;
            foreach (var card in Items)
            {
                if (!card.IsBatchMemberVisible) continue;
                if (index == _rows.Count) _rows.Add(card);
                else if (!ReferenceEquals(_rows[index], card)) _rows.Insert(index, card);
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
            _changedBatches.Clear();
            return;
        }

        if (args.OldItems?[0] is ItemCardViewModel previous)
        {
            _projectedCards.Remove(previous.Id);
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
        var expanded = !card.IsBatchExpanded;
        _batchExpansion[batchId] = expanded;
        foreach (var member in members)
        {
            member.IsBatchExpanded = expanded;
            SetMemberVisibility(member, member.IsBatchHeader || expanded, ref checks);
        }
        _appendOnly = false;
        PublishRows();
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
            foreach (var card in group)
            {
                var isHeader = ReferenceEquals(card, header);
                card.IsBatchHeader = isHeader;
                card.IsBatchExpanded = expanded;
                SetMemberVisibility(card, isHeader || expanded, ref checks);
            }
        }
        PublishRows(replace);
        _changedBatches.Clear();
        BatchVisibilityChanged?.Invoke(this, EventArgs.Empty);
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
