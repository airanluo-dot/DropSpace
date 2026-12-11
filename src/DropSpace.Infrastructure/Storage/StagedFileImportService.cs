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
        if (ownedLease is not null)
        {
            leases.Add(ownedLease);
        }
        var rejected = 0;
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
        var prepared = new List<OwnedFileCandidate>(admitted.Count);
        var committed = false;
        try
        {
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
            if (!committed)
                foreach (var entry in prepared) await DiscardAsync(entry.Payload).ConfigureAwait(false);

            // Once admitted, the whole staging batch is ours, including files not yet
            // visited when cancellation interrupted the import. Never delete references.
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

            if (stagingLeases is not null)
            {
                foreach (var lease in leases)
                {
                    try
                    {
                        await stagingLeases.CompleteAsync(lease, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (IsFileFailure(exception))
                    {
                        // One retained or temporarily inaccessible lease must not prevent
                        // later leases from being completed. The durable lease record remains
                        // available for recovery on the next startup.
                        logger.LogWarning(exception, "Staging lease completion was deferred.");
                    }
                }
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

    private string ResolveStagedPath(string path) =>
        ReparseSafePathPolicy.ResolveExistingContainedPath(paths.Staging, path);

    private string ResolveOwnedStagedPath(StagingLease lease, string path)
    {
        if (string.IsNullOrWhiteSpace(lease.RootPath))
        {
            throw new InvalidDataException("The owned staging lease has no resolved root.");
        }

        var withinLease = ReparseSafePathPolicy.ResolveExistingContainedPath(lease.RootPath, path);
        return ReparseSafePathPolicy.ResolveExistingContainedPath(paths.Staging, withinLease);
    }

    private static bool IsFileFailure(Exception exception) =>
        exception is ArgumentException or IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException;
}
