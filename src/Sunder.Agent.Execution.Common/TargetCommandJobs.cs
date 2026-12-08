using Sunder.Package.Agent.Contracts.Models;

namespace Sunder.Agent.Execution.Common;

internal sealed record CommandJobScope(Guid? SessionId, string WorkspaceId, string BindingId)
{
    internal static CommandJobScope From(AgentExecutionTargetContext context)
        => new(context.SessionId, context.Workspace.WorkspaceId, context.Binding.BindingId);
}

/// <summary>One target activation owns the process, output and cancellation for each ticket it issues.</summary>
internal sealed class TargetCommandJobs : IAsyncDisposable
{
    private const int MaxActive = 32;
    private const int MaxFinished = 32;
    private const int OutputCapacity = 51_200;
    private static readonly TimeSpan ReservationLifetime = TimeSpan.FromMinutes(1);

    private readonly object _gate = new();
    private readonly Dictionary<Guid, Job> _jobs = [];
    private bool _stopping;
    private Task? _shutdown;

    // Reserve has no process side effect. The caller can persist this ticket
    // before Start; Start never creates a job for an unknown or retired ticket.
    internal Guid Reserve(CommandJobScope scope,
        Func<CommandOutputWindow, CancellationToken, ValueTask<AgentShellCommandResult>> launch)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopping, this);
            Trim();
            if (_jobs.Values.Count(job => !job.IsFinished) >= MaxActive)
                throw new InvalidOperationException("The execution target has too many active commands.");

            var ticket = Guid.NewGuid();
            _jobs.Add(ticket, new Job(scope, launch));
            return ticket;
        }
    }

    internal Task<AgentShellCommandResult> Start(CommandJobScope scope, Guid ticket)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopping, this);
            var job = Find(scope, ticket);
            if (job.Work is not null) return job.Work;
            if (job.ReservedAt + ReservationLifetime <= DateTimeOffset.UtcNow)
                throw new InvalidOperationException("The command reservation expired before it started.");

            var launch = job.Launch!;
            job.Launch = null;
            job.Work = RunAsync(job, launch);
            return job.Work;
        }
    }

    private static async Task<AgentShellCommandResult> RunAsync(Job job,
        Func<CommandOutputWindow, CancellationToken, ValueTask<AgentShellCommandResult>> launch)
    {
        // No target or process code executes while the registry lock is held.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
            job.Stop.Token.ThrowIfCancellationRequested();
            return await launch(job.Output, job.Stop.Token).ConfigureAwait(false);
        }
        finally
        {
            job.Output.Complete();
        }
    }

    internal async Task<CommandOutputPage> ReadAsync(CommandJobScope scope, Guid ticket,
        long offset, int maximumCharacters, TimeSpan wait, CancellationToken cancellationToken)
    {
        if (wait < TimeSpan.Zero || wait > TimeSpan.FromSeconds(20)) throw new ArgumentOutOfRangeException(nameof(wait));
        if (maximumCharacters is < 2 or > OutputCapacity) throw new ArgumentOutOfRangeException(nameof(maximumCharacters));
        cancellationToken.ThrowIfCancellationRequested();
        Job job;
        lock (_gate) job = Find(scope, ticket);
        if (wait != TimeSpan.Zero)
        {
            using var reader = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            reader.CancelAfter(wait);
            try { await job.Output.WaitForOutputAsync(offset, reader.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return job.Output.Read(offset, maximumCharacters);
    }

    internal Task CancelAsync(CommandJobScope scope, Guid ticket)
    {
        lock (_gate) return StopAsync(Find(scope, ticket));
    }

    private static async Task StopAsync(Job job)
    {
        if (job.Work is null)
        {
            job.Launch = null;
            job.Work = Task.FromCanceled<AgentShellCommandResult>(new CancellationToken(true));
            job.Output.Complete();
            return;
        }
        if (job.IsFinished)
        {
            _ = job.Work.Exception;
            return;
        }
        if (!job.Work.IsCompleted) job.Cancellation ??= job.Stop.CancelAsync();
        if (job.Cancellation is not null) await job.Cancellation.ConfigureAwait(false);
        try { await job.Work.ConfigureAwait(false); }
        catch (OperationCanceledException) when (job.Stop.IsCancellationRequested) { }
    }

    internal async ValueTask<AgentShellCommandResult> RunForegroundAsync(CommandJobScope scope, Guid ticket, CancellationToken caller)
    {
        try
        {
            caller.ThrowIfCancellationRequested();
            return await Start(scope, ticket).WaitAsync(caller).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (caller.IsCancellationRequested)
        {
            await CancelAsync(scope, ticket).ConfigureAwait(false);
            throw;
        }
    }

    private Job Find(CommandJobScope scope, Guid ticket)
        => _jobs.TryGetValue(ticket, out var job) && job.Scope == scope
            ? job : throw new KeyNotFoundException("The command is not available for this workspace and session.");

    private void Trim()
    {
        var now = DateTimeOffset.UtcNow;
        var expired = _jobs.Where(entry => entry.Value.Work is null && entry.Value.ReservedAt + ReservationLifetime <= now);
        var old = _jobs.Where(entry => entry.Value.IsFinished).OrderByDescending(entry => entry.Value.ReservedAt).Skip(MaxFinished);
        foreach (var (ticket, job) in expired.Concat(old).ToArray())
        {
            _jobs.Remove(ticket);
            job.Output.Complete();
            job.Stop.Dispose();
            _ = job.Work?.Exception; // A detached caller may never collect the final result.
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _stopping = true;
            _shutdown ??= DrainAsync(_jobs.Values.ToArray());
            return new(_shutdown);
        }
    }

    private async Task DrainAsync(Job[] jobs)
    {
        try { await Task.WhenAll(jobs.Select(StopAsync)).ConfigureAwait(false); }
        finally
        {
            lock (_gate)
            {
                _jobs.Clear();
                foreach (var job in jobs) job.Stop.Dispose();
            }
        }
    }

    private sealed class Job(CommandJobScope scope, Func<CommandOutputWindow, CancellationToken, ValueTask<AgentShellCommandResult>> launch)
    {
        internal CommandJobScope Scope { get; } = scope;
        internal DateTimeOffset ReservedAt { get; } = DateTimeOffset.UtcNow;
        internal CommandOutputWindow Output { get; } = new(OutputCapacity);
        internal CancellationTokenSource Stop { get; } = new();
        internal Func<CommandOutputWindow, CancellationToken, ValueTask<AgentShellCommandResult>>? Launch { get; set; } = launch;
        internal Task<AgentShellCommandResult>? Work { get; set; }
        internal Task? Cancellation { get; set; }
        internal bool IsFinished => Work is { IsCompleted: true } && Cancellation is not { IsCompleted: false };
    }
}
