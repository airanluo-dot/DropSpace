using DropSpace.Core.Models;
using Microsoft.Data.Sqlite;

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
