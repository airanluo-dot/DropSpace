using DropSpace.Core.Models;
using DropSpace.Core.Abstractions;
using Windows.Storage;

namespace DropSpace.App.Services;

public sealed class DragStorageItemService(IPayloadStore payloadStore)
{
    private const int MaximumLookups = 8;
    private readonly SemaphoreSlim _gate = new(MaximumLookups, MaximumLookups);

    public Task<IReadOnlyList<IStorageItem>> ResolveBatchAsync(
        IReadOnlyList<DropItem> members, CancellationToken cancellationToken = default) =>
        WaitForResultAsync(ResolveBatchCoreAsync(members, cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<IStorageItem>> ResolveBatchCoreAsync(
        IReadOnlyList<DropItem> members, CancellationToken cancellationToken)
    {
        // Bound queued work as well as active native calls. Preserve the
        // repository order even if a slow network folder completes last.
        var resolved = new IStorageItem?[members.Count];
        await Parallel.ForAsync(0, members.Count, new ParallelOptions
        {
            MaxDegreeOfParallelism = MaximumLookups,
            CancellationToken = cancellationToken,
            TaskScheduler = TaskScheduler.Default,
        }, async (index, token) =>
        {
            try
            {
                resolved[index] = await ResolveOwnedAsync(members[index], token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                // A path that vanished since the last availability check has
                // the same effect on this drag as one already marked missing.
            }
        }).ConfigureAwait(false);
        return resolved.OfType<IStorageItem>().ToArray();
    }

    public Task<IStorageItem?> ResolveAsync(
        DropItem item, CancellationToken cancellationToken = default) =>
        WaitForResultAsync(ResolveOwnedAsync(item, cancellationToken), cancellationToken);

    private static async Task<T> WaitForResultAsync<T>(Task<T> owned, CancellationToken token)
    {
        // One cancellable wait per drag. Native calls keep their slots until
        // completion even if the caller has retired the whole group.
        try { return await owned.WaitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _ = owned.ContinueWith(static failed => { _ = failed.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }

    private async Task<IStorageItem?> ResolveOwnedAsync(DropItem item, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        cancellationToken.ThrowIfCancellationRequested();
        if (item.Status != ItemStatus.Available) return null;

        await _gate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            IStorageItem? resolved = null;
            if (item.File is { } file)
            {
                resolved = file.EntryKind == FileEntryKind.Folder
                    ? await NativeAsyncLifetime.AwaitAsync(StorageFolder.GetFolderFromPathAsync(file.OriginalPath), cancellationToken)
                    : await NativeAsyncLifetime.AwaitAsync(StorageFile.GetFileFromPathAsync(file.OriginalPath), cancellationToken);
            }
            else if (item.Kind == ItemKind.Image && item.Payload is { } payload)
            {
                resolved = await NativeAsyncLifetime.AwaitAsync(
                    StorageFile.GetFileFromPathAsync(payloadStore.ResolvePath(payload.RelativePath)), cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            return resolved;
        }
        finally
        {
            _gate.Release();
        }
    }
}
