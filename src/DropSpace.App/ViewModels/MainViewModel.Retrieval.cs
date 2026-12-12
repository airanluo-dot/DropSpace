using DropSpace.Core.Models;
using Microsoft.Extensions.Logging;

namespace DropSpace.App.ViewModels;

public sealed partial class MainViewModel
{
    // The island queries the same repository and prepares the same card assets as
    // the main window, without changing its navigation or search query.
    internal async Task<IReadOnlyList<ItemCardViewModel>> QueryRetrievalItemsAsync(
        string query, ItemSource? source, bool pinnedOnly, CancellationToken cancellationToken)
    {
        var items = await _projection.LoadCardRowsAsync(
            new ItemQuery(Source: source, PinnedOnly: pinnedOnly, Search: query, Limit: 100),
            includeActions: false, cancellationToken);
        return await PrepareIslandCardsAsync(items, includeActions: false, cancellationToken);
    }

    internal async Task<DropItem> ResolveCardContentAsync(ItemCardViewModel card, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!_disposed && !card.IsPresentationRetired)
        {
            if (!card.HasTextPreviewOnly) return card.Item;
            var generation = card.PresentationGeneration;
            var full = await _projection.ReadFullTextAsync(card.Item, token);
            if (!_disposed && card.IsPresentationCurrent(generation) && full?.Status == ItemStatus.Available)
                return full;
        }
        throw new InvalidOperationException("The selected item is no longer available.");
    }

    internal async Task<string?> ReadDragTextAsync(DropItem snapshot)
    {
        try
        {
            var item = await _projection.ReadFullTextAsync(snapshot, _lifetimeCancellation.Token).ConfigureAwait(false);
            return item?.Status == ItemStatus.Available ? item.Text?.InlineText : null;
        }
        catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested) { return null; }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "Drag text could not be read.");
            return null;
        }
    }

    internal Task<DropItem?> ValidateRetrievalItemAsync(ItemCardViewModel card, CancellationToken cancellationToken) =>
        RefreshFileAvailabilityAsync(card, cancellationToken);

    internal async Task<ItemCardViewModel?> ReadRetrievalItemAsync(DropItem previous, CancellationToken token)
    {
        var item = await _projection.ReloadCardAsync(previous, token);
        if (item is null) return null;
        var card = new ItemCardViewModel(item, _strings);
        if (item.Status != ItemStatus.Processing) await LoadThumbnailSafelyAsync(card, token);
        return card.IsPresentationRetired ? null : card;
    }

    internal async Task RefreshRetainedRetrievalAsync(ItemSource source = ItemSource.Space)
    {
        if (source == ItemSource.Clipboard) NotifyClipboardProjectionChanged();
        else await PublishSpaceProjectionChangedAsync(CancellationToken.None);
        await ReloadAsync();
    }
}
