// Ported from NovaClip Beta8, b798c571dad1cae03c16129e4b4c43b85b428d7a.
using System.Net;
using DropSpace.Core.Downloads;

namespace DropSpace.Infrastructure.Downloads;

/// <summary>Independent HTTP range transport for a private, per-task staging path.</summary>
public sealed class ParallelHttpFileDownloader(DownloadRequestPolicy policy, TimeSpan? idleTimeout = null, DownloadConnectionBudget? connectionBudget = null, DownloadBandwidthLimiter? bandwidthLimiter = null)
{
    private readonly RetryExecutor _retry = new();
    private readonly DownloadBandwidthLimiter _bandwidth = bandwidthLimiter ?? new();
    private readonly DownloadConnectionBudget _connections = connectionBudget ?? new();
    private readonly HttpTransferDeadline _deadline = new(idleTimeout);
    internal DownloadTransferBudget? Transfers { get; init; }
    internal VerifiedDownloadAssembly? Assembly { get; init; }
    internal bool WroteToAssembly { get; private set; }
    internal Action<string, long> CheckSpace { get; init; } = DownloadStorage.CheckSpace;
    // The sequential transport can take ownership of an ignored Range request
    // and its connection until the first attempt settles.
    internal Func<HttpResponseMessage, IDisposable, Task<long>>? ReceiveWholeFileAsync { get; init; }
    internal readonly record struct RangeSource(Uri Original, Uri? Endpoint, string ETag, long Length, long Prefix);
    private sealed class RangeRejectedException : Exception { }

