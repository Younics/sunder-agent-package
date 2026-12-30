using System.Diagnostics;
using System.Text.Json;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Models;
using Sunder.Package.Agent.Protocol;
using Sunder.Package.Agent.Shared.Execution;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Rpc;
using Sunder.Sdk.Services;

namespace Sunder.Package.Agent.Services;

public sealed partial class AgentRunShellCommands(
    IPackageContext package, AgentSessionService sessions, AgentActiveRunRegistry runs,
    IServiceProviders<AgentServices.IExecutionCommandsService> providers, AgentSessionTransitionGate transitions)
{
    internal static bool IsRunCommand(AgentToolInvocationReference invocation, AgentToolExecutionContext context)
        => invocation.OwnerPackageId == AgentShellCommandReservation.ShellPackage
            && invocation.Descriptor.ToolId == "shell"
            && invocation.ExecutionTarget?.SupportsFacet(AgentExecutionFacetIds.LiveCommands) == true
            && context is { SessionId: not null, RunId: not null, RunRevision: > 0, Workspace: not null, ExecutionBinding: not null }
            && !string.IsNullOrWhiteSpace(context.ToolCallId);

    internal async Task<AgentToolResult> ExecuteReservedAsync(AgentToolInvocationReference invocation,
        AgentToolExecutionContext context, AgentToolResult reply,
        Func<AgentServices.IExecutionCommandsService, AgentCommandTicket, CancellationToken, ValueTask<AgentToolResult?>> startInWorkspace,
        CancellationToken token)
    {
        var command = JsonSerializer.Deserialize<AgentShellCommandReservation>(
            reply.PresentationPayloadJson ?? "null", ShellCommandRecords.ReadOptions);
        var target = invocation.ExecutionTargetProvider;
        if (command is null || target is null || !IsValidReservation(command)
            || command.SessionId != context.SessionId || command.RunId != context.RunId || command.RunRevision != context.RunRevision
            || command.ToolCallId != context.ToolCallId || command.WorkspaceId != context.Workspace?.WorkspaceId
            || command.BindingId != context.ExecutionBinding?.BindingId
            || command.PackageId != target.PackageId || command.PackageVersion != target.PackageVersion
            || command.ProviderId != target.ProviderId + ".commands" || command.ActivationId != target.ActivationId
            || command.SessionGeneration != target.SessionGeneration)
            throw new InvalidDataException("The shell reservation does not match the approved execution.");

        var catalog = await providers.ListAsync(token).ConfigureAwait(false);
        var issuer = FindIssuer(command, catalog) ?? throw new InvalidOperationException("The command issuer is no longer active.");
        var ticket = Ticket(command);
        var key = new AgentDurableRunKey(command.RunId, command.SessionId, command.RunRevision);
        AgentActiveRunHandle active;
        CancellationTokenSource runCancellation;
        bool mustStayJoined;
        using (await transitions.EnterAsync(key.SessionId, token).ConfigureAwait(false))
        {
            active = runs.GetCurrent(key.SessionId, key.RunId, key.RunRevision) ?? throw new AgentRunTranscriptWriteRejectedException();
            if (sessions.GetLatestRun(key.SessionId) is not { FinishedAtUtc: null } current || current.Key != key)
                throw new AgentRunTranscriptWriteRejectedException();
            if (await ReadOwnershipAsync(Key(command), token).ConfigureAwait(false) is not null)
                throw new InvalidOperationException("The command already has a launch record; its launch will not be repeated.");
            mustStayJoined = active.IsCallerOwned || sessions.Store.HasOwnedPackageSubmission(key);
            sessions.Store.EnsureRuntimeGenerationCurrent();
            await SaveAsync(new(command, Phase.Foreground, reply.ToolId), token).ConfigureAwait(false);
            _admissions.Writer.TryWrite(true);
            runCancellation = CancellationTokenSource.CreateLinkedTokenSource(token, active.CancellationTokenSource.Token);
        }

        using var lifetime = runCancellation;
        token = lifetime.Token;
        try
        {
            // Only the execution that saved the new reservation may start it. Recovery
            // can inspect or cancel this ticket even if Start never returns a reply.
            await target.EnsureCurrentAsync(token).ConfigureAwait(false);
            bool startAcknowledged;
            try
            {
                if (await startInWorkspace(issuer.Service, ticket, token).ConfigureAwait(false) is { } rejected)
                {
                    await CancelAfterFailureAsync(command).ConfigureAwait(false);
                    return rejected;
                }
                startAcknowledged = true;
            }
            catch (SunderRpcException error) when (!token.IsCancellationRequested
                && error.Error.Kind is not (SunderRpcErrorKind.Cancelled or SunderRpcErrorKind.DeadlineExceeded))
            {
                // A failed RPC proves neither admission nor rejection. Only an
                // observed launch or terminal result can resolve this ticket.
                startAcknowledged = false;
            }
            var started = Stopwatch.GetTimestamp();
            long offset = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var remaining = TimeSpan.FromSeconds(command.ForegroundWaitSeconds) - Stopwatch.GetElapsedTime(started);
                var detach = !mustStayJoined && (remaining <= TimeSpan.Zero || sessions.Store.HasPendingSteer(key));
                var wait = mustStayJoined ? 1000 : (int)Math.Clamp(remaining.TotalMilliseconds, 0, 500);
                if (detach) wait = 0;
                var page = await issuer.Service.ReadCommandAsync(ticket, offset, 51_200, wait, token).ConfigureAwait(false);
                if (page.StartOffset < offset || page.StartOffset > page.NextOffset || page.NextOffset > page.EndOffset
                    || page.NextOffset - page.StartOffset != page.Text.Length || (page.State == "completed") != (page.Result is not null))
                    throw new InvalidDataException("The command issuer returned an inconsistent output page.");
                offset = page.NextOffset;
                if (IsTerminal(page.State))
                {
                    await ForgetAsync(command, token).ConfigureAwait(false);
                    return FinalResult(reply.ToolId, reply.BackendId, page);
                }
                if (!detach) continue;
                using (await transitions.EnterAsync(key.SessionId, token).ConfigureAwait(false))
                {
                    var saved = await ReadOwnershipAsync(Key(command), token).ConfigureAwait(false);
                    if (saved?.State != Phase.Foreground || !runs.IsCurrent(key.SessionId, key.RunId, key.RunRevision))
                        throw new OperationCanceledException("The run stopped before the command could detach.");
                    sessions.Store.EnsureRuntimeGenerationCurrent();
                    await SaveAsync(saved with { State = Phase.Detached }, token).ConfigureAwait(false);
                }
                return DetachedResult(reply, command.CommandId, page.State, startAcknowledged);
            }
        }
        catch
        {
            // The caller's expired ancestry must not prevent cleanup of an already
            // owned process. This service-owned operation can cancel, never start.
            await AgentServiceOwnedTask.Run(() => CancelAfterFailureAsync(command)).ConfigureAwait(false);
            throw;
        }
    }

    private static AgentToolResult DetachedResult(AgentToolResult reply, Guid commandId, string targetState, bool startAcknowledged)
    {
        var state = targetState == "running" ? "running" : startAcknowledged ? "queued" : "unconfirmed";
        var status = state switch
        {
            "running" => $"Command {commandId} is running.",
            "queued" => $"Command {commandId} is queued and has not started yet.",
            _ => $"The start of command {commandId} could not be confirmed. Do not launch it again.",
        };
        return new(reply.ToolId, $"Shell command {state}", Content: $"{status} Open it in Commands for the current output.",
            StructuredPayloadJson: JsonSerializer.Serialize(new { commandId, state }), BackendId: reply.BackendId,
            IsError: state == "unconfirmed", ErrorCode: state == "unconfirmed" ? AgentToolResultErrorCodes.ToolOutcomeAmbiguous : null)
        { RequiresPromptContextRefresh = true };
    }

    private static AgentToolResult FinalResult(string toolId, string? backend, AgentCommandPage page)
    {
        if (page.Result is not { } result)
            return new(toolId, "Shell command " + page.State, Content: page.Failure ?? "The command was canceled.",
                IsError: true, ErrorCode: "shell-command-stopped", BackendId: backend) { RequiresPromptContextRefresh = true };
        return new(toolId, result.TimedOut ? "Shell command timed out" : $"Shell command exited with code {result.ExitCode}",
            Content: string.IsNullOrWhiteSpace(result.Output) ? $"Command exited with code {result.ExitCode} and no output." : result.Output,
            WasTruncated: result.WasTruncated, IsError: result.TimedOut || result.ExitCode != 0,
            ErrorCode: result.TimedOut ? AgentToolResultErrorCodes.ShellTimeout : result.ExitCode == 0 ? null : AgentToolResultErrorCodes.ShellNonZeroExit,
            BackendId: backend) { RequiresPromptContextRefresh = true };
    }

    private static bool IsValidReservation(AgentShellCommandReservation command)
        => command.TicketId != Guid.Empty && command.SessionId != Guid.Empty && command.RunId != Guid.Empty
           && command.RunRevision > 0 && command.ForegroundWaitSeconds is >= 0 and <= 60
           && !string.IsNullOrWhiteSpace(command.WorkspaceId) && !string.IsNullOrWhiteSpace(command.BindingId)
           && !string.IsNullOrWhiteSpace(command.ToolCallId)
           && ShellCommandRecords.IsValidIssuer(command.PackageId, command.PackageVersion, command.ProviderId,
               command.ActivationId, command.ActivationEpoch, command.SessionGeneration)
           && command.CommandId == AgentShellCommandReservation.IdFor(
               command.SessionId, command.RunId, command.RunRevision, command.ToolCallId);

    private static ServiceProvider<AgentServices.IExecutionCommandsService>? FindIssuer(AgentShellCommandReservation command,
        ServiceProviderCatalog<AgentServices.IExecutionCommandsService> catalog)
        => catalog.Providers.SingleOrDefault(candidate => candidate.State == ServiceProviderState.Active
            && candidate.PackageId == command.PackageId && candidate.PackageVersion == command.PackageVersion
            && candidate.ProviderId == command.ProviderId && candidate.ActivationId == command.ActivationId
            && candidate.ActivationEpoch == command.ActivationEpoch && candidate.SessionGeneration == command.SessionGeneration);

    private static AgentCommandTicket Ticket(AgentShellCommandReservation command)
        => new(command.TicketId, command.SessionId, command.WorkspaceId, command.BindingId);

    private static bool IsTerminal(string state) => state is "completed" or "failed" or "canceled";
}
