using System.Diagnostics;
using DropSpace.Core.Downloads;

namespace DropSpace.Infrastructure.Downloads;

/// <summary>One transfer, excluding retained bytes. Keep UI/journal work off the per-read path.</summary>
internal sealed class DownloadTransferProgress(long retained, long? length, IProgress<TrackProgress>? sink)
{
    private readonly object _gate = new();
    private readonly long _retained = retained;
    private long _bytes = retained;
    private long _sampleBytes = retained;
    private long _reportedBytes = retained;
    private long _sampleStart = Stopwatch.GetTimestamp();
    private long _lastReport;
    private DateTimeOffset? _lastByte;
    private double _speed;
    private int _active;

    public bool NearEnd => length is { } total && Bytes >= total - total / 20;
    public long Bytes => Interlocked.Read(ref _bytes);
    public void Connected() => Interlocked.Increment(ref _active);
    public void Disconnected() => Interlocked.Decrement(ref _active);

    public void Advance(int count)
    {
        var bytes = Interlocked.Add(ref _bytes, count);
        var last = Volatile.Read(ref _lastReport);
        var enteringTail = length is { } size && bytes >= size - size / 100 && bytes - count < size - size / 100;
        if (!enteringTail && bytes - count != _retained && Stopwatch.GetElapsedTime(last).TotalMilliseconds < 100) return;
        lock (_gate)
        {
            if (last != _lastReport) return;
            Publish(DownloadStage.Transferring, 0, null);
        }
    }

    // Each package part has one writer. A failed flush may leave a
    // different prefix on disk when that part is reopened for a retry.
    public void Reconcile(long delta)
    {
        if (delta == 0) return;
        lock (_gate)
        {
            Interlocked.Add(ref _bytes, delta);
            _sampleBytes = Math.Min(_sampleBytes, Bytes);
            Publish(DownloadStage.Transferring, 0, null);
        }
    }

    public async Task ReportIdleAsync(PeriodicTimer timer)
    {
        while (await timer.WaitForNextTickAsync().ConfigureAwait(false)) ReportIdle();
    }

    public void ReportIdle()
    {
        var last = Volatile.Read(ref _lastReport);
        if (Stopwatch.GetElapsedTime(last).TotalMilliseconds < 100) return;
        lock (_gate)
        {
            if (last != _lastReport || Volatile.Read(ref _active) == 0) return;
            // A burst can stop inside the 100 ms reporting window. Publish
            // the pending bytes before deciding the server has gone idle.
            if (_reportedBytes == Bytes)
            {
                if (_speed == 0 || Stopwatch.GetElapsedTime(last).TotalSeconds < 1) return;
                _sampleBytes = _reportedBytes;
            }
            Publish(DownloadStage.Transferring, 0, null);
        }
    }

    public void Report(DownloadStage stage = DownloadStage.Transferring, int attempt = 0, string? error = null)
    {
        lock (_gate) Publish(stage, attempt, error);
    }

    private void Publish(DownloadStage stage, int attempt, string? error)
    {
        var now = Stopwatch.GetTimestamp();
        var bytes = Bytes;
        var elapsed = Stopwatch.GetElapsedTime(_sampleStart, now).TotalSeconds;
        if (bytes > _reportedBytes) _lastByte = DateTimeOffset.UtcNow;
        _reportedBytes = bytes;
        if (elapsed >= .5 || _speed == 0 && elapsed >= .1)
        {
            _speed = (bytes - _sampleBytes) / Math.Max(.001, elapsed);
            if (elapsed >= .5)
            {
                _sampleStart = now;
                _sampleBytes = bytes;
            }
        }
        Volatile.Write(ref _lastReport, now);
        var active = Volatile.Read(ref _active);
        sink?.Report(new(TrackType.File, bytes, length, active == 0 ? 0 : _speed, active, stage, attempt, _lastByte, error));
    }
}
