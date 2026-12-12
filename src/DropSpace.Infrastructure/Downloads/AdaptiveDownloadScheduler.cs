using System.Diagnostics;
using System.Threading.Channels;
using static DropSpace.Infrastructure.Downloads.HttpByteRangePlanner;

namespace DropSpace.Infrastructure.Downloads;

/// <summary>Exactly one writer owns a slice until its request, writes and lease have settled.</summary>
internal sealed class DownloadSlice(ByteRange range, bool replacement = false)
{
    private long _next = range.From;
    public long Next => Volatile.Read(ref _next);
    public long Start => range.From;
    public long End => range.To;
    public bool Replacement => replacement;
    public volatile bool Reading;
    private long _attemptStart;
    public long AttemptStart => Volatile.Read(ref _attemptStart);
    public void BeginAttempt() => Volatile.Write(ref _attemptStart, Stopwatch.GetTimestamp());
    public void Advance(int count) => Volatile.Write(ref _next, Next + count);
}

/// <summary>Share incomplete byte ranges without racing active requests or disk writes.</summary>
internal static class AdaptiveDownloadScheduler
{
    private const int TickMilliseconds = 50;
    private const int MaxTailWorkers = 32;
    private const int MinSplitBytes = 16 * 1024;
    internal const int MinimumSharedLength = 2 * MinSplitBytes;

    private sealed class Worker(DownloadSlice slice, CancellationTokenSource stop, Task task)
    {
        public DownloadSlice Slice => slice;
        public CancellationTokenSource Stop => stop;
        public Task Task => task;
        public int ReplacementSlots { get; set; }
        public bool Expanding { get; set; }
        private long _sampleStart;
        private long _sampleOffset;

        public bool IsStraggler(long now, bool monitor, bool spare, double peerRate)
        {
            if (!monitor || Slice.Replacement || Stop.IsCancellationRequested)
            {
                _sampleStart = 0;
                return false;
            }
            var offset = Slice.Next;
            if (_sampleStart == 0 || Slice.AttemptStart > _sampleStart)
            {
                _sampleStart = now;
                _sampleOffset = offset;
                return false;
            }
            var seconds = Stopwatch.GetElapsedTime(_sampleStart, now).TotalSeconds;
            // Give a new request longer to establish the connection. Only
            // interrupt network I/O, never a bandwidth, disk or retry wait.
            var left = Slice.End - offset + 1;
            var window = offset == Slice.Start ? 1 : left < peerRate / 4 ? .15 : .35;
            if (!Slice.Reading || seconds < window) return false;
            var rate = (offset - _sampleOffset) / seconds;
            _sampleStart = now;
            _sampleOffset = offset;
            // A trickling request can avoid the idle timeout indefinitely.
            // Reconnect once if peers were much faster, or share a large tail.
            var stalled = rate < peerRate / 3 && left > rate * .5;
            var worthSplitting = spare && left >= MinimumSharedLength && left > rate;
            return left > 0 && (stalled || worthSplitting || spare && rate == 0);
        }
    }

