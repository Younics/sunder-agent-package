#if SUNDER_AGENT_LIVE_COMMANDS
using System.Diagnostics;
using System.Text.Json;
using Sunder.Generated.Packages.Younics_Ai_Agent_Models;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Sdk.Rpc;
using Sunder.Sdk.Services;
using IExecutionCommandsService = Sunder.Generated.Packages.Younics_Ai_Agent_Services.CYounics_Ai_Agent_Execution_Commands.IExecutionCommandsService;
using IExecutionTargetService = Sunder.Generated.Packages.Younics_Ai_Agent_Services.CYounics_Ai_Agent_Execution_Target.IExecutionTargetService;

namespace Sunder.Package.Agent.Tools.Shell;

internal sealed partial class ShellCommandRuns
{
    internal static bool SupportsLiveCommands(AgentExecutionTargetDescriptor descriptor)
        => descriptor.SupportsShell && descriptor.Facets.Contains(Protocol.AgentExecutionFacetIds.LiveCommands, StringComparer.Ordinal);

    internal ValueTask<ServiceProviderCatalog<IExecutionTargetService>> ListExecutionTargetsAsync(CancellationToken token)
        => _targets.ListAsync(token);

    internal async Task<ServiceProvider<IExecutionCommandsService>?> FindLiveIssuerAsync(
        ServiceReference<IExecutionTargetService> selected, CancellationToken token, string? ownerPackageId = null)
    {
        var targets = await ListExecutionTargetsAsync(token).ConfigureAwait(false);
        var target = targets.Providers.SingleOrDefault(candidate => candidate.State == ServiceProviderState.Active
            && (ownerPackageId is null || candidate.PackageId == ownerPackageId)
            && candidate.RetirementToken == selected.RetirementToken);
        if (target is null) return null;

        var commands = await _commandTargets.ListAsync(token).ConfigureAwait(false);
        // The Host gives sibling providers the package activation ID and session
        // generation, but allocates an epoch per provider. Pin the issuer's own epoch.
        return commands.Providers.SingleOrDefault(candidate =>
            candidate.State == ServiceProviderState.Active && candidate.PackageId == target.PackageId
            && candidate.PackageVersion == target.PackageVersion && candidate.ProviderId == target.ProviderId + ".commands"
            && candidate.ActivationId == target.ActivationId && candidate.SessionGeneration == target.SessionGeneration);
    }

