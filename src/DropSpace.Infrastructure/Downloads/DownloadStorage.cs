using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DropSpace.Infrastructure.Storage;

namespace DropSpace.Infrastructure.Downloads;

internal static class DownloadStorage
{
    public static string NormalizeDirectory(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    public static bool SameDirectory(string left, string right) => string.Equals(
        NormalizeDirectory(left), NormalizeDirectory(right),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    public static string Identity(Uri uri) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uri.AbsoluteUri)));
    public static string Safe(string root, string path)
    {
        root = NormalizeDirectory(root);
        return ReparseSafePathPolicy.PrepareContainedFileDestination(root, Path.GetRelativePath(root, path));
    }
    internal static string PartName(int index) => $"part-{index:D2}.bin";

    // Keep deletion restricted to canonical engine names, even if a directory
    // holds unrelated files. Enumerate the directory once instead of issuing
    // a separate file probe for every possible connection.
    private static readonly FrozenSet<string> RangeArtifacts = Enumerable.Range(0, DownloadConnectionBudget.Maximum)
        .Select(PartName).Append(RangeDownloadFile.BodyName).Append("identity.json").Append("identity.json.tmp")
        .ToFrozenSet(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    public static IEnumerable<string> Artifacts(string staging)
    {
        var root = Path.GetDirectoryName(staging)!;
        foreach (var suffix in new[] { "", ".resume.json", ".resume.json.tmp", ".request.json", ".request.json.tmp" })
        {
            var path = ReparseSafePathPolicy.ResolveOwnedFilePathForDeletion(root, Path.GetFileName(staging) + suffix);
            if (File.Exists(path)) yield return ReparseSafePathPolicy.ResolveExistingContainedPath(root, path);
        }
        foreach (var file in RangeFiles(staging)) yield return file;
    }
    internal static void ClearRanges(string staging)
    {
        foreach (var path in RangeFiles(staging).ToArray()) File.Delete(path);
    }

    private static IEnumerable<string> RangeFiles(string staging)
    {
        var root = Path.GetDirectoryName(staging)!;
        var ranges = staging + ".ranges";
        if (!Directory.Exists(ranges)) yield break;
        foreach (var path in ExistingRangeFiles(root, ranges, partsOnly: false)) yield return path;
    }

    public static void RemoveRangeParts(string staging)
    {
        // Confirm all names and paths before replacing the persisted identity.
        // A failed cleanup must not re-label any old bytes as a new download.
        var root = Path.GetDirectoryName(staging)!;
        var paths = ExistingRangeFiles(root, staging + ".ranges", partsOnly: true).ToArray();
        foreach (var path in paths) File.Delete(path);
    }

    private static IEnumerable<string> ExistingRangeFiles(string root, string ranges, bool partsOnly)
    {
        ReparseSafePathPolicy.ResolveExistingContainedPath(root, ranges);
        foreach (var entry in Directory.EnumerateFiles(ranges))
        {
            if (!RangeArtifacts.TryGetValue(Path.GetFileName(entry), out var name)) continue;
            if (partsOnly && !name.StartsWith("part-", StringComparison.Ordinal)) continue;
            yield return ReparseSafePathPolicy.ResolveExistingContainedPath(root, Path.Combine(ranges, name));
        }
    }

    public static void HideStagingDirectory(string outputDirectory)
    {
        var directory = Path.Combine(outputDirectory, ".dropspace-downloads");
        if (!OperatingSystem.IsWindows() || !Directory.Exists(directory)) return;
        directory = ReparseSafePathPolicy.ResolveExistingContainedPath(outputDirectory, directory);
        var attributes = File.GetAttributes(directory);
        if (!attributes.HasFlag(FileAttributes.Hidden)) File.SetAttributes(directory, attributes | FileAttributes.Hidden);
    }
    public static void Clean(string staging)
    {
        foreach (var path in Artifacts(staging).ToArray()) File.Delete(path);
        var ranges = staging + ".ranges";
        if (Directory.Exists(ranges) && !Directory.EnumerateFileSystemEntries(ranges).Any()) Directory.Delete(ranges);
    }
    public static void CheckSpace(string path, long bytes)
    {
        var drive = new DriveInfo(Path.GetPathRoot(path)!);
        if (drive.IsReady) CheckAvailableSpace(bytes, drive.AvailableFreeSpace);
    }
    internal static void CheckAvailableSpace(long bytes, long availableBytes)
    {
        if (bytes < 0 || availableBytes < 0 || availableBytes < checked(bytes + 64L * 1024 * 1024))
            throw new IOException("Insufficient download disk space.");
    }
    public static async Task WriteAsync<T>(string path, T value, CancellationToken token)
    {
        Safe(Path.GetDirectoryName(path)!, path);
        Safe(Path.GetDirectoryName(path)!, path + ".tmp");
        await using (var file = new FileStream(path + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
        {
            await JsonSerializer.SerializeAsync(file, value, cancellationToken: token).ConfigureAwait(false);
            await file.FlushAsync(token).ConfigureAwait(false);
            file.Flush(true);
        }
        File.Move(path + ".tmp", path, true);
    }
}
