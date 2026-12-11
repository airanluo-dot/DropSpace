using System.Globalization;
using System.Text;
using System.Text.Json;
using DropSpace.Core.Abstractions;
using DropSpace.Core.Models;
using DropSpace.Core.Policies;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace DropSpace.Infrastructure.Data;

public sealed partial class SqliteItemRepository(
    SqliteDatabase database,
    ILogger<SqliteItemRepository> logger) : IItemRepository, IPayloadCleanupRepository
{
    private const int MaximumIdsPerCommand = 1_000;

    public Task InitializeAsync(CancellationToken cancellationToken = default) => database.InitializeAsync(cancellationToken);

    public Task<DropItem> AddFileAsync(FileCandidate candidate, CancellationToken cancellationToken = default) =>
        AddFileCoreAsync(candidate, ItemSource.Space, null, null, null, cancellationToken);

    public Task<DropItem> AddSpaceFileAsync(
        FileCandidate candidate,
        string? metadataJson,
        CancellationToken cancellationToken = default) =>
        AddFileCoreAsync(candidate, ItemSource.Space, null, metadataJson, null, cancellationToken);

    public async Task AddSpaceFilesAsync(
        IReadOnlyList<FileCandidate> candidates,
        Guid batchId,
        long? dropSessionId,
        string acquisitionKind,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentException.ThrowIfNullOrWhiteSpace(acquisitionKind);
        if (candidates.Count == 0) return;
        var snapshot = candidates.ToArray();
        await database.WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Task.Run(() => AddSpaceFilesCoreAsync(snapshot, batchId, dropSessionId, acquisitionKind, cancellationToken),
                CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            database.WriteGate.Release();
        }
    }

    private async Task AddSpaceFilesCoreAsync(FileCandidate[] candidates, Guid batchId, long? dropSessionId,
        string acquisitionKind, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var lookup = CreateSpaceLookup(connection, transaction);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var additions = new List<FileCandidate>(candidates.Length);
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(candidate);
            if (!seen.Add(candidate.NormalizedPath)) continue;
            if (await ReuseSpaceFileAsync(lookup, candidate.NormalizedPath, cancellationToken).ConfigureAwait(false) is null)
                additions.Add(candidate);
        }

        // Only newly inserted rows belong to this drop. Number them in their
        // original order after excluding restored and already-present references.
        await using var insert = CreateFileInsert(connection, transaction);
        for (var index = 0; index < additions.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var metadata = JsonSerializer.Serialize(new DropBatchMetadata(batchId, dropSessionId, index, additions.Count, acquisitionKind));
            await InsertFileAsync(insert, Guid.NewGuid(), ItemSource.Space, additions[index], DateTimeOffset.UtcNow,
                null, null, metadata, cancellationToken).ConfigureAwait(false);
        }
        cancellationToken.ThrowIfCancellationRequested();
        await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
    }

    public Task<DropItem> AddOwnedSpaceFileAsync(
        FileCandidate candidate,
        PayloadRecord payload,
        string? metadataJson,
        CancellationToken cancellationToken = default) =>
        AddFileCoreAsync(candidate, ItemSource.Space, null, metadataJson, payload, cancellationToken);

    public async Task AddOwnedSpaceFilesAsync(
        IReadOnlyList<OwnedFileCandidate> files, Guid batchId, long? dropSessionId, string acquisitionKind,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentException.ThrowIfNullOrWhiteSpace(acquisitionKind);
        if (files.Count == 0) return;

        // The staging worker has already finished every payload copy. Hold
        // the database writer only for the metadata transaction. Each copy has
        // its own generated path and must retain its own payload identity.
        var entries = files.ToArray();
        await database.WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using var payload = CreatePayloadInsert(connection, transaction);
            await using var insert = CreateFileInsert(connection, transaction);
            for (var index = 0; index < entries.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entry = entries[index];
                await InsertPayloadAsync(payload, entry.Payload, cancellationToken).ConfigureAwait(false);
                var metadata = JsonSerializer.Serialize(new DropBatchMetadata(batchId, dropSessionId, index, entries.Length, acquisitionKind));
                await InsertFileAsync(insert, Guid.NewGuid(), ItemSource.Space, entry.Candidate, DateTimeOffset.UtcNow,
                    null, entry.Payload.Id, metadata, cancellationToken).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            database.WriteGate.Release();
        }
    }

    public Task<DropItem> AddClipboardFileAsync(
        FileCandidate candidate,
        string fingerprint,
        string? metadataJson,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fingerprint);
        return AddFileCoreAsync(candidate, ItemSource.Clipboard, fingerprint, metadataJson, null, cancellationToken);
    }

    public async Task<IReadOnlyList<DropItem>> AddClipboardFilesAsync(
        IReadOnlyList<ClipboardFileCandidate> candidates,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        if (candidates.Count == 0)
        {
            return [];
        }

        await database.WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var itemIds = new List<Guid>(candidates.Count);
            await using var insert = CreateFileInsert(connection, (SqliteTransaction)transaction);
            foreach (var entry in candidates)
            {
                ArgumentNullException.ThrowIfNull(entry);
                ArgumentNullException.ThrowIfNull(entry.Candidate);
                ArgumentException.ThrowIfNullOrWhiteSpace(entry.Fingerprint);
                var itemId = Guid.NewGuid();
                var now = DateTimeOffset.UtcNow;
                await InsertFileAsync(insert, itemId, ItemSource.Clipboard, entry.Candidate, now,
                    entry.Fingerprint, null, entry.MetadataJson, cancellationToken).ConfigureAwait(false);
                itemIds.Add(itemId);
            }

            // A cancellation after all rows are written must not leave the caller unsure
            // whether the transaction committed. Materialize before committing so a
            // reload failure rolls back the entire batch.
            var result = new List<DropItem>(itemIds.Count);
            await using var reload = connection.CreateCommand();
            reload.Transaction = (SqliteTransaction)transaction;
            reload.CommandText = $"""
                {SelectColumns}
                FROM json_each(@ids) AS batch CROSS JOIN items i ON i.id = unhex(batch.value)
                {ItemJoins}
                WHERE i.pending_delete_token IS NULL ORDER BY batch.key;
                """;
            var keys = reload.Parameters.Add("@ids", SqliteType.Text);
            foreach (var batch in itemIds.Chunk(MaximumIdsPerCommand))
            {
                keys.Value = IdsJson(batch);
                await using var reader = await reload.ExecuteReaderAsync(CancellationToken.None).ConfigureAwait(false);
                while (await reader.ReadAsync(CancellationToken.None).ConfigureAwait(false))
                {
                    result.Add(ReadItem(reader));
                }
            }
            if (result.Count != itemIds.Count)
            {
                throw new InvalidDataException("A clipboard file row could not be reloaded.");
            }
            await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            return result;
        }
        finally
        {
            database.WriteGate.Release();
        }
    }

    private async Task<DropItem> AddFileCoreAsync(
        FileCandidate candidate,
        ItemSource source,
        string? fingerprint,
        string? metadataJson,
        PayloadRecord? payload,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        await database.WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Keep write admission on the caller; the admitted owner must run
            // even if cancellation arrives before its worker starts.
            return await Task.Run(
                    () => AddFileSqlCoreAsync(candidate, source, fingerprint, metadataJson, payload, cancellationToken),
                    CancellationToken.None)
                .ConfigureAwait(false);
        }
        finally
        {
            database.WriteGate.Release();
        }
    }

    private async Task<DropItem> AddFileSqlCoreAsync(
        FileCandidate candidate,
        ItemSource source,
        string? fingerprint,
        string? metadataJson,
        PayloadRecord? payload,
        CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        if (source == ItemSource.Space)
        {
            await using var lookup = CreateSpaceLookup(connection, null);
            if (await ReuseSpaceFileAsync(lookup, candidate.NormalizedPath, cancellationToken).ConfigureAwait(false) is { } existingId)
            {
                logger.LogInformation("An existing Space reference was reused instead of creating a duplicate.");
                return (await GetWithConnectionAsync(connection, existingId, CancellationToken.None).ConfigureAwait(false))!;
            }
        }

        var now = DateTimeOffset.UtcNow;
        var itemId = Guid.NewGuid();
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (payload is not null)
        {
            await InsertPayloadAsync(connection, transaction, payload, cancellationToken).ConfigureAwait(false);
        }
        await using var insert = CreateFileInsert(connection, (SqliteTransaction)transaction);
        await InsertFileAsync(insert, itemId, source, candidate, now, fingerprint, payload?.Id, metadataJson,
            cancellationToken).ConfigureAwait(false);
        return await ReadAndCommitItemAsync(connection, transaction, itemId).ConfigureAwait(false);
    }

    public Task<DropItem> AddTextAsync(TextCandidate candidate, CancellationToken cancellationToken = default) =>
        AddTextCoreAsync(candidate, ItemSource.Clipboard, null, cancellationToken);

    public Task<DropItem> AddSpaceTextAsync(
        TextCandidate candidate,
        string? metadataJson = null,
        CancellationToken cancellationToken = default) =>
        AddTextCoreAsync(candidate, ItemSource.Space, metadataJson, cancellationToken);

    private async Task<DropItem> AddTextCoreAsync(
        TextCandidate candidate,
        ItemSource source,
        string? metadataJson,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        await database.WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            var itemId = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            var title = ContentClassifier.Truncate(candidate.Title, 512);
            var searchText = ContentClassifier.BuildSearchText(candidate.Title, candidate.Text);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await InsertBaseItemAsync(
                    connection,
                    transaction,
                    itemId,
                    source,
                    candidate.Kind,
                    title,
                    now,
                    ItemStatus.Available,
                    searchText,
                    candidate.Fingerprint,
                    null,
                    cancellationToken,
                    metadataJson)
                .ConfigureAwait(false);

            await using (var textCommand = connection.CreateCommand())
            {
                textCommand.Transaction = (SqliteTransaction)transaction;
                textCommand.CommandText = """
                    INSERT INTO text_payloads (
                        item_id, inline_text, character_count, detected_subtype, detection_confidence, language_hint)
                    VALUES (@item_id, CAST(@inline_text AS TEXT), @character_count, @detected_subtype, @detection_confidence, NULL);
                    """;
                textCommand.Parameters.AddWithValue("@item_id", ToBytes(itemId));
                textCommand.Parameters.AddWithValue("@inline_text", DbText(candidate.Text));
                textCommand.Parameters.AddWithValue("@character_count", candidate.Text.Length);
                textCommand.Parameters.AddWithValue("@detected_subtype", (int)candidate.Subtype);
                textCommand.Parameters.AddWithValue("@detection_confidence", (int)candidate.Confidence);
                await textCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            if (candidate.Url is not null)
            {
                await using var urlCommand = connection.CreateCommand();
                urlCommand.Transaction = (SqliteTransaction)transaction;
                urlCommand.CommandText = """
                    INSERT INTO url_metadata (item_id, normalized_url, display_url, host, scheme)
                    VALUES (@item_id, @normalized_url, CAST(@display_url AS TEXT), @host, @scheme);
                    """;
                urlCommand.Parameters.AddWithValue("@item_id", ToBytes(itemId));
                urlCommand.Parameters.AddWithValue("@normalized_url", candidate.Url.NormalizedUrl);
                urlCommand.Parameters.AddWithValue("@display_url", DbText(candidate.Url.DisplayUrl));
                urlCommand.Parameters.AddWithValue("@host", candidate.Url.Host);
                urlCommand.Parameters.AddWithValue("@scheme", candidate.Url.Scheme);
                await urlCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                return await ReadAndCommitItemAsync(connection, transaction, itemId).ConfigureAwait(false);
            }

            // SQLite encodes strings as UTF-8. Unpaired surrogates are replaced
            // on write, so read the stored values back in that exceptional case.
            if (HasUnpairedSurrogate(candidate.Text) || HasUnpairedSurrogate(title) ||
                HasUnpairedSurrogate(candidate.Fingerprint) || HasUnpairedSurrogate(metadataJson))
            {
                return await ReadAndCommitItemAsync(connection, transaction, itemId).ConfigureAwait(false);
            }

            // All fields of a new text item are known. Reuse the same immutable
            // strings instead of joining and decoding the entire body again.
            var saved = new DropItem(itemId, source, candidate.Kind, title, now, null, false,
                ItemStatus.Available, searchText, 1, candidate.Fingerprint, metadataJson, null,
                new TextPayload(candidate.Text, candidate.Text.Length, candidate.Subtype, candidate.Confidence, null),
                null, null, null);
            await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            return saved;
        }
        finally
        {
            database.WriteGate.Release();
        }
    }

    public async Task<DropItem> AddImageAsync(ImageCandidate candidate, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        await database.WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            var itemId = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await InsertPayloadAsync(connection, transaction, candidate.Payload, cancellationToken).ConfigureAwait(false);
            await InsertBaseItemAsync(
                    connection,
                    transaction,
                    itemId,
                    ItemSource.Clipboard,
                    ItemKind.Image,
                    $"Image {candidate.PixelWidth} × {candidate.PixelHeight}",
                    now,
                    ItemStatus.Available,
                    $"image {candidate.PixelWidth} {candidate.PixelHeight}",
                    candidate.Fingerprint,
                    candidate.Payload.Id,
                    cancellationToken)
                .ConfigureAwait(false);

            await using var imageCommand = connection.CreateCommand();
            imageCommand.Transaction = (SqliteTransaction)transaction;
            imageCommand.CommandText = """
                INSERT INTO image_payloads (
                    item_id, pixel_width, pixel_height, encoded_bytes, mime_type, has_alpha, thumbnail_revision)
                VALUES (@item_id, @pixel_width, @pixel_height, @encoded_bytes, @mime_type, @has_alpha, 1);
                """;
            imageCommand.Parameters.AddWithValue("@item_id", ToBytes(itemId));
            imageCommand.Parameters.AddWithValue("@pixel_width", candidate.PixelWidth);
            imageCommand.Parameters.AddWithValue("@pixel_height", candidate.PixelHeight);
            imageCommand.Parameters.AddWithValue("@encoded_bytes", candidate.EncodedBytes);
            imageCommand.Parameters.AddWithValue("@mime_type", candidate.MimeType);
            imageCommand.Parameters.AddWithValue("@has_alpha", DbValue(candidate.HasAlpha is null ? null : candidate.HasAlpha.Value ? 1 : 0));
            await imageCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return await ReadAndCommitItemAsync(connection, transaction, itemId).ConfigureAwait(false);
        }
        finally
        {
            database.WriteGate.Release();
        }
    }

    public async Task<IReadOnlyList<DropItem>> QueryAsync(ItemQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var page = await ReadPageAsync(query, null, Math.Max(0, query.Offset), cancellationToken).ConfigureAwait(false);
        return page.Items;
    }

    public Task<ItemQueryPage> QueryPageAsync(
        ItemQuery query,
        ItemQueryCursor? cursor = null,
        CancellationToken cancellationToken = default) =>
        ReadPageAsync(query, cursor, 0, cancellationToken);

    private async Task<ItemQueryPage> ReadPageAsync(
        ItemQuery query,
        ItemQueryCursor? cursor,
        int offset,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var normalizedSearch = string.IsNullOrWhiteSpace(query.Search)
            ? null
            : SearchNormalizer.Normalize(query.Search);
        var clauses = new List<string> { "i.pending_delete_token IS NULL" };
        await using var command = connection.CreateCommand();

        if (query.Source is not null)
        {
            clauses.Add("i.source = @source");
            command.Parameters.AddWithValue("@source", (int)query.Source.Value);
        }

        if (query.PinnedOnly)
        {
            clauses.Add("i.is_pinned = 1");
        }

        if (query.Kind is not null)
        {
            clauses.Add("i.kind = @kind");
            command.Parameters.AddWithValue("@kind", (int)query.Kind.Value);
        }

        if (query.Status is not null)
        {
            clauses.Add("i.status = @status");
            command.Parameters.AddWithValue("@status", (int)query.Status.Value);
        }

        if (query.InlineTextLimit is < 0) throw new ArgumentOutOfRangeException(nameof(query.InlineTextLimit));
        command.Parameters.AddWithValue("@include_search_text", query.IncludeInlineSearchText);
        command.Parameters.AddWithValue("@inline_limit", DbValue(query.InlineTextLimit));
        var requestedLimit = Math.Clamp(query.Limit, 1, 100_000);
        command.Parameters.AddWithValue("@limit", requestedLimit + 1);
        var useTrigramIndex = false;
        var containsSearch = "instr(i.search_text, @exact) > 0";
        var rankExpression = "0";
        string? windowFilters = null;
        if (normalizedSearch is not null)
        {
            var escaped = EscapeLike(normalizedSearch);
            command.Parameters.AddWithValue("@exact", DbText(normalizedSearch));
            // MATCH treats NUL as the end of the phrase. SQLite also caps the
            // escaped LIKE pattern at 50,000 bytes, including the trailing '%'.
            if (normalizedSearch.Contains('\0') || Encoding.UTF8.GetByteCount(escaped) >= 50_000)
            {
                const string term = "CAST(@exact AS TEXT)";
                clauses.Add($"(instr(lower(i.search_text), {term}) > 0 OR instr(lower(i.title), {term}) > 0)");
                rankExpression = $"CASE WHEN i.search_text = {term} THEN 0 WHEN instr(lower(i.search_text), {term}) = 1 THEN 1 ELSE 2 END";
            }
            else
            {
                if (offset == 0 && requestedLimit <= 250 && normalizedSearch.Length is > 0 and < 8)
                {
                    windowFilters = string.Join(" AND ", clauses);
                }

                // The trigram tokenizer counts Unicode characters, not UTF-16 code units.
                useTrigramIndex = normalizedSearch.EnumerateRunes().Take(3).Count() == 3;
                if (useTrigramIndex)
                {
                    clauses.Add("items_search MATCH @fts_query");
                    command.Parameters.AddWithValue("@fts_query", EscapeFtsPhrase(normalizedSearch));
                }
                else
                {
                    // LIKE stops at embedded NULs and only folds ASCII case.
                    // For other scripts a literal search covers the entire value.
                    if (normalizedSearch.AsSpan().IndexOfAnyInRange('a', 'z') >= 0)
                    {
                        containsSearch = """
                            (i.search_text LIKE @search ESCAPE '\' OR
                                (instr(i.search_text, char(0)) > 0 AND instr(lower(i.search_text), @exact) > 0))
                            """;
                        command.Parameters.AddWithValue("@search", $"%{escaped}%");
                    }
                    clauses.Add(containsSearch);
                }
                rankExpression = "CASE WHEN i.search_text = @exact THEN 0 WHEN i.search_text LIKE @prefix ESCAPE '\\' THEN 1 ELSE 2 END";
                command.Parameters.AddWithValue("@prefix", $"{escaped}%");
            }
        }

        if (cursor is not null)
        {
            if (normalizedSearch is not null)
            {
                clauses.Add($"({rankExpression} > @cursor_rank OR ({rankExpression} = @cursor_rank AND {BeforeCursor}))");
                command.Parameters.AddWithValue("@cursor_rank", cursor.SearchRank);
            }
            else
            {
                clauses.Add(BeforeCursor);
            }
            command.Parameters.AddWithValue("@cursor_created", ToTimestamp(cursor.CreatedAtUtc));
            command.Parameters.AddWithValue("@cursor_id", ToBytes(cursor.Id));
        }

        if (windowFilters is not null && useTrigramIndex)
        {
            // Avoid preparing the timeline query for sparse FTS terms. This
            // estimate only selects a plan. Each page uses one fresh snapshot.
            command.CommandText = "SELECT 1 FROM items_search WHERE items_search MATCH @fts_query LIMIT 1 OFFSET (@limit - 1);";
            if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null) windowFilters = null;
        }
        if (windowFilters is not null)
        {
            command.CommandText = RecentSearchSql(windowFilters, rankExpression, useTrigramIndex, containsSearch, cursor is not null);
            var page = await ReadPageRowsAsync(command, requestedLimit, true, query.InlineTextLimit, cancellationToken).ConfigureAwait(false);
            if (page.HasMore) return page;
        }

        var where = string.Join(" AND ", clauses);
        var limit = "LIMIT @limit";
        if (offset > 0)
        {
            limit += " OFFSET @offset";
            command.Parameters.AddWithValue("@offset", offset);
        }

        if (normalizedSearch is null && offset == 0)
        {
            command.CommandText = $"{SelectPageColumns} FROM items i {ItemJoins} WHERE {where} ORDER BY i.created_at_utc DESC, i.id DESC {limit};";
        }
        else
        {
            // Limit narrow keys before joining file, text, image, URL and payload data.
            // FTS supplies candidate rowids; a sparse match must not scan the whole timeline.
            var from = useTrigramIndex
                ? "items_search CROSS JOIN items i ON i.rowid = items_search.rowid"
                : "items i";
            var order = normalizedSearch is null ? "" : "search_rank, ";
            command.CommandText = $"""
                WITH page AS MATERIALIZED (
                    SELECT i.rowid AS item_rowid, i.created_at_utc, i.id, {rankExpression} AS search_rank
                    FROM {from} WHERE {where}
                    ORDER BY {order}i.created_at_utc DESC, i.id DESC {limit}
                )
                {SelectRankedPage} ORDER BY {RankedOrder};
                """;
        }

        return await ReadPageRowsAsync(command, requestedLimit, normalizedSearch is not null, query.InlineTextLimit, cancellationToken)
            .ConfigureAwait(false);
    }

    private const string BeforeCursor = "(i.created_at_utc, i.id) < (@cursor_created, @cursor_id)";
    private const string SelectRankedPage = $"""
        {SelectPageColumns}, page.search_rank
        FROM page CROSS JOIN items i ON i.rowid = page.item_rowid
        {ItemJoins}
        """;
    private const string RankedOrder = "page.search_rank, page.created_at_utc DESC, page.id DESC";

    private static string RecentSearchSql(string filters, string rank, bool useTrigramIndex,
        string containsSearch, bool hasCursor)
    {
        // Short, common terms can fill the whole page from a small time window.
        // The eight-character index gives a conservative lower bound on rank
        // for shorter queries. An out-of-scope match can only cause a full sort.
        // After a cursor, its own rank is the best rank still eligible.
        const string bestRank = """
            (SELECT CASE
              WHEN EXISTS (SELECT 1 FROM items WHERE pending_delete_token IS NULL
                           AND substr(search_text, 1, 8) COLLATE NOCASE = @exact) THEN 0
              WHEN EXISTS (SELECT 1 FROM items WHERE pending_delete_token IS NULL
                           AND substr(search_text, 1, 8) COLLATE NOCASE LIKE @prefix ESCAPE '\') THEN 1
              ELSE 2 END)
            """;
        const string matches = """
            recent.item_rowid IN (
                SELECT rowid FROM items_search WHERE items_search MATCH @fts_query
                AND rowid BETWEEN (SELECT MIN(item_rowid) FROM recent) AND (SELECT MAX(item_rowid) FROM recent))
            """;
        // The rowid range only bounds FTS work. Actual membership and order
        // come from the timeline. Return nothing unless the extra row also
        // fits this rank, so a partial window can never skip a better result.
        return $"""
            WITH recent AS MATERIALIZED (
                SELECT i.rowid AS item_rowid, i.created_at_utc, i.id
                FROM items i WHERE i.pending_delete_token IS NULL {(hasCursor ? "AND " + BeforeCursor : "")}
                ORDER BY i.created_at_utc DESC, i.id DESC LIMIT 4 * @limit
            ), page AS MATERIALIZED (
                SELECT recent.*, {rank} AS search_rank
                FROM recent CROSS JOIN items i ON i.rowid = recent.item_rowid
                WHERE {filters} AND {(useTrigramIndex ? matches : containsSearch)}
                  AND ({rank}) = {(hasCursor ? "@cursor_rank" : bestRank)}
                ORDER BY recent.created_at_utc DESC, recent.id DESC LIMIT @limit
            )
            {SelectRankedPage}
            WHERE (SELECT COUNT(*) FROM page) = @limit
            ORDER BY {RankedOrder};
            """;
    }

    private static async Task<ItemQueryPage> ReadPageRowsAsync(
        SqliteCommand command,
        int requestedLimit,
        bool isSearch,
        int? inlineLimit,
        CancellationToken cancellationToken)
    {
        var items = new List<DropItem>(Math.Min(requestedLimit + 1, 1_024));
        var lastRank = 0;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (items.Count < requestedLimit && await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            items.Add(ReadItem(reader, inlineLimit));
            if (isSearch) lastRank = reader.GetInt32(reader.FieldCount - 1);
        }

        var hasMore = items.Count == requestedLimit && await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        var last = items.Count == 0 ? null : items[^1];
        var nextCursor = last is null ? null : new ItemQueryCursor(lastRank, last.CreatedAtUtc, last.Id);
        return new ItemQueryPage(items, nextCursor, hasMore);
    }

    public async Task<IReadOnlyList<DropItem>> QueryDropBatchAsync(
        Guid dropBatchId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            {SelectSql}
            WHERE i.pending_delete_token IS NULL AND i.metadata_json IS NOT NULL
              AND CASE WHEN json_valid(i.metadata_json) THEN json_extract(i.metadata_json, '$.DropBatchId') END = @batch
            ORDER BY i.created_at_utc, i.id;
            """;
        command.Parameters.AddWithValue("@batch", dropBatchId.ToString());
        var items = new List<DropItem>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            items.Add(ReadItem(reader));
        }
        return items;
    }

    public async Task SetPinnedAsync(Guid id, bool isPinned, CancellationToken cancellationToken = default)
    {
        await ExecuteItemUpdateAsync(
                "UPDATE items SET is_pinned = @value, revision = revision + 1 WHERE id = @id AND pending_delete_token IS NULL;",
                id,
                isPinned ? 1 : 0,
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<BatchPinResult> SetPinnedManyAsync(
        IReadOnlyCollection<Guid> ids,
        bool isPinned,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var distinctIds = ids
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToArray();
        if (distinctIds.Length == 0)
        {
            return new BatchPinResult(
                new Dictionary<Guid, bool>(),
                Array.Empty<Guid>());
        }

        await database.WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Admission stays in caller order. Once the write slot is owned, the
            // worker must run even if cancellation arrives before it is scheduled;
            // the business token remains attached to SQL; finally releases the slot.
            return await Task.Run(() => SetPinnedManyCoreAsync(distinctIds, isPinned, cancellationToken), CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            database.WriteGate.Release();
        }
    }

    private async Task<BatchPinResult> SetPinnedManyCoreAsync(
        Guid[] distinctIds,
        bool isPinned,
        CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var previousStates = new Dictionary<Guid, bool>();
        await UpdatePinBatchesAsync(connection, (SqliteTransaction)transaction,
            distinctIds, isPinned, previousStates, cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        var affectedIds = previousStates.Keys.ToArray();
        return new BatchPinResult(previousStates, affectedIds);
    }

    public async Task<int> RestorePinnedStatesAsync(
        IReadOnlyDictionary<Guid, bool> previousStates,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(previousStates);
        var states = previousStates
            .Where(entry => entry.Key != Guid.Empty)
            .ToArray();
        if (states.Length == 0)
        {
            return 0;
        }

        await database.WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => RestorePinnedStatesCoreAsync(states, cancellationToken), CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            database.WriteGate.Release();
        }
    }

    private async Task<int> RestorePinnedStatesCoreAsync(
        KeyValuePair<Guid, bool>[] states,
        CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var changed = 0;
        foreach (var group in states.GroupBy(entry => entry.Value, entry => entry.Key))
        {
            changed += await UpdatePinBatchesAsync(connection, (SqliteTransaction)transaction,
                group, group.Key, null, cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return changed;
    }

    public async Task MarkUsedAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await database.WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Task.Run(() => MarkUsedCoreAsync(id, cancellationToken), CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            database.WriteGate.Release();
        }
    }

    private async Task MarkUsedCoreAsync(
        Guid id, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE items SET last_used_at_utc = @now, revision = revision + 1 WHERE id = @id AND pending_delete_token IS NULL;";
        command.Parameters.AddWithValue("@now", ToTimestamp(DateTimeOffset.UtcNow));
        command.Parameters.AddWithValue("@id", ToBytes(id));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateFileStatusAsync(
        Guid id,
        ItemStatus status,
        string? reason,
        CancellationToken cancellationToken = default)
    {
        await database.WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Task.Run(() => UpdateFileStatusCoreAsync(id, status, reason, null, null, null, cancellationToken), CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            database.WriteGate.Release();
        }
    }

    public async Task<bool> TryUpdateFileStatusAsync(
        Guid id,
        int expectedRevision,
        string expectedNormalizedPath,
        FileEntryKind expectedEntryKind,
        ItemStatus status,
        string? reason,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedNormalizedPath);
        await database.WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => UpdateFileStatusCoreAsync(id, status, reason,
                expectedRevision, expectedNormalizedPath, expectedEntryKind, cancellationToken), CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            database.WriteGate.Release();
        }
    }

    private async Task<bool> UpdateFileStatusCoreAsync(
        Guid id,
        ItemStatus status,
        string? reason,
        int? expectedRevision,
        string? expectedNormalizedPath,
        FileEntryKind? expectedEntryKind,
        CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (var itemCommand = connection.CreateCommand())
        {
            itemCommand.Transaction = (SqliteTransaction)transaction;
            itemCommand.CommandText = "UPDATE items SET status = @status, revision = revision + 1 WHERE id = @id AND pending_delete_token IS NULL;";
            if (expectedRevision is not null)
            {
                itemCommand.CommandText = """
                    UPDATE items SET status = @status, revision = revision + 1
                    WHERE id = @id AND revision = @expected_revision AND pending_delete_token IS NULL
                      AND EXISTS (
                        SELECT 1 FROM file_references
                        WHERE item_id = @id AND normalized_path = @expected_path AND entry_kind = @expected_kind);
                    """;
                itemCommand.Parameters.AddWithValue("@expected_revision", expectedRevision.Value);
                itemCommand.Parameters.AddWithValue("@expected_path", expectedNormalizedPath!);
                itemCommand.Parameters.AddWithValue("@expected_kind", (int)expectedEntryKind!.Value);
            }
            itemCommand.Parameters.AddWithValue("@status", (int)status);
            itemCommand.Parameters.AddWithValue("@id", ToBytes(id));
            // A stale observation, removed row or pending removal must not touch the
            // reference detail either. Disposal rolls back this uncommitted transaction.
            if (await itemCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
            {
                return false;
            }
        }

        await using (var referenceCommand = connection.CreateCommand())
        {
            referenceCommand.Transaction = (SqliteTransaction)transaction;
            referenceCommand.CommandText = """
                UPDATE file_references
                SET availability_reason = @reason, last_checked_at_utc = @now
                WHERE item_id = @id;
                """;
            referenceCommand.Parameters.AddWithValue("@reason", DbValue(reason));
            referenceCommand.Parameters.AddWithValue("@now", ToTimestamp(DateTimeOffset.UtcNow));
            referenceCommand.Parameters.AddWithValue("@id", ToBytes(id));
            await referenceCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task ReplaceFileReferenceAsync(
        Guid id,
        FileCandidate replacement,
        CancellationToken cancellationToken = default)
    {
        await ReplaceFileReferenceCoreAsync(id, replacement, null, null, null, cancellationToken).ConfigureAwait(false);
    }

    public Task<bool> TryReplaceFileReferenceAsync(
        Guid id,
        int expectedRevision,
        string expectedNormalizedPath,
        FileEntryKind expectedEntryKind,
        FileCandidate replacement,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedNormalizedPath);
        return ReplaceFileReferenceCoreAsync(id, replacement,
            expectedRevision, expectedNormalizedPath, expectedEntryKind, cancellationToken);
    }

    private async Task<bool> ReplaceFileReferenceCoreAsync(
        Guid id,
        FileCandidate replacement,
        int? expectedRevision,
        string? expectedNormalizedPath,
        FileEntryKind? expectedEntryKind,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        await database.WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            (Guid Id, string Path)? formerPayload = null;
            await using (var select = connection.CreateCommand())
            {
                select.Transaction = (SqliteTransaction)transaction;
                select.CommandText = """
                    SELECT p.id, p.relative_path
                    FROM items i
                    JOIN file_references f ON f.item_id = i.id
                    LEFT JOIN payloads p ON p.id = i.payload_id
                    WHERE i.id = @id AND i.pending_delete_token IS NULL;
                    """;
                if (expectedRevision is not null)
                {
                    select.CommandText = """
                        SELECT p.id, p.relative_path
                        FROM items i
                        JOIN file_references f ON f.item_id = i.id
                        LEFT JOIN payloads p ON p.id = i.payload_id
                        WHERE i.id = @id AND i.pending_delete_token IS NULL
                          AND i.revision = @expected_revision
                          AND f.normalized_path = @expected_path AND f.entry_kind = @expected_kind;
                        """;
                    select.Parameters.AddWithValue("@expected_revision", expectedRevision.Value);
                    select.Parameters.AddWithValue("@expected_path", expectedNormalizedPath!);
                    select.Parameters.AddWithValue("@expected_kind", (int)expectedEntryKind!.Value);
                }
                select.Parameters.AddWithValue("@id", ToBytes(id));
                await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    return false;
                }

                if (!reader.IsDBNull(0))
                {
                    formerPayload = (ReadGuid(reader, 0), reader.GetString(1));
                }
            }

            // Locating a restored managed file must not turn the chosen file into
            // an obsolete payload scheduled for deletion. Older relinks could leave
            // the file reference inconsistent with its payload, so compare the
            // selected file with the authoritative payload location.
            var detachPayload = formerPayload is { } ownedPayload &&
                !string.Equals(database.ResolvePayloadPath(ownedPayload.Path),
                    Path.GetFullPath(replacement.OriginalPath), StringComparison.OrdinalIgnoreCase);
            await using (var itemCommand = connection.CreateCommand())
            {
                itemCommand.Transaction = (SqliteTransaction)transaction;
                itemCommand.CommandText = """
                    UPDATE items
                    SET title = @title, kind = @kind, status = @status, search_text = @search_text,
                        created_at_utc = CASE WHEN source = @recent_source AND @status = @available_status AND
                            (status <> @available_status OR EXISTS (SELECT 1 FROM file_references WHERE item_id = @id AND
                                (known_size IS NOT @replacement_size OR known_modified_at_utc IS NOT @replacement_modified)))
                            THEN @refreshed_at ELSE created_at_utc END,
                        payload_id = CASE WHEN @detach_payload = 1 THEN NULL ELSE payload_id END,
                        revision = revision + 1
                    WHERE id = @id AND pending_delete_token IS NULL
                      AND EXISTS (SELECT 1 FROM file_references WHERE item_id = @id);
                    """;
                itemCommand.Parameters.AddWithValue("@title", replacement.Title);
                itemCommand.Parameters.AddWithValue("@kind", replacement.EntryKind == FileEntryKind.Folder ? (int)ItemKind.Folder : (int)ItemKind.File);
                itemCommand.Parameters.AddWithValue("@status", (int)replacement.Status);
                itemCommand.Parameters.AddWithValue("@search_text", ContentClassifier.BuildSearchText(replacement.Title, replacement.OriginalPath));
                itemCommand.Parameters.AddWithValue("@id", ToBytes(id));
                itemCommand.Parameters.AddWithValue("@detach_payload", detachPayload ? 1 : 0);
                itemCommand.Parameters.AddWithValue("@recent_source", (int)ItemSource.Recent);
                itemCommand.Parameters.AddWithValue("@available_status", (int)ItemStatus.Available);
                itemCommand.Parameters.AddWithValue("@replacement_size", DbValue(replacement.KnownSize));
                itemCommand.Parameters.AddWithValue("@replacement_modified", DbTimestamp(replacement.KnownModifiedAtUtc));
                itemCommand.Parameters.AddWithValue("@refreshed_at", ToTimestamp(DateTimeOffset.UtcNow));
                await itemCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (var referenceCommand = connection.CreateCommand())
            {
                referenceCommand.Transaction = (SqliteTransaction)transaction;
                referenceCommand.CommandText = """
                    UPDATE file_references
                    SET original_path = @original_path,
                        normalized_path = @normalized_path,
                        entry_kind = @entry_kind,
                        extension = @extension,
                        known_size = @known_size,
                        known_modified_at_utc = @known_modified_at_utc,
                        last_checked_at_utc = @last_checked_at_utc,
                        availability_reason = @availability_reason
                    WHERE item_id = @id
                      AND EXISTS (SELECT 1 FROM items WHERE id = @id AND pending_delete_token IS NULL);
                    """;
                referenceCommand.Parameters.AddWithValue("@original_path", replacement.OriginalPath);
                referenceCommand.Parameters.AddWithValue("@normalized_path", replacement.NormalizedPath);
                referenceCommand.Parameters.AddWithValue("@entry_kind", (int)replacement.EntryKind);
                referenceCommand.Parameters.AddWithValue("@extension", DbValue(replacement.Extension));
                referenceCommand.Parameters.AddWithValue("@known_size", DbValue(replacement.KnownSize));
                referenceCommand.Parameters.AddWithValue("@known_modified_at_utc", DbTimestamp(replacement.KnownModifiedAtUtc));
                referenceCommand.Parameters.AddWithValue("@last_checked_at_utc", ToTimestamp(DateTimeOffset.UtcNow));
                referenceCommand.Parameters.AddWithValue("@availability_reason", DbValue(replacement.AvailabilityReason));
                referenceCommand.Parameters.AddWithValue("@id", ToBytes(id));
                await referenceCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            if (detachPayload && formerPayload is { } obsoletePayload)
            {
                // Publish the cleanup obligation in the same transaction that removes
                // ownership. The helpers retain payloads still referenced by another item.
                await QueuePayloadDeleteAsync(connection, (SqliteTransaction)transaction, obsoletePayload, cancellationToken)
                    .ConfigureAwait(false);
                await using var deletePayload = connection.CreateCommand();
                deletePayload.Transaction = (SqliteTransaction)transaction;
                deletePayload.CommandText = "DELETE FROM payloads WHERE id = @id AND NOT EXISTS (SELECT 1 FROM items WHERE payload_id = @id);";
                deletePayload.Parameters.AddWithValue("@id", ToBytes(obsoletePayload.Id));
                await deletePayload.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            database.WriteGate.Release();
        }
    }

    public async Task<string?> RemoveAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await database.WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            var removed = await RemoveManyCoreAsync(connection, [id], cancellationToken).ConfigureAwait(false);
            return removed.PayloadPaths.FirstOrDefault();
        }
        finally
        {
            database.WriteGate.Release();
        }
    }

    public async Task<int> BeginPendingRemovalAsync(
        IReadOnlyCollection<Guid> ids,
        string token,
        DateTimeOffset expiresAtUtc,
        CancellationToken cancellationToken = default)
    {
        ValidatePendingArguments(ids, token, expiresAtUtc);
        if (ids.Count == 0)
        {
            return 0;
        }

        await database.WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var marked = await MarkPendingIdsAsync(connection, (SqliteTransaction)transaction, ids, token, expiresAtUtc, cancellationToken)
                .ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return marked;
        }
        finally
        {
            database.WriteGate.Release();
        }
    }

    public async Task<int> BeginPendingClipboardClearAsync(
        DateTimeOffset? fromUtc,
        bool includePinned,
        string token,
        DateTimeOffset expiresAtUtc,
        CancellationToken cancellationToken = default)
    {
        ValidatePendingArguments(null, token, expiresAtUtc);
        await database.WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.Transaction = (SqliteTransaction)transaction;
            // Entering removal retires in-flight observations even if Undo restores
            // the same ID and path before their native/file work returns.
            var sql = new StringBuilder("UPDATE items SET pending_delete_token = @token, pending_delete_expires_at_utc = @expires, revision = revision + 1 WHERE source = @source AND pending_delete_token IS NULL");
            command.Parameters.AddWithValue("@token", token);
            command.Parameters.AddWithValue("@expires", ToTimestamp(expiresAtUtc));
            command.Parameters.AddWithValue("@source", (int)ItemSource.Clipboard);
            if (!includePinned)
            {
                sql.Append(" AND is_pinned = 0");
            }

            if (fromUtc is not null)
            {
                sql.Append(" AND created_at_utc >= @from");
                command.Parameters.AddWithValue("@from", ToTimestamp(fromUtc.Value));
            }

            command.CommandText = sql.Append(';').ToString();
            var marked = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return marked;
        }
        finally
        {
            database.WriteGate.Release();
        }
    }

    public async Task<int> UndoPendingRemovalAsync(
        string token,
        CancellationToken cancellationToken = default)
    {
        ValidateToken(token);
        await database.WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE items SET pending_delete_token = NULL, pending_delete_expires_at_utc = NULL WHERE pending_delete_token = @token;";
            command.Parameters.AddWithValue("@token", token);
            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            database.WriteGate.Release();
        }
    }

    public async Task<FinalizedRemovalResult> FinalizePendingRemovalAsync(
        string token,
        CancellationToken cancellationToken = default)
    {
        ValidateToken(token);
        await database.WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var result = await FinalizePendingRemovalCoreAsync(connection, (SqliteTransaction)transaction, token, cancellationToken)
                .ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return result;
        }
        finally
        {
            database.WriteGate.Release();
        }
    }

    public Task<FinalizedRemovalResult> FinalizeExpiredPendingRemovalsAsync(
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default) =>
        RecoverPendingRemovalsCoreAsync(nowUtc, restoreUnexpired: false, cancellationToken);

    public Task<FinalizedRemovalResult> RecoverPendingRemovalsAsync(
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default) =>
        RecoverPendingRemovalsCoreAsync(nowUtc, restoreUnexpired: true, cancellationToken);

    private async Task<FinalizedRemovalResult> RecoverPendingRemovalsCoreAsync(
        DateTimeOffset nowUtc,
        bool restoreUnexpired,
        CancellationToken cancellationToken)
    {
        await database.WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            if (restoreUnexpired)
            {
                // A crash loses the UndoCoordinator's token/timer. Preserve the user's
                // remaining undo opportunity by restoring these records atomically with
                // expired-token cleanup, rather than leaving invisible orphaned items.
                await using var restore = connection.CreateCommand();
                restore.Transaction = (SqliteTransaction)transaction;
                restore.CommandText = "UPDATE items SET pending_delete_token = NULL, pending_delete_expires_at_utc = NULL WHERE pending_delete_token IS NOT NULL AND (pending_delete_expires_at_utc IS NULL OR pending_delete_expires_at_utc > @now);";
                restore.Parameters.AddWithValue("@now", ToTimestamp(nowUtc));
                await restore.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            await using var tokenCommand = connection.CreateCommand();
            tokenCommand.Transaction = (SqliteTransaction)transaction;
            tokenCommand.CommandText = "SELECT DISTINCT pending_delete_token FROM items WHERE pending_delete_token IS NOT NULL AND pending_delete_expires_at_utc <= @now;";
            tokenCommand.Parameters.AddWithValue("@now", ToTimestamp(nowUtc));
            var tokens = new List<string>();
            await using (var reader = await tokenCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    tokens.Add(reader.GetString(0));
                }
            }

            var paths = new List<string>();
            var removedCount = 0;
            foreach (var token in tokens)
            {
                var result = await FinalizePendingRemovalCoreAsync(connection, (SqliteTransaction)transaction, token, cancellationToken)
                    .ConfigureAwait(false);
                removedCount += result.RemovedCount;
                paths.AddRange(result.PayloadRelativePaths);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new FinalizedRemovalResult(removedCount, paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
        }
        finally
        {
            database.WriteGate.Release();
        }
    }

    public async Task<ClearResult> ClearClipboardAsync(
        DateTimeOffset? fromUtc,
        bool includePinned,
        CancellationToken cancellationToken = default)
    {
        await database.WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            var sql = new StringBuilder("SELECT id FROM items WHERE source = @source AND pending_delete_token IS NULL");
            await using var command = connection.CreateCommand();
            command.Parameters.AddWithValue("@source", (int)ItemSource.Clipboard);
            if (!includePinned)
            {
                sql.Append(" AND is_pinned = 0");
            }

            if (fromUtc is not null)
            {
                sql.Append(" AND created_at_utc >= @from");
                command.Parameters.AddWithValue("@from", ToTimestamp(fromUtc.Value));
            }

            command.CommandText = sql.Append(';').ToString();
            var ids = new List<Guid>();
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    ids.Add(ReadGuid(reader, 0));
                }
            }

            var removed = await RemoveManyCoreAsync(connection, ids, cancellationToken).ConfigureAwait(false);
            return new ClearResult(removed.RemovedCount, removed.PayloadPaths);
        }
        finally
        {
            database.WriteGate.Release();
        }
    }

    public Task<RetentionResult> ApplyRetentionAsync(
        DateTimeOffset ageCutoffUtc,
        int countLimit,
        CancellationToken cancellationToken = default) =>
        ApplyRetentionAsync(ageCutoffUtc, countLimit, Array.Empty<Guid>(), cancellationToken);

    public async Task<RetentionResult> ApplyRetentionAsync(
        DateTimeOffset ageCutoffUtc,
        int countLimit,
        IReadOnlyCollection<Guid> protectedIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(countLimit);
        ArgumentNullException.ThrowIfNull(protectedIds);
        // One JSON parameter avoids a parameter-count limit for large pin batches.
        var protectedIdJson = IdsJson(protectedIds.Where(id => id != Guid.Empty).Distinct());
        await database.WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            var ids = new List<Guid>();
            await using (var command = connection.CreateCommand())
            {
                // Exclude Undo-protected rows before ranking so an unpin cannot
                // push unrelated history past the count limit during its Undo window.
                command.CommandText = """
                    WITH ranked AS (
                        SELECT id, created_at_utc,
                               ROW_NUMBER() OVER (ORDER BY created_at_utc DESC, id DESC) AS retention_rank
                        FROM items
                        WHERE source = @source
                          AND is_pinned = 0
                          AND pending_delete_token IS NULL
                          AND id NOT IN (SELECT unhex(value) FROM json_each(@protected_ids))
                    )
                    SELECT id
                    FROM ranked
                    WHERE created_at_utc < @cutoff OR retention_rank > @count_limit;
                    """;
                command.Parameters.AddWithValue("@source", (int)ItemSource.Clipboard);
                command.Parameters.AddWithValue("@cutoff", ToTimestamp(ageCutoffUtc));
                command.Parameters.AddWithValue("@count_limit", countLimit);
                command.Parameters.AddWithValue("@protected_ids", protectedIdJson);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    ids.Add(ReadGuid(reader, 0));
                }
            }

            if (ids.Count == 0)
            {
                return new RetentionResult(0, Array.Empty<string>());
            }

            // Re-check source/pin/pending state in the actual DELETE as a second line of
            // defense. This keeps the retention invariant correct even if a future writer
            // accidentally bypasses the shared repository write gate.
            return await RemoveManyCoreAsync(
                    connection,
                    ids,
                    cancellationToken,
                    protectPinnedClipboard: true)
                .ConfigureAwait(false);
        }
        finally
        {
            database.WriteGate.Release();
        }
    }

    public async Task<IReadOnlyList<PayloadDeleteOutboxEntry>> GetPendingPayloadDeletesAsync(
        int maximumEntries = 256,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumEntries);
        maximumEntries = Math.Min(maximumEntries, 1_024);
        // Rotate failed attempts behind unattempted/older work. A fixed oldest-created
        // batch of locked or invalid paths must not starve every later obligation.
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, relative_path, created_at_utc, attempt_count, last_attempt_at_utc, last_error_category
            FROM payload_delete_outbox
            ORDER BY last_attempt_at_utc, created_at_utc, id
            LIMIT @limit;
            """;
        command.Parameters.AddWithValue("@limit", maximumEntries);
        var entries = new List<PayloadDeleteOutboxEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            entries.Add(new PayloadDeleteOutboxEntry(
                reader.GetString(0),
                reader.GetString(1),
                ParseTimestamp(reader.GetString(2)),
                reader.GetInt32(3),
                GetNullableTimestamp(reader, 4),
                GetNullableString(reader, 5)));
        }

        return entries;
    }

    public async Task<IReadOnlySet<string>> GetOwnedPayloadPathsAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT relative_path FROM payloads
            UNION
            SELECT relative_path FROM payload_delete_outbox;
            """;
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            paths.Add(reader.GetString(0));
        }

        return paths;
    }

    public async Task CompletePayloadDeleteAsync(
        string entryId,
        CancellationToken cancellationToken = default)
    {
        ValidateOutboxId(entryId);
        await database.WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM payload_delete_outbox WHERE id = @id;";
            command.Parameters.AddWithValue("@id", entryId);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            database.WriteGate.Release();
        }
    }

    public async Task RecordPayloadDeleteFailureAsync(
        string entryId,
        string errorCategory,
        CancellationToken cancellationToken = default)
    {
        ValidateOutboxId(entryId);
        if (string.IsNullOrWhiteSpace(errorCategory) || errorCategory.Length > 128)
        {
            throw new ArgumentException("The payload cleanup error category is invalid.", nameof(errorCategory));
        }

        await database.WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE payload_delete_outbox
                SET attempt_count = attempt_count + 1,
                    last_attempt_at_utc = @now,
                    last_error_category = @category
                WHERE id = @id;
                """;
            command.Parameters.AddWithValue("@now", ToTimestamp(DateTimeOffset.UtcNow));
            command.Parameters.AddWithValue("@category", errorCategory);
            command.Parameters.AddWithValue("@id", entryId);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            database.WriteGate.Release();
        }
    }

    public async Task<int> CountAsync(
        ItemSource? source = null,
        bool pinnedOnly = false,
        CancellationToken cancellationToken = default)
    {
        return await Task.Run(() => CountCoreAsync(source, pinnedOnly, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> CountCoreAsync(
        ItemSource? source,
        bool pinnedOnly,
        CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var sql = new StringBuilder("SELECT COUNT(*) FROM items");
        var clauses = new List<string> { "pending_delete_token IS NULL" };
        await using var command = connection.CreateCommand();
        if (source is not null)
        {
            clauses.Add("source = @source");
            command.Parameters.AddWithValue("@source", (int)source.Value);
        }

        if (pinnedOnly)
        {
            clauses.Add("is_pinned = 1");
        }

        if (clauses.Count > 0)
        {
            sql.Append(" WHERE ").AppendJoin(" AND ", clauses);
        }

        command.CommandText = sql.Append(';').ToString();
        return Convert.ToInt32(
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            CultureInfo.InvariantCulture);
    }

    public async Task<int> CountClipboardAsync(DateTimeOffset? fromUtc, bool includePinned, CancellationToken cancellationToken = default)
    {
        return await Task.Run(() => CountClipboardCoreAsync(fromUtc, includePinned, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> CountClipboardCoreAsync(DateTimeOffset? fromUtc, bool includePinned, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        var clauses = new List<string> { "pending_delete_token IS NULL", "source = @source" };
        command.Parameters.AddWithValue("@source", (int)ItemSource.Clipboard);
        if (!includePinned) clauses.Add("is_pinned = 0");
        if (fromUtc is not null)
        {
            clauses.Add("created_at_utc >= @from_utc");
            command.Parameters.AddWithValue("@from_utc", ToTimestamp(fromUtc.Value));
        }
        command.CommandText = $"SELECT COUNT(*) FROM items WHERE {string.Join(" AND ", clauses)};";
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    private async Task ExecuteItemUpdateAsync(
        string sql,
        Guid id,
        object value,
        CancellationToken cancellationToken)
    {
        await database.WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.Parameters.AddWithValue("@id", ToBytes(id));
            command.Parameters.AddWithValue("@value", value);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            database.WriteGate.Release();
        }
    }

    // IDs are BLOBs in Guid.ToByteArray order. Decode the input list, never the
    // indexed column. One bound parameter avoids quadratic named-parameter lookup.
    private static string IdsJson(IEnumerable<Guid> ids)
    {
        if (!ids.TryGetNonEnumeratedCount(out var count))
        {
            var snapshot = ids.ToArray();
            ids = snapshot;
            count = snapshot.Length;
        }
        if (count == 0) return "[]";

        // Hex digits never need JSON escaping. Each element is 32 digits,
        // two quotes and a comma. The last comma becomes the closing bracket.
        return string.Create(checked(1 + count * 35), ids, static (output, values) =>
        {
            output[0] = '[';
            var index = 1;
            Span<byte> bytes = stackalloc byte[16];
            foreach (var id in values)
            {
                output[index++] = '"';
                id.TryWriteBytes(bytes);
                Convert.TryToHexString(bytes, output[index..], out var written);
                index += written;
                output[index++] = '"';
                output[index++] = ',';
            }
            output[^1] = ']';
        });
    }

    private static async Task<int> UpdatePinBatchesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IEnumerable<Guid> ids,
        bool isPinned,
        Dictionary<Guid, bool>? previousStates,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE items SET is_pinned = @value, revision = revision + 1
            WHERE id IN (SELECT unhex(value) FROM json_each(@ids))
              AND pending_delete_token IS NULL AND is_pinned <> @value
            """;
        if (previousStates is not null) command.CommandText += " RETURNING id";
        command.Parameters.AddWithValue("@value", isPinned ? 1 : 0);
        var keys = command.Parameters.Add("@ids", SqliteType.Text);
        var changed = 0;
        foreach (var batch in ids.Chunk(MaximumIdsPerCommand))
        {
            keys.Value = IdsJson(batch);
            if (previousStates is null)
            {
                changed += await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            // The boolean constraint and <> predicate determine the old value.
            // RETURNING excludes missing, unchanged and pending rows from Undo.
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                previousStates.Add(ReadGuid(reader, 0), !isPinned);
                changed++;
            }
        }
        return changed;
    }

    private static SqliteCommand CreateSpaceLookup(SqliteConnection connection, SqliteTransaction? transaction)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT f.item_id, i.pending_delete_token IS NOT NULL AS pending
            FROM file_references f
            JOIN items i ON i.id = f.item_id
            WHERE i.source = @source
              AND f.normalized_path = @path COLLATE DROPSPACE_PATH
              AND (i.pending_delete_token IS NULL OR i.pending_delete_expires_at_utc IS NULL OR i.pending_delete_expires_at_utc > @now)
            ORDER BY pending, i.created_at_utc DESC, i.id
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("@source", (int)ItemSource.Space);
        command.Parameters.Add("@path", SqliteType.Text);
        command.Parameters.AddWithValue("@now", ToTimestamp(DateTimeOffset.UtcNow));
        return command;
    }

    private static async Task<Guid?> ReuseSpaceFileAsync(SqliteCommand lookup, string normalizedPath,
        CancellationToken cancellationToken)
    {
        lookup.Parameters["@path"].Value = normalizedPath;
        Guid id;
        await using (var reader = await lookup.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
            id = ReadGuid(reader, 0);
            if (!reader.GetBoolean(1)) return id;
        }

        // Re-adding during Undo restores only this reference. Its siblings
        // retain their existing removal token and deadline.
        await using var restore = lookup.Connection!.CreateCommand();
        restore.Transaction = lookup.Transaction;
        restore.CommandText = """
            UPDATE items SET pending_delete_token = NULL, pending_delete_expires_at_utc = NULL,
                revision = revision + 1 WHERE id = @id AND pending_delete_token IS NOT NULL;
            """;
        restore.Parameters.AddWithValue("@id", ToBytes(id));
        await restore.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return id;
    }

    private const string InsertBaseItemSql = """
        INSERT INTO items (
            id, source, kind, title, created_at_utc, last_used_at_utc, is_pinned, status,
            fingerprint, search_text, payload_id, metadata_json, revision)
        VALUES (
            @id, @source, @kind, CAST(@title AS TEXT), @created_at_utc, NULL, 0, @status,
            @fingerprint, CAST(@search_text AS TEXT), @payload_id, @metadata_json, 1);
        """;

    private static async Task InsertBaseItemAsync(
        SqliteConnection connection,
        System.Data.Common.DbTransaction transaction,
        Guid itemId,
        ItemSource source,
        ItemKind kind,
        string title,
        DateTimeOffset createdAtUtc,
        ItemStatus status,
        string searchText,
        string? fingerprint,
        Guid? payloadId,
        CancellationToken cancellationToken,
        string? metadataJson = null)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = InsertBaseItemSql;
        BindItem(command, itemId, source, kind, title, createdAtUtc, status, searchText, fingerprint, payloadId, metadataJson);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void BindItem(
        SqliteCommand command,
        Guid itemId,
        ItemSource source,
        ItemKind kind,
        string title,
        DateTimeOffset createdAtUtc,
        ItemStatus status,
        string searchText,
        string? fingerprint,
        Guid? payloadId,
        string? metadataJson = null)
    {
        command.Parameters.AddWithValue("@id", ToBytes(itemId));
        command.Parameters.AddWithValue("@source", (int)source);
        command.Parameters.AddWithValue("@kind", (int)kind);
        command.Parameters.AddWithValue("@title", DbText(ContentClassifier.Truncate(title, 512)));
        command.Parameters.AddWithValue("@created_at_utc", ToTimestamp(createdAtUtc));
        command.Parameters.AddWithValue("@status", (int)status);
        command.Parameters.AddWithValue("@fingerprint", DbValue(fingerprint));
        command.Parameters.AddWithValue("@search_text", DbText(searchText));
        command.Parameters.AddWithValue("@payload_id", payloadId is null ? DBNull.Value : ToBytes(payloadId.Value));
        command.Parameters.AddWithValue("@metadata_json", DbValue(metadataJson));
    }

    private static async Task InsertPayloadAsync(
        SqliteConnection connection,
        System.Data.Common.DbTransaction transaction,
        PayloadRecord payload,
        CancellationToken cancellationToken)
    {
        await using var command = CreatePayloadInsert(connection, (SqliteTransaction)transaction);
        await InsertPayloadAsync(command, payload, cancellationToken).ConfigureAwait(false);
    }

    private static SqliteCommand CreatePayloadInsert(SqliteConnection connection, SqliteTransaction transaction)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO payloads (
                id, kind, relative_path, byte_length, content_hash, created_at_utc, storage_version)
            VALUES (
                @id, @kind, @relative_path, @byte_length, @content_hash, @created_at_utc, @storage_version);
            """;
        return command;
    }

    private static Task<int> InsertPayloadAsync(SqliteCommand command, PayloadRecord payload, CancellationToken cancellationToken)
    {
        command.Parameters.Clear();
        command.Parameters.AddWithValue("@id", ToBytes(payload.Id));
        command.Parameters.AddWithValue("@kind", payload.Kind);
        command.Parameters.AddWithValue("@relative_path", payload.RelativePath);
        command.Parameters.AddWithValue("@byte_length", payload.ByteLength);
        command.Parameters.AddWithValue("@content_hash", Convert.FromHexString(payload.ContentHash));
        command.Parameters.AddWithValue("@created_at_utc", ToTimestamp(payload.CreatedAtUtc));
        command.Parameters.AddWithValue("@storage_version", payload.StorageVersion);
        return command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static SqliteCommand CreateFileInsert(SqliteConnection connection, SqliteTransaction transaction)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = InsertBaseItemSql + """
            INSERT INTO file_references (
                item_id, original_path, normalized_path, entry_kind, extension, known_size,
                known_modified_at_utc, volume_hint, last_checked_at_utc, availability_reason)
            VALUES (
                @id, @original_path, @normalized_path, @entry_kind, @extension, @known_size,
                @known_modified_at_utc, NULL, @created_at_utc, @availability_reason);
            """;
        return command;
    }

    private static Task<int> InsertFileAsync(
        SqliteCommand command, Guid itemId, ItemSource source, FileCandidate candidate, DateTimeOffset now,
        string? fingerprint, Guid? payloadId, string? metadata, CancellationToken cancellationToken)
    {
        // One reusable pair of statements for every row in this transaction.
        // The base item and its reference share identity and observation time.
        command.Parameters.Clear();
        BindItem(command, itemId, source, candidate.EntryKind == FileEntryKind.Folder ? ItemKind.Folder : ItemKind.File,
            candidate.Title, now, candidate.Status, ContentClassifier.BuildSearchText(candidate.Title, candidate.OriginalPath),
            fingerprint, payloadId, metadata);
        command.Parameters.AddWithValue("@original_path", candidate.OriginalPath);
        command.Parameters.AddWithValue("@normalized_path", candidate.NormalizedPath);
        command.Parameters.AddWithValue("@entry_kind", (int)candidate.EntryKind);
        command.Parameters.AddWithValue("@extension", DbValue(candidate.Extension));
        command.Parameters.AddWithValue("@known_size", DbValue(candidate.KnownSize));
        command.Parameters.AddWithValue("@known_modified_at_utc", DbTimestamp(candidate.KnownModifiedAtUtc));
        command.Parameters.AddWithValue("@availability_reason", DbValue(candidate.AvailabilityReason));
        return command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static bool HasUnpairedSurrogate(ReadOnlySpan<char> text)
    {
        int index;
        while ((index = text.IndexOfAnyInRange('\ud800', '\udfff')) >= 0)
        {
            if (index + 1 >= text.Length || !char.IsSurrogatePair(text[index], text[index + 1])) return true;
            text = text[(index + 2)..];
        }
        return false;
    }

    private static async Task<DropItem> ReadAndCommitItemAsync(
        SqliteConnection connection, System.Data.Common.DbTransaction transaction, Guid id)
    {
        // A caller may delete its staged payload on failure. Don't commit a
        // reference until we know we can return the complete saved item.
        var saved = await GetWithConnectionAsync(connection, id, CancellationToken.None, (SqliteTransaction)transaction)
            .ConfigureAwait(false) ?? throw new InvalidDataException("The saved item could not be reloaded.");
        await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        return saved;
    }

    private static async Task<DropItem?> GetWithConnectionAsync(
        SqliteConnection connection,
        Guid id,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction = null)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = string.Concat(SelectSql, " WHERE i.pending_delete_token IS NULL AND i.id = @id LIMIT 1;");
        command.Parameters.AddWithValue("@id", ToBytes(id));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadItem(reader) : null;
    }

    private static void ValidatePendingArguments(
        IReadOnlyCollection<Guid>? ids,
        string token,
        DateTimeOffset expiresAtUtc)
    {
        if (ids is not null && ids.Any(id => id == Guid.Empty))
        {
            throw new ArgumentException("Pending removal IDs must be non-empty.", nameof(ids));
        }

        ValidateToken(token);
        if (expiresAtUtc == default)
        {
            throw new ArgumentOutOfRangeException(nameof(expiresAtUtc));
        }
    }

    private static void ValidateToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 128)
        {
            throw new ArgumentException("The pending removal token is invalid.", nameof(token));
        }
    }

    private static async Task<int> MarkPendingIdsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyCollection<Guid> ids,
        string token,
        DateTimeOffset expiresAtUtc,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE items SET pending_delete_token = @token, pending_delete_expires_at_utc = @expires,
                             revision = revision + 1
            WHERE id IN (SELECT unhex(value) FROM json_each(@ids)) AND pending_delete_token IS NULL;
            """;
        command.Parameters.AddWithValue("@token", token);
        command.Parameters.AddWithValue("@expires", ToTimestamp(expiresAtUtc));
        var keys = command.Parameters.Add("@ids", SqliteType.Text);
        var marked = 0;
        foreach (var batch in ids.Chunk(MaximumIdsPerCommand))
        {
            keys.Value = IdsJson(batch);
            marked += await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        return marked;
    }

    private static async Task<FinalizedRemovalResult> FinalizePendingRemovalCoreAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string token,
        CancellationToken cancellationToken)
    {
        var payloads = new List<(Guid Id, string Path)>();
        await using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = """
                SELECT DISTINCT p.id, p.relative_path
                FROM items i
                JOIN payloads p ON p.id = i.payload_id
                WHERE i.pending_delete_token = @token;
                """;
            select.Parameters.AddWithValue("@token", token);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                payloads.Add((ReadGuid(reader, 0), reader.GetString(1)));
            }
        }

        int removedCount;
        await using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM items WHERE pending_delete_token = @token;";
            delete.Parameters.AddWithValue("@token", token);
            removedCount = await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var deletedPayloadPaths = new List<string>();
        foreach (var payload in payloads)
        {
            await QueuePayloadDeleteAsync(connection, transaction, payload, cancellationToken).ConfigureAwait(false);
            await using var deletePayload = connection.CreateCommand();
            deletePayload.Transaction = transaction;
            deletePayload.CommandText = "DELETE FROM payloads WHERE id = @id AND NOT EXISTS (SELECT 1 FROM items WHERE payload_id = @id);";
            deletePayload.Parameters.AddWithValue("@id", ToBytes(payload.Id));
            if (await deletePayload.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0)
            {
                deletedPayloadPaths.Add(payload.Path);
            }
        }

        return new FinalizedRemovalResult(
            removedCount,
            deletedPayloadPaths
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray());
    }

    private static async Task<RetentionResult> RemoveManyCoreAsync(
        SqliteConnection connection,
        IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken,
        bool protectPinnedClipboard = false)
    {
        if (ids.Count == 0)
        {
            return new RetentionResult(0, Array.Empty<string>());
        }

        var payloads = new List<(Guid Id, string Path)>();
        var deletedPayloadPaths = new List<string>();
        var removedCount = 0;
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        foreach (var id in ids)
        {
            await using (var select = connection.CreateCommand())
            {
                select.Transaction = (SqliteTransaction)transaction;
                select.CommandText = """
                    SELECT p.id, p.relative_path
                    FROM items i
                    JOIN payloads p ON p.id = i.payload_id
                    WHERE i.id = @id;
                    """;
                select.Parameters.AddWithValue("@id", ToBytes(id));
                await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    payloads.Add((ReadGuid(reader, 0), reader.GetString(1)));
                }
            }

            await using var delete = connection.CreateCommand();
            delete.Transaction = (SqliteTransaction)transaction;
            delete.CommandText = protectPinnedClipboard
                ? "DELETE FROM items WHERE id = @id AND source = @source AND is_pinned = 0 AND pending_delete_token IS NULL;"
                : "DELETE FROM items WHERE id = @id;";
            delete.Parameters.AddWithValue("@id", ToBytes(id));
            if (protectPinnedClipboard)
            {
                delete.Parameters.AddWithValue("@source", (int)ItemSource.Clipboard);
            }
            removedCount += await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (var payload in payloads.DistinctBy(payload => payload.Id))
        {
            await QueuePayloadDeleteAsync(connection, (SqliteTransaction)transaction, payload, cancellationToken).ConfigureAwait(false);
            await using var deletePayload = connection.CreateCommand();
            deletePayload.Transaction = (SqliteTransaction)transaction;
            deletePayload.CommandText = "DELETE FROM payloads WHERE id = @id AND NOT EXISTS (SELECT 1 FROM items WHERE payload_id = @id);";
            deletePayload.Parameters.AddWithValue("@id", ToBytes(payload.Id));
            if (await deletePayload.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0)
            {
                deletedPayloadPaths.Add(payload.Path);
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new RetentionResult(
            removedCount,
            deletedPayloadPaths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
    }

    private static async Task QueuePayloadDeleteAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        (Guid Id, string Path) payload,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT OR IGNORE INTO payload_delete_outbox (
                id, relative_path, created_at_utc, attempt_count, last_attempt_at_utc, last_error_category)
            SELECT @id, relative_path, @created, 0, NULL, NULL
            FROM payloads
            WHERE id = @payload_id
              AND NOT EXISTS (SELECT 1 FROM items WHERE payload_id = @payload_id);
            """;
        command.Parameters.AddWithValue("@id", Guid.NewGuid().ToString("N"));
        command.Parameters.AddWithValue("@payload_id", ToBytes(payload.Id));
        command.Parameters.AddWithValue("@created", ToTimestamp(DateTimeOffset.UtcNow));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void ValidateOutboxId(string entryId)
    {
        if (string.IsNullOrWhiteSpace(entryId) || entryId.Length > 128)
        {
            throw new ArgumentException("The payload cleanup outbox ID is invalid.", nameof(entryId));
        }
    }

    private static DropItem ReadItem(SqliteDataReader reader, int? inlineLimit = null)
    {
        var file = reader.IsDBNull(13)
            ? null
            : new FileReference(
                reader.GetString(13),
                reader.GetString(14),
                (FileEntryKind)reader.GetInt32(15),
                GetNullableString(reader, 16),
                GetNullableInt64(reader, 17),
                GetNullableTimestamp(reader, 18),
                GetNullableTimestamp(reader, 19),
                GetNullableString(reader, 20));

        var text = reader.IsDBNull(21)
            ? null
            : new TextPayload(
                inlineLimit.HasValue
                    ? ContentClassifier.Truncate(reader.GetString(21), inlineLimit.Value)
                    : reader.GetString(21),
                reader.GetInt32(22),
                (DetectedSubtype)reader.GetInt32(23),
                (DetectionConfidence)reader.GetInt32(24),
                GetNullableString(reader, 25));

        var image = reader.IsDBNull(26)
            ? null
            : new ImagePayload(
                reader.GetInt32(26),
                reader.GetInt32(27),
                reader.GetInt64(28),
                reader.GetString(29),
                reader.IsDBNull(30) ? null : reader.GetInt32(30) != 0,
                reader.GetInt32(31));

        var url = reader.IsDBNull(32)
            ? null
            : new UrlMetadata(
                reader.GetString(32),
                reader.GetString(33),
                reader.GetString(34),
                reader.GetString(35));

        var payload = reader.IsDBNull(36)
            ? null
            : new PayloadRecord(
                ReadGuid(reader, 36),
                reader.GetString(37),
                reader.GetString(38),
                reader.GetInt64(39),
                Convert.ToHexStringLower((byte[])reader.GetValue(40)),
                ParseTimestamp(reader.GetString(41)),
                reader.GetInt32(42));

        return new DropItem(
            ReadGuid(reader, 0),
            (ItemSource)reader.GetInt32(1),
            (ItemKind)reader.GetInt32(2),
            reader.GetString(3),
            ParseTimestamp(reader.GetString(4)),
            GetNullableTimestamp(reader, 5),
            reader.GetInt32(6) != 0,
            (ItemStatus)reader.GetInt32(7),
            reader.GetString(8),
            reader.GetInt32(9),
            GetNullableString(reader, 10),
            GetNullableString(reader, 11),
            file,
            text,
            image,
            url,
            payload);
    }

    private const string SelectSql = SelectColumns + " FROM items i " + ItemJoins;

    private const string SelectColumns = $"""
        {ItemColumns}, i.search_text, {FileColumns}, t.inline_text, {PayloadColumns}
        """;

    // SQLite substr(TEXT) counts scalars and stops at NUL. Read a byte prefix
    // large enough for every requested UTF-16 unit and the next scalar, then
    // trim once in ReadItem. Interactive cards always request the full body.
    private const string SelectPageColumns = $"""
        {ItemColumns}, CASE WHEN @include_search_text OR t.item_id IS NULL THEN i.search_text ELSE '' END, {FileColumns},
        CASE WHEN @inline_limit IS NULL OR t.character_count <= @inline_limit THEN t.inline_text
             ELSE CAST(substr(CAST(t.inline_text AS BLOB), 1, 3 * @inline_limit + 4) AS TEXT) END,
        {PayloadColumns}
        """;

    private const string ItemColumns = """
        SELECT
            i.id, i.source, i.kind, i.title, i.created_at_utc, i.last_used_at_utc,
            i.is_pinned, i.status
        """;

    private const string FileColumns = """
            i.revision, i.fingerprint, i.metadata_json, i.payload_id,
            f.original_path, f.normalized_path, f.entry_kind, f.extension, f.known_size,
            f.known_modified_at_utc, f.last_checked_at_utc, f.availability_reason
        """;

    private const string PayloadColumns = """
            t.character_count, t.detected_subtype, t.detection_confidence, t.language_hint,
            im.pixel_width, im.pixel_height, im.encoded_bytes, im.mime_type, im.has_alpha, im.thumbnail_revision,
            u.normalized_url, u.display_url, u.host, u.scheme,
            p.id, p.kind, p.relative_path, p.byte_length, p.content_hash, p.created_at_utc, p.storage_version
        """;

    private const string ItemJoins = """
        LEFT JOIN file_references f ON f.item_id = i.id
        LEFT JOIN text_payloads t ON t.item_id = i.id
        LEFT JOIN image_payloads im ON im.item_id = i.id
        LEFT JOIN url_metadata u ON u.item_id = i.id
        LEFT JOIN payloads p ON p.id = i.payload_id
        """;

    private static byte[] ToBytes(Guid id) => id.ToByteArray();

    private static Guid ReadGuid(SqliteDataReader reader, int ordinal) => new((byte[])reader.GetValue(ordinal));

    // The provider's large-string binder treats an embedded NUL as a
    // terminator. Bind these values with a byte count and CAST back to TEXT
    // in SQL so the stored value still matches its length and fingerprint.
    private static object DbText(string value) =>
        value.Contains('\0') ? Encoding.UTF8.GetBytes(value) : value;

    private static object DbValue(object? value) => value ?? DBNull.Value;

    private static object DbTimestamp(DateTimeOffset? value) => value is null ? DBNull.Value : ToTimestamp(value.Value);

    private static string ToTimestamp(DateTimeOffset value) => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseTimestamp(string value) =>
        DateTimeOffset.TryParseExact(value, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp)
            ? timestamp
            : DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private static DateTimeOffset? GetNullableTimestamp(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : ParseTimestamp(reader.GetString(ordinal));

    private static string? GetNullableString(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static long? GetNullableInt64(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal);

    private static string EscapeFtsPhrase(string value) =>
        string.Concat("\"", value.Replace("\"", "\"\"", StringComparison.Ordinal), "\"");

    private static string EscapeLike(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("%", "\\%", StringComparison.Ordinal)
        .Replace("_", "\\_", StringComparison.Ordinal);
}
