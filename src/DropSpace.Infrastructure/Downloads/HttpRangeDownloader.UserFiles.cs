using System.Net;
using DropSpace.Core.Downloads;

namespace DropSpace.Infrastructure.Downloads;

public sealed partial class HttpRangeDownloader
{
    private sealed record Probe(string? ETag, long Length, Uri? Endpoint = null, long Prefix = 0);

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

        var parallel = new ParallelHttpFileDownloader(policy, _deadline.Timeout, Connections, Bandwidth) { Transfers = Transfers };
        var received = await parallel.DownloadRangesAsync(new(uri, probe.Endpoint, probe.ETag, probe.Length, probe.Prefix),
            staging, DownloadConnectionBudget.Maximum, retry, progress, token, userFile: true).ConfigureAwait(false);
        if (received is { } length) return length;
        return await _retry.ExecuteAsync(ct => DownloadOnceAsync(uri, staging, policy, progress, null, null, ct, userFile: true),
            retry, IsUserFileTransient, token, Retrying).ConfigureAwait(false);
    }

    private async Task<Probe?> ProbeAsync(Uri uri, string staging, DownloadRequestPolicy policy,
        IProgress<TrackProgress> progress, CancellationToken token)
    {
        // A partial sequential response (including a legacy single-connection
        // download) can become a parallel transfer after If-Range confirmation.
        var (saved, offset) = await ReadResumeAsync(uri, staging, token).ConfigureAwait(false);
        if (offset > 0 && saved!.Length is { } known)
        {
            // Small unsplittable tails can finish with one ordinary resume
            // request. Keep larger prefixes eligible for live mode changes.
            var minimum = Connections.Limit == 1 ? 512 * 1024 : AdaptiveDownloadScheduler.MinimumSharedLength;
            if (known < 2 * 1024 * 1024 || known - offset < minimum) return null;
        }
        progress.Report(new(TrackType.File, 0, null, Stage: DownloadStage.WaitingConnection));
        using var lease = await Connections.AcquireAsync(token).ConfigureAwait(false);
        progress.Report(new(TrackType.File, 0, null, ActiveConnections: 1, Stage: DownloadStage.Probing));
        using var head = await _deadline.RunAsync(ct => policy.SendAsync(uri, offset, offset,
            offset > 0 ? saved!.ETag : null, ct), token).ConfigureAwait(false);
        if (head.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable) return null;
        RetryExecutor.EnsureSuccess(head);
        if (DownloadRequestPolicy.CanReuseFullResponse(head,
            offset > 0 && saved!.ETag == head.Headers.ETag?.ToString() ? saved.Length : null))
            return new(null, await SaveBodyAsync(uri, staging, head, 0, progress, null, null, token, userFile: true).ConfigureAwait(false));
        var range = head.Content.Headers.ContentRange;
        var tag = head.Headers.ETag;
        if (head.StatusCode != HttpStatusCode.PartialContent || range?.Unit != "bytes" ||
            range.From != offset || range.To != offset || range.Length is not { } length || length <= offset ||
            tag is null || tag.IsWeak || tag.Tag == "*" || DownloadRequestPolicy.HasEncoding(head)) return null;
        if (length < 2 * 1024 * 1024 || head.Content.Headers.ContentLength is { } probeLength && probeLength != 1) return null;
        if (offset > 0 && (saved!.ETag != tag.ToString() || saved.Length is { } oldLength && oldLength != length)) offset = 0;
        // Only the headers choose a plan. The probe byte is never part of the file.
        if (Bandwidth.IsLimited) await Bandwidth.ConsumeAsync(1, token).ConfigureAwait(false);
        // Follow the redirect chain once for this run. Expiring destinations
        // stay in memory and never replace the original URL in the journal.
        return new(tag.ToString(), length, head.RequestMessage?.RequestUri, offset);
    }

    // A local write/space error cannot be repaired by replaying HTTP requests.
    internal static bool IsUserFileTransient(Exception error) => error is IOException io
        ? io is HttpIOException or EndOfStreamException || io.InnerException is System.Net.Sockets.SocketException
        : IsTransient(error);
}
