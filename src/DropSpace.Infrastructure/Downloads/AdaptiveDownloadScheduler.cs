// Ported from NovaClip Beta8, b798c571dad1cae03c16129e4b4c43b85b428d7a.
using System.Diagnostics;

namespace DropSpace.Infrastructure.Downloads;

/// <summary>Managed packages keep their fixed, validator-bound parts. Change
/// only how many requests are admitted as the current ones finish.</summary>
internal static class AdaptiveDownloadScheduler
{
    public static async Task RunAsync(int count, int maximum, DownloadConcurrencyController concurrency,
        Func<int, Task> download, DownloadTransferProgress progress, CancellationToken token)
    {
        if (count <= 0) return;
        maximum = Math.Clamp(maximum, 1, count);
        var previous = progress.Bytes;
        var target = Math.Min(maximum, concurrency.Update(0, previous, false));
        var next = 0;
        var running = new List<Task>();
        var start = Stopwatch.GetTimestamp();
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(50));
        var tick = timer.WaitForNextTickAsync().AsTask();
        try
        {
            while ((next < count || running.Count > 0) && !token.IsCancellationRequested)
            {
                while (next < count && running.Count < target) running.Add(download(next++));
                if (await Task.WhenAny(running.Append(tick)).ConfigureAwait(false) != tick)
                {
                    if (running.Any(task => task.IsFaulted || task.IsCanceled)) break;
                    running.RemoveAll(task => task.IsCompletedSuccessfully);
                    continue;
                }
                tick = timer.WaitForNextTickAsync().AsTask();
                var current = progress.Bytes;
                var elapsed = (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                target = Math.Min(maximum, concurrency.Update(elapsed, current, current > previous && next < count,
                    running.Count));
                if (current == previous) progress.ReportIdle();
                previous = current;
            }
        }
        finally
        {
            // Part failures cancel their siblings. Observe all of them before
            // merging, returning a rejected range, or releasing the transfer.
            await Task.WhenAll(running).ConfigureAwait(false);
        }
        token.ThrowIfCancellationRequested();
    }
}
