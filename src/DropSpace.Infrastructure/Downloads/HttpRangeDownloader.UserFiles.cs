using System.Net;
using DropSpace.Core.Downloads;

namespace DropSpace.Infrastructure.Downloads;

public sealed partial class HttpRangeDownloader
{
    private sealed record Probe(string? ETag, long Length, Uri? Endpoint = null, long Prefix = 0);
    private sealed class RangeRejectedException : Exception { }

    // DownloadManager already owns the task journal, URL validation and output
    // reservation. No package intent file, per-request logging or full-file hash.
    internal async Task<long> DownloadUserFileAsync(Uri uri, string staging, IProgress<TrackProgress> progress,
        CancellationToken token)
    {
        using var transfer = await AcquireTransferAsync(token, TimeSpan.FromMinutes(30)).ConfigureAwait(false);
        var policy = OrdinaryPolicy;
        // A single active connection can still use a range checkpoint. This
        // lets a manual transfer switch to automatic mode without losing bytes.
        var probeRanges = true;
        var retry = new RetryPolicy(InitialDelay: TimeSpan.FromMilliseconds(200));
        void Retrying(int attempt, Exception error, TimeSpan _) =>
            progress.Report(new(TrackType.File, 0, null, Stage: DownloadStage.RetryWaiting, Attempt: attempt, ErrorCode: error.GetType().Name));

        var probe = await _retry.ExecuteAsync(async ct =>
        {
            if (probeRanges)
            {
                var result = await ProbeAsync(uri, staging, policy, progress, ct).ConfigureAwait(false);
                if (result is not null) return result;
            }
            probeRanges = false;
            return new Probe(null, await DownloadOnceAsync(uri, staging, policy, progress, null, null, ct, userFile: true).ConfigureAwait(false));
        }, retry, IsUserFileTransient, token, Retrying).ConfigureAwait(false);
        if (probe.ETag is null) return probe.Length;

        using var file = await RangeDownloadFile.OpenAsync(staging, uri, probe.ETag, probe.Length,
            probe.Prefix, Connections.Limit, token).ConfigureAwait(false);
        try
        {
            await DownloadRangesAsync(uri, policy, probe, file, retry, progress, token).ConfigureAwait(false);
            file.Finish(staging);
            return probe.Length;
        }
        catch (RangeRejectedException)
        {
            // Every worker has joined before a different representation
            // can replace its bytes.
            file.Discard();
            token.ThrowIfCancellationRequested();
        }
        return await _retry.ExecuteAsync(ct => DownloadOnceAsync(uri, staging, policy, progress, null, null, ct, userFile: true),
            retry, IsUserFileTransient, token, Retrying).ConfigureAwait(false);
    }

