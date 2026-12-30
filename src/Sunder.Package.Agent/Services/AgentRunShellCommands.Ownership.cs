using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Threading.Channels;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Models;
using Sunder.Sdk.Rpc;
using Sunder.Sdk.Services;

namespace Sunder.Package.Agent.Services;

public sealed partial class AgentRunShellCommands
{
    private const string Prefix = "run.shell-command.v1.";
    private readonly Channel<bool> _admissions = Channel.CreateBounded<bool>(1);
    private readonly HashSet<Guid> _canceling = [];
    private readonly ShellCommandRecords _records = new(package);
    // The numeric values are part of the persisted v1 owner record.
    internal enum Phase { Foreground = 0, Detached = 1, Stopping = 2, StoppingDetached = 3 }

    internal sealed record Ownership(AgentShellCommandReservation Command, Phase State, string ToolId = "shell")
    {
        internal AgentDurableRunKey Run => new(Command.RunId, Command.SessionId, Command.RunRevision);
        internal AgentToolNotice Notice => new(Command.CommandId, Run, Command.ToolCallId, ToolId,
            AgentShellCommandReservation.ShellPackage, Command.PackageId);
        internal bool IsDetached => State is Phase.Detached or Phase.StoppingDetached;
        internal bool IsStopping => State is Phase.Stopping or Phase.StoppingDetached;
        internal Ownership Stop() => this with { State = IsDetached ? Phase.StoppingDetached : Phase.Stopping };
    }

    private static string Key(AgentShellCommandReservation command) => $"{Prefix}{command.SessionId:N}.{command.CommandId:N}";
    private async Task<Ownership?> ReadOwnershipAsync(string key, CancellationToken token)
    {
        var json = await package.Storage.State.GetValueAsync(key, token).ConfigureAwait(false);
        if (json is null) return null;
        return JsonSerializer.Deserialize<Ownership>(json, ShellCommandRecords.ReadOptions) is { Command: { } command } row
            && Key(command) == key && Enum.IsDefined(row.State) && !string.IsNullOrWhiteSpace(row.ToolId)
            && IsValidReservation(command)
            ? row : throw new InvalidDataException("Stored shell command ownership is invalid.");
    }
    private Task SaveAsync(Ownership row, CancellationToken token)
        => package.Storage.State.SetValueAsync(Key(row.Command), JsonSerializer.Serialize(row), token);
    private Task ForgetAsync(AgentShellCommandReservation command, CancellationToken token)
        => package.Storage.State.DeleteValueAsync(Key(command), token);

    // Claim under the session gate and release after the RPCs. A recovery pass
    // must not cancel a subset of an in-flight Stop in journal order. Only the
    // durable phase survives a restart, so a failed batch remains recoverable.
    internal sealed class StopBatch(AgentRunShellCommands owner) : IDisposable
    {
        private readonly List<Ownership> _rows = [];
        internal bool HasTickets => _rows.Count != 0;

        internal Task MarkStoppingAsync(Guid sessionId) => owner.MarkStoppingAsync(sessionId, this);

        internal void Claim(Ownership row)
        {
            lock (owner._canceling)
                if (owner._canceling.Add(row.Command.CommandId)) _rows.Add(row);
        }

        internal Task CancelAsync(CancellationToken token = default,
            ServiceProviderCatalog<AgentServices.IExecutionCommandsService>? catalog = null)
            => owner.CancelAsync(_rows, token, catalog);

        public void Dispose()
        {
            lock (owner._canceling)
                foreach (var row in _rows) owner._canceling.Remove(row.Command.CommandId);
            _rows.Clear();
        }
    }

    private async Task MarkStoppingAsync(Guid sessionId, StopBatch batch)
    {
        var keys = await package.Storage.State.ListKeysAsync($"{Prefix}{sessionId:N}.").ConfigureAwait(false);
        ExceptionDispatchInfo? failure = null;
        foreach (var key in keys)
        {
            try
            {
                if (await ReadOwnershipAsync(key, default).ConfigureAwait(false) is not { } row) continue;
                var stopping = row.Stop();
                if (!row.IsStopping) await SaveAsync(stopping, default).ConfigureAwait(false);
                batch.Claim(stopping);
            }
            catch (Exception error) when (!AgentServiceExceptionPolicy.IsFatal(error))
            {
                failure ??= ExceptionDispatchInfo.Capture(error);
            }
        }
        failure?.Throw();
    }

