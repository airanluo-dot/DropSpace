using DropSpace.Core.Abstractions;
using DropSpace.Core.Models;
using Microsoft.Extensions.Logging;

namespace DropSpace.Infrastructure.Storage;

/// <summary>Drains the transactional payload-delete outbox and owns physical cleanup.</summary>
public sealed class PayloadCleanupCoordinator(
    AppStoragePaths paths,
    IPayloadCleanupRepository repository,
    IPayloadStore payloads,
    OwnedPayloadReconciler reconciler,
    ILogger<PayloadCleanupCoordinator> logger) : IPayloadCleanupCoordinator
{
    private const int BatchSize = 256;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public Task<int> DrainAsync(CancellationToken cancellationToken = default) =>
        RunPassAsync(recover: false, cancellationToken);

    public Task<int> RecoverAsync(CancellationToken cancellationToken = default) =>
        RunPassAsync(recover: true, cancellationToken);

    private async Task<int> RunPassAsync(bool recover, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(async () =>
            {
                var completed = await DrainCoreAsync(cancellationToken).ConfigureAwait(false);
                if (!recover) return completed;
                return completed + await reconciler.ReconcileAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<int> DrainCoreAsync(CancellationToken cancellationToken)
    {
        var entries = await repository.GetPendingPayloadDeletesAsync(BatchSize, cancellationToken).ConfigureAwait(false);
        if (entries.Count == 0) return 0;
        var completed = new List<string>(entries.Count);
        try
        {
            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (await TryDeleteAsync(entry, cancellationToken).ConfigureAwait(false))
                    completed.Add(entry.Id);
            }
        }
        finally
        {
            // Acknowledge only completed deletes, including the successful prefix
            // of a canceled pass. A crash before this write leaves safe retries.
            if (completed.Count != 0)
                await repository.CompletePayloadDeletesAsync(completed, CancellationToken.None).ConfigureAwait(false);
        }
        return completed.Count;
    }

    private async Task<bool> TryDeleteAsync(
        PayloadDeleteOutboxEntry entry,
        CancellationToken cancellationToken)
    {
        try
        {
            var path = ReparseSafePathPolicy.ResolveOwnedFilePathForDeletion(paths.Payloads, entry.RelativePath);
            await payloads.DeleteQueuedAsync(
                    Path.GetRelativePath(paths.Payloads, path),
                    cancellationToken)
                .ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException)
        {
            var category = exception is InvalidDataException or ArgumentException
                ? "malformed-relative-path"
                : exception.GetType().Name;
            try
            {
                await repository.RecordPayloadDeleteFailureAsync(entry.Id, category, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception persistenceException) when (persistenceException is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                logger.LogError(persistenceException, "Payload cleanup failure could not update outbox entry {EntryId}.", entry.Id);
            }

            logger.LogWarning(
                exception,
                "Owned payload cleanup retained outbox entry {EntryId} with category {ErrorCategory}.",
                entry.Id,
                category);
            return false;
        }
    }
}
