using System.Buffers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.IO.Compression;
using DropSpace.Core.Abstractions;
using DropSpace.Core.Lyrics;
using DropSpace.Infrastructure.Downloads;
using DropSpace.Infrastructure.Storage;

namespace DropSpace.Infrastructure.Lyrics;

/// <summary>The app embeds the trusted component inventory. It never downloads
/// an executable URL from a profile or negotiates an app version with a worker.</summary>
public sealed class CudaLyricsRuntimePackage
{
    // Preserve the existing DLC command identifier. It is not a worker version.
    public const string PackageId = "llama-cpp-v0.5.0-cuda13-win-x64-v1";
    public const string ResourcePrefix = "DropSpace.CudaLyricsRuntime.";
    public const string ManifestResourceName = ResourcePrefix + "cuda-runtime-manifest.json";
    public const string DownloadResourceName = ResourcePrefix + "cuda-runtime-download.json";
    public const string ExecutableName = "plain-lyrics-worker-cuda.exe";
    private const string Family = "cuda13";
    private const string Releases = "https://github.com/airanluo-dot/DropSpace/releases/download/";
    private const string PreviousManifest = "da8742d806541edf452061eec408f645be704445952a93895bc8e9d6a200215a";
    private static readonly string[] Names = [ExecutableName, "cublas64_13.dll", "cublasLt64_13.dll"];
    private static readonly string[] Notices = ["LICENSE-llama.cpp", "LICENSE-CUDA.txt"];
    private static readonly FileEntry[] Previous =
    [
        new(ExecutableName, 134269440, "ba0364858c09b5ee0b3309e352bb9c042db52f55f5f32cefe92b196f65c2fe12"),
        new(Names[1], 54942320, "1119dbca0a808e0c8850bb4221e330daf0b5ddb348d62d37b6ac533854723df9"),
        new(Names[2], 492752496, "0f5bc315fef706b5626248ebd74e8a48a9e82fa2f0cad38330f5f70984913107"),
    ];
    private static readonly SemaphoreSlim ExtractionGate = new(1, 1);
    private readonly string _root;
    private readonly HttpRangeDownloader _downloads;
    private readonly Lazy<Inventory> _inventory;
    private volatile bool _needsRepair;
    private readonly Func<string, Stream?> _openResource;

    private sealed record FileEntry(string Name, long Bytes, string Sha256);
    private sealed record Package(FileEntry Zip, Uri Url, FileEntry[] Members);
    private sealed record Inventory(string ComponentId, FileEntry Manifest, FileEntry[] Binaries,
        FileEntry[] Notices, Package Worker, Package Libraries, string Directory);

    public CudaLyricsRuntimePackage(Assembly assembly, string cacheRoot, HttpRangeDownloader? downloads = null)
        : this((assembly ?? throw new ArgumentNullException(nameof(assembly))).GetManifestResourceStream, cacheRoot, downloads) { }

    internal CudaLyricsRuntimePackage(Func<string, Stream?> openResource, string cacheRoot, HttpRangeDownloader? downloads = null)
    {
        _openResource = openResource ?? throw new ArgumentNullException(nameof(openResource));
        _root = Path.GetFullPath(cacheRoot);
        _downloads = downloads ?? new();
        _inventory = new(ReadInventory);
    }

    private byte[] Resource(string key)
    {
        using var stream = _openResource(key) ?? throw new FileNotFoundException("The CUDA inventory is unavailable.");
        if (stream.Length is <= 0 or > 16384) throw Invalid();
        var data = new byte[stream.Length];
        stream.ReadExactly(data);
        return data;
    }

