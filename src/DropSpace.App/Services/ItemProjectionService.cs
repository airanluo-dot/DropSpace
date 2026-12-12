using DropSpace.Core.Abstractions;
using DropSpace.Core.Models;

namespace DropSpace.App.Services;

public sealed record ItemProjectionRequest(string Section, string SearchText);

public sealed class ItemProjectionService(IItemRepository repository)
{
    public const int DefaultPageSize = 200;

    public Task<ItemQueryPage> LoadPageAsync(
        ItemProjectionRequest request,
        ItemQueryCursor? cursor = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var query = BuildQuery(request) with { IncludeInlineSearchText = false };
        // Microsoft.Data.Sqlite executes its async APIs synchronously. Move the whole
        // query invocation off the UI caller; awaiting an already-created task would
        // leave connection setup, SQL execution and row materialization on that caller.
        return Task.Run(() => repository.QueryPageAsync(query, cursor, cancellationToken), cancellationToken);
    }

    internal Task<IReadOnlyList<DropItem>> LoadClipboardIslandAsync(int previewLength, CancellationToken token) =>
        Task.Run(async () =>
        {
            var query = new ItemQuery(Source: ItemSource.Clipboard, Limit: 20) { IncludeInlineSearchText = false };
            var rows = await repository.QueryAsync(query with { InlineTextLimit = previewLength * 2 }, token).ConfigureAwait(false);
            // Preview trims both ends before adding an ellipsis. A prefix consisting
            // mostly of whitespace may not tell us where the visible text ends.
            foreach (var row in rows)
            {
                if (row.Url is null && row.Text is { InlineText: { } prefix } text &&
                    prefix.Length < text.CharacterCount && prefix.AsSpan().Trim().Length <= previewLength)
                    return await repository.QueryAsync(query, token).ConfigureAwait(false);
            }
            return rows;
        }, token);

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
