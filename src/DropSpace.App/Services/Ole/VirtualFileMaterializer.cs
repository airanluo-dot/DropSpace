using System.Buffers;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using DropSpace.Infrastructure.Storage;
using Microsoft.Extensions.Logging;

namespace DropSpace.App.Services;

internal sealed record MaterializedVirtualFileBatch(
    IReadOnlyList<string> Paths,
    StagingLease Lease);

/// <summary>
/// Materializes FILEDESCRIPTORW/FILECONTENTS payloads on the OLE apartment that supplied them.
/// Content is copied in bounded chunks into an isolated staging batch and the whole batch is
/// rolled back on cancellation or failure.
/// </summary>
internal sealed class VirtualFileMaterializer
{
    private const int Success = 0;
    private const int MaximumItems = 1_000;
    private const int BufferSize = 128 * 1024;
    private const int WorkerBufferSize = 512 * 1024;
    private const long MaximumFileBytes = 2L * 1024 * 1024 * 1024;
    private const long MaximumBatchBytes = 8L * 1024 * 1024 * 1024;
    private readonly AppStoragePaths _paths;
    private readonly OleFileDataClassifier _classifier;
    private readonly ILogger<VirtualFileMaterializer> _logger;
    private readonly StagingLeaseStore _stagingLeases;

    public VirtualFileMaterializer(
        AppStoragePaths paths,
        OleFileDataClassifier classifier,
        ILogger<VirtualFileMaterializer> logger,
        StagingLeaseStore stagingLeases)
    {
        _paths = paths;
        _classifier = classifier;
        _logger = logger;
        _stagingLeases = stagingLeases;
    }

