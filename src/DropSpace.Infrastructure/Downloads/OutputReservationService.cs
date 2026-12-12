// Ported from NovaClip Beta8, b798c571dad1cae03c16129e4b4c43b85b428d7a.
using System.Buffers.Text;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using DropSpace.Core.Downloads;
using DropSpace.Infrastructure.Storage;

namespace DropSpace.Infrastructure.Downloads;

public sealed class OutputReservationService : IOutputReservationService
{
    private const string MarkerSuffix = ".dropspace-reservation";
    private readonly object _gate = new();
    private bool _disposed;

    public Task<OutputReservation> ReserveAsync(Guid taskId, string directory, string fileName, CancellationToken cancellationToken = default)
    {
        if (taskId == Guid.Empty) throw new ArgumentException("The task ID cannot be empty.", nameof(taskId));
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        if (!Path.IsPathRooted(directory)) throw new ArgumentException("The output directory must be absolute.", nameof(directory));
        if (Path.GetFileName(fileName) != fileName || fileName is "." or ".." || fileName.IndexOfAny(['/', '\\', '\0']) >= 0)
        {
            throw new ArgumentException("The output file name must be a single file name.", nameof(fileName));
        }

        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Directory.CreateDirectory(directory);
        }

        // Existing names need only a collision check. Validate the parent
        // first and repeat containment checks before touching a free name.
        ReparseSafePathPolicy.RevalidatePreparedDestination(directory, Path.Combine(directory, fileName));
        var baseName = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        for (var index = 0; index < 100_000; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var candidateName = index == 0 ? fileName : $"{baseName} ({index}){extension}";
            var outputPath = Path.Combine(directory, candidateName);
            if (Path.Exists(outputPath)) continue;
            if (index != 0) ReparseSafePathPolicy.RevalidatePreparedDestination(directory, outputPath);
            var markerPath = outputPath + MarkerSuffix;
            ReparseSafePathPolicy.RevalidatePreparedDestination(directory, markerPath);
            if (Path.Exists(markerPath) && !TryReclaimStaleMarker(markerPath)) continue;
            var ownsMarker = false;
            try
            {
                using var marker = new FileStream(markerPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 256, FileOptions.WriteThrough);
                ownsMarker = true;
                var content = $"{taskId:D}|{Environment.ProcessId.ToString(CultureInfo.InvariantCulture)}|{DateTimeOffset.UtcNow:O}";
                var bytes = Encoding.UTF8.GetBytes(content);
                marker.Write(bytes);
                marker.Flush(true);
                return Task.FromResult(new OutputReservation(taskId, outputPath, markerPath));
            }
            catch (IOException) when (!ownsMarker && (Path.Exists(markerPath) || Path.Exists(outputPath)))
            {
                // Another task may own the marker. Reclaim only markers whose owner process is gone.
                // Retry the same candidate after a stale marker is removed.
                if (TryReclaimStaleMarker(markerPath)) index--;
            }
            catch (UnauthorizedAccessException) when (!ownsMarker && (Path.Exists(markerPath) || Path.Exists(outputPath)))
            {
                // A concurrent commit may remove its marker between CreateNew failing and
                // this filter running. Its committed output is also collision evidence.
                // Real directory permission failures still propagate when neither exists.
                if (TryReclaimStaleMarker(markerPath)) index--;
            }
            catch
            {
                // A failed write/flush of our newly created marker is a storage failure,
                // not a collision with another owner. Remove that partial and stop retrying.
                if (ownsMarker) TryDeleteMarker(markerPath);
                throw;
            }
        }

