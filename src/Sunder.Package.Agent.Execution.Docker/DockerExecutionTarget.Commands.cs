using Sunder.Agent.Execution.Common;
using Sunder.Package.Agent.Contracts.Models;

namespace Sunder.Package.Agent.Execution.Docker;

public sealed partial class DockerExecutionTarget
{
    public ValueTask<AgentShellCommandResult> ExecuteShellAsync(
        CYounics_Ai_Agent_Execution_Target_ExecutionTargetExecuteShellRequest invocation,
        CancellationToken cancellationToken = default)
    {
        var (context, request) = (invocation.Context, invocation.Request);
        cancellationToken.ThrowIfCancellationRequested();
        LoopbackServerCommand.RejectUnary(request.Command);
        return CommandJobs.RunForegroundAsync(CommandJobScope.From(context), ReserveCommand(context, request), cancellationToken);
    }

    internal Guid ReserveCommand(AgentExecutionTargetContext context, AgentShellCommandRequest request)
        => CommandJobs.Reserve(CommandJobScope.From(context), async (output, stop) =>
        {
#if SUNDER_AGENT_LIVE_COMMANDS
            if (LoopbackServerCommand.Parse(request.Command, request.WorkingDirectory) is { } server)
                return await ServeAsync(context, server, request.TimeoutSeconds, output, stop).ConfigureAwait(false);
#endif
            using var writer = await _workspaceWriters.EnterAsync(context.Workspace.WorkspaceId, stop).ConfigureAwait(false);
            var config = await BuildRuntimeConfigAsync(context, stop).ConfigureAwait(false);
            using var configurationScope = _commandRunner.UseConfiguration(config);
            using var lease = await AcquireContainerAsync(context, config, stop).ConfigureAwait(false);
            return await _commandRunner.ExecuteShellAsync(config, lease.ContainerName, context, request, stop, output)
                .ConfigureAwait(false);
        });

    public ValueTask DisposeAsync() => CommandJobs.DisposeAsync();

#if SUNDER_AGENT_LIVE_COMMANDS
    private async ValueTask<AgentShellCommandResult> ServeAsync(AgentExecutionTargetContext context,
        LoopbackServerCommand server, long? timeout, CommandOutputWindow output, CancellationToken stop)
    {
        // The mount challenge needs exclusive access. The listener retains just
        // the verified directory, never the container lease or workspace writer.
        LocalSecureRoot assets;
        DockerHostPathBinding path;
        using (await _workspaceWriters.EnterAsync(context.Workspace.WorkspaceId, stop).ConfigureAwait(false))
        {
            var config = await BuildRuntimeConfigAsync(context, stop).ConfigureAwait(false);
            using var configurationScope = _commandRunner.UseConfiguration(config);
            timeout ??= config.DefaultTimeoutSeconds;
            path = DockerPathResolver.ResolveServerDirectory(config, server.Directory);
            using var operation = await AcquireStructuredOperationAsync(context, config, stop).ConfigureAwait(false);
            assets = StaticWorkspaceAsset.OpenDirectory(operation.GetMountRoot(path.Mount), path.HostPath, stop);
        }
        using (assets)
            return await LoopbackFileServer.RunAsync(assets, path.ContainerPath, server.Port, timeout, output, stop).ConfigureAwait(false);
    }

    public ValueTask<AgentCommandTicket> ReserveCommandAsync(
        CYounics_Ai_Agent_Execution_Commands_ExecutionCommandsReserveCommandRequest request, CancellationToken token = default)
        => TargetCommandJobs.ReserveTicket(request, ReserveCommand, token);

    public ValueTask StartCommandAsync(AgentCommandTicket ticket, CancellationToken token = default)
        => CommandJobs.StartTicketAsync(ticket, token);

    public ValueTask<AgentCommandPage> ReadCommandAsync(
        CYounics_Ai_Agent_Execution_Commands_ExecutionCommandsReadCommandRequest request, CancellationToken token = default)
        => CommandJobs.ReadTicketAsync(request, token);

    public ValueTask CancelCommandAsync(AgentCommandTicket ticket, CancellationToken token = default)
        => CommandJobs.CancelTicketAsync(ticket, token);
#endif

    public async ValueTask<AgentShellCommandResult> ExecuteProcessAsync(
        CYounics_Ai_Agent_Execution_Target_ExecutionTargetExecuteProcessRequest invocation,
        CancellationToken cancellationToken = default)
    {
        var (context, request) = (invocation.Context, invocation.Request);
        using var writer = await _workspaceWriters.EnterAsync(context.Workspace.WorkspaceId, cancellationToken).ConfigureAwait(false);
        var config = await BuildRuntimeConfigAsync(context, cancellationToken);
        using var configurationScope = _commandRunner.UseConfiguration(config);
        using var lease = await AcquireContainerAsync(context, config, cancellationToken);
        return await _commandRunner.ExecuteProcessAsync(config, lease.ContainerName, context, request, cancellationToken);
    }
}
