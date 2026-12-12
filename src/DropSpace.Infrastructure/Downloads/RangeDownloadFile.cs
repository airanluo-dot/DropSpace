using DropSpace.Infrastructure.Storage;
using Microsoft.Win32.SafeHandles;
using static DropSpace.Infrastructure.Downloads.HttpByteRangePlanner;

namespace DropSpace.Infrastructure.Downloads;

/// <summary>One private, offset-written body. Its length is never a completion signal.
/// Checkpoints describe only holes left after durable writes, ordered by file offset.</summary>
internal sealed class RangeDownloadFile : IDisposable
{
    internal const int MaximumSlices = 512;
    internal const string BodyName = "ranges.partial";
    private sealed record Identity(string Url, string ETag, long Length, int Parts = 0,
        ByteRange[]? Missing = null, long Written = 0, long? AssemblyOffset = null);

    private readonly string _path;
    private readonly string _metadata;
    private readonly Identity _identity;
    public SafeFileHandle Handle { get; }
    public List<DownloadSlice> Slices { get; }
    public long Retained { get; }
    public bool Shared => _identity.AssemblyOffset is not null;
    public long Offset => _identity.AssemblyOffset ?? 0;

    private RangeDownloadFile(string path, string metadata, Identity identity, SafeFileHandle handle, ByteRange[] missing)
    {
        _path = path;
        _metadata = metadata;
        _identity = identity;
        Handle = handle;
        Slices = missing.Select(range => new DownloadSlice(range)).ToList();
        Retained = identity.Length - missing.Sum(range => range.Length);
    }

    // A known hole makes scanning a preallocated, multi-GB region pointless.
    // This is only a hint to defer hashing. Reuse still requires a matching
    // live validator, and all regions must pass their independent pinned hash.
    internal static async ValueTask<bool> HasMissingBytesAsync(string staging, Uri uri, long offset, long bytes, CancellationToken token)
    {
        var metadata = Path.Combine(staging + ".ranges", "identity.json");
        if (!File.Exists(metadata)) return false;
        metadata = ReparseSafePathPolicy.ResolveExistingContainedPath(Path.GetDirectoryName(staging)!, metadata);
        return await DownloadStorage.ReadReceiptAsync<Identity>(metadata, token).ConfigureAwait(false) is { Parts: 0, Missing.Length: > 0 } state &&
            state.AssemblyOffset == offset && state.Length == bytes && state.Url == DownloadStorage.Identity(uri) && Valid(state);
    }