    // Null means the server cannot safely support parallel ranges; caller uses sequential transport.
    public async Task<long?> TryDownloadAsync(Uri uri, string stagingPath, int connections,
        RetryPolicy retryPolicy, IProgress<TrackProgress>? progress, CancellationToken cancellationToken, long? expectedBytes = null,
        long? maximumBytes = null)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (uri.Scheme is not ("http" or "https")) throw new ArgumentException("HTTP(S) is required.", nameof(uri));
        if (!Path.IsPathRooted(stagingPath)) throw new ArgumentException("An absolute staging path is required.", nameof(stagingPath));
        var probe = await _retry.ExecuteAsync(async token =>
        {
            progress?.Report(new(TrackType.File, 0, expectedBytes, Stage: DownloadStage.WaitingConnection));
            var lease = await _connections.AcquireAsync(token).ConfigureAwait(false);
            HttpResponseMessage? response = null;
            try
            {
                progress?.Report(new(TrackType.File, 0, expectedBytes, ActiveConnections: 1, Stage: DownloadStage.Probing));
                response = await _deadline.RunAsync(ct => policy.SendAsync(uri, 0, 0, null, ct), token).ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.RequestedRangeNotSatisfiable) RetryExecutor.EnsureSuccess(response);
                return (response, lease);
            }
            catch
            {
                // Backoff must not hold a slot needed by another transfer.
                response?.Dispose();
                lease.Dispose();
                throw;
            }
        }, retryPolicy, IsTransient, cancellationToken, (attempt, error, delay) =>
            progress?.Report(new(TrackType.File, 0, expectedBytes, Stage: DownloadStage.RetryWaiting, Attempt: attempt, ErrorCode: error.GetType().Name))).ConfigureAwait(false);
        using var probeLease = probe.lease;
        using var head = probe.response;
        if (ReceiveWholeFileAsync is not null && DownloadRequestPolicy.CanReuseFullResponse(head, expectedBytes) &&
            !File.Exists(stagingPath))
        {
            // A 200 with a full, declared body is already a sequential GET.
            // Preserve the normal resume path if there is a partial on disk.
            return await ReceiveWholeFileAsync(head, probeLease).ConfigureAwait(false);
        }
        var range = head.Content.Headers.ContentRange;
        var tag = head.Headers.ETag;
        if (head.StatusCode != HttpStatusCode.PartialContent || range?.Unit != "bytes" ||
            range.From != 0 || range.To != 0 || range.Length is not > 0 ||
            tag is null || tag.IsWeak || tag.Tag == "*" || DownloadRequestPolicy.HasEncoding(head)) return null;
        if (head.Content.Headers.ContentLength is { } probeLength && probeLength != 1) return null;
        await using (var probeBody = await head.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
        {
            var probeBytes = new byte[2];
            var read = await _deadline.RunAsync(ct => probeBody.ReadAsync(probeBytes.AsMemory(0, 1), ct).AsTask(), cancellationToken).ConfigureAwait(false);
            if (read != 1 || await _deadline.RunAsync(ct => probeBody.ReadAsync(probeBytes.AsMemory(1, 1), ct).AsTask(), cancellationToken).ConfigureAwait(false) != 0) return null;
            if (_bandwidth.IsLimited) await _bandwidth.ConsumeAsync(1, cancellationToken).ConfigureAwait(false);
        }
        var length = range.Length.Value;
        if (maximumBytes is { } maximum && length > maximum) throw new InvalidDataException("Download exceeded the allowed size.");
        if (expectedBytes is { } expected && length != expected) throw new InvalidDataException("Download differs from trusted size.");
        var endpoint = head.RequestMessage?.RequestUri;
        head.Dispose();
        probeLease.Dispose();
        var capacity = _connections.Capacity();
        var minimum = capacity.Automatic ? HttpByteRangePlanner.AutomaticPartSize : HttpByteRangePlanner.MinimumPartSize;
        if ((connections < 2 || length < 2 * minimum) && !Directory.Exists(stagingPath + ".ranges"))
            return null;

        var validator = tag.ToString();
        var prefix = await HttpRangeDownloader.MatchingPrefixAsync(uri, stagingPath, validator, length, cancellationToken).ConfigureAwait(false);
        return await DownloadRangesAsync(new(uri, endpoint, validator, length, prefix), stagingPath, connections,
            retryPolicy, progress, cancellationToken, userFile: false).ConfigureAwait(false);
    }

    // Both callers use the same exclusive slice owner, durable hole list
    // and tail recovery. Package verification still runs on the completed
    // staging file in HttpRangeDownloader, before any publication.
    internal async Task<long?> DownloadRangesAsync(RangeSource source, string staging, int maximumConnections,
        RetryPolicy retry, IProgress<TrackProgress>? progress, CancellationToken token, bool userFile)
    {
        var capacity = _connections.Capacity();
        maximumConnections = Math.Clamp(maximumConnections, 1, DownloadConnectionBudget.Maximum);
        var minimum = userFile || capacity.Automatic ? HttpByteRangePlanner.AutomaticPartSize : HttpByteRangePlanner.MinimumPartSize;
        var plannedLimit = Math.Min(maximumConnections, capacity.Limit);
        using var file = await RangeDownloadFile.OpenAsync(staging, source.Original, source.ETag, source.Length, source.Prefix,
            plannedLimit, minimum, CheckSpace, token, Assembly).ConfigureAwait(false);
        var meter = new DownloadTransferProgress(file.Retained, source.Length, progress);
        meter.Report();
        try
        {
            var concurrency = new DownloadConcurrencyController(_connections, Transfers, _bandwidth, source.Length,
                manualStart: userFile ? 16 : 4, maximumConnections: maximumConnections);
            using var requests = new RangeRequests(policy, source);
            Func<Exception, bool> transient = userFile ? HttpRangeDownloader.IsUserFileTransient : IsTransient;
            await AdaptiveDownloadScheduler.RunAsync(file, concurrency,
                (slice, stop) => _retry.ExecuteAsync(ct => ReadSliceAsync(requests, file, slice, meter, concurrency, ct),
                    retry, transient, stop, (attempt, error, delay) =>
                    {
                        concurrency.Retrying(error, delay);
                        meter.Report(DownloadStage.RetryWaiting, attempt, error.GetType().Name);
                    }),
                meter, plannedLimit, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }
        catch (RangeRejectedException)
        {
            // All writes and leases have settled. Never append a switched
            // representation to a partial response from its predecessor.
            file.Discard();
            token.ThrowIfCancellationRequested();
            return null;
        }
        catch
        {
            await file.SaveAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        finally { meter.Report(); }
        file.Finish(staging);
        WroteToAssembly = file.Shared;
        return source.Length;
    }

    private sealed class RangeRequests(DownloadRequestPolicy policy, RangeSource source) : IDisposable
    {
        private Uri _endpoint = source.Endpoint ?? source.Original;
        private readonly SemaphoreSlim? _refresh = source.Endpoint is null || source.Endpoint == source.Original ? null : new(1, 1);
        public string ETag => source.ETag;
        public long Length => source.Length;

        public Task<HttpResponseMessage> SendAsync(long from, long to, CancellationToken token)
        {
            var endpoint = Volatile.Read(ref _endpoint);
            return _refresh is null || endpoint == source.Original
                ? policy.SendAsync(source.Original, from, to, ETag, token)
                : SendRedirectedAsync(endpoint, from, to, token);
        }

        private async Task<HttpResponseMessage> SendRedirectedAsync(Uri endpoint, long from, long to, CancellationToken token)
        {
            var result = await policy.SendAsync(endpoint, from, to, ETag, token).ConfigureAwait(false);
            if (!Expired(result)) return result;
            result.Dispose();

            // Re-resolve a signed destination once per transfer and generation.
            // Only the address is shared. Each worker still checks every hop,
            // validator and interval and owns its own body and cancellation.
            if (ReferenceEquals(endpoint, Volatile.Read(ref _endpoint)))
            {
                await _refresh!.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (ReferenceEquals(endpoint, _endpoint))
                    {
                        result = await policy.SendAsync(source.Original, from, to, ETag, token).ConfigureAwait(false);
                        var renewed = result.StatusCode == HttpStatusCode.PartialContent ? result.RequestMessage?.RequestUri : null;
                        Volatile.Write(ref _endpoint, renewed ?? source.Original);
                        return result;
                    }
                }
                finally { _refresh.Release(); }
            }

            var latest = Volatile.Read(ref _endpoint);
            result = await policy.SendAsync(latest, from, to, ETag, token).ConfigureAwait(false);
            if (latest == source.Original || !Expired(result)) return result;
            result.Dispose();
            // Some signatures are bound to one specific range. Let the
            // origin sign each remaining request independently in that case.
            Interlocked.CompareExchange(ref _endpoint, source.Original, latest);
            return await policy.SendAsync(source.Original, from, to, ETag, token).ConfigureAwait(false);
        }

        private static bool Expired(HttpResponseMessage response) => response.StatusCode is
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone;

        public void Dispose() => _refresh?.Dispose();
    }

    private async Task<long> ReadSliceAsync(RangeRequests source, RangeDownloadFile file, DownloadSlice slice,
        DownloadTransferProgress meter, DownloadConcurrencyController concurrency, CancellationToken token)
    {
        var from = slice.Next;
        if (from > slice.End) return from;
        using var lease = await concurrency.AcquireAsync(token).ConfigureAwait(false);
        slice.BeginAttempt();
        meter.Connected();
        try
        {
            slice.Reading = true;
            using var response = await _deadline.RunAsync(ct => source.SendAsync(from, slice.End, ct), token).ConfigureAwait(false);
            slice.Reading = false;
            if (response.StatusCode is HttpStatusCode.OK or HttpStatusCode.RequestedRangeNotSatisfiable)
                throw new RangeRejectedException();
            RetryExecutor.EnsureSuccess(response);
            var range = response.Content.Headers.ContentRange;
            var contentLength = response.Content.Headers.ContentLength;
            if (response.StatusCode != HttpStatusCode.PartialContent || DownloadRequestPolicy.HasEncoding(response) ||
                range?.Unit != "bytes" || range.From != from || range.To != slice.End || range.Length != source.Length ||
                response.Headers.ETag?.ToString() != source.ETag ||
                contentLength is { } declared && declared != slice.End - from + 1)
                throw new RangeRejectedException();

            await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            await using var body = _deadline.OpenBody(input, token, slice.End - from + 1);
            while (true)
            {
                var left = slice.End - slice.Next + 1;
                slice.Reading = true;
                var count = await body.ReadAsync(_bandwidth.IsLimited ? 0 : left).ConfigureAwait(false);
                slice.Reading = false;
                if (count == 0) throw new EndOfStreamException("File part ended prematurely.");
                if (count > left) throw new RangeRejectedException();
                if (_bandwidth.IsLimited) await _bandwidth.ConsumeAsync(count, token).ConfigureAwait(false);
                await RandomAccess.WriteAsync(file.Handle, body.Buffer[..count], file.Offset + slice.Next, token).ConfigureAwait(false);
                // Content-Length is already enforced by HttpClient. Only an
                // unframed range needs an extra read to rule out excess data.
                if (count == left && contentLength is null)
                {
                    slice.Reading = true;
                    if (await body.ReadAsync().ConfigureAwait(false) != 0) throw new RangeRejectedException();
                    slice.Reading = false;
                }
                slice.Advance(count);
                meter.Advance(count);
                if (count == left) return slice.Next;
            }
        }
        finally
        {
            slice.Reading = false;
            meter.Disconnected();
        }
    }

    private static bool IsTransient(Exception exception) => exception is IOException or TimeoutException ||
        exception is HttpRequestException { StatusCode: null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests } ||
        exception is HttpRequestException { StatusCode: >= HttpStatusCode.InternalServerError };
}
