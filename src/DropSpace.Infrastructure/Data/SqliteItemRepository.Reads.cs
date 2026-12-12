using System.Buffers;
using System.Text;
using System.Text.Unicode;
using DropSpace.Core.Models;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace DropSpace.Infrastructure.Data;

public sealed partial class SqliteItemRepository
{
    private readonly record struct ItemRead(Guid Id, TaskCompletionSource<DropItem?> Completion);

    private readonly object _readGate = new();
    private List<ItemRead>? _collectingReads;

    public async Task<DropItem?> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = new TaskCompletionSource<DropItem?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = cancellationToken.UnsafeRegister(static (state, token) =>
            ((TaskCompletionSource<DropItem?>)state!).TrySetCanceled(token), result);
        lock (_readGate)
        {
            if (_collectingReads is null || _collectingReads.Count == MaximumIdsPerCommand)
            {
                var batch = _collectingReads = [];
                _ = Task.Run(() => ReadBatchAsync(batch));
            }
            _collectingReads.Add(new ItemRead(id, result));
        }
        return await result.Task.ConfigureAwait(false);
    }

    public Task<bool> IsAvailableRevisionAsync(Guid id, int revision, CancellationToken cancellationToken = default) =>
        Task.Run(async () =>
        {
            await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT 1 FROM items
                WHERE id = @id AND revision = @revision AND status = @available AND pending_delete_token IS NULL;
                """;
            command.Parameters.AddWithValue("@id", ToBytes(id));
            command.Parameters.AddWithValue("@revision", revision);
            command.Parameters.AddWithValue("@available", (int)ItemStatus.Available);
            return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
        }, cancellationToken);

    public Task<ItemContentPage?> GetContentPageAsync(Guid id, InlineContentRange range,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(range.Offset);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(range.Count);
        return Task.Run(async () =>
        {
            await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                {ItemColumns}, CASE WHEN @include_search OR t.item_id IS NULL THEN i.search_text ELSE '' END,
                {FileColumns}, CASE WHEN t.inline_text IS NOT NULL THEN '' END, {PayloadColumns}, t.rowid
                FROM items i {ItemJoins}
                WHERE i.pending_delete_token IS NULL AND i.id = @id;
                """;
            command.Parameters.AddWithValue("@id", ToBytes(id));
            command.Parameters.AddWithValue("@include_search", range.IncludeSearchText);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
            var item = ReadItem(reader);
            if (item.Text is null) return new ItemContentPage(item);

            // Keep the reader open so rowid, revision and the UTF-8 text share a
            // single snapshot, even during a concurrent change or cleanup.
            var rowId = reader.GetInt64(reader.FieldCount - 1);
            cancellationToken.ThrowIfCancellationRequested();
            if (!range.AsBytes && range.Offset == 0)
            {
                using var prefix = new TextPrefixReader(connection.Handle!, Math.Min(item.Text.CharacterCount, range.Count));
                var body = prefix.Read(rowId, out var complete);
                // An older row may have been cut short at an embedded NUL.
                var text = item.Text with { InlineText = body, CharacterCount = complete ? body.Length : item.Text.CharacterCount };
                return new ItemContentPage(item with { Text = text });
            }

            using var content = new SqliteBlob(connection, "text_payloads", "inline_text", rowId, readOnly: true);
            if (!range.AsBytes)
            {
                var text = ReadTextPage(content, item.Text, range, cancellationToken);
                return new ItemContentPage(item with { Text = text });
            }

            var bytes = new byte[(int)Math.Clamp(content.Length - range.Offset, 0, range.Count)];
            if (bytes.Length > 0)
            {
                content.Position = range.Offset;
                content.ReadExactly(bytes, 0, bytes.Length);
            }
            return new ItemContentPage(item with { Text = item.Text with { InlineText = null } }, bytes, content.Length);
        }, cancellationToken);
    }

    // Reuse SQLite's read-only blob cursor for the duration of one page.
    // Read only the data needed for the preview, even for a multi-MiB row.
    private sealed class TextPrefixReader(sqlite3 connection, int limit) : IDisposable
    {
        private sqlite3_blob? _content;

        public int Limit { get; } = limit;

        public string Read(long rowId, out bool complete)
        {
            complete = false;
            if (Limit == 0) return string.Empty;
            var result = _content is null
                ? raw.sqlite3_blob_open(connection, "main", "text_payloads", "inline_text", rowId, 0, out _content)
                : raw.sqlite3_blob_reopen(_content, rowId);
            SqliteException.ThrowExceptionForRC(result, connection);

            // A UTF-16 unit takes at most three UTF-8 bytes. The decoder leaves
            // a supplementary scalar out if the last unit cannot hold the pair.
            var total = raw.sqlite3_blob_bytes(_content);
            var length = (int)Math.Min(total, 3L * Limit);
            var bytes = ArrayPool<byte>.Shared.Rent(length);
            var capacity = Math.Min(length, Limit);
            var chars = ArrayPool<char>.Shared.Rent(capacity);
            try
            {
                var prefix = bytes.AsSpan(0, length);
                SqliteException.ThrowExceptionForRC(raw.sqlite3_blob_read(_content, prefix, 0), connection);
                var status = Utf8.ToUtf16(prefix, chars.AsSpan(0, capacity), out _, out var written,
                    isFinalBlock: length == total);
                complete = length == total && status == OperationStatus.Done;
                return new string(chars, 0, written);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(bytes, clearArray: true);
                ArrayPool<char>.Shared.Return(chars, clearArray: true);
            }
        }

        public void Dispose() => _content?.Dispose();
    }

    private static readonly Encoding InlineTextEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private static TextPayload ReadTextPage(SqliteBlob content, TextPayload text, InlineContentRange range,
        CancellationToken cancellationToken)
    {
        if (range.Offset > text.CharacterCount) return text;
        var offset = (int)range.Offset;
        // In ASCII the byte and UTF-16 offsets coincide. Otherwise skip decoded
        // units, without allocating the prefix or interpreting NUL or a leading BOM.
        var skipped = 0;
        if (content.Length == text.CharacterCount) content.Position = skipped = offset;
        using var reader = new StreamReader(content, InlineTextEncoding, detectEncodingFromByteOrderMarks: false,
            bufferSize: 16384, leaveOpen: true);
        var count = Math.Min(range.Count, text.CharacterCount - offset);
        var buffer = ArrayPool<char>.Shared.Rent(Math.Max(count, Math.Min(offset - skipped, 16384)));
        try
        {
            while (skipped < offset)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var read = reader.Read(buffer, 0, Math.Min(buffer.Length, offset - skipped));
                if (read == 0) return text with { CharacterCount = skipped };
                skipped += read;
            }
            var length = reader.ReadBlock(buffer, 0, count);
            // Older rows can have a truncated body after an embedded NUL.
            var total = length < count || reader.Peek() < 0 ? offset + length : text.CharacterCount;
            if (length > 0 && char.IsHighSurrogate(buffer[length - 1])) length--;
            return text with { InlineText = new string(buffer, 0, length), CharacterCount = total };
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer, clearArray: true);
        }
    }

    private async Task ReadBatchAsync(List<ItemRead> batch)
    {
        // Coalesce only calls already queued when this worker starts. Detach
        // before acquiring the SQLite snapshot so a later validation can
        // never observe a read started before its file check. No delay or cache.
        lock (_readGate)
        {
            if (ReferenceEquals(batch, _collectingReads)) _collectingReads = null;
        }

        batch.RemoveAll(static request => request.Completion.Task.IsCanceled);
        if (batch.Count == 0) return;
        try
        {
            await using var connection = await database.OpenConnectionAsync().ConfigureAwait(false);
            if (batch.Count == 1)
            {
                var item = await GetWithConnectionAsync(connection, batch[0].Id, CancellationToken.None).ConfigureAwait(false);
                batch[0].Completion.TrySetResult(item);
                return;
            }

            // One row per caller, including missing, repeated and pending IDs.
            // The caller index avoids sorting potentially large text payloads.
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                {SelectColumns}, request.key
                FROM json_each(@ids) AS request
                LEFT JOIN items i ON i.id = unhex(request.value) AND i.pending_delete_token IS NULL
                {ItemJoins};
                """;
            command.Parameters.AddWithValue("@ids", IdsJson(batch.Select(static read => read.Id)));
            await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
            while (await reader.ReadAsync().ConfigureAwait(false))
            {
                var completion = batch[reader.GetInt32(reader.FieldCount - 1)].Completion;
                if (completion.Task.IsCanceled) continue;
                try
                {
                    completion.TrySetResult(reader.IsDBNull(0) ? null : ReadItem(reader));
                }
                catch (Exception exception)
                {
                    // A malformed row belongs to its caller alone.
                    completion.TrySetException(exception);
                }
            }
        }
        catch (Exception exception)
        {
            foreach (var request in batch) request.Completion.TrySetException(exception);
        }
    }
}