    private async Task DownloadRangesAsync(Uri uri, DownloadRequestPolicy policy, Probe probe, RangeDownloadFile file,
        RetryPolicy retry, IProgress<TrackProgress> progress, CancellationToken token)
    {
        var meter = new DownloadTransferProgress(file.Retained, probe.Length, progress);
        meter.Report();
        try
        {
            var concurrency = new DownloadConcurrencyController(Connections, Transfers, Bandwidth, probe.Length);
            await UserFileRangeScheduler.RunAsync(file, concurrency,
                (slice, stop) => _retry.ExecuteAsync(ct => ReadSliceAsync(uri, policy, probe, file, slice, meter, concurrency, ct),
                    retry, IsUserFileTransient, stop, (attempt, error, delay) =>
                    {
                        concurrency.Retrying(error, delay);
                        meter.Report(DownloadStage.RetryWaiting, attempt, error.GetType().Name);
                    }),
                meter, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }
        catch (RangeRejectedException) { throw; }
        catch
        {
            await file.SaveAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        finally { meter.Report(); }
    }

    private async Task<Probe?> ProbeAsync(Uri uri, string staging, DownloadRequestPolicy policy,
        IProgress<TrackProgress> progress, CancellationToken token)
    {
        // A partial sequential response (including a legacy single-connection
        // download) can become a parallel transfer after If-Range confirmation.
        var (saved, offset) = await ReadResumeAsync(uri, staging, token).ConfigureAwait(false);
        if (offset > 0 && (Connections.Limit == 1 || saved!.Length - offset < 512 * 1024)) return null;
        progress.Report(new(TrackType.File, 0, null, Stage: DownloadStage.WaitingConnection));
        using var lease = await Connections.AcquireAsync(token).ConfigureAwait(false);
        progress.Report(new(TrackType.File, 0, null, ActiveConnections: 1, Stage: DownloadStage.Probing));
        using var head = await _deadline.RunAsync(ct => policy.SendAsync(uri, offset, offset,
            offset > 0 ? saved!.ETag : null, ct), token).ConfigureAwait(false);
        if (head.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable) return null;
        RetryExecutor.EnsureSuccess(head);
        if (head.StatusCode == HttpStatusCode.OK && head.Content.Headers.ContentRange is null)
            return new(null, await SaveBodyAsync(uri, staging, head, 0, progress, null, null, token, userFile: true).ConfigureAwait(false));
        var range = head.Content.Headers.ContentRange;
        var tag = head.Headers.ETag;
        if (head.StatusCode != HttpStatusCode.PartialContent || range?.Unit != "bytes" ||
            range.From != offset || range.To != offset || range.Length is not { } length || length <= offset ||
            tag is null || tag.IsWeak || tag.Tag == "*" || HasEncoding(head)) return null;
        if (length < 2 * 1024 * 1024 || head.Content.Headers.ContentLength is { } probeLength && probeLength != 1) return null;
        if (offset > 0 && (saved!.ETag != tag.ToString() || saved.Length is { } oldLength && oldLength != length)) offset = 0;
        // Only the headers choose a plan. The probe byte is never part of the file.
        if (Bandwidth.IsLimited) await Bandwidth.ConsumeAsync(1, token).ConfigureAwait(false);
        // Follow the redirect chain once for this run. Expiring destinations
        // stay in memory and never replace the original URL in the journal.
        return new(tag.ToString(), length, head.RequestMessage?.RequestUri, offset);
    }

    private async Task<long> ReadSliceAsync(Uri uri, DownloadRequestPolicy policy, Probe probe, RangeDownloadFile file, DownloadSlice slice,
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
            using var response = await _deadline.RunAsync(async ct =>
            {
                var endpoint = probe.Endpoint ?? uri;
                var result = await policy.SendAsync(endpoint, from, slice.End, probe.ETag, ct).ConfigureAwait(false);
                if (endpoint == uri || result.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or
                    HttpStatusCode.NotFound or HttpStatusCode.Gone)) return result;
                // A signed redirect can expire while earlier ranges are downloading.
                result.Dispose();
                return await policy.SendAsync(uri, from, slice.End, probe.ETag, ct).ConfigureAwait(false);
            }, token).ConfigureAwait(false);
            slice.Reading = false;
            if (response.StatusCode is HttpStatusCode.OK or HttpStatusCode.RequestedRangeNotSatisfiable)
                throw new RangeRejectedException();
            RetryExecutor.EnsureSuccess(response);
            var range = response.Content.Headers.ContentRange;
            var contentLength = response.Content.Headers.ContentLength;
            if (response.StatusCode != HttpStatusCode.PartialContent || HasEncoding(response) ||
                range?.Unit != "bytes" || range.From != from || range.To != slice.End || range.Length != probe.Length ||
                response.Headers.ETag?.ToString() != probe.ETag ||
                contentLength is { } declared && declared != slice.End - from + 1)
                throw new RangeRejectedException();

            await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var body = _deadline.OpenBody(input, token, slice.End - from + 1);
            while (true)
            {
                slice.Reading = true;
                var count = await body.ReadAsync().ConfigureAwait(false);
                slice.Reading = false;
                if (count == 0) throw new EndOfStreamException("File part ended prematurely.");
                var left = slice.End - slice.Next + 1;
                if (count > left) throw new RangeRejectedException();
                if (Bandwidth.IsLimited) await Bandwidth.ConsumeAsync(count, token).ConfigureAwait(false);
                await RandomAccess.WriteAsync(file.Handle, body.Buffer[..count], slice.Next, token).ConfigureAwait(false);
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

    // A local write/space error cannot be repaired by replaying HTTP requests.
    private static bool IsUserFileTransient(Exception error) => error is IOException io
        ? io is HttpIOException or EndOfStreamException || io.InnerException is System.Net.Sockets.SocketException
        : IsTransient(error);

    private static bool HasEncoding(HttpResponseMessage response) =>
        response.Content.Headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase));
}
