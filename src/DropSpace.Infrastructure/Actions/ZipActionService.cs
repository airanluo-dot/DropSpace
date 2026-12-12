using System.Buffers;
using System.IO.Compression;
using DropSpace.Core.Actions;
using DropSpace.Core.Content;
using DropSpace.Core.Preview;
using DropSpace.Infrastructure.Content;
using DropSpace.Infrastructure.Storage;

namespace DropSpace.Infrastructure.Actions;

public sealed class ZipActionService(AppStoragePaths paths, IItemContentResolver contentResolver) : IItemAction
{
    public ZipActionService(AppStoragePaths paths) : this(paths, new ItemContentResolver(paths))
    {
    }

    private const int MaximumEntries = 10_000;
    private const long MaximumBytes = 64L * 1024 * 1024 * 1024;

    public ItemActionDescriptor Descriptor { get; } = new(ItemActionId.CompressZip, "ActionCompressZip.Text", "ZipFolder", ItemActionGroup.Transform, 30, false, false);

    public ItemActionCapability Evaluate(ItemSelectionSnapshot selection)
    {
        var available = !selection.IsEmpty && selection.Items.All(item =>
            ItemContentPolicy.AvailablePathType(item) is ItemContentType.File or ItemContentType.Folder or ItemContentType.Image);
        return new ItemActionCapability(available, available ? null : "Select readable files or folders.", Descriptor);
    }

    // Directory traversal and native file opens can block before the first read.
    public Task<ItemActionResult> ExecuteAsync(ItemActionContext context, CancellationToken cancellationToken = default) =>
        Task.Run(() => CreateArchiveAsync(context, cancellationToken), cancellationToken);

