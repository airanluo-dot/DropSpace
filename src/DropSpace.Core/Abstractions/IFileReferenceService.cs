using DropSpace.Core.Models;

namespace DropSpace.Core.Abstractions;

public interface IFileReferenceService
{
    Task<FileCandidate> InspectAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>Returns inspected references in input order, omitting rejected paths.</summary>
    Task<IReadOnlyList<FileCandidate>> InspectBatchAsync(
        IReadOnlyList<string> paths, CancellationToken cancellationToken = default);

    Task<FileAvailabilityCheck> CheckAvailabilityAsync(
        FileReference reference,
        CancellationToken cancellationToken = default);
}
