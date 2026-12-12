using DropSpace.App.ViewModels;
using DropSpace.Core.Abstractions;
using DropSpace.Core.Models;
using DropSpace.Core.Policies;
using DropSpace.Infrastructure.Actions;

namespace DropSpace.App.Services;

public sealed record ItemProjectionRequest(string Section, string SearchText);

public sealed class ItemProjectionService(IItemRepository repository)
{
    public const int DefaultPageSize = 200;
    // A QR-capable value must be complete. Truncating a surrogate pair may
    // remove a UTF-16 unit, so retain two units past the maximum byte count.
    private const int ActionTextLimit = QrCodeActionService.MaximumUtf8Bytes + 2;
    private const int PreviewLength = ItemCardViewModel.TextPreviewLength;

    public Task<ItemQueryPage> LoadPageAsync(
        ItemProjectionRequest request,
        ItemQueryCursor? cursor = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var query = BuildQuery(request) with { IncludeInlineSearchText = false, InlineTextLimit = ActionTextLimit };
        // Microsoft.Data.Sqlite executes its async APIs synchronously. Move the whole
        // query invocation off the UI caller; awaiting an already-created task would
        // leave connection setup, SQL execution and row materialization on that caller.
        return Task.Run(async () =>
        {
            var page = await repository.QueryPageAsync(query, cursor, cancellationToken).ConfigureAwait(false);
            var rows = await CompletePreviewsAsync(page.Items, cancellationToken).ConfigureAwait(false);
            return ReferenceEquals(rows, page.Items) ? page : page with { Items = rows };
        }, cancellationToken);
    }

    internal Task<IReadOnlyList<DropItem>> LoadCardRowsAsync(
        ItemQuery query, bool includeActions, CancellationToken token) =>
        Task.Run(async () =>
        {
            var rows = await repository.QueryAsync(query with
            {
                IncludeInlineSearchText = false,
                InlineTextLimit = includeActions ? ActionTextLimit : PreviewLength * 2,
            }, token).ConfigureAwait(false);
            return await CompletePreviewsAsync(rows, token).ConfigureAwait(false);
        }, token);

    // A pin change or a selected row pushed off the first page needs fresh
    // metadata, but it does not need to materialize a multi-megabyte body.
    internal async Task<DropItem?> ReloadCardAsync(DropItem previous, CancellationToken token)
    {
        if (previous.Text is { CharacterCount: > ActionTextLimit })
        {
            var page = await repository.GetContentPageAsync(previous.Id, new InlineContentRange(0, ActionTextLimit), token)
                .ConfigureAwait(false);
            if (page?.Item.Text?.InlineText is not { } prefix || !NeedsMoreText(page.Item, prefix)) return page?.Item;
            // Leading whitespace can put the visible preview beyond the prefix.
        }
        var current = await repository.GetAsync(previous.Id, token).ConfigureAwait(false);
        return current is null ? null : ForActionCard(current);
    }

    // Live clipboard captures arrive with complete bodies.
    // Only the card projection may be shortened, never the original event or store.
    internal static DropItem ForActionCard(DropItem item)
    {
        if (item.Text is not { InlineText: { } body } text) return item;
        if (body.Length > ActionTextLimit)
        {
            var prefix = ContentClassifier.Truncate(body, ActionTextLimit);
            if (!NeedsMoreText(item, prefix)) text = text with { InlineText = prefix };
        }
        return item with { Text = text, SearchText = string.Empty };
    }

    private static bool NeedsMoreText(DropItem row, string prefix) =>
        row.Url is null && prefix.Length < row.Text!.CharacterCount && prefix.AsSpan().Trim().Length <= PreviewLength;

    private async Task<IReadOnlyList<DropItem>> CompletePreviewsAsync(IReadOnlyList<DropItem> rows, CancellationToken token)
    {
        // Trimming an indented or whitespace-heavy prefix may hide where the
        // actual preview ends. Fetch only those bodies, keeping query order.
        List<(int Index, Task<DropItem?> Read)>? pending = null;
        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            if (row.Text?.InlineText is { } prefix && NeedsMoreText(row, prefix))
                (pending ??= []).Add((index, ReadFullTextAsync(row, token)));
        }
        if (pending is null) return rows;
        var resolved = await Task.WhenAll(pending.Select(entry => entry.Read)).ConfigureAwait(false);
        var result = rows.ToList();
        for (var i = pending.Count - 1; i >= 0; i--)
        {
            var index = pending[i].Index;
            if (resolved[i] is { } full) result[index] = rows[index] with { Text = full.Text };
            else result.RemoveAt(index);
        }
        return result;
    }

    // A drag can outlive the selection. Match the immutable payload captured
    // at the gesture, allowing pin and last-use revisions on that same item.
    internal async Task<DropItem?> ReadFullTextAsync(DropItem expected, CancellationToken token)
    {
        var full = await repository.GetAsync(expected.Id, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return full is { Text.InlineText: not null } && full.Source == expected.Source &&
            full.Fingerprint == expected.Fingerprint ? full : null;
    }

    internal static ItemQuery BuildQuery(ItemProjectionRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.SearchText))
        {
            return new ItemQuery(Search: request.SearchText, Limit: DefaultPageSize);
        }

        return request.Section switch
        {
            "Clipboard" => new ItemQuery(Source: ItemSource.Clipboard, Limit: DefaultPageSize),
            "Pinned" => new ItemQuery(PinnedOnly: true, Limit: DefaultPageSize),
            _ => new ItemQuery(Source: ItemSource.Space, Limit: DefaultPageSize),
        };
    }
}
