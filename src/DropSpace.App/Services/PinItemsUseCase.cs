using DropSpace.Core.Models;

namespace DropSpace.App.Services;

/// <summary>
/// Owns the batch-pin decision and delegates persistence plus Undo ownership to
/// the shared mutation coordinator. UI projections never perform per-row writes.
/// </summary>
public sealed class PinItemsUseCase(UndoCoordinator undo)
{
    public Task<BatchPinResult> ToggleAsync(
        DropBatchSelection selection,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selection);
        return SetAsync(selection.Ids, !selection.AllPinned, cancellationToken);
    }

    public Task<BatchPinResult> SetAsync(
        IReadOnlyCollection<Guid> ids,
        bool isPinned,
        CancellationToken cancellationToken = default) =>
        undo.SetPinnedAsync(ids, isPinned, isPinned ? "UndoPinned" : "UndoUnpinned", cancellationToken);
}
