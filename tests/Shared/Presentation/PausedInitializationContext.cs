using Sunder.Package.Agent.TestSupport;

namespace Sunder.Package.Agent.Tests;

// Hold the first UI continuation across Quit. Record any subsequent dispatcher
// escalation without throwing on a test host thread.
internal sealed class PausedInitializationContext : SynchronizationContext
{
    public TaskCompletionSource<Action> Pending { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public FailureRecordingSynchronizationContext FollowUp { get; } = new();

    public Task Start(Func<Task> initialize)
    {
        var previous = Current;
        try
        {
            SetSynchronizationContext(this);
            return initialize();
        }
        finally { SetSynchronizationContext(previous); }
    }

    public override void Post(SendOrPostCallback callback, object? state)
    {
        if (!Pending.TrySetResult(() => callback(state))) FollowUp.Post(callback, state);
    }
}