    private async Task<ItemActionResult> CreateArchiveAsync(ItemActionContext context, CancellationToken cancellationToken)
    {
        var capability = Evaluate(context.Selection);
        if (!capability.IsAvailable) return ItemActionResult.Failure("not-available", "ActionUnavailable");
        var root = ActionOutputPolicy.ResolveDirectory(paths, context.DestinationDirectory);
        string? archivePath = null;
        try
        {
            await using var output = ActionOutputPolicy.CreateNewFile(
                root,
                context.Selection.IsSingle ? GetEntryName(context.Selection.Single) : "DropSpace files",
                ".zip",
                out archivePath);
            using var budget = new ArchiveBudget();
            using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var selected in context.Selection.Items)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var content = contentResolver.Resolve(selected);
                    if (!content.HasReadablePath)
                        throw new FileNotFoundException("A selected archive source is unavailable.");
                    var source = content.ReadablePath!;
                    var baseName = GetEntryName(selected);
                    if (File.GetAttributes(source).HasFlag(FileAttributes.Directory))
                    {
                        await AddDirectoryAsync(archive, source, baseName, archivePath!, budget, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await AddFileAsync(archive, source, baseName, budget, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            // Include the central directory in the completed output.
            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            return ItemActionResult.Success([archivePath!], messageResourceKey: "ActionCompleted");
        }
        catch
        {
            ActionOutputPolicy.TryDeleteIncompleteOutput(archivePath);
            throw;
        }
    }

    private static async Task AddDirectoryAsync(
        ZipArchive archive,
        string root,
        string prefix,
        string archivePath,
        ArchiveBudget budget,
        CancellationToken cancellationToken)
    {
        var pending = new Queue<(string Path, string Name)>();
        if (File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Selected ZIP source directories must not be reparse points.");
        pending.Enqueue((root, AddDirectoryEntry(archive, prefix, budget)));
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = pending.Dequeue();
            var attributes = File.GetAttributes(current.Path);
            if (attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                // Nested links remain excluded, but silently omitting an explicitly
                // selected root would report an incomplete export as successful.
                if (PathsEqual(current.Path, root))
                    throw new InvalidDataException("Selected ZIP source directories must not be reparse points.");
                continue;
            }
            foreach (var child in Directory.EnumerateFileSystemEntries(current.Path))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (PathsEqual(child, archivePath)) continue;
                var childName = string.Concat(current.Name, "/", SanitizeEntryName(Path.GetFileName(child)));
                var childAttributes = File.GetAttributes(child);
                if (childAttributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                if (childAttributes.HasFlag(FileAttributes.Directory)) pending.Enqueue((child, AddDirectoryEntry(archive, childName, budget)));
                else await AddFileAsync(archive, child, childName, budget, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static bool PathsEqual(string left, string right) =>
        string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);

    private static string AddDirectoryEntry(ZipArchive archive, string name, ArchiveBudget budget)
    {
        if (++budget.Entries > MaximumEntries) throw new InvalidDataException("The ZIP item limit was exceeded.");
        var uniqueName = GetUniqueEntryName(name, budget);
        archive.CreateEntry(uniqueName + "/");
        return uniqueName;
    }

    private static async Task AddFileAsync(ZipArchive archive, string path, string name, ArchiveBudget budget, CancellationToken cancellationToken)
    {
        if (++budget.Entries > MaximumEntries) throw new InvalidDataException("The ZIP item limit was exceeded.");
        await using var input = ReparseSafeFileOpen.OpenRead(path, bufferSize: 1);
        var length = input.Length;
        checked { budget.Bytes += length; }
        if (budget.Bytes > MaximumBytes) throw new InvalidDataException("The ZIP byte limit was exceeded.");
        var uniqueName = GetUniqueEntryName(name, budget);
        var entry = archive.CreateEntry(uniqueName, CompressionLevel.Fastest);
        await using var output = entry.Open();
        // The checked handle length is the budget, even if a source changes.
        var remaining = length;
        while (remaining > 0)
        {
            var chunk = budget.GetBuffer(remaining);
            await input.ReadExactlyAsync(chunk, cancellationToken).ConfigureAwait(false);
            await output.WriteAsync(chunk, cancellationToken).ConfigureAwait(false);
            remaining -= chunk.Length;
        }
        if (input.Length != length)
            throw new InvalidDataException("A file changed while it was being archived.");
    }

    private static string SanitizeEntryName(string name) =>
        string.IsNullOrWhiteSpace(name) || name is "." or ".." ? "item" : name.Replace('\0', '_').Replace('/', '_').Replace('\\', '_');

    private static string GetEntryName(DropItemSnapshot item)
    {
        var fallback = Path.GetFileName(item.Payload?.RelativePath ?? item.OriginalPath) ?? "item";
        return SanitizeEntryName(string.IsNullOrWhiteSpace(item.Title) ? fallback : item.Title);
    }

    private static string GetUniqueEntryName(string name, ArchiveBudget budget)
    {
        // Every component was sanitized before assembly. Sanitizing the assembled path
        // would replace its separators and silently flatten the selected directory tree.
        if (budget.EntryNames.Add(name)) return name;

        // Entries never leave this archive. Earlier suffixes stay occupied,
        // including any selected names that already contained a number.
        var extension = Path.GetExtension(name.AsSpan());
        var stem = name.AsSpan(0, name.Length - extension.Length);
        var suffix = budget.NextSuffix.GetValueOrDefault(name, 1);
        for (; suffix <= MaximumEntries; suffix++)
        {
            var alternative = $"{stem} ({suffix}){extension}";
            if (budget.EntryNames.Add(alternative))
            {
                budget.NextSuffix[name] = suffix + 1;
                return alternative;
            }
        }

        throw new InvalidDataException("The ZIP entry name collision limit was exceeded.");
    }

    private sealed class ArchiveBudget : IDisposable
    {
        private byte[]? _buffer;

        public int Entries { get; set; }

        public long Bytes { get; set; }

        public HashSet<string> EntryNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> NextSuffix { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Memory<byte> GetBuffer(long remaining)
        {
            _buffer ??= ArrayPool<byte>.Shared.Rent(128 * 1024);
            return _buffer.AsMemory(0, (int)Math.Min(remaining, _buffer.Length));
        }

        public void Dispose()
        {
            if (_buffer is null) return;
            ArrayPool<byte>.Shared.Return(_buffer, clearArray: true);
            _buffer = null;
        }
    }
}
