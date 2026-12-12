using DropSpace.Core.Models;

namespace DropSpace.App.ViewModels;

public sealed partial class MainViewModel
{
    // The island queries the same repository and prepares the same card assets as
    // the main window, without changing its navigation or search query.
    internal async Task<IReadOnlyList<ItemCardViewModel>> QueryRetrievalItemsAsync(
        string query, ItemSource? source, bool pinnedOnly, CancellationToken cancellationToken)
    {
        var items = await _projection.LoadIslandPreviewsAsync(
            new ItemQuery(Source: source, PinnedOnly: pinnedOnly, Search: query, Limit: 100),
            ItemCardViewModel.TextPreviewLength, cancellationToken);
        return await PrepareIslandCardsAsync(items, includeActions: false, cancellationToken);
    }

    internal Task<DropItem?> ReadRetrievalTextAsync(DropItem expected, CancellationToken token) =>
        _projection.ReadIslandTextAsync(expected, token);

    internal Task<DropItem?> ValidateRetrievalItemAsync(ItemCardViewModel card, CancellationToken cancellationToken) =>
        RefreshFileAvailabilityAsync(card, cancellationToken);

    internal async Task<ItemCardViewModel?> ReadRetrievalItemAsync(Guid id, CancellationToken token)
    {
        var item = await _repository.GetAsync(id, token);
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