    public async Task<MaterializedVirtualFileBatch> MaterializeAsync(
        IDataObject dataObject,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dataObject);
        var asyncCapability = dataObject as IDataObjectAsyncCapability;
        var asyncOperationStarted = false;
        var operationResult = 0;
        try
        {
            if (asyncCapability is not null && asyncCapability.GetAsyncMode(out var asyncMode) >= 0 && asyncMode &&
                asyncCapability.StartOperation(nint.Zero) >= 0) asyncOperationStarted = true;
        }
        catch (COMException) { /* No async lifetime was acquired: copy synchronously before Drop returns. */ }
        var relativeRoot = $"virtual-{Guid.NewGuid():N}";
        StagingLease? lease = null;
        List<OwnedVirtualMedium>? ownedMedia = null;
        try
        {
            // Preserve the materializer's storage initialization contract even when
            // cancellation arrives before the lease gate can be acquired.
            _paths.EnsureCreated();
            // The durable lease is created before the first payload byte is written. If the
            // process dies during OLE materialization, startup recovery still owns the tree.
            var leaseTask = _stagingLeases.AcquireAsync(
                "virtual-file",
                relativeRoot,
                sensitivePlaintext: true,
                allowExistingRoot: false,
                cancellationToken: cancellationToken);
            // A synchronous OLE provider does not retain IDataObject lifetime after Drop
            // returns, so its path must not yield before the first source read.
            lease = asyncOperationStarted
                ? await leaseTask.ConfigureAwait(true)
                : leaseTask.GetAwaiter().GetResult();
            var batchRoot = lease.RootPath;
            // StartOperation and the first yield occur while Drop still owns the supplying STA.
            // Returning the incomplete task lets the OLE callback finish promptly; continuation
            // resumes on that same UI apartment and yields between bounded stream chunks.
            if (asyncOperationStarted) await Task.Yield();
            var descriptors = ReadDescriptors(dataObject);
            var paths = new List<string>(descriptors.Count);
            var names = new BatchNames(batchRoot);
            using var writer = new BatchWriter(descriptors, asyncOperationStarted);
            if (!asyncOperationStarted)
            {
                // A non-async OLE source may release IDataObject as soon as Drop returns. Take
                // ownership of every returned medium before returning, then copy only those
                // already-owned handles on a worker. This keeps the source-lifetime contract
                // without making Explorer wait for the complete payload.
                ownedMedia = new List<OwnedVirtualMedium>(descriptors.Count);
                for (var index = 0; index < descriptors.Count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var descriptor = descriptors[index];
                    var destination = names.Reserve(descriptor.FileName);
                    ownedMedia.Add(AcquireContentMedium(dataObject, index, destination, marshalForBackground: true));
                    paths.Add(destination);
                }

                var acquiredMedia = ownedMedia;
                var copyTask = Task.Run(
                    () => CopyOwnedMediaAsync(acquiredMedia, descriptors, writer, cancellationToken),
                    CancellationToken.None);
                ownedMedia = null;
                await copyTask.ConfigureAwait(false);
            }
            else
            {
                for (var index = 0; index < descriptors.Count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var descriptor = descriptors[index];
                    var destination = names.Reserve(descriptor.FileName);
                    using var medium = AcquireContentMedium(dataObject, index, destination);
                    await writer.WriteAsync(medium, descriptor.AnnouncedSize, allowAsync: true, cancellationToken);
                    paths.Add(destination);
                }
            }

            _logger.LogInformation(
                "Virtual-file batch materialized into confined staging: itemCount={ItemCount}, byteCount={ByteCount}. User filenames and paths were omitted.",
                paths.Count,
                writer.TotalBytes);
            return new MaterializedVirtualFileBatch(paths, lease);
        }
        catch
        {
            operationResult = unchecked((int)0x80004005);
            if (ownedMedia is not null)
            {
                foreach (var medium in ownedMedia)
                {
                    medium.Dispose();
                }
            }
            if (lease is not null)
            {
                try
                {
                    // EndOperation in finally belongs to the supplying OLE apartment even
                    // when rollback has to await another staging operation.
                    if (!await _stagingLeases.CompleteAsync(lease, CancellationToken.None).ConfigureAwait(asyncOperationStarted))
                    {
                        _logger.LogWarning("Virtual-file staging rollback was deferred; its lease remains durable.");
                    }
                }
                catch (Exception cleanupException) when (cleanupException is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    _logger.LogWarning(cleanupException, "Virtual-file staging rollback could not complete; its lease remains durable.");
                }
            }
            throw;
        }
        finally
        {
            if (asyncOperationStarted)
            {
                try { _ = asyncCapability!.EndOperation(operationResult, nint.Zero, operationResult == 0 ? 1u : 0u); }
                catch (Exception exception)
                {
                    _logger.LogWarning("OLE EndOperation failed: {Category}.", exception.GetType().Name);
                }
            }
        }
    }

    internal Task<bool> CompleteLeaseAsync(
        StagingLease lease,
        CancellationToken cancellationToken = default) =>
        _stagingLeases.CompleteAsync(lease, cancellationToken);

    private IReadOnlyList<VirtualFileDescriptor> ReadDescriptors(IDataObject dataObject)
    {
        var format = CreateFormat(
            _classifier.FileGroupDescriptorWClipboardFormat,
            TYMED.TYMED_HGLOBAL,
            -1);
        if (dataObject.QueryGetData(ref format) != Success)
        {
            throw new InvalidDataException("The virtual-file descriptor format is unavailable.");
        }

        dataObject.GetData(ref format, out var medium);
        try
        {
            if (medium.tymed != TYMED.TYMED_HGLOBAL || medium.unionmember == nint.Zero)
            {
                throw new InvalidDataException("The virtual-file descriptor medium is invalid.");
            }

            var size = checked((long)GlobalSize(medium.unionmember).ToUInt64());
            if (size < sizeof(uint))
                throw new InvalidDataException("The virtual-file descriptor header is incomplete.");
            var pointer = GlobalLock(medium.unionmember);
            if (pointer == nint.Zero)
            {
                throw new InvalidDataException("The virtual-file descriptor memory could not be locked.");
            }

            try
            {
                return ReadDescriptorsFromMemory(pointer, size);
            }
            finally
            {
                _ = GlobalUnlock(medium.unionmember);
            }
        }
        finally
        {
            ReleaseStgMedium(ref medium);
        }
    }

    internal static IReadOnlyList<VirtualFileDescriptor> ReadDescriptorsFromMemory(nint pointer, long size)
    {
        if (pointer == nint.Zero || size < sizeof(uint))
            throw new InvalidDataException("The virtual-file descriptor header is incomplete.");
        var count = Marshal.ReadInt32(pointer);
        var descriptorSize = Marshal.SizeOf<FileDescriptorW>();
        if (count is < 1 or > MaximumItems || sizeof(uint) + (long)count * descriptorSize > size)
            throw new InvalidDataException("The virtual-file descriptor count or size is invalid.");

        var descriptors = new List<VirtualFileDescriptor>(count);
        long totalAnnounced = 0;
        for (var index = 0; index < count; index++)
        {
            var native = Marshal.PtrToStructure<FileDescriptorW>(pointer + sizeof(uint) + index * descriptorSize);
            var safeName = ValidateLeafName(native.FileName);
            // FILEDESCRIPTOR fields are valid only when their corresponding flag
            // is set. Providers may leave unannounced size bytes unspecified.
            long? announcedSize = (native.Flags & 0x40) != 0
                ? ((long)native.FileSizeHigh << 32) | native.FileSizeLow : null;
            if (announcedSize is < 0 or > MaximumFileBytes)
                throw new InvalidDataException("A virtual file announced an unsupported size.");
            totalAnnounced += announcedSize ?? 0;
            if (totalAnnounced > MaximumBatchBytes)
                throw new InvalidDataException("The virtual-file batch announced an unsupported size.");
            descriptors.Add(new VirtualFileDescriptor(safeName, announcedSize));
        }
        return descriptors;
    }

    private OwnedVirtualMedium AcquireContentMedium(
        IDataObject dataObject,
        int index,
        string destination,
        bool marshalForBackground = false)
    {
        var format = CreateFormat(
            _classifier.FileContentsClipboardFormat,
            TYMED.TYMED_ISTREAM | TYMED.TYMED_HGLOBAL,
            index);
        if (dataObject.QueryGetData(ref format) != Success)
        {
            throw new InvalidDataException("A virtual-file content stream is unavailable.");
        }

        dataObject.GetData(ref format, out var medium);
        try
        {
            if (medium.tymed is not (TYMED.TYMED_ISTREAM or TYMED.TYMED_HGLOBAL) || medium.unionmember == nint.Zero)
            {
                throw new InvalidDataException("The virtual-file content medium is invalid.");
            }

            if (marshalForBackground && medium.tymed == TYMED.TYMED_ISTREAM)
            {
                var marshaled = MarshalStreamForBackground(medium.unionmember);
                ReleaseStgMedium(ref medium);
                return OwnedVirtualMedium.FromMarshaledStream(destination, marshaled);
            }

            return new OwnedVirtualMedium(destination, medium);
        }
        catch
        {
            ReleaseStgMedium(ref medium);
            throw;
        }
    }

    private static async Task CopyOwnedMediaAsync(
        IReadOnlyList<OwnedVirtualMedium> media,
        IReadOnlyList<VirtualFileDescriptor> descriptors,
        BatchWriter writer,
        CancellationToken cancellationToken)
    {
        try
        {
            for (var index = 0; index < media.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await writer.WriteAsync(media[index], descriptors[index].AnnouncedSize, allowAsync: false, cancellationToken);
            }
        }
        finally
        {
            foreach (var content in media) content.Dispose();
        }
    }

    // One sequential writer per batch. Keep COM reads and releases on the
    // supplying STA for async sources, or the unmarshaling worker otherwise.
    private sealed class BatchWriter : IDisposable
    {
        private readonly byte[] _buffer;

        public BatchWriter(IReadOnlyList<VirtualFileDescriptor> descriptors, bool onSupplyingThread)
        {
            var chunk = onSupplyingThread ? BufferSize : WorkerBufferSize;
            var largest = descriptors.Max(file => file.AnnouncedSize ?? chunk);
            _buffer = ArrayPool<byte>.Shared.Rent((int)Math.Clamp(largest, 1, chunk));
        }

        public long TotalBytes { get; private set; }

        public async ValueTask WriteAsync(OwnedVirtualMedium content, long? announcedSize,
            bool allowAsync, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remaining = Math.Min(MaximumFileBytes, MaximumBatchBytes - TotalBytes);
            if (announcedSize > remaining) throw new InvalidDataException("A virtual-file batch exceeded its size limit.");
            var limit = announcedSize ?? remaining;
            var memory = content.Medium.tymed == TYMED.TYMED_HGLOBAL;
            // Memory is already chunked. Only short provider stream reads need
            // additional buffering to avoid a write-through flush on every read.
            var outputBuffer = memory ? 1 : (int)Math.Clamp(limit, 1, BufferSize);
            var options = FileOptions.WriteThrough | FileOptions.SequentialScan;
            if (allowAsync) options |= FileOptions.Asynchronous;
            await using var output = new FileStream(content.Destination, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, outputBuffer, options);
            long written;
            if (memory)
            {
                written = await CopyGlobalMemoryAsync(content.Medium.unionmember, output, announcedSize, limit,
                    allowAsync, cancellationToken);
            }
            else
            {
                var marshaled = content.TryTakeMarshaledStream(out var packet);
                var pointer = marshaled ? UnmarshalStream(packet) : content.Medium.unionmember;
                written = await CopyComStreamAsync(pointer, output, limit, allowAsync, marshaled, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (announcedSize.HasValue && written != announcedSize)
                throw new InvalidDataException("A virtual file ended before its declared size.");
            TotalBytes += written;
        }

        private static nint UnmarshalStream(nint packet)
        {
            var interfaceId = IStreamInterfaceId;
            var result = CoGetInterfaceAndReleaseStream(packet, ref interfaceId, out var stream);
            if (result < 0)
            {
                if (stream != nint.Zero) _ = Marshal.Release(stream);
                Marshal.ThrowExceptionForHR(result);
            }
            if (stream == nint.Zero) throw new COMException("The OLE content stream could not be unmarshaled.");
            return stream;
        }

        private async ValueTask<long> CopyComStreamAsync(nint unknown, Stream destination, long limit,
            bool allowAsync, bool releaseInterfacePointer, CancellationToken cancellationToken)
        {
            nint countPointer = 0;
            IStream? stream = null;
            long total = 0;
            try
            {
                // No prior rental or file contents are exposed to the next provider.
                Array.Clear(_buffer);
                countPointer = Marshal.AllocCoTaskMem(sizeof(int));
                stream = (IStream)Marshal.GetObjectForIUnknown(unknown);
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var requested = (int)Math.Min(_buffer.Length, limit - total + 1);
                    Marshal.WriteInt32(countPointer, -1);
                    stream.Read(_buffer, requested, countPointer);
                    var count = Marshal.ReadInt32(countPointer);
                    if (count < 0 || count > requested) throw new InvalidDataException("Invalid virtual stream read count.");
                    if (count == 0) return total;
                    total += count;
                    if (total > limit) throw new InvalidDataException("A virtual-file stream exceeded its size limit.");
                    await WriteChunkAsync(destination, count, allowAsync, cancellationToken);
                }
            }
            finally
            {
                Marshal.FreeCoTaskMem(countPointer);
                if (stream is not null && Marshal.IsComObject(stream)) _ = Marshal.ReleaseComObject(stream);
                if (releaseInterfacePointer) _ = Marshal.Release(unknown);
            }
        }

        private async ValueTask<long> CopyGlobalMemoryAsync(nint memory, Stream destination,
            long? announcedSize, long limit, bool allowAsync, CancellationToken cancellationToken)
        {
            // GlobalSize is the allocation capacity. A provider can round it
            // up beyond FD_FILESIZE, including for a legitimate empty file.
            var capacity = checked((long)GlobalSize(memory).ToUInt64());
            if (capacity > MaximumFileBytes || (capacity == 0 && Marshal.GetLastPInvokeError() != 0))
                throw new InvalidDataException("The virtual-file memory size is invalid.");
            var length = announcedSize ?? capacity;
            if (length > capacity || length > limit)
                throw new InvalidDataException("The virtual-file memory length is inconsistent with its size limit.");
            if (length == 0)
            {
                if (allowAsync) await Task.Yield();
                return 0;
            }
            var pointer = GlobalLock(memory);
            if (pointer == nint.Zero) throw new InvalidDataException("The virtual-file memory could not be locked.");
            try
            {
                for (long offset = 0; offset < length;)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var count = (int)Math.Min(_buffer.Length, length - offset);
                    Marshal.Copy(pointer + checked((int)offset), _buffer, 0, count);
                    await WriteChunkAsync(destination, count, allowAsync, cancellationToken);
                    offset += count;
                }
                return length;
            }
            finally
            {
                _ = GlobalUnlock(memory);
            }
        }

        private async ValueTask WriteChunkAsync(Stream destination, int count,
            bool allowAsync, CancellationToken cancellationToken)
        {
            if (!allowAsync)
            {
                destination.Write(_buffer, 0, count);
                return;
            }

            var write = destination.WriteAsync(_buffer.AsMemory(0, count), cancellationToken);
            var synchronous = write.IsCompleted;
            await write;
            if (synchronous) await Task.Yield();
        }

        public void Dispose() => ArrayPool<byte>.Shared.Return(_buffer, clearArray: true);
    }

    private sealed class BatchNames(string root)
    {
        private readonly string _prefix = root + Path.DirectorySeparatorChar;
        private readonly HashSet<string> _reserved = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> _nextSuffix = new(StringComparer.OrdinalIgnoreCase);

        public string Reserve(string leafName)
        {
            var stem = Path.GetFileNameWithoutExtension(leafName);
            var extension = Path.GetExtension(leafName);
            for (var suffix = _nextSuffix.GetValueOrDefault(leafName); suffix < 10_000; suffix++)
            {
                var name = suffix == 0 ? leafName : $"{stem} ({suffix}){extension}";
                var candidate = Path.GetFullPath(Path.Combine(root, name));
                if (!candidate.StartsWith(_prefix, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("A virtual filename escaped the staging root.");
                if (!_reserved.Add(candidate) || File.Exists(candidate) || Directory.Exists(candidate)) continue;
                _nextSuffix[leafName] = suffix + 1;
                return candidate;
            }
            throw new IOException("A unique virtual filename could not be allocated.");
        }
    }

    private static string ValidateLeafName(string? name)
    {
        var trimmed = name?.Trim().TrimEnd('.') ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmed) ||
            !string.Equals(Path.GetFileName(trimmed), trimmed, StringComparison.Ordinal) ||
            trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new InvalidDataException("A virtual filename was unsafe.");
        }
        return trimmed;
    }

    private static FORMATETC CreateFormat(short format, TYMED medium, int index) => new()
    {
        cfFormat = format,
        dwAspect = DVASPECT.DVASPECT_CONTENT,
        lindex = index,
        ptd = nint.Zero,
        tymed = medium,
    };

    internal readonly record struct VirtualFileDescriptor(string FileName, long? AnnouncedSize);

    private sealed class OwnedVirtualMedium(string destination, STGMEDIUM medium) : IDisposable
    {
        private STGMEDIUM _medium = medium;
        private nint _marshaledStream;

        private OwnedVirtualMedium(string destination, nint marshaledStream)
            : this(destination, default(STGMEDIUM))
        {
            _marshaledStream = marshaledStream;
        }

        public string Destination { get; } = destination;

        public STGMEDIUM Medium => _medium;

        public static OwnedVirtualMedium FromMarshaledStream(string destination, nint marshaledStream)
        {
            if (marshaledStream == nint.Zero) throw new ArgumentException("A marshaled stream is required.", nameof(marshaledStream));
            return new OwnedVirtualMedium(destination, marshaledStream);
        }

        public bool TryTakeMarshaledStream(out nint marshaledStream)
        {
            marshaledStream = Interlocked.Exchange(ref _marshaledStream, nint.Zero);
            return marshaledStream != nint.Zero;
        }

        public void Dispose()
        {
            var marshaledStream = Interlocked.Exchange(ref _marshaledStream, nint.Zero);
            if (marshaledStream != nint.Zero)
            {
                // Releasing only the packet stream leaks its marshaled interface reference.
                // Consume the packet even when cancellation prevents reading the content;
                // this works on either apartment and releases the packet on failure too.
                var interfaceId = IStreamInterfaceId;
                var result = CoGetInterfaceAndReleaseStream(marshaledStream, ref interfaceId, out var stream);
                if (stream != nint.Zero) _ = Marshal.Release(stream);
                if (result < 0) System.Diagnostics.Debug.WriteLine($"OLE marshal cleanup failed: 0x{result:X8}.");
            }

            if (_medium.unionmember == nint.Zero)
            {
                return;
            }

            var medium = _medium;
            _medium = default;
            ReleaseStgMedium(ref medium);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FileDescriptorW
    {
        public uint Flags;
        public Guid ClassId;
        public int SizeX;
        public int SizeY;
        public int PointX;
        public int PointY;
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string FileName;
    }

    [ComImport]
    [Guid("3D8B0590-F691-11D2-8EA9-006097DF5BD4")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IDataObjectAsyncCapability
    {
        [PreserveSig] int SetAsyncMode([MarshalAs(UnmanagedType.Bool)] bool asyncMode);
        [PreserveSig] int GetAsyncMode([MarshalAs(UnmanagedType.Bool)] out bool asyncMode);
        [PreserveSig] int StartOperation(nint bindContext);
        [PreserveSig] int InOperation([MarshalAs(UnmanagedType.Bool)] out bool inOperation);
        [PreserveSig] int EndOperation(int result, nint bindContext, uint effects);
    }

    [DllImport("ole32.dll")]
    private static extern void ReleaseStgMedium(ref STGMEDIUM medium);

    private static readonly Guid IStreamInterfaceId = new("0000000C-0000-0000-C000-000000000046");

    [DllImport("ole32.dll")]
    private static extern int CoMarshalInterThreadInterfaceInStream(
        ref Guid riid,
        nint pUnk,
        out nint ppStm);

    [DllImport("ole32.dll")]
    private static extern int CoGetInterfaceAndReleaseStream(
        nint pStm,
        ref Guid riid,
        out nint ppv);

    private static nint MarshalStreamForBackground(nint stream)
    {
        var interfaceId = IStreamInterfaceId;
        var result = CoMarshalInterThreadInterfaceInStream(ref interfaceId, stream, out var marshaled);
        if (result < 0)
        {
            // The OLE API normally returns a null output on failure, but release a defensive
            // non-null result as an interface pointer if a non-conforming provider leaves one.
            if (marshaled != nint.Zero) _ = Marshal.Release(marshaled);
            Marshal.ThrowExceptionForHR(result);
        }

        return marshaled;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GlobalLock(nint memory);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(nint memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nuint GlobalSize(nint memory);
}
