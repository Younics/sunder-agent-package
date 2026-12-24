using System.Text.Json;
using System.Threading.Channels;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Models;
using Sunder.Sdk.Rpc;
using Sunder.Sdk.Services;
using AgentServices = Sunder.Generated.Packages.Younics_Ai_Agent_Services;

namespace Sunder.Package.Agent.Services;

public sealed partial class AgentRunShellCommands
{
    private const string Prefix = "run.shell-command.v1.";
    private readonly Channel<bool> _admissions = Channel.CreateBounded<bool>(1);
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
        return JsonSerializer.Deserialize<Ownership>(json) is { } row && Key(row.Command) == key
            ? row : throw new InvalidDataException("Stored shell command ownership is invalid.");
    }
    private Task SaveAsync(Ownership row, CancellationToken token)
        => package.Storage.State.SetValueAsync(Key(row.Command), JsonSerializer.Serialize(row), token);
    private Task ForgetAsync(AgentShellCommandReservation command, CancellationToken token)
        => package.Storage.State.DeleteValueAsync(Key(command), token);

    // The session gate excludes new admissions and detaches while Stop records
    // its intent, including tickets from already completed turns.
    internal async Task<IReadOnlyList<Ownership>> MarkStoppingAsync(Guid sessionId)
    {
        var result = new List<Ownership>();
        var keys = await package.Storage.State.ListKeysAsync($"{Prefix}{sessionId:N}.").ConfigureAwait(false);
        foreach (var key in keys)
        {
            if (await ReadOwnershipAsync(key, default).ConfigureAwait(false) is not { } row) continue;
            var stopping = row.Stop();
            await SaveAsync(stopping, default).ConfigureAwait(false);
            result.Add(stopping);
        }
        return result;
    }

    internal async Task CancelAsync(IReadOnlyList<Ownership> commands, CancellationToken token = default)
    {
        if (commands.Count == 0) return;
        var catalog = await providers.ListAsync(token).ConfigureAwait(false);
        await Task.WhenAll(commands.Select(row => ResolveAsync(row, catalog, token))).ConfigureAwait(false);
    }

    private async Task CancelAfterFailureAsync(AgentShellCommandReservation command)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            Ownership stopping;
            using (await transitions.EnterAsync(command.SessionId, budget.Token).ConfigureAwait(false))
            {
                if (await ReadOwnershipAsync(Key(command), budget.Token).ConfigureAwait(false) is not { } row) return;
                stopping = row.Stop();
                await SaveAsync(stopping, budget.Token).ConfigureAwait(false);
            }
            await CancelAsync([stopping], budget.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is OperationCanceledException or SunderRpcException) { /* Reconciliation retries the durable stop. */ }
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
        var catalog = await providers.ListAsync(token).ConfigureAwait(false);
        foreach (var key in keys)
        {
            try { await ReconcileCommandAsync(key, catalog, token).ConfigureAwait(false); }
            catch (SunderRpcException) { /* One unreachable issuer must not prevent other tickets from stopping. */ }
        }
        return true;
    }

    private async Task ReconcileCommandAsync(string key, ServiceProviderCatalog<AgentServices.IExecutionCommandsService> catalog,
        CancellationToken token)
    {
        var sessionId = Guid.ParseExact(key.AsSpan(Prefix.Length, 32), "N");
        Ownership row;
        using (await transitions.EnterAsync(sessionId, token).ConfigureAwait(false))
        {
            if (await ReadOwnershipAsync(key, token).ConfigureAwait(false) is not { } current) return;
            row = current;
            // Read the phase and check the active handle under the detach gate. A
            // turn that detached and then completed must keep its command running.
            if (!row.IsStopping && !HasOwner(row))
            {
                row = row.Stop();
                await SaveAsync(row, token).ConfigureAwait(false);
            }
        }
        if (row.State != Phase.Foreground) await ResolveAsync(row, catalog, token).ConfigureAwait(false);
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
