using System.Text.Json;
using Sunder.Generated.Packages.Younics_Ai_Agent_Models;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Sdk.Services;

namespace Sunder.Package.Agent.Tools.Shell;

internal sealed partial class ShellCommandRuns
{
    private readonly ShellCommandJournal _journal;
    private readonly IServiceProviders<IExecutionTargetService> _targets;
    private readonly IServiceProviders<IExecutionCommandsService> _commandTargets;
    public ShellCommandRuns(ShellCommandJournal journal, IServiceProviders<IExecutionTargetService> targets,
        IServiceProviders<IExecutionCommandsService> commandTargets)
    { _journal = journal; _targets = targets; _commandTargets = commandTargets; }

    internal static bool HasRunIdentity(AgentToolExecutionContext context)
        => context.SessionId is { } session && session != Guid.Empty && context.RunId is { } run && run != Guid.Empty
            && context.RunRevision is > 0 && !string.IsNullOrWhiteSpace(context.ToolCallId)
            && context.ResourceOperation is { ToolOwnerPackageId: "younics.ai.agent.tools.shell" } operation
            && operation.RunId == run && operation.RunRevision == context.RunRevision && operation.ToolCallId == context.ToolCallId;

    internal async Task<AgentToolResult> ExecuteAsync(AgentToolExecutionContext context, AgentToolRequest request,
        ServiceReference<IExecutionTargetService> reference, AgentExecutionTargetDescriptor descriptor,
        AgentExecutionTargetContext targetContext, AgentShellCommandRequest command, int? foregroundWaitSeconds, CancellationToken token)
    {
        var proposed = ShellCommandJournal.Create(context, request.ArgumentsJson, command.Command);
        ShellCommandRecord? previous;
        try { previous = await _journal.FindAsync(proposed.Item.CommandId, token).ConfigureAwait(false); }
        catch (Exception error) when (error is JsonException or InvalidDataException)
        {
            return ShellToolSource.Error(request.ToolId,
                "The saved command could not be verified. It may have run. Check its effects before trying again.",
                AgentToolResultErrorCodes.ToolOutcomeAmbiguous);
        }
        if (previous is not null)
        {
            if (previous.RequestHash != proposed.RequestHash)
                return ShellToolSource.Error(request.ToolId, "This shell call already has different arguments or workspace ownership.", "shell-command-conflict");
            return Receipt(request.ToolId, descriptor, await RefreshAsync(previous, token).ConfigureAwait(false));
        }
        if (SupportsLiveCommands(descriptor))
            return await RunLiveAsync(proposed, context, request.ToolId, reference, descriptor, targetContext, command,
                foregroundWaitSeconds ?? 10, token).ConfigureAwait(false);
        if (foregroundWaitSeconds is not null)
            return ShellToolSource.Error(request.ToolId, "The selected target does not support a separate foreground wait.", "shell-live-unavailable");

        var (row, added) = await _journal.AdmitAsync(proposed with { Item = proposed.Item with { State = "running" } }, token).ConfigureAwait(false);
        if (row is null) return PendingLimitReached(request.ToolId);
        if (!added) return Receipt(request.ToolId, descriptor, row);
        try
        {
            var result = await reference.Service.ExecuteShellAsync(new() { Context = targetContext, Request = command }, token).ConfigureAwait(false);
            await _journal.UpdateAsync(row.Item.CommandId, current => Finish(current, result), token).ConfigureAwait(false);
            return ShellToolSource.Completed(request.ToolId, descriptor, result);
        }
        catch
        {
            // The durable pre-dispatch row already prevents replay if this update also fails.
            await MarkUnconfirmedAsync(row.Item.CommandId).ConfigureAwait(false);
            throw;
        }
    }

    internal async Task<ShellCommandDetail?> DetailAsync(Guid id, CancellationToken token)
    {
        var row = await _journal.FindAsync(id, token).ConfigureAwait(false);
        if (row is null) return null;
        row = await RefreshAsync(row, token).ConfigureAwait(false);
        var command = await _journal.ReadCommandAsync(row, token).ConfigureAwait(false);
        return command is null ? null : new(row.Item with { Command = command }, row.Output, row.WasTruncated,
            !row.IsFinal && row.TicketId is not null && row.BindingId is not null);
    }