    public static async Task<RangeDownloadFile> OpenAsync(string staging, Uri uri, string tag, long length,
        long prefix, int connections, long minimumPartSize, Action<string, long> checkSpace, CancellationToken token,
        VerifiedDownloadAssembly? assembly = null)
    {
        var root = Path.GetDirectoryName(staging)!;
        var cache = staging + ".ranges";
        var metadata = DownloadStorage.Safe(root, Path.Combine(cache, "identity.json"));
        var path = DownloadStorage.Safe(root, Path.Combine(cache, BodyName));
        var identity = new Identity(DownloadStorage.Identity(uri), tag, length);
        Identity? old = null;
        if (prefix > 0)
        {
            // Make the prefix durable and record its single trailing hole
            // before the move. Interrupted preallocation can then resume with
            // either the sequential sidecar or this range receipt.
            checkSpace(staging, length - prefix);
            DownloadStorage.ClearRanges(staging);
            var original = DownloadStorage.Safe(root, staging);
            using (var prefixHandle = File.OpenHandle(original, FileMode.Open, FileAccess.Write, FileShare.None))
            {
                if (RandomAccess.GetLength(prefixHandle) != prefix) throw new InvalidDataException("Download prefix changed.");
                RandomAccess.FlushToDisk(prefixHandle);
                old = identity with { Missing = [new(prefix, length - 1)], Written = prefix };
                await DownloadStorage.WriteReceiptAsync(metadata, old, token).ConfigureAwait(false);
            }
            File.Move(original, path);
        }
        else old = await DownloadStorage.ReadReceiptAsync<Identity>(metadata, token).ConfigureAwait(false);
        if (old is not null && (old.Url != identity.Url || old.ETag != tag || old.Length != length)) old = null;

        // Standalone partials retain their original layout until verified.
        // New model parts can share one exclusive output without a second
        // full-sized copy. An offset is never inferred from file length.
        var pieces = connections == 1 ? 1 : (int)Math.Clamp(length / (8 * 1024 * 1024), connections, connections * 4);
        if (assembly is not null && prefix == 0 && !File.Exists(staging) && !File.Exists(path) && old is not { Parts: > 0 })
        {
            var end = assembly.EndOfPart(length);
            var currentLength = RandomAccess.GetLength(assembly.Handle);
            identity = identity with { AssemblyOffset = assembly.Offset };
            if (old is { Parts: 0, Missing: not null } && old.AssemblyOffset == assembly.Offset && Valid(old) && currentLength >= end)
                return new(path, metadata, identity, assembly.Handle, ResumePlan(old.Missing, length - old.Written, connections));

            DownloadStorage.ClearRanges(staging);
            if (currentLength < end)
            {
                checkSpace(staging, end - currentLength);
                RandomAccess.SetLength(assembly.Handle, end);
            }
            return new(path, metadata, identity, assembly.Handle, Create(length, pieces, minimumPartSize).ToArray());
        }
        if (old is { Parts: 0, Missing: not null, AssemblyOffset: null } && Valid(old) && File.Exists(path))
        {
            var existing = File.OpenHandle(path, FileMode.Open, FileAccess.Write, FileShare.None, FileOptions.Asynchronous);
            try
            {
                var size = RandomAccess.GetLength(existing);
                if (size == old.Written && size > 0 && old.Missing is [{ From: var from }] && from == size)
                {
                    if (prefix == 0) checkSpace(staging, length - size);
                    RandomAccess.SetLength(existing, length);
                    size = length;
                }
                if (size == length)
                {
                    if (prefix > 0) File.Delete(DownloadStorage.Safe(root, staging + ".resume.json"));
                    return new(path, metadata, identity, existing, ResumePlan(old.Missing, length - old.Written, connections));
                }
            }
            catch { existing.Dispose(); throw; }
            existing.Dispose();
        }

        // Legacy identities bind part-NN.bin files to the original equal partition.
        // Import only their actual prefixes, even when the connection setting changed.
        var legacy = old is { Missing: null, Parts: >= 2 and <= DownloadConnectionBudget.Maximum };
        // Legacy automatic packages used 1 MiB parts, manual packages 2 MiB.
        // The saved count determines the exact old boundaries in both cases.
        var plan = legacy ? Create(length, old!.Parts, AutomaticPartSize) : Create(length, pieces, minimumPartSize);
        File.Delete(DownloadStorage.Safe(root, staging + ".resume.json"));
        File.Delete(DownloadStorage.Safe(root, staging));
        if (legacy) File.Delete(path);
        else DownloadStorage.ClearRanges(staging);
        checkSpace(staging, length);
        var handle = File.OpenHandle(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, FileOptions.Asynchronous);
        try
        {
            RandomAccess.SetLength(handle, length);
            var missing = legacy && plan.Count == old!.Parts
                ? await ImportAsync(handle, cache, plan, token).ConfigureAwait(false)
                : plan.ToArray();
            var file = new RangeDownloadFile(path, metadata, identity, handle, missing);
            if (legacy)
            {
                // Keep the old checkpoint intact until its replacement is durable.
                await file.SaveAsync(token).ConfigureAwait(false);
                for (var index = 0; index < old!.Parts; index++)
                    File.Delete(DownloadStorage.Safe(cache, Path.Combine(cache, DownloadStorage.PartName(index))));
            }
            return file;
        }
        catch { handle.Dispose(); throw; }
    }

    // A saved interval describes missing bytes, not a fixed connection.
    // Collapse adjacent work from older checkpoints. Even with many small
    // gaps, a large contiguous hole can use the remaining slice budget.
    private static ByteRange[] ResumePlan(ByteRange[] holes, long remaining, int connections)
    {
        var size = Compact(holes);
        if (size != holes.Length) Array.Resize(ref holes, size);
        const long minimum = 256 * 1024;
        if (connections <= 1 || remaining < 2 * minimum || holes.Length >= MaximumSlices) return holes;
        var target = Math.Max(minimum, remaining / connections);
        var extra = MaximumSlices - holes.Length;
        List<ByteRange>? ranges = null;
        for (var i = 0; i < holes.Length; i++)
        {
            var hole = holes[i];
            var count = (int)Math.Min(1 + extra, Math.Round((double)hole.Length / target));
            if (count < 2 || hole.Length < 2 * minimum)
            {
                ranges?.Add(hole);
                continue;
            }
            if (ranges is null)
            {
                ranges = new(Math.Max(holes.Length, connections));
                for (var j = 0; j < i; j++) ranges.Add(holes[j]);
            }
            var parts = Create(hole.Length, Math.Min(connections, count), minimum);
            foreach (var part in parts)
                ranges.Add(new(hole.From + part.From, hole.From + part.To));
            extra -= parts.Count - 1;
        }
        return ranges?.ToArray() ?? holes;
    }

