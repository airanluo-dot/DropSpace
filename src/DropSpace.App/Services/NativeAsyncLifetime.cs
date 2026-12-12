using Windows.Foundation;

namespace DropSpace.App.Services;

/// <summary>Retains native input ownership through Completed and any in-flight Cancel call.</summary>
internal static class NativeAsyncLifetime
{
    // The caller may retire its presentation immediately. The underlying
    // owner still holds any stream and admission slot until native completion.
    internal static Task<T> WaitForResultAsync<T>(Task<T> owned, CancellationToken token) =>
        owned.IsCompleted || !token.CanBeCanceled ? owned : WaitForOwnerAsync(owned, token);

    private static async Task<T> WaitForOwnerAsync<T>(Task<T> owned, CancellationToken token)
    {
        try { return await owned.WaitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Only a detached owner needs a separate observer for late errors.
            _ = owned.ContinueWith(static failed => { _ = failed.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }

    // AsTask(token) can cancel its projected Task before the native operation has
    // completed. Owners of streams/readers must await actual completion instead.
    // A late successful result is returned so the caller can acquire/dispose it,
    // then check its token before using it or starting another native operation.
    internal static Task<T> AwaitAsync<T>(IAsyncOperation<T> operation, CancellationToken token,
        Func<Action, Task>? cancelNative = null)
    {
        var completion = operation.AsTask(CancellationToken.None);
        return !token.CanBeCanceled || completion.IsCompleted ? completion :
            AwaitCompletionAsync(completion, operation, token, cancelNative);
    }

    internal static Task<T> AwaitAsync<T, TProgress>(IAsyncOperationWithProgress<T, TProgress> operation,
        CancellationToken token)
    {
        var completion = operation.AsTask(CancellationToken.None);
        return !token.CanBeCanceled || completion.IsCompleted ? completion :
            AwaitCompletionAsync(completion, operation, token, null);
    }

    internal static Task AwaitAsync(IAsyncAction operation, CancellationToken token,
        Func<Action, Task>? cancelNative = null)
    {
        var completion = operation.AsTask(CancellationToken.None);
        return !token.CanBeCanceled || completion.IsCompleted ? completion :
            AwaitCompletionAsync(CompleteActionAsync(completion), operation, token, cancelNative);
    }

    private static async Task<bool> CompleteActionAsync(Task completion)
    {
        await completion.ConfigureAwait(false);
        return true;
    }

    private static async Task<T> AwaitCompletionAsync<T>(Task<T> completion, IAsyncInfo operation, CancellationToken token,
        Func<Action, Task>? cancelNative)
    {
        Task cancellation = Task.CompletedTask;
        var registration = token.Register(() =>
        {
            // Register can invoke inline for an already-canceled token, including
            // on the UI dispatcher. Publisher Cancel must never run on that thread.
            Volatile.Write(ref cancellation, Task.Run(async () =>
            {
                try
                {
                    if (cancelNative is null) operation.Cancel();
                    else await cancelNative(operation.Cancel).ConfigureAwait(false);
                }
                catch (Exception) { /* Failed cancellation is not completion. */ }
            }));
        });
        try { return await completion.ConfigureAwait(false); }
        finally
        {
            registration.Dispose();
            await Volatile.Read(ref cancellation).ConfigureAwait(false);
        }
    }
}
