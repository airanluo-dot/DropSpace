using System.Collections.Concurrent;
using DropSpace.Core.Abstractions;
using DropSpace.Core.Models;
using Microsoft.Extensions.Logging;

namespace DropSpace.Infrastructure.Storage;

public sealed class LocalFileReferenceService(
    ILogger<LocalFileReferenceService>? logger = null,
    Func<string, FileCandidate>? inspectOverride = null,
    Func<FileReference, FileAvailabilityCheck>? availabilityOverride = null) : IFileReferenceService
{
    private static readonly TimeSpan RemoteMetadataTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RemoteGateAcquisitionTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan AvailabilityCacheLifetime = TimeSpan.FromSeconds(2);
    private const int MaximumAvailabilityCacheEntries = 1_024;
    private const int LocalConcurrency = 8;
    private const int RemoteConcurrency = 2;
    private readonly SemaphoreSlim _localGate = new(LocalConcurrency, LocalConcurrency);
    private readonly SemaphoreSlim _remoteGate = new(RemoteConcurrency, RemoteConcurrency);
    private readonly object _availabilityCacheGate = new();
    private readonly Dictionary<string, CachedAvailability> _availabilityCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ILogger<LocalFileReferenceService>? _logger = logger;
    private readonly Func<string, FileCandidate> _inspectOperation = inspectOverride ?? Inspect;
    private readonly Func<FileReference, FileAvailabilityCheck> _availabilityOperation = availabilityOverride ?? CheckAvailability;

    internal int AvailabilityCacheCount
    {
        get { lock (_availabilityCacheGate) return _availabilityCache.Count; }
    }

    public Task<FileCandidate> InspectAsync(string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return InspectCoreAsync(path, IsRemotePath(path), cancellationToken);
    }

    private async Task<FileCandidate> InspectCoreAsync(string path, bool remote, CancellationToken cancellationToken)
    {
        var gate = remote ? _remoteGate : _localGate;
        await WaitForGateAsync(gate, remote, cancellationToken).ConfigureAwait(false);
        var result = await ExecuteMetadataAsync(
                () => _inspectOperation(path),
                remote,
                gate,
                cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    public async Task<IReadOnlyList<FileCandidate>> InspectBatchAsync(
        IReadOnlyList<string> paths, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        cancellationToken.ThrowIfCancellationRequested();
        if (paths.Count == 0) return [];
        if (paths.Count == 1)
        {
            try { return [await InspectAsync(paths[0], cancellationToken).ConfigureAwait(false)]; }
            catch (Exception exception) when (IsRejectedPath(exception))
            {
                _logger?.LogWarning(exception, "A file reference could not be inspected.");
                return [];
            }
        }

        var input = paths.ToArray();
        var results = new FileCandidate?[input.Length];
        // A drive can be remapped between drops. Share its type only within
        // this inspection. Never cache the files' own metadata or permissions.
        var drives = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        using var remoteSlots = new SemaphoreSlim(RemoteConcurrency, RemoteConcurrency);
        var options = new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = LocalConcurrency };
        await Parallel.ForAsync(0, input.Length, options, async (index, token) =>
        {
            try
            {
                var path = input[index];
                ArgumentException.ThrowIfNullOrWhiteSpace(path);
                if (IsRemotePath(path, drives))
                {
                    // Do not consume the remote admission timeout while queued
                    // behind siblings. Native work retains the shared gate.
                    await remoteSlots.WaitAsync(token).ConfigureAwait(false);
                    try { results[index] = await InspectCoreAsync(path, true, token).ConfigureAwait(false); }
                    finally { remoteSlots.Release(); }
                }
                else
                {
                    // Parallel.ForAsync already runs on a worker. Keep the same
                    // admission limit without scheduling another task per file.
                    await _localGate.WaitAsync(token).ConfigureAwait(false);
                    try { results[index] = _inspectOperation(path); }
                    finally { _localGate.Release(); }
                }
            }
            catch (Exception exception) when (IsRejectedPath(exception))
            {
                _logger?.LogWarning(exception, "A file reference could not be inspected.");
            }
        }).ConfigureAwait(false);

        // Completion order must not affect group indices or clipboard byte limits.
        return results.OfType<FileCandidate>().ToArray();
    }

    private static bool IsRejectedPath(Exception exception) =>
        exception is ArgumentException or IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException;

    public async Task<FileAvailabilityCheck> CheckAvailabilityAsync(
        FileReference reference,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reference);
        var key = NormalizeForComparison(reference.OriginalPath);
        var remote = IsRemotePath(reference.OriginalPath);
        var expectedDirectory = reference.EntryKind == FileEntryKind.Folder;
        if (remote)
        {
            lock (_availabilityCacheGate)
            {
                if (_availabilityCache.TryGetValue(key, out var cached))
                {
                    if (cached.ExpectedDirectory == expectedDirectory &&
                        DateTimeOffset.UtcNow - cached.CreatedAtUtc <= AvailabilityCacheLifetime)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        return cached.Result;
                    }

                    _availabilityCache.Remove(key);
                }
            }
        }

        var gate = remote ? _remoteGate : _localGate;
        await WaitForGateAsync(gate, remote, cancellationToken).ConfigureAwait(false);
        var result = await ExecuteMetadataAsync(
                () => _availabilityOperation(reference),
                remote,
                gate,
                cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (remote)
        {
            // The metadata gate is released before publication. Serialize prune/write
            // together so concurrent completions cannot exceed the cache's hard cap.
            lock (_availabilityCacheGate)
            {
                PruneAvailabilityCache(key);
                _availabilityCache[key] = new CachedAvailability(DateTimeOffset.UtcNow, expectedDirectory, result);
            }
        }
        return result;
    }

    private async Task WaitForGateAsync(
        SemaphoreSlim gate,
        bool remote,
        CancellationToken cancellationToken)
    {
        if (!remote)
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!await gate.WaitAsync(RemoteGateAcquisitionTimeout, cancellationToken).ConfigureAwait(false))
        {
            _logger?.LogWarning(
                "Remote metadata gate acquisition timed out; active remote work remains bounded at two operations.");
            throw new IOException("Remote file metadata capacity is temporarily unavailable.");
        }
    }

    private void PruneAvailabilityCache(string currentKey)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var key in _availabilityCache
                     .Where(pair => now - pair.Value.CreatedAtUtc > AvailabilityCacheLifetime)
                     .Select(pair => pair.Key).ToArray())
        {
            _availabilityCache.Remove(key);
        }

        if (_availabilityCache.Count < MaximumAvailabilityCacheEntries || _availabilityCache.ContainsKey(currentKey))
        {
            return;
        }

        var removeCount = _availabilityCache.Count - MaximumAvailabilityCacheEntries + 1;
        foreach (var key in _availabilityCache
                     .OrderBy(pair => pair.Value.CreatedAtUtc)
                     .Take(removeCount)
                     .Select(pair => pair.Key).ToArray())
        {
            _availabilityCache.Remove(key);
        }
    }

    private static async Task<T> ExecuteMetadataAsync<T>(
        Func<T> operation,
        bool remote,
        SemaphoreSlim gate,
        CancellationToken cancellationToken)
    {
        if (!remote)
        {
            try
            {
                return await Task.Run(operation, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }

        // Cancellation cannot interrupt a synchronous Win32/SMB metadata call. Keep the
        // bounded remote gate occupied until the underlying operation exits, even when the
        // caller's five-second wait has already returned.
        var work = Task.Run(operation, CancellationToken.None);
        try
        {
            return await work.WaitAsync(RemoteMetadataTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException exception)
        {
            throw new IOException("Remote file metadata inspection timed out.", exception);
        }
        finally
        {
            if (work.IsCompleted)
            {
                gate.Release();
            }
            else
            {
                _ = ReleaseGateAfterAsync(work, gate);
            }
        }
    }

    private static async Task ReleaseGateAfterAsync(Task work, SemaphoreSlim gate)
    {
        try { await work.ConfigureAwait(false); }
        catch (Exception) { }
        finally { gate.Release(); }
    }

    private static FileCandidate Inspect(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var title = GetTitle(fullPath);
        var entryKind = string.Equals(Path.GetExtension(fullPath), ".lnk", StringComparison.OrdinalIgnoreCase)
            ? FileEntryKind.Shortcut
            : FileEntryKind.File;
        var status = ItemStatus.Missing;
        string? reason = "File no longer exists";
        long? size = null;
        DateTimeOffset? modified = null;

        try
        {
            // FileSystemInfo caches all three fields from one metadata read.
            // Its missing-path sentinel is -1 (which also has Directory set).
            var info = new FileInfo(fullPath);
            var attributes = info.Attributes;
            if (attributes != (FileAttributes)(-1))
            {
                if ((attributes & FileAttributes.Directory) != 0) entryKind = FileEntryKind.Folder;
                else size = info.Length;
                modified = info.LastWriteTimeUtc;
                status = ItemStatus.Available;
                reason = null;
            }
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
        }
        catch (UnauthorizedAccessException)
        {
            status = ItemStatus.Unavailable;
            reason = "Access denied";
        }
        catch (IOException)
        {
            status = ItemStatus.Unavailable;
            reason = "Storage unavailable";
        }
        catch (NotSupportedException)
        {
            status = ItemStatus.Unavailable;
            reason = "Unsupported path";
        }

        return new FileCandidate(
            fullPath,
            NormalizeForComparison(fullPath),
            entryKind,
            title,
            entryKind == FileEntryKind.Folder ? null : Path.GetExtension(fullPath),
            size,
            modified,
            status,
            reason);
    }

    private static FileAvailabilityCheck CheckAvailability(FileReference reference)
    {
        try
        {
            var attributes = File.GetAttributes(reference.OriginalPath);
            var isDirectory = attributes.HasFlag(FileAttributes.Directory);
            var expectedDirectory = reference.EntryKind == FileEntryKind.Folder;
            return isDirectory == expectedDirectory
                ? new FileAvailabilityCheck(ItemStatus.Available, null)
                : new FileAvailabilityCheck(ItemStatus.Unavailable, "Entry type changed");
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return new FileAvailabilityCheck(ItemStatus.Missing, "File no longer exists");
        }
        catch (UnauthorizedAccessException)
        {
            return new FileAvailabilityCheck(ItemStatus.Unavailable, "Access denied");
        }
        catch (Exception exception) when (exception is IOException or NotSupportedException)
        {
            return new FileAvailabilityCheck(ItemStatus.Unavailable, "Storage unavailable");
        }
    }

    private static string NormalizeForComparison(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var root = Path.GetPathRoot(fullPath);
        return string.Equals(fullPath, root, StringComparison.OrdinalIgnoreCase)
            ? fullPath
            : fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static string GetTitle(string fullPath)
    {
        var title = Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return string.IsNullOrWhiteSpace(title) ? fullPath : title;
    }

    private static bool IsRemotePath(string path, ConcurrentDictionary<string, bool>? drives = null)
    {
        var fullPath = Path.GetFullPath(path);
        if (fullPath.StartsWith("\\\\", StringComparison.Ordinal))
        {
            return true;
        }

        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrWhiteSpace(root)) return false;
        return drives is null ? IsNetworkDrive(root) : drives.GetOrAdd(root, static drive => IsNetworkDrive(drive));
    }

    private static bool IsNetworkDrive(string root)
    {
        try
        {
            return new DriveInfo(root).DriveType == DriveType.Network;
        }
        catch (ArgumentException) { return false; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private sealed record CachedAvailability(
        DateTimeOffset CreatedAtUtc,
        bool ExpectedDirectory,
        FileAvailabilityCheck Result);
}
