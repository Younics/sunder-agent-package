using System.Runtime.ExceptionServices;

namespace Sunder.Package.Agent.Shared.Presentation;

internal static class PresentationWait
{
    internal static Task WhenAllAsync(CancellationToken token, params Task[] reads)
        => Task.WhenAll(reads).WaitAndObserveAsync(token);

    internal static async Task<T> WaitAndObserveAsync<T>(this Task<T> pending, CancellationToken token)
    {
        await WaitAndObserveAsync((Task)pending, token).ConfigureAwait(false);
        return await pending.ConfigureAwait(false);
    }

    // Navigation and Quit must release a view even if a service ignores
    // cancellation. WaitAsync stops waiting, but the operation can still fault.
    internal static async Task WaitAndObserveAsync(this Task pending, CancellationToken token)
    {
        try { await pending.WaitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _ = pending.ContinueWith(static completed =>
            {
                var failure = completed.Exception!;
                if (PresentationExceptionPolicy.IsFatal(failure))
                    ThreadPool.QueueUserWorkItem(static state => ExceptionDispatchInfo.Capture((Exception)state!).Throw(), failure);
            }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            throw;
        }
    }
}
