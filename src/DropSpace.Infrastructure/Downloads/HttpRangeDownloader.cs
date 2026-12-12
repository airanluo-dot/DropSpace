using Microsoft.Extensions.Logging;
// File-only adaptation of NovaClip Beta8 HttpRangeDownloader. No media/authentication dependencies.
using System.Net;
using System.Net.Http.Headers;
using DropSpace.Infrastructure.Storage;
using System.Text.Json;
using DropSpace.Core.Downloads;

namespace DropSpace.Infrastructure.Downloads;

public sealed partial class HttpRangeDownloader(ILogger<HttpRangeDownloader>? logger = null) : IDisposable
{
    public DownloadConnectionBudget Connections { get; } = new();
    public DownloadBandwidthLimiter Bandwidth { get; } = new();
    public DownloadTransferBudget Transfers { get; } = new();
    private readonly HttpClient _client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.None }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly HttpTransferDeadline _deadline = new();
    private readonly RetryExecutor _retry = new();
    private sealed record ResumeMetadata(string Identity, string? ETag, long? Length);
    public DownloadRequestPolicy OrdinaryPolicy => new(_client, uri => uri.Scheme is "http" or "https");

    /// <summary>Discard only engine-owned staging files after the caller has awaited the transfer.</summary>
    public static void DeleteStagingFiles(string stagingPath) => DownloadStorage.Clean(stagingPath);

    public Task DownloadAsync(Uri uri, string stagingPath, DownloadRequestPolicy policy,
        IProgress<TrackProgress>? progress, CancellationToken token, long? expectedBytes = null, string? sha256 = null,
        long? maximumBytes = null, TimeSpan? transferTimeout = null, TimeSpan? queueTimeout = null) =>
        DownloadCoreAsync(uri, stagingPath, policy, progress, token, expectedBytes, sha256, maximumBytes, transferTimeout, queueTimeout, null);

    internal Task DownloadPartAsync(Uri uri, string stagingPath, DownloadRequestPolicy policy, IProgress<TrackProgress> progress,
        CancellationToken token, long bytes, string sha256, VerifiedDownloadAssembly assembly) =>
        DownloadCoreAsync(uri, stagingPath, policy, progress, token, bytes, sha256, bytes, null, null, assembly);

    /// <summary>Keep the validated archive handle open through extraction. The caller owns it.</summary>
    internal async Task<FileStream> DownloadArchiveAsync(Uri uri, string path, DownloadRequestPolicy policy,
        IProgress<TrackProgress>? progress, CancellationToken token, long bytes, string sha256,
        TimeSpan? transferTimeout = null, TimeSpan? queueTimeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sha256);
        return await DownloadCoreAsync(uri, path, policy, progress, token, bytes, sha256, bytes,
            transferTimeout, queueTimeout, null, keepArchive: true).ConfigureAwait(false)
            ?? throw new InvalidDataException("Missing verified archive.");
    }

    private async Task<FileStream?> DownloadCoreAsync(Uri uri, string stagingPath, DownloadRequestPolicy policy,
        IProgress<TrackProgress>? progress, CancellationToken token, long? expectedBytes, string? sha256,
        long? maximumBytes, TimeSpan? transferTimeout, TimeSpan? queueTimeout, VerifiedDownloadAssembly? assembly, bool keepArchive = false)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (uri.Scheme is not ("http" or "https")) throw new ArgumentException("HTTP(S) is required.", nameof(uri));
        if (!Path.IsPathRooted(stagingPath)) throw new ArgumentException("An absolute staging path is required.", nameof(stagingPath));
        if (maximumBytes is <= 0 || expectedBytes is < 0 ||
            maximumBytes is { } maximum && expectedBytes > maximum)
            throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        var runId = Guid.NewGuid();
        policy = policy.Observe((host, status) => logger?.LogInformation(
            "Download run {RunId}: host {Host}, HTTP {Status}", runId, host, status));
        var sink = progress;
        TrackProgress? previous = null;
        var notificationGate = new object();
        progress = new DownloadManager.InlineProgress(value =>
        {
            lock (notificationGate)
            {
                value = value with { RunId = runId, LastByteAt = value.LastByteAt ?? previous?.LastByteAt };
                if (previous?.Stage != value.Stage)
                    logger?.LogInformation("Download run {RunId}: {Stage}, bytes {Bytes}/{Total}, connections {Connections}, attempt {Attempt}, lastByte {LastByte}, error {Error}",
                        runId, value.Stage, value.DownloadedBytes, value.TotalBytes, value.ActiveConnections, value.Attempt, value.LastByteAt, value.ErrorCode);
                previous = value;
                sink?.Report(value);
            }
        });
        DownloadStorage.Safe(Path.GetDirectoryName(stagingPath)!, stagingPath);
        // Persist managed transfer intent before waiting for a task slot. The owning catalog
        // reconstructs its trust policy on resume; no serialized delegate or sensitive URL.
        await DownloadStorage.WriteAsync(stagingPath + ".request.json", new
        { SourceIdentity = DownloadStorage.Identity(uri), ExpectedBytes = expectedBytes, Sha256 = sha256, MaximumBytes = maximumBytes }, token).ConfigureAwait(false);
        progress?.Report(new(TrackType.File, 0, expectedBytes, Stage: DownloadStage.Queued));
        using var transfer = await AcquireTransferAsync(token, queueTimeout ?? TimeSpan.FromMinutes(30)).ConfigureAwait(false);
        var callerToken = token;
        var wroteToAssembly = false;
        FileStream? archive = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (transferTimeout is { } duration) deadline.CancelAfter(duration);
        token = deadline.Token;
        try
        {
            DownloadStorage.Safe(Path.GetDirectoryName(stagingPath)!, stagingPath);
            var expectedHash = sha256 is null ? null : Convert.FromHexString(sha256);
            // A crash can leave the fully assembled output in staging. Only an
            // independently supplied size and digest can authorize reuse without
            // contacting the origin. Neither the journal nor an ETag is proof.
            if (expectedHash is not null && expectedBytes is { } required &&
                new FileInfo(stagingPath) is { Exists: true } staged && staged.Length == required)
            {
                policy.EnsureTrusted(uri);
                if (await VerifyAsync(required, expectedHash).ConfigureAwait(false)) return Complete(required);
                // A rejected legacy import may have overwritten a shared
                // region. No checkpoint for that region remains trustworthy.
                if (assembly is not null)
                {
                    DownloadStorage.ClearRanges(stagingPath);
                    File.Delete(stagingPath);
                }
            }

            var capacity = Connections.Capacity();
            var partSize = capacity.Automatic ? HttpByteRangePlanner.AutomaticPartSize : HttpByteRangePlanner.MinimumPartSize;
            long? length = null;
            // A large file can start on one connection and switch to automatic
            // in flight. Small files only need a probe for a saved range plan.
            if ((expectedBytes ?? maximumBytes ?? long.MaxValue) >= 2 * partSize ||
                Directory.Exists(stagingPath + ".ranges"))
            {
                var parallel = new ParallelHttpFileDownloader(policy, _deadline.Timeout, Connections, Bandwidth)
                {
                    Transfers = Transfers,
                    Assembly = assembly,
                    ReceiveWholeFileAsync = DownloadSequentialAsync,
                };
                // A saved partition can outlive several settings changes. Let
                // the live budget determine admission throughout this run.
                length = await parallel.TryDownloadAsync(uri, stagingPath, DownloadConnectionBudget.Maximum,
                    new(), progress, token, expectedBytes, maximumBytes).ConfigureAwait(false);
                wroteToAssembly |= parallel.WroteToAssembly;
            }
            var received = length ?? await DownloadSequentialAsync(null, null).ConfigureAwait(false);
            if (expectedHash is not null && !await VerifyAsync(received, expectedHash).ConfigureAwait(false))
            {
                DownloadStorage.Clean(stagingPath);
                throw new InvalidDataException("Download hash mismatch.");
            }
            return Complete(received);
        }
        catch (OperationCanceledException error) when (!callerToken.IsCancellationRequested && deadline.IsCancellationRequested)
        { throw new DownloadTransferTimeoutException(error); }
        finally
        {
            if (archive is not null) await archive.DisposeAsync().ConfigureAwait(false);
        }

        FileStream? Complete(long bytes)
        {
            progress?.Report(new(TrackType.File, bytes, expectedBytes, Stage: DownloadStage.Completed));
            if (archive is null) return null;
            token.ThrowIfCancellationRequested();
            var result = archive;
            archive = null;
            return result;
        }

        async Task<bool> VerifyAsync(long length, byte[] expectedHash)
        {
            progress?.Report(new(TrackType.File, length, expectedBytes, Stage: DownloadStage.Verifying));
            if (assembly is not null)
                return await assembly.VerifyPartAsync(wroteToAssembly ? null : stagingPath, length, expectedHash, token).ConfigureAwait(false);
            var input = await FileFingerprint.OpenVerifiedAsync(stagingPath, length, expectedHash, token,
                keepArchive ? 65536 : 1).ConfigureAwait(false);
            if (input is null) return false;
            if (keepArchive) archive = input;
            else await input.DisposeAsync().ConfigureAwait(false);
            return true;
        }

        Task<long> DownloadSequentialAsync(HttpResponseMessage? first, IDisposable? probeLease) =>
            _retry.ExecuteAsync(async ct =>
            {
                // A server may ignore Range. Keep a valid legacy prefix in
                // its original file, but stream new parts into the same model.
                var region = assembly is not null && !File.Exists(stagingPath) ? assembly : null;
                wroteToAssembly = region is not null;
                if (first is null)
                    return await DownloadOnceAsync(uri, stagingPath, policy, progress, expectedBytes, maximumBytes, ct, assembly: region)
                        .ConfigureAwait(false);

                // Release the probe before any backoff. A retry must reopen the
                // partial with its validator and acquire its own connection.
                using var lease = probeLease;
                using var response = first;
                first = null;
                return await SaveBodyAsync(uri, stagingPath, response, 0, progress, expectedBytes, maximumBytes, ct, assembly: region)
                    .ConfigureAwait(false);
            }, new(), IsTransient, token, (attempt, error, delay) =>
                progress?.Report(new(TrackType.File, previous?.DownloadedBytes ?? 0, expectedBytes,
                    Stage: DownloadStage.RetryWaiting, Attempt: attempt, ErrorCode: error.GetType().Name)));
    }

    private async Task<IDisposable> AcquireTransferAsync(CancellationToken token, TimeSpan queueTimeout)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        wait.CancelAfter(queueTimeout);
        try { return await Transfers.AcquireAsync(wait.Token).ConfigureAwait(false); }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested && wait.IsCancellationRequested)
        { throw new DownloadQueueTimeoutException(error); }
    }

    private static async Task<(ResumeMetadata? Metadata, long Offset)> ReadResumeAsync(Uri uri, string path, CancellationToken token)
    {
        if (!File.Exists(path)) return (null, 0);
        var metadataPath = path + ".resume.json";
        ResumeMetadata? metadata = null;
        DownloadStorage.Safe(Path.GetDirectoryName(path)!, metadataPath);
        try
        {
            if (new FileInfo(metadataPath) is { Exists: true, Length: < 16384 })
                metadata = JsonSerializer.Deserialize<ResumeMetadata>(await File.ReadAllTextAsync(metadataPath, token).ConfigureAwait(false));
        }
        catch (JsonException) { }
        // A corrupted or weak validator must not reach If-Range. Restart the
        // sequential body rather than associating the partial with another file.
        var offset = metadata is not null && metadata.Identity == DownloadStorage.Identity(uri) &&
            EntityTagHeaderValue.TryParse(metadata.ETag, out var tag) && !tag.IsWeak && tag.Tag != "*" &&
            new FileInfo(path) is { Exists: true } partial ? partial.Length : 0;
        if (metadata?.Length is { } previousLength && offset >= previousLength) offset = 0;
        return (metadata, offset);
    }

    internal static async Task<long> MatchingPrefixAsync(Uri uri, string path, string validator, long length, CancellationToken token)
    {
        var (metadata, offset) = await ReadResumeAsync(uri, path, token).ConfigureAwait(false);
        return offset > 0 && offset < length && metadata!.ETag == validator &&
            (metadata.Length is null || metadata.Length == length) ? offset : 0;
    }

    private async Task<long> DownloadOnceAsync(Uri uri, string path, DownloadRequestPolicy policy,
        IProgress<TrackProgress>? progress, long? expected, long? maximumBytes, CancellationToken token, bool userFile = false,
        VerifiedDownloadAssembly? assembly = null)
    {
        var (metadata, offset) = await ReadResumeAsync(uri, path, token).ConfigureAwait(false);
        progress?.Report(new(TrackType.File, offset, expected, Stage: DownloadStage.WaitingConnection));
        using var lease = await Connections.AcquireAsync(token).ConfigureAwait(false);
        HttpResponseMessage? response = null;
        try
        {
            progress?.Report(new(TrackType.File, offset, expected, ActiveConnections: 1, Stage: DownloadStage.Connecting));
            response = await _deadline.RunAsync(ct => policy.SendAsync(uri, offset > 0 ? offset : null, null, offset > 0 ? metadata!.ETag : null, ct), token).ConfigureAwait(false);
            if (offset > 0 && (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable ||
                response.StatusCode == HttpStatusCode.PartialContent && !ValidResume(response, metadata!, offset) ||
                response.StatusCode == HttpStatusCode.OK && !DownloadRequestPolicy.CanReuseFullResponse(response,
                    metadata!.ETag == response.Headers.ETag?.ToString() ? metadata.Length : expected)))
            {
                response.Dispose();
                response = await _deadline.RunAsync(ct => policy.SendAsync(uri, null, null, null, ct), token).ConfigureAwait(false);
                offset = 0;
            }
            RetryExecutor.EnsureSuccess(response);
            if (response.StatusCode == HttpStatusCode.OK) offset = 0;
            else if (offset == 0 || response.StatusCode != HttpStatusCode.PartialContent)
                throw new InvalidDataException("Invalid download range response.");
            return await SaveBodyAsync(uri, path, response, offset, progress, expected, maximumBytes, token, userFile, assembly).ConfigureAwait(false);
        }
        finally { response?.Dispose(); }
    }

    private async Task<long> SaveBodyAsync(Uri uri, string path, HttpResponseMessage response, long offset,
        IProgress<TrackProgress>? progress, long? expected, long? maximumBytes, CancellationToken token, bool userFile = false,
        VerifiedDownloadAssembly? assembly = null)
    {
        var metadataPath = path + ".resume.json";
        if (DownloadRequestPolicy.HasEncoding(response))
            throw new InvalidDataException("Encoded download response is unsupported.");
        if (offset == 0 && response.Content.Headers.Contains("Content-Range"))
            throw new InvalidDataException("Unexpected content range on a full download.");
        var total = offset > 0 ? response.Content.Headers.ContentRange!.Length : response.Content.Headers.ContentLength;
        if (expected is { } size && total is { } declared && size != declared) throw new InvalidDataException("Unexpected download size.");
        total ??= expected;
        if (maximumBytes is { } maximum && (total > maximum || offset > maximum))
            throw new InvalidDataException("Download exceeded the allowed size.");
        // A sequential body can never be combined with a parallel checkpoint.
        if (userFile || Directory.Exists(path + ".ranges")) DownloadStorage.ClearRanges(path);
        var tag = response.Headers.ETag is { IsWeak: false, Tag: not "*" } strong ? strong.ToString() : null;
        if (assembly is not null && (offset != 0 || total is not > 0))
            throw new InvalidDataException("Invalid sequential model region.");
        using var region = assembly is null ? null : await RangeDownloadFile.OpenAsync(path, uri, tag ?? string.Empty,
            total!.Value, 0, 1, HttpByteRangePlanner.MinimumPartSize, DownloadStorage.CheckSpace, token, assembly).ConfigureAwait(false);
        if (region is { Shared: false }) throw new InvalidDataException("Model staging file changed.");
        if (region is null && total is { } budget) DownloadStorage.CheckSpace(path, Math.Max(0, budget - offset));
        // Truncate the old body before installing a new identity: a crash cannot associate
        // bytes from an old representation with a newly fetched validator.
        DownloadStorage.Safe(Path.GetDirectoryName(path)!, path);
        await using var output = region is not null ? null : new FileStream(path, offset > 0 ? FileMode.Append : FileMode.Create,
            FileAccess.Write, FileShare.Read, 131072, FileOptions.Asynchronous);
        if (offset > 0 && output?.Length != offset) throw new InvalidDataException("Download prefix changed during resume.");
        // A fresh response without a strong validator cannot be resumed. A
        // validated append already has the matching sidecar.
        if (region is null && (!userFile || offset == 0 && tag is not null))
            await DownloadStorage.WriteAsync(metadataPath, new ResumeMetadata(DownloadStorage.Identity(uri), tag, total), token).ConfigureAwait(false);
        else if (offset == 0 && File.Exists(metadataPath))
            File.Delete(DownloadStorage.Safe(Path.GetDirectoryName(path)!, metadataPath));
        await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var body = _deadline.OpenBody(input, token);
        var downloaded = offset;
        var meter = new DownloadTransferProgress(offset, total, progress);
        meter.Connected();
        meter.Report();
        // Sequential downloads have no range scheduler to observe an idle
        // stream. Use one ticker for the response, never one per read.
        var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        var idle = meter.ReportIdleAsync(timer);
        try
        {
            int count;
            while ((count = await body.ReadAsync().ConfigureAwait(false)) > 0)
            {
                if (total is { } limit && count > limit - downloaded) throw new InvalidDataException("Download exceeded expected length.");
                if (maximumBytes is { } bound && count > bound - downloaded) throw new InvalidDataException("Download exceeded the allowed size.");
                if (Bandwidth.IsLimited) await Bandwidth.ConsumeAsync(count, token).ConfigureAwait(false);
                if (region is null) await output!.WriteAsync(body.Buffer[..count], token).ConfigureAwait(false);
                else
                {
                    await RandomAccess.WriteAsync(region.Handle, body.Buffer[..count], region.Offset + downloaded, token).ConfigureAwait(false);
                    region.Slices[0].Advance(count);
                }
                downloaded += count;
                meter.Advance(count);
            }
            if (output is not null) await output.FlushAsync(token).ConfigureAwait(false);
            if (total is { } final && final != downloaded) throw new EndOfStreamException("Download ended prematurely.");
            region?.Finish(path);
        }
        catch when (region is not null)
        {
            await region.SaveAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        finally
        {
            timer.Dispose();
            await idle.ConfigureAwait(false);
            meter.Disconnected();
            meter.Report();
        }
        return downloaded;
    }

    private static bool ValidResume(HttpResponseMessage response, ResumeMetadata metadata, long offset)
    {
        var range = response.Content.Headers.ContentRange;
        return response.Headers.ETag is { IsWeak: false } tag && tag.ToString() == metadata.ETag &&
            range?.Unit == "bytes" && range.From == offset && range.Length is { } length && range.To == length - 1 &&
            (metadata.Length is null || metadata.Length == length) &&
            (response.Content.Headers.ContentLength is null || response.Content.Headers.ContentLength == length - offset);
    }
    private static bool IsTransient(Exception exception) => exception is TimeoutException or IOException ||
        exception is HttpRequestException { StatusCode: null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError };
    public void Dispose() => _client.Dispose();
}

public sealed class DownloadQueueTimeoutException(Exception inner) : TimeoutException("Download queue wait expired.", inner);
public sealed class DownloadTransferTimeoutException(Exception inner) : TimeoutException("Download transfer deadline expired.", inner);
