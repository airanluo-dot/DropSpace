using DropSpace.Core.Abstractions;
using DropSpace.Core.Models;
using DropSpace.Core.Policies;
using Microsoft.Extensions.Logging;

namespace DropSpace.Infrastructure.Storage;

public sealed record StagedFileImportResult(int Accepted, int Rejected);

/// <summary>Transfers custody of confined staging files to durable Space payloads.</summary>
public sealed class StagedFileImportService(
    AppStoragePaths paths,
    IFileReferenceService references,
    IPayloadStore payloads,
    IItemRepository repository,
    ILogger<StagedFileImportService> logger,
    StagingLeaseStore? stagingLeases = null)
{
    public Task<StagedFileImportResult> ImportBatchAsync(
        IReadOnlyList<string> stagingPaths,
        long? dropSessionId,
        string acquisitionKind,
        long maximumFileBytes,
        CancellationToken cancellationToken = default,
        StagingLease? ownedLease = null)
    {
        ArgumentNullException.ThrowIfNull(stagingPaths);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumFileBytes);
        if (ownedLease is not null && stagingLeases is null)
        {
            throw new InvalidOperationException("An owned staging lease requires a staging lease store.");
        }

        var admittedPaths = stagingPaths.ToArray();
        // ImportCoreAsync owns cleanup for every admitted staging path. Never let Task.Run's
        // scheduling token short-circuit that finally block when the caller is already
        // cancelled; cancellation is still passed into the body for a prompt bounded exit.
        return Task.Run(
            () => ImportCoreAsync(admittedPaths, dropSessionId, acquisitionKind, maximumFileBytes, cancellationToken, ownedLease),
            CancellationToken.None);
    }

    private async Task<StagedFileImportResult> ImportCoreAsync(
        IReadOnlyList<string> stagingPaths, long? dropSessionId, string acquisitionKind,
        long maximumFileBytes, CancellationToken cancellationToken, StagingLease? ownedLease)
    {
        var admitted = new List<string>();
        var leases = new List<StagingLease>();
        var rejected = 0;
        var prepared = new List<OwnedFileCandidate>();
        var committed = false;
        if (ownedLease is not null)
        {
            ownedLease = await stagingLeases!.BeginImportAsync(ownedLease).ConfigureAwait(false);
            leases.Add(ownedLease);
        }
        try
        {
            foreach (var path in stagingPaths.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    admitted.Add(ownedLease is null
                        ? ResolveStagedPath(path)
                        : ResolveOwnedStagedPath(ownedLease, path));
                }
                catch (Exception exception) when (IsFileFailure(exception))
                {
                    rejected++;
                    logger.LogWarning(exception, "Staging admission rejected an unowned or unavailable path.");
                }
            }

            prepared.EnsureCapacity(admitted.Count);
            if (stagingLeases is not null && ownedLease is null)
            {
                foreach (var root in admitted
                             .Select(path => Path.GetDirectoryName(path) ?? paths.Staging)
                             .Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    // A file directly below staging has no independently owned
                    // directory. Keep its existing per-file cleanup semantics;
                    // normal virtual-file batches use a dedicated subdirectory.
                    if (string.Equals(root, paths.Staging, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var relativeRoot = Path.GetRelativePath(paths.Staging, root);
                    leases.Add(await stagingLeases.AcquireAsync(
                            "staged-import",
                            relativeRoot,
                            sensitivePlaintext: false,
                            cancellationToken: cancellationToken)
                        .ConfigureAwait(false));
                }
            }

            var candidates = await references.InspectBatchAsync(admitted, cancellationToken).ConfigureAwait(false);
            rejected += admitted.Count - candidates.Count;
            foreach (var candidate in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                PayloadRecord? payload = null;
                try
                {
                    // Inspection is not authority to open. Recheck confinement
                    // immediately before opening, even when the batch took time.
                    var path = ownedLease is null ? ResolveStagedPath(candidate.OriginalPath)
                        : ResolveOwnedStagedPath(ownedLease, candidate.OriginalPath);
                    // The store fills its own pooled buffer, including short reads.
                    await using (var input = ReparseSafeFileOpen.OpenRead(path, bufferSize: 1))
                    {
                        payload = await payloads.WriteFileAsync("files", candidate.Extension, input, maximumFileBytes, cancellationToken).ConfigureAwait(false);
                    }
                    var ownedPath = payloads.ResolvePath(payload.RelativePath);
                    var owned = candidate with
                    {
                        OriginalPath = ownedPath, NormalizedPath = Path.GetFullPath(ownedPath),
                        KnownSize = payload.ByteLength, Status = ItemStatus.Available, AvailabilityReason = null,
                    };
                    prepared.Add(new(owned, payload));
                    payload = null;
                }
                catch (Exception exception) when (IsFileFailure(exception))
                {
                    rejected++;
                    logger.LogWarning(exception, "An owned staging item could not be imported.");
                }
                finally
                {
                    if (payload is not null) await DiscardAsync(payload).ConfigureAwait(false);
                }
            }

            // Count only completed copies. Individual input failures do not
            // discard good files, and cancellation cannot split a durable batch.
            cancellationToken.ThrowIfCancellationRequested();
            if (prepared.Count > 0)
                await repository.AddOwnedSpaceFilesAsync(prepared, Guid.NewGuid(), dropSessionId,
                    acquisitionKind, cancellationToken).ConfigureAwait(false);
            committed = true;
            return new StagedFileImportResult(prepared.Count, rejected);
        }
        finally
        {
            try
            {
                if (!committed)
                    foreach (var entry in prepared) await DiscardAsync(entry.Payload).ConfigureAwait(false);

                // A caller-supplied lease retires through its active record only.
                // Never delete those files by name before the ownership check.
                if (ownedLease is null) DeleteUnleasedFiles(admitted);
            }
            finally
            {
                if (stagingLeases is not null)
                {
                    foreach (var lease in leases)
                    {
                        try
                        {
                            if (ownedLease is not null)
                                await stagingLeases.CompleteImportAsync(lease).ConfigureAwait(false);
                            else
                                await stagingLeases.CompleteAsync(lease, CancellationToken.None).ConfigureAwait(false);
                        }
                        catch (Exception exception) when (IsFileFailure(exception))
                        {
                            // Other leases must still retire. This record remains for startup recovery.
                            logger.LogWarning(exception, "Staging lease completion was deferred.");
                        }
                    }
                }
            }
        }
    }

    private void DeleteUnleasedFiles(List<string> admitted)
    {
        var parents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in admitted)
        {
            try
            {
                File.Delete(ResolveStagedPath(path));
                var parent = Path.GetDirectoryName(path)!;
                if (!string.Equals(parent, paths.Staging, StringComparison.OrdinalIgnoreCase)) parents.Add(parent);
            }
            catch (Exception exception) when (IsFileFailure(exception))
            {
                logger.LogWarning(exception, "Consumed staging cleanup was deferred.");
            }
        }
        foreach (var parent in parents)
        {
            try
            {
                var directory = ResolveStagedPath(parent);
                if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
            }
            catch (Exception exception) when (IsFileFailure(exception))
            {
                logger.LogWarning(exception, "Consumed staging directory cleanup was deferred.");
            }
        }
    }

    private async Task DiscardAsync(PayloadRecord payload)
    {
        try { await payloads.DeleteAsync(payload.RelativePath, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception exception) when (IsFileFailure(exception))
        {
            logger.LogWarning(exception, "Uncommitted payload cleanup was deferred.");
        }
    }

    private string ResolveStagedPath(string path)
    {
        var resolved = ReparseSafePathPolicy.ResolveExistingContainedPath(paths.Staging, path);
        if (StagingLeaseStore.IsWithin(resolved, paths.StagingLeases))
            throw new InvalidDataException("A staging lease record is not an importable file.");
        return resolved;
    }

    private string ResolveOwnedStagedPath(StagingLease lease, string path)
    {
        // The full walk from the staging area covers the lease root too.
        var resolved = ResolveStagedPath(path);
        if (!StagingLeaseStore.IsWithin(resolved, lease.RootPath) ||
            string.Equals(resolved, lease.RootPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("A staged file is outside its batch.");
        return resolved;
    }

    private static bool IsFileFailure(Exception exception) =>
        exception is ArgumentException or IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException;
}
