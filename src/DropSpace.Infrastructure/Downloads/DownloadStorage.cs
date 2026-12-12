using System.Buffers;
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
        ReparseSafePathPolicy.ResolveExistingContainedPath(root, ranges);
        foreach (var entry in Directory.EnumerateFiles(ranges))
        {
            if (!RangeArtifacts.TryGetValue(Path.GetFileName(entry), out var name)) continue;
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
    // Credit only the payload reused or replaced before writing. Legacy
    // part files can coexist with their replacement while being imported.
    internal static long RemainingBodyBytes(string staging, long length)
    {
        var body = File.Exists(staging) ? staging : Path.Combine(staging + ".ranges", RangeDownloadFile.BodyName);
        if (!File.Exists(body)) return length;
        var existing = ReparseSafePathPolicy.ResolveExistingContainedPath(Path.GetDirectoryName(staging)!, body);
        return Math.Max(0, length - new FileInfo(existing).Length);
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

    // A full 64 KiB response header can expand sixfold as JSON escapes.
    // Another 64 KiB covers the file identity and up to 512 missing ranges.
    // The task journal has its own, smaller limit.
    private const int MaximumReceiptBytes = (6 + 1) * 64 * 1024;
    private static readonly JsonSerializerOptions ReceiptJson = new() { IgnoreReadOnlyProperties = true };

    internal static Task WriteReceiptAsync<T>(string path, T value, CancellationToken token) =>
        WriteAsync(path, value, token, ReceiptJson, MaximumReceiptBytes);

    internal static async ValueTask<T?> ReadReceiptAsync<T>(string path, CancellationToken token) where T : class
    {
        if (!File.Exists(path)) return null;
        await using var file = ReparseSafeFileOpen.OpenRead(path, bufferSize: 1);
        var length = file.Length;
        if (length is 0 or > MaximumReceiptBytes) return null;
        var buffer = ArrayPool<byte>.Shared.Rent((int)length);
        try
        {
            await file.ReadExactlyAsync(buffer.AsMemory(0, (int)length), token).ConfigureAwait(false);
            if (file.Length != length) throw new InvalidDataException("Download receipt changed during recovery.");
            return ReadJson<T>(buffer, (int)length);
        }
        catch (JsonException) { return null; }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    internal static T? ReadJson<T>(byte[] bytes, int length)
    {
        // The writer emits a UTF-8 object without a BOM. Preserve the
        // previous reader's BOM detection for files from earlier installations.
        if (length > 0 && bytes[0] == (byte)'{')
            return JsonSerializer.Deserialize<T>(bytes.AsSpan(0, length));

        using var reader = new StreamReader(new MemoryStream(bytes, 0, length, writable: false));
        return JsonSerializer.Deserialize<T>(reader.ReadToEnd());
    }

    public static async Task WriteAsync<T>(string path, T value, CancellationToken token,
        JsonSerializerOptions? options = null, int maximumBytes = int.MaxValue)
    {
        Safe(Path.GetDirectoryName(path)!, path);
        Safe(Path.GetDirectoryName(path)!, path + ".tmp");
        bool fits;
        await using (var file = new FileStream(path + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
        {
            await JsonSerializer.SerializeAsync(file, value, options, token).ConfigureAwait(false);
            fits = file.Position <= maximumBytes;
            if (fits)
            {
                await file.FlushAsync(token).ConfigureAwait(false);
                file.Flush(true);
            }
        }
        if (!fits)
        {
            // Never replace a readable checkpoint with one the same reader rejects.
            File.Delete(path + ".tmp");
            throw new InvalidDataException("Oversized download metadata.");
        }
        File.Move(path + ".tmp", path, true);
    }
}
