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
    private enum Phase { Foreground, Detached, Stopping }
    private sealed record Ownership(AgentShellCommandReservation Command, Phase State);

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
    internal async Task<IReadOnlyList<AgentShellCommandReservation>> MarkStoppingAsync(Guid sessionId)
    {
        var result = new List<AgentShellCommandReservation>();
        var keys = await package.Storage.State.ListKeysAsync($"{Prefix}{sessionId:N}.").ConfigureAwait(false);
        foreach (var key in keys)
            if (await ReadOwnershipAsync(key, default).ConfigureAwait(false) is { } row)
            {
                await SaveAsync(row with { State = Phase.Stopping }, default).ConfigureAwait(false);
                result.Add(row.Command);
            }
        return result;
    }

    internal async Task CancelAsync(IReadOnlyList<AgentShellCommandReservation> commands, CancellationToken token = default)
    {
        if (commands.Count == 0) return;
        var catalog = await providers.ListAsync(token).ConfigureAwait(false);
        await Task.WhenAll(commands.Select(command => CancelAsync(command, catalog, token))).ConfigureAwait(false);
    }

    private async Task CancelAsync(AgentShellCommandReservation command, ServiceProviderCatalog<AgentServices.IExecutionCommandsService> catalog,
        CancellationToken token)
    {
        if (FindIssuer(command, catalog) is not { } issuer) return;
        try { await issuer.Service.CancelCommandAsync(Ticket(command), token).ConfigureAwait(false); }
        catch (SunderRpcException error) when (error.Error.Code == "agent.execution.command-unavailable") { }
        await ForgetAsync(command, token).ConfigureAwait(false);
    }

    private async Task CancelAfterFailureAsync(AgentShellCommandReservation command)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            using (await transitions.EnterAsync(command.SessionId, budget.Token).ConfigureAwait(false))
            {
                if (await ReadOwnershipAsync(Key(command), budget.Token).ConfigureAwait(false) is not { } row) return;
                await SaveAsync(row with { State = Phase.Stopping }, budget.Token).ConfigureAwait(false);
            }
            await CancelAsync([command], budget.Token).ConfigureAwait(false);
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

    private async Task<bool> ReconcileAsync(CancellationToken token)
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
            var command = current.Command;
            var run = sessions.GetRun(command.RunId);
            // Read the phase and check the active handle under the detach gate. A
            // turn that detached and then completed must keep its command running.
            if (row.State != Phase.Stopping && (run is null || run.Status is AgentDurableRunStatus.Stopped or AgentDurableRunStatus.Interrupted
                || row.State == Phase.Foreground && !runs.IsCurrent(sessionId, command.RunId, command.RunRevision)))
            {
                row = row with { State = Phase.Stopping };
                await SaveAsync(row, token).ConfigureAwait(false);
            }
        }
        if (row.State == Phase.Stopping)
        {
            await CancelAsync(row.Command, catalog, token).ConfigureAwait(false);
            return;
        }
        if (row.State != Phase.Detached || FindIssuer(row.Command, catalog) is not { } issuer) return;
        try
        {
            var page = await issuer.Service.ReadCommandAsync(Ticket(row.Command), 0, 2, 0, token).ConfigureAwait(false);
            if (!IsTerminal(page.State)) return;
        }
        catch (SunderRpcException error) when (error.Error.Code == "agent.execution.command-unavailable") { }
        await ForgetAsync(row.Command, token).ConfigureAwait(false);
    }
}
