using System.Collections.Specialized;
using DropSpace.Core.Actions;
using DropSpace.Core.Preview;

namespace DropSpace.App.ViewModels;

public sealed partial class MainViewModel
{
    internal event EventHandler? BatchVisibilityChanged;

    private readonly Dictionary<Guid, ItemCardViewModel> _projectedCards = [];
    private readonly Dictionary<Guid, List<ItemCardViewModel>> _projectedBatches = [];
    private readonly HashSet<Guid> _changedBatches = [];

    // Observe the same mutations as the ListView. IDs survive pin/status edits,
    // but a removed card must stop being actionable even if its ID is reloaded.
    private void OnProjectionChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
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
        var expanded = !card.IsBatchExpanded;
        _batchExpansion[batchId] = expanded;
        foreach (var member in members)
        {
            member.IsBatchExpanded = expanded;
            member.IsBatchMemberVisible = member.IsBatchHeader || expanded;
        }
        BatchVisibilityChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ApplyBatchProjectionState()
    {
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
                card.IsBatchMemberVisible = isHeader || expanded;
            }
        }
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
