#if SUNDER_AGENT_PACKAGE_MODELS
using Sunder.Sdk.Rpc;

namespace Sunder.Agent.Execution.Common;

internal sealed partial class TargetCommandJobs
{
    internal static ValueTask<AgentCommandTicket> ReserveTicket(
        CYounics_Ai_Agent_Execution_Commands_ExecutionCommandsReserveCommandRequest invocation,
        Func<AgentExecutionTargetContext, AgentShellCommandRequest, Guid> reserve, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var (context, request) = (invocation.Context, invocation.Request);
        if (context.SessionId is not { } session || session == Guid.Empty || !context.Binding.IsEnabled
            || context.Workspace.WorkspaceId != context.Binding.WorkspaceId || string.IsNullOrWhiteSpace(context.Binding.BindingId))
            throw new ArgumentException("A live command requires an active session and a binding for its workspace.");
        return ValueTask.FromResult(new AgentCommandTicket
        {
            TicketId = reserve(context, request), SessionId = session,
            WorkspaceId = context.Workspace.WorkspaceId, BindingId = context.Binding.BindingId,
        });
    }

    internal ValueTask StartTicketAsync(AgentCommandTicket ticket, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try { _ = Start(Scope(ticket), ticket.TicketId); }
        catch (KeyNotFoundException) { throw Unavailable(); }
        return ValueTask.CompletedTask;
    }

    internal async ValueTask<AgentCommandPage> ReadTicketAsync(
        CYounics_Ai_Agent_Execution_Commands_ExecutionCommandsReadCommandRequest request, CancellationToken token)
    {
        var ticket = request.Ticket;
        try
        {
            var scope = Scope(ticket);
            var page = await ReadAsync(scope, ticket.TicketId, request.Offset, checked((int)request.MaximumCharacters),
                TimeSpan.FromMilliseconds(request.WaitMilliseconds), token).ConfigureAwait(false);
            Task<AgentShellCommandResult>? work;
            bool started;
            lock (_gate)
            {
                var job = Find(scope, ticket.TicketId);
                work = job.Work;
                started = job.Output.HasStarted;
            }
            var state = work switch
            {
                null => "reserved",
                { IsCanceled: true } => "canceled",
                { IsFaulted: true } => "failed",
                { IsCompletedSuccessfully: true } => "completed",
                // The v1 wire contract has no queued state. Until the target
                // confirms launch, the ticket still represents a reservation.
                _ => started ? "running" : "reserved",
            };
            return new AgentCommandPage
            {
                StartOffset = page.StartOffset, NextOffset = page.NextOffset, EndOffset = page.EndOffset,
                Text = page.Text, State = state,
                Result = state == "completed" ? await work!.ConfigureAwait(false) : null,
                Failure = state == "failed" ? work!.Exception!.GetBaseException().Message : null,
            };
        }
        catch (KeyNotFoundException) { throw Unavailable(); }
    }

    internal async ValueTask CancelTicketAsync(AgentCommandTicket ticket, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try { await CancelAsync(Scope(ticket), ticket.TicketId).ConfigureAwait(false); }
        catch (KeyNotFoundException) { throw Unavailable(); }
    }

    private static CommandJobScope Scope(AgentCommandTicket ticket)
        => new(ticket.SessionId, ticket.WorkspaceId, ticket.BindingId);

    private static SunderRpcException Unavailable()
        => new(new(SunderRpcErrorKind.Domain, "agent.execution.command-unavailable",
            "The command is unavailable in this session, workspace, binding or target activation."));
}
#endif