    private async Task CancelAsync(IReadOnlyList<Ownership> commands, CancellationToken token,
        ServiceProviderCatalog<AgentServices.IExecutionCommandsService>? catalog)
    {
        if (commands.Count == 0) return;
        catalog ??= await providers.ListAsync(token).ConfigureAwait(false);
        if (commands.Count == 1)
        {
            await ResolveAsync(commands[0], catalog, token).ConfigureAwait(false);
            return;
        }

        // Stopping a running writer releases the workspace to the next command.
        // Cancel waiting tickets first, even when recovering Stop after a restart.
        async Task<(Ownership Row, int Order)> ClassifyAsync(Ownership row)
        {
            if (FindIssuer(row.Command, catalog) is { } issuer)
            {
                try
                {
                    var page = await issuer.Service.ReadCommandAsync(Ticket(row.Command), 0, 2, 0, token).ConfigureAwait(false);
                    return (row, page.State switch { "reserved" => 0, "running" => 2, _ => 1 });
                }
                catch (SunderRpcException) { /* A failed read must not suppress cancellation. */ }
            }
            return (row, 1);
        }

        var classified = await Task.WhenAll(commands.Select(ClassifyAsync)).ConfigureAwait(false);
        ExceptionDispatchInfo? failure = null;
        foreach (var group in classified.GroupBy(item => item.Order).OrderBy(group => group.Key))
        {
            try { await Task.WhenAll(group.Select(item => ResolveAsync(item.Row, catalog, token))).ConfigureAwait(false); }
            catch (Exception error) when (!token.IsCancellationRequested && !AgentServiceExceptionPolicy.IsFatal(error))
            {
                failure ??= ExceptionDispatchInfo.Capture(error);
            }
        }
        failure?.Throw();
    }

