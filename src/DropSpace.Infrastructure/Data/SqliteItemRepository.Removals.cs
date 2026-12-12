using DropSpace.Core.Models;
using Microsoft.Data.Sqlite;

namespace DropSpace.Infrastructure.Data;

public sealed partial class SqliteItemRepository
{
    // Microsoft.Data.Sqlite executes its async statements synchronously. Acquire
    // the shared slot in caller order, and run the whole transaction off the UI.
    private async Task<T> RunRemovalAsync<T>(Func<SqliteCommand, Task<T>> operation, CancellationToken cancellationToken)
    {
        await database.WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(async () =>
            {
                await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
                await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                var result = await operation(command).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                return result;
            }, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            database.WriteGate.Release();
        }
    }

    public Task<string?> RemoveAsync(Guid id, CancellationToken cancellationToken = default) =>
        RunRemovalAsync(async command =>
        {
            command.CommandText = "DELETE FROM items WHERE id = @id";
            command.Parameters.AddWithValue("@id", ToBytes(id));
            var result = await DeleteAndQueueAsync(command, cancellationToken).ConfigureAwait(false);
            return result.PayloadPaths.FirstOrDefault();
        }, cancellationToken);

    public async Task<int> BeginPendingRemovalAsync(
        IReadOnlyCollection<Guid> ids,
        string token,
        DateTimeOffset expiresAtUtc,
        CancellationToken cancellationToken = default) =>
        (await BeginPendingRemovalCoreAsync(ids, token, expiresAtUtc, default, cancellationToken).ConfigureAwait(false)).MarkedCount;

    public Task<PendingRemovalResult> BeginPendingRemovalAsync(
        IReadOnlyCollection<Guid> ids,
        string token,
        TimeSpan undoWindow,
        CancellationToken cancellationToken = default) =>
        BeginPendingRemovalCoreAsync(ids, token, null, undoWindow, cancellationToken);