    private Inventory ReadInventory()
    {
        try
        {
            var raw = Resource(ManifestResourceName);
            using var manifest = JsonDocument.Parse(raw);
            using var download = JsonDocument.Parse(Resource(DownloadResourceName));
            var inner = manifest.RootElement;
            var outer = download.RootElement;
            var component = inner.GetProperty("runtimeId").GetString();
            if (string.IsNullOrEmpty(component) || component.Length > 120 ||
                !component.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '.') ||
                outer.GetProperty("schemaVersion").GetInt32() != 3 || inner.GetProperty("schemaVersion").GetInt32() != 1 ||
                outer.GetProperty("runtimeId").GetString() != component ||
                outer.GetProperty("repository").GetString() != "airanluo-dot/DropSpace" ||
                outer.GetProperty("componentRelease").GetProperty("tag").GetString() != "cuda-" + component ||
                outer.GetProperty("platform").GetString() != "win-x64" ||
                !Compatible(inner) || !Compatible(outer) ||
                !IsHash(inner.GetProperty("workerSourceSha256").GetString()) ||
                inner.GetProperty("workerSourceSha256").GetString() != outer.GetProperty("workerSourceSha256").GetString())
                throw Invalid();
            var trusted = FileIdentity(outer.GetProperty("manifest"), "cuda-runtime-manifest.json", 16384);
            if (trusted.Bytes != raw.Length || Convert.ToHexStringLower(SHA256.HashData(raw)) != trusted.Sha256) throw Invalid();
            var files = Entries(inner, "files", Names, 805_306_368);
            if (files[0].Bytes > 536_870_912 || files[1].Bytes > 536_870_912 || files.Sum(f => f.Bytes) > 1_073_741_824 ||
                !files.SequenceEqual(Entries(outer, "files", Names, 805_306_368))) throw Invalid();
            var notices = Entries(outer, "notices", Notices, 16_777_216);
            var libraryKey = Combine(files.Skip(1));
            var worker = Archive(outer.GetProperty("worker"), "DropSpace-CUDA-Worker-" + component + ".zip",
                "cuda-" + component, [files[0], trusted, .. notices]);
            var libraries = Archive(outer.GetProperty("libraries"), "DropSpace-cuBLAS13-" + libraryKey[..16] + ".zip",
                "cuda-" + component, [files[1], files[2], notices[1]]);
            return new(component, trusted, files, notices, worker, libraries, Path.Combine(Family, Combine(files)));
        }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException or JsonException)
        { throw Invalid(); }
    }

    private static string Combine(IEnumerable<FileEntry> files) => Convert.ToHexStringLower(
        SHA256.HashData(Encoding.ASCII.GetBytes(string.Join(":", files.Select(file => file.Sha256)))));

    private static bool Compatible(JsonElement node) => node.GetProperty("backend").GetString() == "cuda" &&
        node.GetProperty("protocol").GetInt32() == PersistentPlainLyricsRunner.ProtocolVersion &&
        node.GetProperty("profile").GetString() == PersistentPlainLyricsRunner.ResidentProfileId;

    private static Package Archive(JsonElement value, string name, string tag, FileEntry[] members)
    {
        var zip = FileIdentity(value, name, 1_073_741_824);
        var uri = Releases + tag + "/" + name;
        if (value.GetProperty("url").GetString() != uri) throw Invalid();
        return new(zip, new Uri(uri), members);
    }

    private static FileEntry[] Entries(JsonElement root, string property, string[] names, long limit)
    {
        var entries = root.GetProperty(property);
        if (entries.GetArrayLength() != names.Length) throw Invalid();
        return names.Select((name, index) => FileIdentity(entries[index], name, limit)).ToArray();
    }

    private static FileEntry FileIdentity(JsonElement file, string name, long maximum)
    {
        var hash = file.GetProperty("sha256").GetString();
        var length = file.GetProperty("bytes").GetInt64();
        if (file.GetProperty("name").GetString() != name || !IsHash(hash) || length <= 0 || length > maximum)
            throw Invalid();
        return new(name, length, hash!);
    }

    private static bool IsHash(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    private static InvalidDataException Invalid() => new("Invalid CUDA component identity, payload or protocol.");
    private static string PreviousDirectory => Path.Combine(PackageId, PreviousManifest);
    public string GetManifestCacheIdentity() => _inventory.Value.Manifest.Sha256;
    public long InstalledBytes => _inventory.Value.Binaries.Sum(file => file.Bytes);
    public long DownloadBytes => _inventory.Value.Worker.Zip.Bytes + _inventory.Value.Libraries.Zip.Bytes;

    private bool Present(string directory, IEnumerable<FileEntry> files) => files.All(file =>
    {
        var path = Path.Combine(_root, directory, file.Name);
        return File.Exists(path) && new FileInfo(ReparseSafePathPolicy.ResolveExistingContainedPath(_root, path)).Length == file.Bytes;
    });

    private bool CurrentInstalled(Inventory inventory) =>
        !_needsRepair && Present(inventory.Directory, inventory.Binaries) && Present(inventory.Directory, inventory.Notices);

    public bool HasInstalledFiles => HasCompatibleFiles(null);

    internal bool HasCompatibleFiles(string? verifiedModelSha)
    {
        try
        {
            var inventory = _inventory.Value;
            return CurrentInstalled(inventory) ||
                AiLyricsModelCatalog.IsPrevious(AiLyricsModelCatalog.FindRunnableByHash(verifiedModelSha)) &&
                Present(PreviousDirectory, Previous);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        { return false; }
    }

    public async Task<string> EnsureWorkerAsync(CancellationToken token)
    {
        using var lease = await OpenWorkerLeaseAsync(token).ConfigureAwait(false);
        return lease.ExecutablePath;
    }

    internal Task<LyricsComponentLease> OpenWorkerLeaseAsync(CancellationToken token) => OpenWorkerLeaseAsync(null, token);

    internal async Task<LyricsComponentLease> OpenWorkerLeaseAsync(string? modelHash, CancellationToken token)
    {
        await ExtractionGate.WaitAsync(token).ConfigureAwait(false);
        var leases = new List<FileStream>(Names.Length);
        try
        {
            var inventory = _inventory.Value;
            var current = CurrentInstalled(inventory);
            var legacy = AiLyricsModelCatalog.IsPrevious(AiLyricsModelCatalog.FindRunnableByHash(modelHash)) &&
                !current && Present(PreviousDirectory, Previous);
            if (!legacy && !current) throw new InvalidDataException("CUDA installation is incomplete.");
            var directory = legacy ? PreviousDirectory : inventory.Directory;
            foreach (var file in legacy ? Previous : inventory.Binaries)
            {
                var input = await VerifyAsync(directory, file, token).ConfigureAwait(false);
                if (input is null)
                {
                    // Fail closed for this component. The independent embedded
                    // CPU worker can still run after releasing all GPU handles.
                    if (!legacy) _needsRepair = true;
                    throw new IOException("CUDA installation needs repair.");
                }
                leases.Add(input);
            }
            token.ThrowIfCancellationRequested();
            return new(Path.Combine(_root, directory, ExecutableName), legacy ? PackageId : inventory.ComponentId, leases);
        }
        catch
        {
            foreach (var handle in leases) handle.Dispose();
            throw;
        }
        finally { ExtractionGate.Release(); }
    }

    private async Task<FileStream?> VerifyAsync(string directory, FileEntry file, CancellationToken token)
    {
        var path = Path.Combine(_root, directory, file.Name);
        if (!File.Exists(path)) return null;
        ReparseSafePathPolicy.ResolveExistingContainedPath(_root, path);
        return await FileFingerprint.OpenVerifiedAsync(path, file.Bytes, Convert.FromHexString(file.Sha256), token)
            .ConfigureAwait(false);
    }

    // All ownership checks, including removal, are limited to our known
    // component file names in hash-addressed directories.
    private IEnumerable<string> Directories()
    {
        foreach (var name in new[] { Family, PackageId })
        {
            var path = Path.Combine(_root, name);
            if (!Directory.Exists(path)) continue;
            foreach (var directory in Directory.EnumerateDirectories(ReparseSafePathPolicy.ResolveExistingContainedPath(_root, path)))
            {
                if (!IsHash(Path.GetFileName(directory))) continue;
                yield return ReparseSafePathPolicy.ResolveExistingContainedPath(_root, directory);
            }
        }
    }

    private IEnumerable<string> OwnedArtifactPaths()
    {
        foreach (var directory in Directories())
        {
            foreach (var artifact in DownloadStorage.Artifacts(Path.Combine(directory, "download.zip.partial"))) yield return artifact;
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                var name = Path.GetFileName(file);
                var partial = name.EndsWith(".partial", StringComparison.Ordinal) &&
                    Guid.TryParseExact(name.Split('.')[0], "N", out _) &&
                    (name.EndsWith(".zip.partial", StringComparison.Ordinal) ||
                     name.EndsWith(".notice.partial", StringComparison.Ordinal) || name.Length == 40);
                if (Names.Contains(name, StringComparer.Ordinal) || Notices.Contains(name, StringComparer.Ordinal) || partial)
                    yield return ReparseSafePathPolicy.ResolveExistingContainedPath(_root, file);
            }
        }
    }

    public long GetOwnedArtifactBytes() => OwnedArtifactPaths().Sum(path => new FileInfo(path).Length);

    public Task<DlcPackageInspection> InspectAsync(CancellationToken token) => Task.Run(async () =>
    {
        await ExtractionGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var inventory = _inventory.Value;
            var installed = CurrentInstalled(inventory);
            long bytes = 0;
            var any = false;
            foreach (var path in OwnedArtifactPaths())
            {
                token.ThrowIfCancellationRequested();
                any = true;
                bytes = checked(bytes + new FileInfo(path).Length);
            }
            var canUpdate = !installed && !_needsRepair && Present(PreviousDirectory, Previous) &&
                inventory.Binaries.Skip(1).SequenceEqual(Previous.Skip(1));
            return new DlcPackageInspection(installed, any, bytes)
            {
                UpdateDownloadBytes = canUpdate ? inventory.Worker.Zip.Bytes : null,
            };
        }
        finally { ExtractionGate.Release(); }
    }, token);

    public async Task RemoveAsync(CancellationToken token)
    {
        await ExtractionGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            foreach (var file in OwnedArtifactPaths().ToArray())
            {
                token.ThrowIfCancellationRequested();
                File.Delete(ReparseSafePathPolicy.ResolveOwnedFilePathForDeletion(_root, Path.GetRelativePath(_root, file)));
            }
            foreach (var directory in Directories()) DownloadStorage.Clean(Path.Combine(directory, "download.zip.partial"));
        }
        finally { ExtractionGate.Release(); }
    }

    public async Task DownloadAsync(bool consent, IProgress<double>? progress, CancellationToken token)
    {
        if (!consent) throw new InvalidOperationException("Explicit CUDA component download consent is required.");
        await ExtractionGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var inventory = _inventory.Value;
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(TimeSpan.FromMinutes(30));
            token = budget.Token;
            var missing = new HashSet<string>(StringComparer.Ordinal);
            var previous = Directories().Where(directory => !string.Equals(directory, Path.Combine(_root, inventory.Directory),
                StringComparison.OrdinalIgnoreCase)).ToArray();
            foreach (var file in inventory.Binaries.Concat(inventory.Notices))
            {
                token.ThrowIfCancellationRequested();
                await using var existing = await VerifyAsync(inventory.Directory, file, token).ConfigureAwait(false);
                if (existing is null && !await ReuseAsync(inventory.Directory, file, previous, token).ConfigureAwait(false))
                    missing.Add(file.Name);
            }

            // Only the executable group contains the worker's license. Both
            // downloads include NVIDIA's notice, so it never forces a DLL fetch.
            var downloads = new List<Package>(2);
            if (missing.Contains(ExecutableName) || Notices.Any(missing.Contains)) downloads.Add(inventory.Worker);
            if (missing.Contains(Names[1]) || missing.Contains(Names[2])) downloads.Add(inventory.Libraries);
            var total = downloads.Sum(item => item.Zip.Bytes);
            long completed = 0;
            foreach (var package in downloads)
            {
                await InstallAsync(inventory, package, missing, new DownloadManager.InlineProgress(value =>
                    progress?.Report((double)(completed + value.DownloadedBytes) / total * .95)), token).ConfigureAwait(false);
                completed += package.Zip.Bytes;
            }
            if (missing.Count != 0) throw Invalid();
            _needsRepair = false;
            progress?.Report(1);
        }
        finally { ExtractionGate.Release(); }
    }

    private async Task<bool> ReuseAsync(string relative, FileEntry file, IEnumerable<string> previous, CancellationToken token)
    {
        foreach (var directory in previous)
        {
            if (file.Name == ExecutableName && Path.GetFileName(directory) == PreviousManifest) continue;
            var candidate = Path.Combine(directory, file.Name);
            if (!File.Exists(candidate) || new FileInfo(candidate).Length != file.Bytes) continue;
            var prior = Path.GetRelativePath(_root, directory);
            await using var input = await VerifyAsync(prior, file, token).ConfigureAwait(false);
            if (input is null) continue;
            // Keep the previous install intact for rollback. Do not mutate the
            // source, even when an update is cancelled after a local copy.
            var temp = Prepare(relative, Guid.NewGuid().ToString("N") + ".partial");
            try
            {
                await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 131072, FileOptions.Asynchronous))
                    await input.CopyToAsync(output, token).ConfigureAwait(false);
                await CommitAsync(relative, file, temp, token).ConfigureAwait(false);
                return true;
            }
            finally { DeletePartial(temp); }
        }
        return false;
    }

    private string Prepare(string directory, string name) =>
        ReparseSafePathPolicy.PrepareContainedFileDestination(_root, Path.Combine(directory, name));

    private async Task CommitAsync(string directory, FileEntry entry, string temp, CancellationToken token)
    {
        var path = Prepare(directory, entry.Name);
        await using (var verified = await FileFingerprint.OpenVerifiedAsync(temp, entry.Bytes,
            Convert.FromHexString(entry.Sha256), token).ConfigureAwait(false))
            if (verified is null) throw Invalid();
        token.ThrowIfCancellationRequested();
        ReparseSafePathPolicy.RevalidatePreparedDestination(_root, path);
        File.Move(temp, path, true);
    }

    private async Task InstallAsync(Inventory inventory, Package package, HashSet<string> missing,
        IProgress<DropSpace.Core.Downloads.TrackProgress> progress, CancellationToken token)
    {
        var archivePath = Prepare(Path.Combine(Family, package.Zip.Sha256), "download.zip.partial");
        var required = DownloadStorage.RemainingBodyBytes(archivePath, package.Zip.Bytes) +
            package.Members.Where(entry => missing.Contains(entry.Name)).Sum(entry => entry.Bytes);
        if (new DriveInfo(Path.GetPathRoot(_root)!).AvailableFreeSpace < required + 64L * 1024 * 1024)
            throw new IOException("Insufficient free space for CUDA components.");
        using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var policy = new DownloadRequestPolicy(client, destination => destination.Scheme == Uri.UriSchemeHttps &&
            destination.IsDefaultPort && destination.UserInfo.Length == 0 && (destination == package.Url ||
                destination.Host is "release-assets.githubusercontent.com" or "objects.githubusercontent.com"),
            request => request.Headers.UserAgent.ParseAdd("DropSpace"));
        var tempFiles = new List<(FileEntry Entry, string Path)>();
        var complete = false;
        try
        {
            await using var archive = await _downloads.DownloadArchiveAsync(package.Url, archivePath, policy,
                progress, token, package.Zip.Bytes, package.Zip.Sha256).ConfigureAwait(false);
            using var zip = new ZipArchive(archive, ZipArchiveMode.Read);
            if (zip.Entries.Count != package.Members.Length ||
                !zip.Entries.Select(item => item.FullName).ToHashSet(StringComparer.Ordinal)
                    .SetEquals(package.Members.Select(entry => entry.Name))) throw Invalid();

            using var owner = MemoryPool<byte>.Shared.Rent(128 * 1024);
            foreach (var entry in package.Members)
            {
                var part = zip.GetEntry(entry.Name)!;
                if (part.Length != entry.Bytes || ((part.ExternalAttributes >> 16) & 0xf000) == 0xa000) throw Invalid();
                if (!missing.Contains(entry.Name))
                {
                    using var content = part.Open();
                    if (!CryptographicOperations.FixedTimeEquals(await SHA256.HashDataAsync(content, token).ConfigureAwait(false),
                        Convert.FromHexString(entry.Sha256))) throw Invalid();
                    continue;
                }
                var temp = Prepare(inventory.Directory, Guid.NewGuid().ToString("N") + ".partial");
                tempFiles.Add((entry, temp));
                await ExtractAsync(part, temp, entry.Bytes, owner.Memory, token).ConfigureAwait(false);
            }
            foreach (var item in tempFiles)
            {
                await CommitAsync(inventory.Directory, item.Entry, item.Path, token).ConfigureAwait(false);
                missing.Remove(item.Entry.Name);
            }
            complete = true;
        }
        finally
        {
            foreach (var item in tempFiles) DeletePartial(item.Path);
            if (complete) DownloadStorage.Clean(archivePath);
        }
    }

    private static async Task ExtractAsync(ZipArchiveEntry entry, string path, long bytes, Memory<byte> buffer, CancellationToken token)
    {
        if (entry.Length != bytes) throw new InvalidDataException("CUDA component size mismatch.");
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous);
        await using var input = entry.Open();
        while (bytes > 0)
        {
            var block = buffer[..(int)Math.Min(bytes, buffer.Length)];
            await input.ReadExactlyAsync(block, token).ConfigureAwait(false);
            await output.WriteAsync(block, token).ConfigureAwait(false);
            bytes -= block.Length;
        }
        if (await input.ReadAsync(buffer[..1], token).ConfigureAwait(false) != 0)
            throw new InvalidDataException("CUDA component exceeded its trusted size.");
    }

    private static void DeletePartial(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { System.Diagnostics.Trace.TraceWarning("CUDA partial cleanup needs retry ({0})", error.GetType().Name); }
    }

}