    public static async Task RunAsync(RangeDownloadFile file, DownloadConcurrencyController concurrency,
        Func<DownloadSlice, CancellationToken, Task> download,
        DownloadTransferProgress progress, int plannedLimit, CancellationToken token)
    {
        var slices = file.Slices;
        var target = concurrency.Update(0, progress.Bytes, false);
        var pending = new Queue<DownloadSlice>(slices);
        var running = new List<Worker>(Math.Min(target, slices.Count));
        var previous = progress.Bytes;
        var lastSaved = previous;
        var savedAt = Stopwatch.GetTimestamp();
        var start = savedAt;
        var initial = previous;
        var originalCount = slices.Count;
        // Register one completion per request. Waiting on all live tasks
        // again after every completion is quadratic at high connection counts.
        // Signals can coalesce: the loop drains every settled worker.
        var wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            AllowSynchronousContinuations = true,
            FullMode = BoundedChannelFullMode.DropWrite,
        });
        Action notify = () => wake.Writer.TryWrite(true);
        var tick = 0;
        using var timer = new Timer(_ =>
        {
            Volatile.Write(ref tick, 1);
            notify();
        }, null, TickMilliseconds, TickMilliseconds);
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (BalancePending(slices, pending, target - running.Count))
                    originalCount = slices.Count;
                var settled = false;
                while (running.Count < target && pending.TryDequeue(out var slice))
                {
                    var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
                    Task task;
                    try { task = download(slice, stop.Token); }
                    catch { stop.Dispose(); throw; }
                    running.Add(new Worker(slice, stop, task));
                    if (task.IsCompleted) settled = true;
                    else task.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(notify);
                }
                if (running.Count == 0) return;
                // Cancellation already reaches every worker. Their completion
                // or the 50 ms timer will wake the loop without registering
                // another cancellation callback on every read.
                if (!settled) await wake.Reader.ReadAsync().ConfigureAwait(false);
                for (var index = running.Count - 1; index >= 0; index--)
                {
                    var worker = running[index];
                    if (!worker.Task.IsCompleted) continue;
                    running.RemoveAt(index);
                    using var stop = worker.Stop;
                    try { await worker.Task.ConfigureAwait(false); }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested && !token.IsCancellationRequested)
                    {
                        // The retired reader's last completed write is now final.
                        Redistribute(slices, pending, worker.Slice, worker.ReplacementSlots, replacement: !worker.Expanding);
                        if (worker.Expanding) originalCount = slices.Count;
                    }
                }
                if (running.Count == 0 || Interlocked.Exchange(ref tick, 0) == 0) continue;
                var current = progress.Bytes;
                var now = Stopwatch.GetTimestamp();
                var elapsed = Stopwatch.GetElapsedTime(start, now);
                target = concurrency.Update((long)elapsed.TotalMilliseconds, current, current > previous && pending.Count > 0,
                    running.Count);
                if (current == previous) progress.ReportIdle();
                previous = current;
                // Plan for the new ceiling, not just the first ramp-up step.
                // Without queued work a transfer switched to auto could never
                // grow past its first 32 requests. Admission still follows
                // measured throughput and the shared connection budget.
                if (concurrency.PlanLimit > plannedLimit && target >= running.Count && !concurrency.Throttled)
                {
                    plannedLimit = concurrency.PlanLimit;
                    var count = pending.Count + running.Count;
                    if (count >= plannedLimit) continue;
                    var share = Math.DivRem(plannedLimit, count, out var extra);
                    int Slots(DownloadSlice item)
                    {
                        var slots = share + (extra > 0 ? 1 : 0);
                        var usable = (int)Math.Clamp((item.End - item.Next + 1) / (512 * 1024), 1, slots);
                        if (usable > share) extra--;
                        return usable;
                    }
                    for (var i = pending.Count; i > 0; i--)
                    {
                        var item = pending.Dequeue();
                        Redistribute(slices, pending, item, Slots(item), replacement: item.Replacement);
                    }
                    originalCount = slices.Count;
                    foreach (var worker in running)
                    {
                        var slots = Slots(worker.Slice);
                        if (slots == 1 || worker.Slice.Replacement || worker.Stop.IsCancellationRequested) continue;
                        worker.Expanding = true;
                        worker.ReplacementSlots = slots;
                        await worker.Stop.CancelAsync().ConfigureAwait(false);
                    }
                    continue;
                }
                if (current != lastSaved && Stopwatch.GetElapsedTime(savedAt, now).TotalSeconds >= 3)
                {
                    await file.SaveAsync(token).ConfigureAwait(false);
                    savedAt = Stopwatch.GetTimestamp();
                    lastSaved = current;
                }

                // Normally wait for a peer to finish. A resumed tail may
                // start with just one hole and have no peer to free a slot.
                var workers = Math.Min(target, originalCount);
                var nearEnd = progress.NearEnd;
                var free = running.Count < (nearEnd ? target : workers)
                    ? Math.Min(target - running.Count, concurrency.Free)
                    : 0;
                var monitor = pending.Count == 0 && !concurrency.Throttled && (free > 0 || nearEnd);
                var average = (current - initial) / elapsed.TotalSeconds / workers;
                List<Worker>? slow = null;
                foreach (var worker in running)
                {
                    if (!worker.IsStraggler(now, monitor, free > 0, average)) continue;
                    (slow ??= []).Add(worker);
                    // Without spare capacity, try just one reconnect per tick.
                    if (slow.Count >= free) break;
                }
                if (slow is null) continue;

                // Allocate before cancellation. Otherwise the first worker to
                // settle takes every unused slot, forcing its peers to restart
                // on a single stream even when several were equally slow.
                for (var i = 0; i < slow.Count; i++)
                {
                    var worker = slow[i];
                    var remaining = slow.Count - i;
                    var share = (free + remaining - 1) / remaining;
                    var left = worker.Slice.End - worker.Slice.Next + 1;
                    worker.ReplacementSlots = (int)Math.Clamp(left / MinSplitBytes, 1, Math.Min(MaxTailWorkers, share + 1));
                    free -= worker.ReplacementSlots - 1;
                    await worker.Stop.CancelAsync().ConfigureAwait(false);
                }
            }
        }
        finally
        {
            if (running.Count > 0)
            {
                // Propagate the triggering error only after no other worker can write.
                await Task.WhenAll(running.Select(worker => worker.Stop.CancelAsync())).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                await Task.WhenAll(running.Select(worker => worker.Task)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                foreach (var worker in running) worker.Stop.Dispose();
            }
        }
    }

    // When growth leaves a few excess pieces (e.g. 128 pieces for 127
    // available streams), share their bytes across the new requests. Only
    // still-queued contiguous ranges may change. Never span a resumed prefix.
    private static bool BalancePending(List<DownloadSlice> slices, Queue<DownloadSlice> pending, int slots)
    {
        if (slots < 4 || pending.Count <= slots || pending.Count > slots + slots / 4 ||
            pending.Peek().Replacement) return false;
        var from = pending.Peek().Start;
        var next = from;
        foreach (var slice in pending)
        {
            if (slice.Start != next) return false;
            next = slice.End + 1;
        }
        slices.RemoveRange(slices.Count - pending.Count, pending.Count);
        pending.Clear();
        EnqueueRanges(slices, pending, from, next - from, slots, replacement: false);
        return true;
    }

    private static void Redistribute(List<DownloadSlice> slices, Queue<DownloadSlice> pending, DownloadSlice old,
        int slots, bool replacement = true)
    {
        var from = old.Next;
        slices.Remove(old);
        if (from > old.End) return;
        var count = Math.Min(slots, RangeDownloadFile.MaximumSlices - slices.Count);
        EnqueueRanges(slices, pending, from, old.End - from + 1, count, replacement);
    }

    private static void EnqueueRanges(List<DownloadSlice> slices, Queue<DownloadSlice> pending,
        long from, long length, int count, bool replacement)
    {
        foreach (var range in Create(length, count, MinSplitBytes))
        {
            var slice = new DownloadSlice(new(from + range.From, from + range.To), replacement);
            slices.Add(slice);
            pending.Enqueue(slice);
        }
    }
}