    private async Task CancelAfterFailureAsync(AgentShellCommandReservation command)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            using var batch = new StopBatch(this);
            using (await transitions.EnterAsync(command.SessionId, budget.Token).ConfigureAwait(false))
            {
                // Session Stop owns the whole batch once it has marked this ticket.
                if (await ReadOwnershipAsync(Key(command), budget.Token).ConfigureAwait(false) is not { IsStopping: false } row) return;
                var stopping = row.Stop();
                await SaveAsync(stopping, budget.Token).ConfigureAwait(false);
                batch.Claim(stopping);
            }
            await batch.CancelAsync(budget.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is OperationCanceledException or SunderRpcException) { /* Reconciliation retries the durable stop. */ }
        catch (Exception error) when (error is JsonException or InvalidDataException)
        {
            await _records.ReportDamageAsync().ConfigureAwait(false);
        }
    }

    internal async Task<bool> ReconcileUntilStoppedAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var hasCommands = true;
            try { hasCommands = await ReconcileAsync(token).ConfigureAwait(false); }
            catch (SunderRpcException) { /* Keep the rows if the catalog or state service is unavailable. */ }
            if (hasCommands) await Task.Delay(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
            else await _admissions.Reader.ReadAsync(token).ConfigureAwait(false);
        }
        return true;
    }

    internal async Task<bool> ReconcileAsync(CancellationToken token)
    {
        var keys = await package.Storage.State.ListKeysAsync(Prefix, token).ConfigureAwait(false);
        if (keys.Count == 0) return false;
        sessions.Store.EnsureRuntimeGenerationCurrent();
        using var stopping = new StopBatch(this);
        var hasCommands = false;
        var detached = new List<Ownership>();
        foreach (var key in keys)
        {
            try
            {
                var row = await ReconcileOwnershipAsync(key, stopping, token).ConfigureAwait(false);
                if (row is null) continue;
                hasCommands = true;
                if (row.IsDetached && !row.IsStopping) detached.Add(row);
            }
            catch (SunderRpcException) { hasCommands = true; }
            catch (Exception error) when (error is JsonException or InvalidDataException)
            {
                await _records.ReportDamageAsync().ConfigureAwait(false);
            }
        }
        // Preserve damaged records for diagnosis. They cannot justify polling
        // storage or the provider catalog once the remaining tickets settle.
        if (!stopping.HasTickets && detached.Count == 0) return hasCommands;
        var catalog = await providers.ListAsync(token).ConfigureAwait(false);
        await ReconcileTicketAsync(stopping.CancelAsync(token, catalog)).ConfigureAwait(false);
        foreach (var row in detached)
            await ReconcileTicketAsync(ResolveAsync(row, catalog, token)).ConfigureAwait(false);
        return true;

        async Task ReconcileTicketAsync(Task operation)
        {
            try { await operation.ConfigureAwait(false); }
            catch (SunderRpcException) { /* Retry unresolved tickets on the next pass. */ }
            catch (Exception error) when (error is JsonException or InvalidDataException)
            {
                await _records.ReportDamageAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task<Ownership?> ReconcileOwnershipAsync(string key, StopBatch stopping, CancellationToken token)
    {
        if (key.Length != Prefix.Length + 65 || !Guid.TryParseExact(key.AsSpan(Prefix.Length, 32), "N", out var sessionId))
            throw new InvalidDataException("Stored shell command ownership key is invalid.");
        using var gate = await transitions.EnterAsync(sessionId, token).ConfigureAwait(false);
        var row = await ReadOwnershipAsync(key, token).ConfigureAwait(false);
        // Check the owner under the detach gate. Completed turns can still own commands.
        if (row is null || !row.IsStopping && HasOwner(row)) return row;
        if (!row.IsStopping)
        {
            row = row.Stop();
            await SaveAsync(row, token).ConfigureAwait(false);
        }
        stopping.Claim(row);
        return row;
    }

    private bool HasOwner(Ownership row)
    {
        var run = sessions.GetRun(row.Command.RunId);
        if (run?.Key != row.Run || run.Status is AgentDurableRunStatus.Stopped or AgentDurableRunStatus.Interrupted)
            return false;
        return row.IsDetached
            ? sessions.Store.HasToolCall(row.Notice)
            : runs.IsCurrent(row.Command.SessionId, row.Command.RunId, row.Command.RunRevision);
    }

    private async Task ResolveAsync(Ownership row, ServiceProviderCatalog<AgentServices.IExecutionCommandsService> catalog,
        CancellationToken token)
    {
        var command = row.Command;
        if (FindIssuer(command, catalog) is not { } issuer) return;
        var ticket = Ticket(command);
        AgentCommandPage? page = null;
        try
        {
            if (row.IsStopping) await issuer.Service.CancelCommandAsync(ticket, token).ConfigureAwait(false);
            if (row.IsDetached)
            {
                // A natural exit may have won the race with Cancel.
                page = await issuer.Service.ReadCommandAsync(ticket, 0, 51_200, 0, token).ConfigureAwait(false);
                if (page.StartOffset < 0 || page.NextOffset - page.StartOffset != page.Text.Length
                    || page.NextOffset > page.EndOffset || page.Text.Length > 51_200
                    || (page.State == "completed") != (page.Result is not null)) return;
                if (page.State == "reserved") return; // Preserve the original queued or uncertain admission.
            }
        }
        catch (SunderRpcException error) when (AgentShellCommandReservation.IsTicketUnavailable(error))
        {
            // Settle the owner record without inventing an exit status.
        }

        using (await transitions.EnterAsync(command.SessionId, token).ConfigureAwait(false))
        {
            if (await ReadOwnershipAsync(Key(command), token).ConfigureAwait(false) is not { } current
                || current.Command != command) return;
            // The transcript and owner journal commit independently. The stable
            // command ID makes delivery idempotent if deletion needs to be retried.
            if (current.IsDetached)
            {
                var observation = Observe(page);
                if (!sessions.TryObserveCommand(current.Notice, observation) || observation.Active) return;
            }
            await ForgetAsync(command, token).ConfigureAwait(false);
        }
    }

    private static ShellObservation Observe(AgentCommandPage? page)
    {
        if (page is null)
            return new("Unavailable", "Final status unavailable", "The command issuer no longer retains this ticket.", false, "shell-command-unavailable");
        var state = page switch
        {
            { Result.TimedOut: true } => "Timed out",
            { Result.ExitCode: 0 } => "Completed",
            { State: "running" } => "Running",
            { State: "canceled" } => "Canceled",
            _ => "Failed",
        };
        var result = page.State == "running" ? null : FinalResult("shell", null, page);
        var output = page.Result?.Output ?? page.Text;
        if (page.Failure is { Length: > 0 } failure) output += "\n" + failure;
        if (string.IsNullOrWhiteSpace(output)) output = result?.Content ?? "Waiting for output…";
        var truncated = page.Result?.WasTruncated ?? (page.StartOffset > 0 || page.NextOffset < page.EndOffset);
        if (output.Length > 51_200)
        {
            var start = output.Length - 51_200;
            output = output[(char.IsLowSurrogate(output[start]) ? start + 1 : start)..];
            truncated = true;
        }
        return new(state, result?.Summary ?? "Shell command running", output, truncated, result?.ErrorCode);
    }
}