    internal async Task<bool> StopAsync(Guid id, CancellationToken token)
    {
        var row = await _journal.FindAsync(id, token).ConfigureAwait(false);
        if (row is null) return false;
        if (row.IsFinal) return true;
        if (row.TicketId is { } ticket && row.BindingId is { } binding)
        {
            var catalog = await _commandTargets.ListAsync(token).ConfigureAwait(false);
            if (Issuer(row, catalog) is not { } issuer) return false;
            try
            {
                await issuer.Service.CancelCommandAsync(new()
                {
                    TicketId = ticket, SessionId = row.Item.SessionId, WorkspaceId = row.Item.WorkspaceId, BindingId = binding,
                }, token).ConfigureAwait(false);
            }
            catch (Sunder.Sdk.Rpc.SunderRpcException error) when (AgentShellCommandReservation.IsTicketUnavailable(error))
            {
                await RefreshLiveAsync(row, catalog, token).ConfigureAwait(false);
                return false;
            }
            // Cancellation can race a natural exit. Only the issuer knows the outcome.
            var observed = await RefreshLiveAsync(row, catalog, token).ConfigureAwait(false);
            return observed.IsFinal && observed.Item.State != "unavailable";
        }
        return false;
    }

    internal async Task<IReadOnlyList<ShellCommandListItem>> ListAsync(CancellationToken token)
    {
        var snapshot = await RefreshJournalAsync(token).ConfigureAwait(false);
        return snapshot.Rows.OrderByDescending(row => row.CreatedAt)
            .Select(row => row.Item with { Command = ShellCommandJournal.Preview(row.Item.Command) }).ToArray();
    }

    private static AgentToolResult PendingLimitReached(string toolId)
        => ShellToolSource.Error(toolId, "Too many commands have an unconfirmed outcome. Check Commands and the Shell log.",
            "shell-command-limit");

    private async Task<ShellCommandJournal.Snapshot> RefreshJournalAsync(CancellationToken token)
    {
        var snapshot = await _journal.ReadAsync(token).ConfigureAwait(false);
        var rows = snapshot.Rows;
        // A command can finish without a foreground waiter or an open panel.
        // Reconcile before listing or counting active commands for a new launch.
        if (rows.Any(row => row.TicketId is not null && !row.IsFinal))
        {
            var catalog = await _commandTargets.ListAsync(token).ConfigureAwait(false);
            for (var i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                if (row.TicketId is not null && !row.IsFinal)
                    rows[i] = await RefreshLiveAsync(row, catalog, token).ConfigureAwait(false);
            }
        }
        return snapshot;
    }

    private Task<ShellCommandRecord> RefreshAsync(ShellCommandRecord row, CancellationToken token)
    {
        if (!row.IsFinal && row.TicketId is not null) return RefreshLiveAsync(row, token);
        return Task.FromResult(row);
    }

    private static ShellCommandRecord Finish(ShellCommandRecord row, AgentShellCommandResult result)
        => row with
        {
            Item = row.Item with { State = result.TimedOut ? "timed-out" : "completed", ExitCode = checked((int)result.ExitCode) },
            Output = ShellCommandJournal.Tail(result.Output),
            WasTruncated = result.WasTruncated || result.Output.Length > ShellCommandJournal.OutputLimit,
        };

    private async Task MarkUnconfirmedAsync(Guid id)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { await _journal.UpdateAsync(id, row => row with { Item = row.Item with { State = "unconfirmed" } }, budget.Token).ConfigureAwait(false); }
        catch (Exception error) when (error is OperationCanceledException or IOException or Sunder.Sdk.Rpc.SunderRpcException) { }
    }

    private static AgentToolResult Receipt(string toolId, AgentExecutionTargetDescriptor descriptor, ShellCommandRecord row)
    {
        if (row.Item.ExitCode is { } exit)
            return ShellToolSource.Completed(toolId, descriptor, new()
            {
                ExitCode = exit, TimedOut = row.Item.State == "timed-out", Output = row.Output,
                WasTruncated = row.WasTruncated, WorkingDirectory = null,
            });
        var errorCode = row.Item.State switch
        {
            "unconfirmed" or "unavailable" => AgentToolResultErrorCodes.ToolOutcomeAmbiguous,
            "failed" or "canceled" => "shell-command-stopped",
            _ => null,
        };
        return new()
        {
            ToolId = toolId, Summary = $"Shell command {row.Item.State}", Content = row.Output,
            StructuredPayloadJson = JsonSerializer.Serialize(new { commandId = row.Item.CommandId, state = row.Item.State }),
            IsError = errorCode is not null, ErrorCode = errorCode,
            WasTruncated = row.WasTruncated, BackendId = $"{descriptor.TargetKind}:{descriptor.TargetId}",
            PresentationPayloadJson = null, Sources = null, RequiresPromptContextRefresh = true,
        };
    }
}
