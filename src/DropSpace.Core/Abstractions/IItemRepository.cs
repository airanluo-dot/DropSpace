using DropSpace.Core.Models;

namespace DropSpace.Core.Abstractions;

public interface IItemRepository
{
    Task InitializeAsync(CancellationToken cancellationToken = default);

    /// <summary>After a relay path has been admitted, update only that same
    /// visible file. A superseded observation returns no item.</summary>
    Task<(DropItem? Item, int? PreviousRevision)> UpsertRecentFileAsync(
        FileCandidate candidate, RecentItemMetadata metadata, Guid? expectedItemId = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    Task<DropItem?> FindRecentFileByPathAsync(string normalizedPath, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    Task RetainRecentAsync(Guid id, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    Task<IReadOnlySet<Guid>> ApplyRecentRetentionAsync(DateTimeOffset ageCutoffUtc, int countLimit, IReadOnlyCollection<Guid> protectedIds, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    Task<DropItem> AddFileAsync(FileCandidate candidate, CancellationToken cancellationToken = default);

    Task<DropItem> AddSpaceFileAsync(
        FileCandidate candidate,
        string? metadataJson,
        CancellationToken cancellationToken = default);

    /// <summary>Accepts one batch of inspected external references. Existing
    /// Space rows retain their group, pin and identity.</summary>
    Task AddSpaceFilesAsync(
        IReadOnlyList<FileCandidate> candidates,
        Guid batchId,
        long? dropSessionId,
        string acquisitionKind,
        CancellationToken cancellationToken = default);

    Task<DropItem> AddOwnedSpaceFileAsync(
        FileCandidate candidate,
        PayloadRecord payload,
        string? metadataJson,
        CancellationToken cancellationToken = default);

    /// <summary>Commits prepared payloads and their file rows together. The
    /// importer owns cleanup until the whole transaction succeeds.</summary>
    Task AddOwnedSpaceFilesAsync(
        IReadOnlyList<OwnedFileCandidate> files,
        Guid batchId,
        long? dropSessionId,
        string acquisitionKind,
        CancellationToken cancellationToken = default);

    Task<DropItem> AddClipboardFileAsync(
        FileCandidate candidate,
        string fingerprint,
        string? metadataJson,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DropItem>> AddClipboardFilesAsync(
        IReadOnlyList<ClipboardFileCandidate> candidates,
        CancellationToken cancellationToken = default);

    Task<DropItem> AddTextAsync(TextCandidate candidate, CancellationToken cancellationToken = default);

    Task<DropItem> AddSpaceTextAsync(
        TextCandidate candidate,
        string? metadataJson = null,
        CancellationToken cancellationToken = default);

    Task<DropItem> AddImageAsync(ImageCandidate candidate, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DropItem>> QueryAsync(ItemQuery query, CancellationToken cancellationToken = default);

    async Task<ItemQueryPage> QueryPageAsync(
        ItemQuery query,
        ItemQueryCursor? cursor = null,
        CancellationToken cancellationToken = default)
    {
        if (cursor is not null)
        {
            throw new NotSupportedException("This repository does not implement keyset continuation.");
        }

        var items = await QueryAsync(query with { Offset = 0 }, cancellationToken).ConfigureAwait(false);
        return new ItemQueryPage(items, null, false);
    }

    /// <summary>Resolves whole-group pin actions for incomplete search or cursor pages.</summary>
    Task<IReadOnlySet<Guid>> QueryFullyPinnedBatchesAsync(
        IReadOnlyCollection<Guid> dropBatchIds,
        CancellationToken cancellationToken = default);

    Task<DropBatchSelection> QueryDropBatchSelectionAsync(
        Guid dropBatchId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DropItem>> QueryDropBatchAsync(
        Guid dropBatchId,
        CancellationToken cancellationToken = default);

    Task<DropItem?> GetAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Checks a displayed stored item without reading its body. External files still need inspection.</summary>
    Task<bool> IsAvailableRevisionAsync(Guid id, int revision, CancellationToken cancellationToken = default);

    Task<ItemContentPage?> GetContentPageAsync(Guid id, InlineContentRange range, CancellationToken cancellationToken = default);

    Task SetPinnedAsync(Guid id, bool isPinned, CancellationToken cancellationToken = default);

    Task<BatchPinResult> SetPinnedManyAsync(
        IReadOnlyCollection<Guid> ids,
        bool isPinned,
        CancellationToken cancellationToken = default);

    Task<int> RestorePinnedStatesAsync(
        IReadOnlyDictionary<Guid, bool> previousStates,
        CancellationToken cancellationToken = default);

    Task MarkUsedAsync(Guid id, CancellationToken cancellationToken = default);

    Task UpdateFileStatusAsync(
        Guid id,
        ItemStatus status,
        string? reason,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Applies a file check only while the observed item revision and reference are
    /// still current. False means no data was changed; callers must read current state.
    /// </summary>
    Task<bool> TryUpdateFileStatusAsync(
        Guid id,
        int expectedRevision,
        string expectedNormalizedPath,
        FileEntryKind expectedEntryKind,
        ItemStatus status,
        string? reason,
        CancellationToken cancellationToken = default);

    Task ReplaceFileReferenceAsync(
        Guid id,
        FileCandidate replacement,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces only the observed file reference. A concurrent edit or removal
    /// retires that observation and returns false without changing storage.
    /// </summary>
    Task<bool> TryReplaceFileReferenceAsync(
        Guid id,
        int expectedRevision,
        string expectedNormalizedPath,
        FileEntryKind expectedEntryKind,
        FileCandidate replacement,
        CancellationToken cancellationToken = default);

    Task<string?> RemoveAsync(Guid id, CancellationToken cancellationToken = default);

    Task<int> BeginPendingRemovalAsync(
        IReadOnlyCollection<Guid> ids,
        string token,
        DateTimeOffset expiresAtUtc,
        CancellationToken cancellationToken = default);

    Task<int> BeginPendingClipboardClearAsync(
        DateTimeOffset? fromUtc,
        bool includePinned,
        string token,
        DateTimeOffset expiresAtUtc,
        CancellationToken cancellationToken = default);

    /// <summary>Start the window when the write transaction owns the rows.
    /// Return the deadline persisted for startup recovery and live Undo.</summary>
    Task<PendingRemovalResult> BeginPendingRemovalAsync(
        IReadOnlyCollection<Guid> ids,
        string token,
        TimeSpan undoWindow,
        CancellationToken cancellationToken = default);

    Task<PendingRemovalResult> BeginPendingClipboardClearAsync(
        DateTimeOffset? fromUtc,
        bool includePinned,
        string token,
        TimeSpan undoWindow,
        CancellationToken cancellationToken = default);

    Task<int> UndoPendingRemovalAsync(
        string token,
        CancellationToken cancellationToken = default);

    Task<FinalizedRemovalResult> FinalizePendingRemovalAsync(
        string token,
        CancellationToken cancellationToken = default);

    Task<FinalizedRemovalResult> FinalizeExpiredPendingRemovalsAsync(
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Recovers removals whose in-memory undo owner was lost at restart. Expired removals
    /// are finalized; still-undoable items are restored so they cannot remain hidden forever.
    /// Call only before admitting new undo operations.
    /// </summary>
    Task<FinalizedRemovalResult> RecoverPendingRemovalsAsync(
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default);

    Task<ClearResult> ClearClipboardAsync(
        DateTimeOffset? fromUtc,
        bool includePinned,
        CancellationToken cancellationToken = default);

    Task<RetentionResult> ApplyRetentionAsync(
        DateTimeOffset ageCutoffUtc,
        int countLimit,
        CancellationToken cancellationToken = default);

    Task<RetentionResult> ApplyRetentionAsync(
        DateTimeOffset ageCutoffUtc,
        int countLimit,
        IReadOnlyCollection<Guid> protectedIds,
        CancellationToken cancellationToken = default);

    Task<int> CountAsync(ItemSource? source = null, bool pinnedOnly = false, CancellationToken cancellationToken = default);

    Task<int> CountClipboardAsync(DateTimeOffset? fromUtc, bool includePinned, CancellationToken cancellationToken = default);
}
