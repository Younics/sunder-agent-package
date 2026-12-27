using System.Runtime.ExceptionServices;
using Sunder.Package.Agent.Shared.Presentation;

namespace Sunder.Package.Agent.PackageViews;

internal static class AgentViewReads
{
    // Navigation and Quit must release a view even if a service ignores
    // cancellation. WaitAsync stops waiting, but the aggregate can still fault.
    internal static async Task WaitAsync(CancellationToken token, params Task[] reads)
    {
        var pending = Task.WhenAll(reads);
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
