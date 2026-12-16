using DropSpace.Core.Downloads;
using DropSpace.Infrastructure.Downloads;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using DropSpace.Core.Lyrics;
using DropSpace.Core.Abstractions;
using DropSpace.Infrastructure.Storage;

namespace DropSpace.Infrastructure.Lyrics;

public sealed class AiModelPackageService : IDisposable
{
    private readonly HttpClient _client;
    private readonly HttpRangeDownloader _downloads;
    private readonly bool _ownsDownloads;
    private readonly string _root;
    private readonly Func<string, AiLyricsModelDescriptor?> _resolve;
    private readonly Func<string, long> _availableFreeSpace;
    private readonly Func<AiLyricsModelDescriptor, IReadOnlyList<AiModelDeliveryManifest.Part>?> _delivery;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private bool _disposed;

    public AiModelPackageService(string root, HttpRangeDownloader? downloads = null) : this(root,
        new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }, AiLyricsModelCatalog.Find, downloads: downloads) { }

    internal AiModelPackageService(string root, HttpMessageHandler handler, Func<string, AiLyricsModelDescriptor?> resolve,
        Func<string, long>? availableFreeSpace = null, HttpRangeDownloader? downloads = null,
        Func<AiLyricsModelDescriptor, IReadOnlyList<AiModelDeliveryManifest.Part>?>? delivery = null)
    {
        _root = Path.GetFullPath(root);
        _downloads = downloads ?? new();
        _ownsDownloads = downloads is null;
        _resolve = resolve;
        _delivery = delivery ?? AiModelDeliveryManifest.Find;
        _availableFreeSpace = availableFreeSpace ?? (path => new DriveInfo(Path.GetPathRoot(path)!).AvailableFreeSpace);
        _client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public Task<string?> GetInstalledPathAsync(string modelId, CancellationToken token) =>
        GetInstalledPathAsync(modelId, token, beforeVerification: null);

    internal async Task<string?> GetInstalledPathAsync(string modelId, CancellationToken token,
        Action<AiLyricsModelDescriptor>? beforeVerification)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var model = _resolve(modelId);
        if (model is null || !Directory.Exists(_root)) return null;
        var path = Path.Combine(_root, model.Sha256 + ".gguf");
        if (!File.Exists(path)) return null;
        ReparseSafePathPolicy.ResolveExistingContainedPath(_root, path);
        return await VerifyAsync(path, model, token, beforeVerification).ConfigureAwait(false) ? path : null;
    }

    // Metadata check only. A resident activation requires the complete SHA-256
    // under a retained read handle immediately before starting its process.
    internal string? GetResidentCandidate(AiLyricsModelDescriptor model, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        token.ThrowIfCancellationRequested();
        if (_resolve(model.Id) != model) throw new InvalidDataException("Unknown resident model.");
        var file = Path.Combine(_root, model.Sha256 + ".gguf");
        if (!File.Exists(file)) return null;
        var path = ReparseSafePathPolicy.ResolveExistingContainedPath(_root, file);
        return new FileInfo(path).Length == model.Bytes ? path : null;
    }

    // Prefer the requested download. A missing replacement may reuse the
    // previous tier only. Its complete hash is still verified before launch.
    public string ResolveInstalledSelection(string selected)
    {
        var previous = AiLyricsModelCatalog.PreviousFor(selected);
        if (previous is null || AiLyricsModelCatalog.FindSelectable(selected) is not { } current ||
            GetResidentCandidate(current, default) is not null) return selected;
        return GetResidentCandidate(previous, default) is not null ? previous.Id : selected;
    }

    public bool HasArtifacts(string modelId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var model = _resolve(modelId);
        if (model is null || !Directory.Exists(_root)) return false;
        return File.Exists(ReparseSafePathPolicy.ResolveOwnedFilePathForDeletion(_root, model.Sha256 + ".gguf")) ||
            OwnedArtifacts(model).Any();
    }

    public Task<DlcPackageInspection> InspectAsync(string modelId, CancellationToken token) =>
        Task.Run(() => InspectInventoryAsync(modelId, token), token);

    private async Task<DlcPackageInspection> InspectInventoryAsync(string modelId, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var model = _resolve(modelId) ?? throw new ArgumentException("Unknown model.", nameof(modelId));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        await _gate.WaitAsync(stop.Token).ConfigureAwait(false);
        try
        {
            if (!Directory.Exists(_root)) return new(false, false, 0);
            var final = ReparseSafePathPolicy.ResolveOwnedFilePathForDeletion(_root, model.Sha256 + ".gguf");
            var installed = File.Exists(final) && new FileInfo(ReparseSafePathPolicy.ResolveExistingContainedPath(_root, final)).Length == model.Bytes;
            var artifacts = OwnedArtifacts(model).ToArray();
            var bytes = artifacts.Sum(path => new FileInfo(path).Length) + (File.Exists(final) ? new FileInfo(final).Length : 0);
            // Inventory is not execution trust: actual use still verifies the complete model.
            return new(installed, artifacts.Length > 0 || File.Exists(final), bytes);
        }
        finally { _gate.Release(); }
    }

    public async Task DeleteAsync(string modelId, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var model = _resolve(modelId) ?? throw new ArgumentException("Unknown model.", nameof(modelId));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        await _gate.WaitAsync(stop.Token).ConfigureAwait(false);
        try
        {
            stop.Token.ThrowIfCancellationRequested();
            if (!Directory.Exists(_root)) return;
            CleanArtifacts(model);
            foreach (var suffix in new[] { ".gguf", ".partial" })
            {
                var path = ReparseSafePathPolicy.ResolveOwnedFilePathForDeletion(_root, model.Sha256 + suffix);
                File.Delete(path);
            }
        }
        finally { _gate.Release(); }
    }

    public async Task<string> DownloadAsync(string modelId, bool consent, IProgress<double>? progress, CancellationToken token, long additionalDiskBytes = 0, IProgress<TrackProgress>? transferProgress = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!consent) throw new InvalidOperationException("Explicit model download consent is required.");
        if (additionalDiskBytes is < 0 or > 536_870_912) throw new ArgumentOutOfRangeException(nameof(additionalDiskBytes));
        var model = _resolve(modelId) ?? throw new ArgumentException("Unknown model.", nameof(modelId));
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        transferProgress?.Report(new(TrackType.File, 0, model.Bytes, Stage: DownloadStage.Checking));
        await _gate.WaitAsync(budget.Token).ConfigureAwait(false);
        try
        {
            budget.Token.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            budget.CancelAfter(DownloadBudget(model));
            token = budget.Token;
            var final = ReparseSafePathPolicy.PrepareContainedFileDestination(_root, model.Sha256 + ".gguf");
            var partial = ReparseSafePathPolicy.PrepareContainedFileDestination(_root, model.Sha256 + ".partial");
            if (await VerifyAsync(final, model, token).ConfigureAwait(false)) return final;
            var parts = _delivery(model);
            // A preallocated multi-part file can be full length with holes.
            // Verify each region instead of discarding healthy siblings.
            if (parts is { Count: > 1 })
                return await DownloadMirrorAsync(model, parts, final, partial, progress, transferProgress, token, additionalDiskBytes).ConfigureAwait(false);
            if (File.Exists(partial) && new FileInfo(partial).Length >= model.Bytes)
            {
                if (await VerifyAsync(partial, model, token).ConfigureAwait(false))
                {
                    token.ThrowIfCancellationRequested();
                    ReparseSafePathPolicy.RevalidatePreparedDestination(_root, final);
                    File.Move(partial, final, true);
                    CleanAfterPublication(model);
                    return final;
                }
                File.Delete(partial);
            }
            if (parts is not null)
                return await DownloadMirrorAsync(model, parts, final, partial, progress, transferProgress, token, additionalDiskBytes).ConfigureAwait(false);
            // Legacy continuous partials without a strong-validator sidecar are restarted by
            // the engine. A complete legacy partial was already accepted only after SHA256 above.
            RequireSpace(DownloadStorage.RemainingBodyBytes(partial, model.Bytes), additionalDiskBytes);
            var policy = new DownloadRequestPolicy(_client, uri => uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
                (uri.Host == "huggingface.co" || uri.Host.EndsWith(".huggingface.co", StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith(".hf.co", StringComparison.OrdinalIgnoreCase)));
            await _downloads.DownloadAsync(model.DownloadUri, partial, policy,
                new DownloadManager.InlineProgress(value => { progress?.Report((double)value.DownloadedBytes / model.Bytes); transferProgress?.Report(value); }),
                token, model.Bytes, model.Sha256).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            ReparseSafePathPolicy.RevalidatePreparedDestination(_root, partial);
            ReparseSafePathPolicy.RevalidatePreparedDestination(_root, final);
            File.Move(partial, final, true);
            CleanAfterPublication(model);
            return final;
        }
        finally { _gate.Release(); }
    }

    private string PartPath(AiLyricsModelDescriptor model, AiModelDeliveryManifest.Part part) =>
        Path.Combine(_root, $"{model.Sha256}.{AiModelDeliveryManifest.For(model)[..16]}.part{part.Order:D3}");

    private IEnumerable<string> OwnedArtifacts(AiLyricsModelDescriptor model)
    {
        foreach (var path in DownloadStorage.Artifacts(Path.Combine(_root, model.Sha256 + ".partial"))) yield return path;
        foreach (var part in _delivery(model) ?? [])
            foreach (var path in DownloadStorage.Artifacts(PartPath(model, part))) yield return path;
    }

    private void CleanArtifacts(AiLyricsModelDescriptor model)
    {
        DownloadStorage.Clean(Path.Combine(_root, model.Sha256 + ".partial"));
        foreach (var part in _delivery(model) ?? []) DownloadStorage.Clean(PartPath(model, part));
    }

    private void RequireSpace(long remaining, long extra)
    {
        if (_availableFreeSpace(_root) < checked(remaining + extra + 64L * 1024 * 1024))
            throw new IOException("Insufficient space for model download.");
    }

    private async Task<string> DownloadMirrorAsync(AiLyricsModelDescriptor model, IReadOnlyList<AiModelDeliveryManifest.Part> parts,
        string final, string assembly, IProgress<double>? ratio, IProgress<TrackProgress>? progress, CancellationToken token, long extra)
    {
        var run = Guid.NewGuid();
        long completed = 0;
        void Report(TrackProgress value)
        {
            progress?.Report(value with { RunId = run });
            ratio?.Report((double)value.DownloadedBytes / model.Bytes);
        }
        var policy = new DownloadRequestPolicy(_client, AiModelDeliveryManifest.Trusted,
            request => request.Headers.UserAgent.ParseAdd("DropSpace-model-download/1"));
        IProgress<TrackProgress> PartProgress(long offset) => new DownloadManager.InlineProgress(value =>
            Report(value with { DownloadedBytes = offset + value.DownloadedBytes, TotalBytes = model.Bytes,
                Stage = value.Stage == DownloadStage.Completed ? DownloadStage.Verifying : value.Stage }));

        if (parts.Count == 1)
        {
            var part = parts[0];
            if (part.Bytes != model.Bytes || !part.Sha256.Equals(model.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Model mirror does not match the execution catalog.");
            // Only the raw part itself is needed. Publication is a rename.
            DownloadStorage.Clean(assembly);
            var path = DownloadStorage.Safe(_root, PartPath(model, part));
            RequireSpace(DownloadStorage.RemainingBodyBytes(path, model.Bytes), extra);
            await _downloads.DownloadAsync(part.Url, path, policy, PartProgress(0), token, part.Bytes, part.Sha256).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            File.Move(path, assembly, true);
            completed = model.Bytes;
        }
        else
        {
            // Legacy continuous validators must never describe a newly written
            // mirror region. Preserve the payload itself for independent checks.
            File.Delete(DownloadStorage.Safe(_root, assembly + ".resume.json"));
            DownloadStorage.ClearRanges(assembly);
            var existing = File.Exists(assembly) ? new FileInfo(assembly).Length : 0;
            RequireSpace(Math.Max(0, model.Bytes - existing), extra);
            using var output = new VerifiedDownloadAssembly(assembly, model.Bytes);
            foreach (var part in parts)
            {
                token.ThrowIfCancellationRequested();
                var path = DownloadStorage.Safe(_root, PartPath(model, part));
                Report(new(TrackType.File, completed, model.Bytes, Stage: DownloadStage.Checking));
                policy.EnsureTrusted(part.Url);
                if (await RangeDownloadFile.HasMissingBytesAsync(path, part.Url, output.Offset, part.Bytes, token).ConfigureAwait(false) ||
                    !await output.VerifyPartAsync(null, part.Bytes, Convert.FromHexString(part.Sha256), token).ConfigureAwait(false))
                    await _downloads.DownloadPartAsync(part.Url, path, policy, PartProgress(completed), token,
                        part.Bytes, part.Sha256, output).ConfigureAwait(false);
                completed = output.Offset;
                // A verified region survives cancellation and supersedes its old
                // standalone archive and per-HTTP checkpoints.
                DownloadStorage.Clean(path);
            }
            Report(new(TrackType.File, completed, model.Bytes, Stage: DownloadStage.Verifying));
            output.VerifyComplete(model.Sha256);
        }
        token.ThrowIfCancellationRequested();
        Report(new(TrackType.File, completed, model.Bytes, Stage: DownloadStage.Publishing));
        token.ThrowIfCancellationRequested();
        ReparseSafePathPolicy.RevalidatePreparedDestination(_root, assembly);
        ReparseSafePathPolicy.RevalidatePreparedDestination(_root, final);
        File.Move(assembly, final, true);
        CleanAfterPublication(model);
        Report(new(TrackType.File, completed, model.Bytes, Stage: DownloadStage.Completed));
        return final;
    }

    private void CleanAfterPublication(AiLyricsModelDescriptor model)
    {
        // Publication succeeded. Cleanup is independent and retried by owned inventory/delete.
        try { CleanArtifacts(model); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { System.Diagnostics.Trace.TraceWarning("Model cache cleanup deferred: {0}", error.GetType().Name); }
    }

    // The optional 7B payload is over four times larger. Keep its total transfer and
    // hash-verification budget bounded without changing the 1.8B or per-read budgets.
    internal static TimeSpan DownloadBudget(AiLyricsModelDescriptor model) =>
        model.Id == AiLyricsModelCatalog.ExperimentalLargePlain.Id || model.Id == AiLyricsModelCatalog.PreviousLargePlain.Id
            ? TimeSpan.FromHours(2) : TimeSpan.FromMinutes(30);

    internal static long ValidateDownloadResponse(HttpResponseMessage response, long offset, long expectedBytes)
    {
        response.EnsureSuccessStatusCode();
        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            var range = response.Content.Headers.ContentRange;
            if (range is null || range.Unit != "bytes" || range.From != offset || range.To != expectedBytes - 1 || range.Length != expectedBytes)
                throw new InvalidDataException("Invalid model download range.");
        }
        else if (response.StatusCode == HttpStatusCode.OK) offset = 0;
        else throw new InvalidDataException("Unexpected model download status.");
        if (response.Content.Headers.ContentLength is long length && length != expectedBytes - offset)
            throw new InvalidDataException("Model response size does not match the catalog.");
        return offset;
    }

    private static async Task<bool> VerifyAsync(string path, AiLyricsModelDescriptor model, CancellationToken token,
        Action<AiLyricsModelDescriptor>? beforeVerification = null)
    {
        if (!File.Exists(path) || new FileInfo(path).Length != model.Bytes) return false;
        await using var input = ReparseSafeFileOpen.OpenRead(path, 1);
        if (input.Length != model.Bytes) return false;
        token.ThrowIfCancellationRequested();
        beforeVerification?.Invoke(model);
        var hash = await FileFingerprint.ComputeHashAsync(input, model.Bytes, token).ConfigureAwait(false);
        return CryptographicOperations.FixedTimeEquals(hash, Convert.FromHexString(model.Sha256));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        _client.Dispose();
        if (_ownsDownloads) _downloads.Dispose();
    }
}