    private async Task<AgentToolResult> RunLiveAsync(ShellCommandRecord proposed, AgentToolExecutionContext context,
        string toolId, ServiceReference<IExecutionTargetService> selected, AgentExecutionTargetDescriptor descriptor,
        AgentExecutionTargetContext targetContext, AgentShellCommandRequest command, int foregroundSeconds, CancellationToken token)
    {
        var issuer = await FindLiveIssuerAsync(selected, token, context.ResourceOperation!.ExecutionTargetOwnerPackageId).ConfigureAwait(false);
        if (issuer is null)
            return ShellToolSource.Error(toolId, "The selected execution target has no current command service.", "shell-live-unavailable");

        await ListAsync(token).ConfigureAwait(false);
        await selected.EnsureCurrentAsync(token).ConfigureAwait(false);
        var ticket = await issuer.Service.ReserveCommandAsync(new() { Context = targetContext, Request = command }, token).ConfigureAwait(false);
        if (ticket.TicketId == Guid.Empty || ticket.SessionId != proposed.Item.SessionId
            || ticket.WorkspaceId != proposed.Item.WorkspaceId || ticket.BindingId != targetContext.Binding.BindingId)
            throw new InvalidDataException("The execution target returned a ticket outside the approved command scope.");

        // Losing a reservation can only expire an unstarted ticket. Only the
        // caller that durably inserted it is allowed to dispatch Start.
        var (row, added) = await _journal.AdmitAsync(proposed with
        {
            TicketId = ticket.TicketId, BindingId = ticket.BindingId, TargetPackage = issuer.PackageId,
            TargetProvider = issuer.ProviderId, TargetVersion = issuer.PackageVersion, TargetActivation = issuer.ActivationId,
            TargetEpoch = issuer.ActivationEpoch, TargetGeneration = issuer.SessionGeneration,
        }, token).ConfigureAwait(false);
        if (!added)
        {
            await issuer.Service.CancelCommandAsync(ticket, token).ConfigureAwait(false);
            return Receipt(toolId, descriptor, await RefreshAsync(row, token).ConfigureAwait(false));
        }

        if (context.ResourceOperation!.ActionId == AgentShellCommandReservation.ReserveAction)
        {
            // Only the successful insert returns the capability to the run owner.
            // A repeated call may inspect this command, but never instruct a new Start.
            var reservation = new AgentShellCommandReservation(row.Item.CommandId, ticket.TicketId, ticket.SessionId,
                ticket.WorkspaceId, ticket.BindingId, row.RunId, row.Revision, context.ToolCallId!,
                issuer.PackageId, issuer.PackageVersion, issuer.ProviderId, issuer.ActivationId,
                issuer.ActivationEpoch, issuer.SessionGeneration, foregroundSeconds);
            return new()
            {
                ToolId = toolId, Summary = "Shell command reserved", Content = null, StructuredPayloadJson = null,
                Sources = null, WasTruncated = false, IsError = false, ErrorCode = AgentShellCommandReservation.Reserved,
                BackendId = $"{descriptor.TargetKind}:{descriptor.TargetId}",
                PresentationPayloadJson = JsonSerializer.Serialize(reservation), RequiresPromptContextRefresh = false,
            };
        }

        try
        {
            await selected.EnsureCurrentAsync(token).ConfigureAwait(false);
            await issuer.Service.StartCommandAsync(ticket, token).ConfigureAwait(false);
            var started = Stopwatch.GetTimestamp();
            var wait = TimeSpan.FromSeconds(foregroundSeconds);
            do
            {
                var remaining = wait - Stopwatch.GetElapsedTime(started);
                var waitMs = (int)Math.Clamp(remaining.TotalMilliseconds, 0, 1000);
                row = await ReadPageAsync(row, issuer, waitMs, token).ConfigureAwait(false);
            }
            while (!row.IsFinal && Stopwatch.GetElapsedTime(started) < wait);
            return Receipt(toolId, descriptor, row);
        }
        catch (Exception error) when (token.IsCancellationRequested || error is SunderRpcException
            { Error.Kind: SunderRpcErrorKind.Cancelled or SunderRpcErrorKind.DeadlineExceeded })
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                await issuer.Service.CancelCommandAsync(ticket, cleanup.Token).ConfigureAwait(false);
                await ReadPageAsync(row, issuer, 0, cleanup.Token).ConfigureAwait(false);
            }
            catch (Exception stopError) when (stopError is OperationCanceledException or SunderRpcException)
            { await MarkUnconfirmedAsync(row.Item.CommandId).ConfigureAwait(false); }
            throw;
        }
        catch
        {
            await MarkUnconfirmedAsync(row.Item.CommandId).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<ShellCommandRecord> RefreshLiveAsync(ShellCommandRecord row, CancellationToken token)
        => await RefreshLiveAsync(row, await _commandTargets.ListAsync(token).ConfigureAwait(false), token).ConfigureAwait(false);

    private static ServiceProvider<IExecutionCommandsService>? Issuer(ShellCommandRecord row,
        ServiceProviderCatalog<IExecutionCommandsService> catalog)
        => catalog.Providers.SingleOrDefault(candidate => candidate.State == ServiceProviderState.Active
            && candidate.PackageId == row.TargetPackage && candidate.PackageVersion == row.TargetVersion && candidate.ProviderId == row.TargetProvider
            && candidate.ActivationId == row.TargetActivation && candidate.ActivationEpoch == row.TargetEpoch
            && candidate.SessionGeneration == row.TargetGeneration);

    private async Task<ShellCommandRecord> RefreshLiveAsync(ShellCommandRecord row,
        ServiceProviderCatalog<IExecutionCommandsService> catalog, CancellationToken token)
    {
        var issuer = Issuer(row, catalog);
        var state = "unconfirmed";
        if (issuer is not null)
        {
            try { return await ReadPageAsync(row, issuer, 0, token).ConfigureAwait(false); }
            catch (SunderRpcException error) when (AgentShellCommandReservation.IsTicketUnavailable(error))
            {
                state = "unavailable";
            }
            catch (SunderRpcException error) when (error.Error.Kind is SunderRpcErrorKind.StaleEndpoint or SunderRpcErrorKind.Unavailable) { }
        }
        return await _journal.UpdateAsync(row.Item.CommandId, current =>
            current with { Item = current.Item with { State = state } }, token).ConfigureAwait(false);
    }

    private async Task<ShellCommandRecord> ReadPageAsync(ShellCommandRecord row,
        ServiceProvider<IExecutionCommandsService> issuer, int waitMilliseconds, CancellationToken token)
    {
        var page = await issuer.Service.ReadCommandAsync(new()
        {
            Ticket = new() { TicketId = row.TicketId!.Value, SessionId = row.Item.SessionId,
                WorkspaceId = row.Item.WorkspaceId, BindingId = row.BindingId! },
            Offset = row.NextOffset, MaximumCharacters = ShellCommandJournal.OutputLimit, WaitMilliseconds = waitMilliseconds,
        }, token).ConfigureAwait(false);
        if (page.StartOffset < row.NextOffset || page.StartOffset > page.NextOffset || page.NextOffset > page.EndOffset
            || page.NextOffset - page.StartOffset != page.Text.Length || page.Text.Length > ShellCommandJournal.OutputLimit
            || (page.State == "completed") != (page.Result is not null))
            throw new InvalidDataException("The execution target returned inconsistent command output offsets or state.");

        return await _journal.UpdateAsync(row.Item.CommandId, current =>
        {
            if (page.Result is { } result) return Finish(current, result);
            // Overlapping reads (e.g. a panel opening mid-wait) can commit out of order.
            if (page.NextOffset < current.NextOffset || page.State == "reserved" && current.Item.State == "running")
                return current;
            var gap = page.StartOffset > current.NextOffset;
            var skip = gap ? 0 : checked((int)(current.NextOffset - page.StartOffset));
            var output = gap ? page.Text : current.Output + page.Text[skip..];
            if (page.Failure is { Length: > 0 } failure) output += "\n" + failure;
            return current with { Item = current.Item with { State = page.State == "reserved" ? "starting" : page.State },
                Output = ShellCommandJournal.Tail(output), NextOffset = page.NextOffset,
                WasTruncated = current.WasTruncated || gap || output.Length > ShellCommandJournal.OutputLimit };
        }, token).ConfigureAwait(false);
    }
}
#endif