        throw new IOException("Unable to reserve a unique output path.");
    }

    public async Task<OutputReservation> CommitAsync(OutputReservation reservation, string stagingPath, CancellationToken cancellationToken = default)
        => await CommitTrackedAsync(reservation, stagingPath, _ => Task.CompletedTask, cancellationToken).ConfigureAwait(false);

    public async Task<OutputReservation> CommitTrackedAsync(OutputReservation reservation, string stagingPath,
        Func<OutputReservation, Task> beforeCommit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        ArgumentNullException.ThrowIfNull(beforeCommit);
        ArgumentException.ThrowIfNullOrWhiteSpace(stagingPath);
        if (!Path.IsPathRooted(stagingPath) || !File.Exists(stagingPath)) throw new FileNotFoundException("The staging output does not exist.", stagingPath);
        cancellationToken.ThrowIfCancellationRequested();

        var current = reservation;
        var directory = Path.GetDirectoryName(reservation.OutputPath)!;
        var fileName = Path.GetFileName(reservation.OutputPath);
        var tracked = false;
        for (var attempt = 0; attempt < 100_000; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!tracked && !Path.Exists(current.OutputPath))
            {
                await beforeCommit(current).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }
            // The user can add a file or another task can take this name
            // during download or while the durable checkpoint is pending.
            if (OwnsMarker(current))
            {
                if (!Path.Exists(current.OutputPath))
                {
                    ReparseSafePathPolicy.RevalidatePreparedDestination(directory, current.OutputPath);
                    try
                    {
                        File.Move(stagingPath, current.OutputPath, overwrite: false);
                        return current with { CleanupPending = !TryReleaseMarker(current) };
                    }
                    catch (Exception error) when ((error is IOException or UnauthorizedAccessException) && Path.Exists(current.OutputPath))
                    {
                        // An output also won the final no-overwrite rename.
                    }
                }
                await ReleaseAsync(current, cancellationToken).ConfigureAwait(false);
            }
            current = await ReserveAsync(current.TaskId, directory, fileName, cancellationToken).ConfigureAwait(false);
            // Transfer replacement ownership before the loop's cancellation check.
            await beforeCommit(current).ConfigureAwait(false);
            tracked = true;
        }

        throw new IOException("Unable to commit the output without replacing an existing file.");
    }

    public Task ReleaseAsync(OutputReservation reservation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        cancellationToken.ThrowIfCancellationRequested();
        if (reservation.TaskId == Guid.Empty) return Task.CompletedTask;
        try
        {
            if (!OwnsMarker(reservation)) return Task.CompletedTask;
            // Release must report failure so the caller retains durable retry ownership.
            // Commit deliberately treats the same auxiliary failure as deferred cleanup.
            File.Delete(reservation.MarkerPath);
        }
        catch (FileNotFoundException)
        {
            // A committed reservation has no marker.
        }
        return Task.CompletedTask;
    }

    private static bool OwnsMarker(OutputReservation reservation)
    {
        if (reservation.MarkerPath != reservation.OutputPath + MarkerSuffix || !File.Exists(reservation.MarkerPath)) return false;
        try { return TryReadMarker(reservation.MarkerPath, out var owner, out _) && owner == reservation.TaskId; }
        catch (FileNotFoundException) { return false; }
    }

    private static bool TryReadMarker(string path, out Guid id, out int processId)
    {
        id = default;
        processId = 0;
        // This name is in a user-selected directory. A foreign file with
        // the same suffix is neither a marker to delete nor a text blob to load.
        ReparseSafePathPolicy.ResolveExistingContainedPath(Path.GetDirectoryName(path)!, path);
        using var file = ReparseSafeFileOpen.OpenRead(path, 1);
        var length = file.Length;
        if (length is < 40 or > 256) return false;
        Span<byte> bytes = stackalloc byte[(int)length];
        file.ReadExactly(bytes);
        if (file.Length != bytes.Length) return false;
        if (bytes.StartsWith(Encoding.UTF8.Preamble)) bytes = bytes[Encoding.UTF8.Preamble.Length..];
        if (!Utf8Parser.TryParse(bytes, out id, out var n, 'D') || id == Guid.Empty || bytes[n] != (byte)'|') return false;
        bytes = bytes[(n + 1)..];
        if (!Utf8Parser.TryParse(bytes, out processId, out n) || processId <= 0 || n >= bytes.Length || bytes[n] != (byte)'|') return false;
        bytes = bytes[(n + 1)..];
        return Utf8Parser.TryParse(bytes, out DateTimeOffset _, out n, 'O') && n == bytes.Length;
    }

    private static bool TryReclaimStaleMarker(string path)
    {
        try
        {
            if (!File.Exists(path) || !TryReadMarker(path, out _, out var processId) || IsProcessAlive(processId)) return false;
            File.Delete(path);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // Keep the marker when its ownership cannot be established.
            return false;
        }
    }

    private static bool TryReleaseMarker(OutputReservation reservation)
    {
        try { return !OwnsMarker(reservation) || TryDeleteMarker(reservation.MarkerPath); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        { Trace.TraceWarning("Download reservation cleanup deferred: {0}", error.GetType().Name); return false; }
    }

    private static bool IsProcessAlive(int processId)
    {
        if (processId <= 0) return false;
        if (processId == Environment.ProcessId) return true;
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch
        {
            return true;
        }
    }

    private static bool TryDeleteMarker(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); return true; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { Trace.TraceWarning("Download reservation cleanup deferred: {0}", error.GetType().Name); return false; }
    }

    public void Dispose()
    {
        lock (_gate) _disposed = true;
        GC.SuppressFinalize(this);
    }
}