    private static int Compact(Span<ByteRange> holes)
    {
        var size = 0;
        foreach (var hole in holes)
        {
            if (size > 0 && holes[size - 1].To + 1 == hole.From)
                holes[size - 1] = new(holes[size - 1].From, hole.To);
            else holes[size++] = hole;
        }
        return size;
    }

    private static async Task<ByteRange[]> ImportAsync(SafeFileHandle handle, string cache,
        IReadOnlyList<ByteRange> plan, CancellationToken token)
    {
        var missing = new List<ByteRange>(plan.Count);
        var buffer = new byte[128 * 1024];
        for (var index = 0; index < plan.Count; index++)
        {
            var range = plan[index];
            var from = range.From;
            var part = DownloadStorage.Safe(cache, Path.Combine(cache, DownloadStorage.PartName(index)));
            if (File.Exists(part))
            {
                await using var input = ReparseSafeFileOpen.OpenRead(part, 1);
                if (input.Length <= range.Length)
                {
                    int count;
                    while ((count = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                    {
                        if (count > range.To - from + 1) throw new InvalidDataException("Download fragment changed.");
                        await RandomAccess.WriteAsync(handle, buffer.AsMemory(0, count), from, token).ConfigureAwait(false);
                        from += count;
                    }
                }
            }
            if (from <= range.To) missing.Add(new(from, range.To));
        }
        return missing.ToArray();
    }

    private static bool Valid(Identity state)
    {
        if (state.Missing is not { Length: <= MaximumSlices }) return false;
        long end = -1, written = state.Length;
        foreach (var range in state.Missing)
        {
            if (range.From <= end || range.To < range.From || range.To >= state.Length) return false;
            written -= range.Length;
            end = range.To;
        }
        return written == state.Written;
    }

    public Task SaveAsync(CancellationToken token)
    {
        // Capture each completed-write boundary once, before the flush.
        // Only a live redistribution can put the intervals out of order.
        Span<ByteRange> holes = stackalloc ByteRange[Slices.Count]; // At most MaximumSlices (8 KiB).
        var count = 0;
        var written = _identity.Length;
        var ordered = true;
        foreach (var slice in Slices)
        {
            var from = slice.Next;
            if (from > slice.End) continue;
            if (count > 0 && from < holes[count - 1].From) ordered = false;
            holes[count++] = new(from, slice.End);
            written -= slice.End - from + 1;
        }
        holes = holes[..count];
        if (!ordered) holes.Sort(static (a, b) => a.From.CompareTo(b.From));
        var missing = holes[..Compact(holes)].ToArray();
        RandomAccess.FlushToDisk(Handle);
        return DownloadStorage.WriteReceiptAsync(_metadata, _identity with { Missing = missing, Written = written }, token);
    }

    public void Discard()
    {
        Dispose();
        File.Delete(_metadata);
        if (!Shared) File.Delete(_path);
    }

    public void Finish(string staging)
    {
        // The pre-sized file can have the right length even with holes.
        // All writes have settled. There is no next resume checkpoint to flush.
        var length = RandomAccess.GetLength(Handle);
        if (Slices.Any(slice => slice.Next <= slice.End) || (Shared ? length < Offset + _identity.Length : length != _identity.Length))
            throw new InvalidDataException("Incomplete download.");
        if (Shared)
        {
            // Cancellation during verification must retry the hash, not the
            // transfers from an earlier checkpoint. The payload stays private.
            File.Delete(_metadata);
            return;
        }
        Dispose();
        File.Move(_path, staging);
    }

    public void Dispose()
    {
        if (!Shared) Handle.Dispose();
    }
}
