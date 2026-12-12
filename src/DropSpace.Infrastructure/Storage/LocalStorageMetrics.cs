using System.IO.Enumeration;
using DropSpace.Core.Abstractions;

namespace DropSpace.Infrastructure.Storage;

public sealed class LocalStorageMetrics(AppStoragePaths paths) : ILocalStorageMetrics
{
    public string RootPath => paths.Root;

    // AI lyric results remain cache. Packages, partial downloads and module-owned
    // data belong to DLC, including retained versions awaiting cleanup.
    private readonly string[] _dlcRoots =
    [
        Path.Combine(paths.Root, "AiLyrics", "Models"),
        Path.Combine(paths.Root, "AiLyrics", "Runtime"),
        Path.Combine(paths.Root, "AiLyrics", "Staging"),
        Path.Combine(paths.Root, "NeteaseEnhancement"),
        Path.Combine(paths.Root, "Modules"),
    ];

    public Task<long?> GetByteLengthAsync(CancellationToken cancellationToken = default) => MeasureAsync(false, cancellationToken);

    public Task<long?> GetDlcByteLengthAsync(CancellationToken cancellationToken = default) => MeasureAsync(true, cancellationToken);

    private Task<long?> MeasureAsync(bool dlc, CancellationToken cancellationToken) => Task.Run<long?>(() =>
    {
        try
        {
            if (!Directory.Exists(paths.Root)) return 0;
            if (File.GetAttributes(paths.Root).HasFlag(FileAttributes.ReparsePoint)) return null;
            var enumeration = new EnumerationOptions
            {
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = false,
            };
            long total = 0;
            var pending = new Stack<(string Path, bool InDlc)>();
            pending.Push((paths.Root, false));
            while (pending.TryPop(out var directory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Windows already returns file lengths with the directory listing.
                // Only directories need a managed path for the next traversal.
                var entries = new FileSystemEnumerable<(string? Child, long Length)>(
                    directory.Path, ReadEntry, enumeration);
                if (dlc && !directory.InDlc)
                    entries.ShouldIncludePredicate = static (ref FileSystemEntry entry) => entry.IsDirectory;

                foreach (var (child, length) in entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (child is null)
                    {
                        total = checked(total + length);
                        continue;
                    }

                    var inside = directory.InDlc || _dlcRoots.Contains(child, StringComparer.OrdinalIgnoreCase);
                    if (inside == dlc || (dlc && LeadsToDlc(child)))
                        pending.Push((child, inside));
                }
            }

            return total;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or OverflowException)
        {
            return null;
        }
    }, cancellationToken);

    private static (string? Child, long Length) ReadEntry(ref FileSystemEntry entry)
    {
        if (entry.IsDirectory) return (entry.ToFullPath(), 0);
        try { return (null, entry.Length); }
        catch (FileNotFoundException) { return default; } // A cache write or transfer finished during the scan.
    }

    private bool LeadsToDlc(string directory)
    {
        foreach (var root in _dlcRoots)
        {
            if (root.Length > directory.Length && root[directory.Length] == Path.DirectorySeparatorChar &&
                root.StartsWith(directory, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}
