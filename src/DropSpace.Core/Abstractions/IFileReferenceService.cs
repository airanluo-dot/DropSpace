using DropSpace.Core.Models;

namespace DropSpace.Core.Abstractions;

public interface IFileAvailabilityChecker
{
    Task<FileAvailabilityCheck> CheckAvailabilityAsync(
        FileReference reference,
        CancellationToken cancellationToken = default);
}

public interface IFileReferenceService : IFileAvailabilityChecker
{
    Task<FileCandidate> InspectAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>Returns inspected references in input order, omitting rejected paths.</summary>
    Task<IReadOnlyList<FileCandidate>> InspectBatchAsync(
        IReadOnlyList<string> paths, CancellationToken cancellationToken = default);

    /// <summary>Shares drive classification for one page only, never file status or permissions.</summary>
    IFileAvailabilityChecker CreateAvailabilityBatch() => this;
}
