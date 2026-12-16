using DropSpace.Core.Downloads;
using DropSpace.Infrastructure.Downloads;

internal static class RetryCheck
{
    internal static async Task RunAsync(string url, string directory)
    {
        using var engine = new HttpRangeDownloader();
        engine.Transfers.SetLimit(1);
        using var held = await engine.Transfers.AcquireAsync(default);
        var journal = new FailingJournal();
        await using var manager = new DownloadManager(engine, journal);
        var queued = new TaskCompletionSource<DownloadTaskSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.TaskChanged += (_, task) =>
        {
            if (task is { State: DownloadTaskState.Queued, Stage: DownloadStage.Queued, RunId: 2 }) queued.TrySetResult(task);
        };
        await manager.EnqueueAsync(url, directory, "retry.bin");
        var id = manager.Tasks.Single().Id;
        await manager.PauseAsync(id);
        journal.FailNextQueue = true;
        try { await manager.ResumeAsync(id); throw new InvalidOperationException("A failed write was accepted."); }
        catch (IOException) { }
        if (manager.FindTask(id) is not { State: DownloadTaskState.Paused, RunId: 1 })
            throw new InvalidOperationException("A failed resume left a queued task without a transfer.");
        await manager.ResumeAsync(id);
        var retry = await queued.Task.WaitAsync(TimeSpan.FromSeconds(3));
        if (journal.Last != retry) throw new InvalidOperationException("The queued run did not match its checkpoint.");
        await manager.CancelAsync(id);
        if (manager.FindTask(id)?.State != DownloadTaskState.Cancelled || File.Exists(retry.OutputPath))
            throw new InvalidOperationException("Cancelling a queued retry left a published file.");
        Console.WriteLine("A journal failure kept the paused download retryable. The next run queued and cancelled cleanly.");
    }

    private sealed class FailingJournal : IDownloadTaskRepository
    {
        public bool FailNextQueue { get; set; }
        public DownloadTaskSnapshot? Last { get; private set; }
        public Task UpsertAsync(DownloadTaskSnapshot snapshot, CancellationToken token = default)
        {
            if (FailNextQueue && snapshot.State == DownloadTaskState.Queued)
            {
                FailNextQueue = false;
                throw new IOException("Simulated journal write failure.");
            }
            Last = snapshot;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<DownloadTaskSnapshot>> GetAllAsync(CancellationToken token = default) =>
            Task.FromResult<IReadOnlyList<DownloadTaskSnapshot>>([]);
    }
}