    private async Task<PendingRemovalResult> BeginPendingRemovalCoreAsync(
        IReadOnlyCollection<Guid> ids, string token, DateTimeOffset? deadline, TimeSpan undoWindow, CancellationToken cancellationToken)
    {
        var snapshot = ids.ToArray();
        ValidatePendingArguments(snapshot, token, deadline, undoWindow);
        if (snapshot.Length == 0) return default;

        return await RunRemovalAsync(async command =>
        {
            // Waiting for the write gate or SQLite writer must not consume the
            // interactive window. Every batch shares this one durable deadline.
            var expiresAtUtc = deadline ?? DateTimeOffset.UtcNow.Add(undoWindow);
            command.CommandText = """
                UPDATE items SET pending_delete_token = @token, pending_delete_expires_at_utc = @expires,
                                 revision = revision + 1
                WHERE id IN (SELECT unhex(value) FROM json_each(@ids)) AND pending_delete_token IS NULL;
                """;
            command.Parameters.AddWithValue("@token", token);
            command.Parameters.AddWithValue("@expires", ToTimestamp(expiresAtUtc));
            var keys = command.Parameters.Add("@ids", SqliteType.Text);
            var marked = 0;
            foreach (var batch in snapshot.Chunk(MaximumIdsPerCommand))
            {
                keys.Value = IdsJson(batch);
                marked += await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            return new PendingRemovalResult(marked, expiresAtUtc);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> BeginPendingClipboardClearAsync(
        DateTimeOffset? fromUtc,
        bool includePinned,
        string token,
        DateTimeOffset expiresAtUtc,
        CancellationToken cancellationToken = default) =>
        (await BeginPendingClipboardClearCoreAsync(fromUtc, includePinned, token, expiresAtUtc, default, cancellationToken)
            .ConfigureAwait(false)).MarkedCount;

    public Task<PendingRemovalResult> BeginPendingClipboardClearAsync(
        DateTimeOffset? fromUtc,
        bool includePinned,
        string token,
        TimeSpan undoWindow,
        CancellationToken cancellationToken = default) =>
        BeginPendingClipboardClearCoreAsync(fromUtc, includePinned, token, null, undoWindow, cancellationToken);

    private async Task<PendingRemovalResult> BeginPendingClipboardClearCoreAsync(
        DateTimeOffset? fromUtc, bool includePinned, string token, DateTimeOffset? deadline, TimeSpan undoWindow,
        CancellationToken cancellationToken)
    {
        ValidatePendingArguments(null, token, deadline, undoWindow);
        return await RunRemovalAsync(async command =>
        {
            var expiresAtUtc = deadline ?? DateTimeOffset.UtcNow.Add(undoWindow);
            // Entering removal retires in-flight observations even if Undo restores
            // the same ID and path before their native/file work returns.
            command.CommandText = """
                UPDATE items SET pending_delete_token = @token, pending_delete_expires_at_utc = @expires,
                                 revision = revision + 1
                """;
            command.Parameters.AddWithValue("@token", token);
            command.Parameters.AddWithValue("@expires", ToTimestamp(expiresAtUtc));
            AppendClipboardFilter(command, fromUtc, includePinned);
            var marked = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return new PendingRemovalResult(marked, expiresAtUtc);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> UndoPendingRemovalAsync(string token, CancellationToken cancellationToken = default)
    {
        ValidateToken(token);
        return await RunRemovalAsync(command =>
        {
            command.CommandText = """
                UPDATE items SET pending_delete_token = NULL, pending_delete_expires_at_utc = NULL
                WHERE pending_delete_token = @token;
                """;
            command.Parameters.AddWithValue("@token", token);
            return command.ExecuteNonQueryAsync(cancellationToken);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<FinalizedRemovalResult> FinalizePendingRemovalAsync(
        string token,
        CancellationToken cancellationToken = default)
    {
        ValidateToken(token);
        return await RunRemovalAsync(command =>
        {
            command.CommandText = "DELETE FROM items WHERE pending_delete_token = @token";
            command.Parameters.AddWithValue("@token", token);
            return DeleteAndQueueAsync(command, cancellationToken);
        }, cancellationToken).ConfigureAwait(false);
    }

    public Task<FinalizedRemovalResult> FinalizeExpiredPendingRemovalsAsync(
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default) =>
        RecoverPendingRemovalsCoreAsync(nowUtc, restoreUnexpired: false, cancellationToken);

    public Task<FinalizedRemovalResult> RecoverPendingRemovalsAsync(
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default) =>
        RecoverPendingRemovalsCoreAsync(nowUtc, restoreUnexpired: true, cancellationToken);

    private Task<FinalizedRemovalResult> RecoverPendingRemovalsCoreAsync(
        DateTimeOffset nowUtc, bool restoreUnexpired, CancellationToken cancellationToken) =>
        RunRemovalAsync(async command =>
        {
            command.Parameters.AddWithValue("@now", ToTimestamp(nowUtc));
            if (restoreUnexpired)
            {
                // A crash loses the in-memory Undo owner. Restore anything whose
                // window is still open in the same transaction as expired cleanup.
                command.CommandText = """
                    UPDATE items SET pending_delete_token = NULL, pending_delete_expires_at_utc = NULL
                    WHERE pending_delete_token IS NOT NULL
                      AND (pending_delete_expires_at_utc IS NULL OR pending_delete_expires_at_utc > @now);
                    """;
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            command.CommandText = """
                DELETE FROM items
                WHERE pending_delete_token IS NOT NULL AND pending_delete_expires_at_utc <= @now
                """;
            return await DeleteAndQueueAsync(command, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    public Task<ClearResult> ClearClipboardAsync(
        DateTimeOffset? fromUtc,
        bool includePinned,
        CancellationToken cancellationToken = default) =>
        RunRemovalAsync(async command =>
        {
            command.CommandText = "DELETE FROM items";
            AppendClipboardFilter(command, fromUtc, includePinned);
            var result = await DeleteAndQueueAsync(command, cancellationToken).ConfigureAwait(false);
            return new ClearResult(result.RemovedCount, result.PayloadPaths);
        }, cancellationToken);

    private static void AppendClipboardFilter(SqliteCommand command, DateTimeOffset? fromUtc, bool includePinned)
    {
        command.CommandText += " WHERE source = @source AND pending_delete_token IS NULL";
        command.Parameters.AddWithValue("@source", (int)ItemSource.Clipboard);
        if (!includePinned) command.CommandText += " AND is_pinned = 0";
        if (fromUtc is { } from)
        {
            command.CommandText += " AND created_at_utc >= @from";
            command.Parameters.AddWithValue("@from", ToTimestamp(from));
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
        var protectedKeys = protectedIds.Where(id => id != Guid.Empty).Distinct().ToArray();
        return await RunRemovalAsync(async command =>
        {
            PrepareRetention(command, ItemSource.Clipboard, ageCutoffUtc, countLimit, protectedKeys);
            var removedIds = new List<Guid>();
            var result = await DeleteAndQueueAsync(command, cancellationToken, removedIds).ConfigureAwait(false);
            return new RetentionResult(result.RemovedCount, result.PayloadPaths) { RemovedIds = removedIds };
        }, cancellationToken).ConfigureAwait(false);
    }

    private static void PrepareRetention(SqliteCommand command, ItemSource source,
        DateTimeOffset ageCutoffUtc, int countLimit, Guid[] protectedIds)
    {
        // Exclude pins and Undo owners before counting. Each half can seek in
        // timeline order. Recheck eligibility in the DELETE itself.
        const string active = "source = @source AND pending_delete_token IS NULL AND is_pinned = 0";
        var eligible = source == ItemSource.Recent ? active + " AND payload_id IS NULL" : active;
        var protection = "";
        if (protectedIds.Length != 0)
        {
            protection = "AND id NOT IN (SELECT unhex(value) FROM json_each(@protected))";
            command.Parameters.AddWithValue("@protected", IdsJson(protectedIds));
        }
        command.Parameters.AddWithValue("@source", (int)source);
        command.Parameters.AddWithValue("@cutoff", ToTimestamp(ageCutoffUtc));
        command.Parameters.AddWithValue("@count", countLimit);
        command.CommandText = $"""
            WITH eligible AS NOT MATERIALIZED (
                SELECT id, created_at_utc FROM items WHERE {eligible} {protection}
            ), overflow AS (
                SELECT id FROM eligible WHERE created_at_utc >= @cutoff
                ORDER BY created_at_utc DESC, id DESC LIMIT -1 OFFSET @count
            )
            DELETE FROM items WHERE {eligible} AND id IN (
                SELECT id FROM eligible WHERE created_at_utc < @cutoff
                UNION ALL SELECT id FROM overflow
            )
            """;
    }

    private static async Task<FinalizedRemovalResult> DeleteAndQueueAsync(SqliteCommand command,
        CancellationToken token, List<Guid>? removedIds = null)
    {
        command.CommandText += removedIds is null ? " RETURNING payload_id;" : " RETURNING payload_id, id;";
        var removed = 0;
        List<Guid>? payloads = null;
        await using (var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                removed++;
                removedIds?.Add(ReadGuid(reader, 1));
                if (!reader.IsDBNull(0)) (payloads ??= []).Add(ReadGuid(reader, 0));
            }
        }
        if (payloads is null) return new FinalizedRemovalResult(removed, []);
        var paths = await DeleteUnreferencedPayloadsAsync(command.Connection!, command.Transaction!, payloads, token)
            .ConfigureAwait(false);
        return new FinalizedRemovalResult(removed, paths);
    }

    private static async Task<IReadOnlyList<string>> DeleteUnreferencedPayloadsAsync(
        SqliteConnection connection, SqliteTransaction transaction, IReadOnlyCollection<Guid> payloadIds,
        CancellationToken cancellationToken)
    {
        // Queue only the payloads detached by this mutation. Any remaining
        // reference (including one hidden by Undo) still owns its file.
        const string unreferenced = """
            id IN (SELECT unhex(value) FROM json_each(@ids))
            AND NOT EXISTS (SELECT 1 FROM items WHERE payload_id = payloads.id)
            """;
        await using var enqueue = connection.CreateCommand();
        enqueue.Transaction = transaction;
        enqueue.CommandText = $"""
            INSERT INTO payload_delete_outbox (id, relative_path, created_at_utc, attempt_count)
            SELECT lower(hex(randomblob(16))), relative_path, @created, 0
            FROM payloads WHERE {unreferenced}
            ON CONFLICT(relative_path) DO NOTHING;
            """;
        enqueue.Parameters.AddWithValue("@created", ToTimestamp(DateTimeOffset.UtcNow));
        var queued = enqueue.Parameters.Add("@ids", SqliteType.Text);
        await using var delete = connection.CreateCommand();
        delete.Transaction = transaction;
        delete.CommandText = $"DELETE FROM payloads WHERE {unreferenced} RETURNING relative_path;";
        var deleted = delete.Parameters.Add("@ids", SqliteType.Text);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var batch in payloadIds.Chunk(MaximumIdsPerCommand))
        {
            queued.Value = deleted.Value = IdsJson(batch);
            await enqueue.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await using var reader = await delete.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                paths.Add(reader.GetString(0));
        }
        return paths.ToArray();
    }
}
