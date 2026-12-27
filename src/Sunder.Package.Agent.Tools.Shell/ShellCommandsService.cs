using Sunder.Sdk.Rpc;
using Sunder.Sdk.Services;

namespace Sunder.Package.Agent.Tools.Shell;

[SunderService(Key = "commands", ContractId = "younics.ai.agent.tools.shell.commands", ServiceId = "commands")]
[SunderServiceProvider(ProviderId = "shell.commands", Audience = SunderServiceAudience.Owner)]
internal sealed partial class ShellCommandsService(ShellCommandRuns runs)
{
    [SunderMethod(Idempotency = SunderServiceIdempotency.Idempotent)]
    public ValueTask<IReadOnlyList<ShellCommandListItem>> ListAsync(SunderRpcInvocationContext context, CancellationToken token = default)
    {
        RequireOwner(context);
        return new(runs.ListAsync(token));
    }

    [SunderMethod(Idempotency = SunderServiceIdempotency.Idempotent)]
    public async ValueTask<ShellCommandDetail?> DetailAsync(Guid commandId, SunderRpcInvocationContext context, CancellationToken token = default)
    {
        RequireOwner(context);
        return await runs.DetailAsync(commandId, token).ConfigureAwait(false);
    }

    [SunderMethod(TimeoutSeconds = 30)]
    public async ValueTask<bool> StopAsync(Guid commandId, SunderRpcInvocationContext context, CancellationToken token = default)
    {
        RequireOwner(context);
        return await runs.StopAsync(commandId, token).ConfigureAwait(false);
    }

    private static void RequireOwner(SunderRpcInvocationContext context)
    {
        if (context.CallerPackageId != "younics.ai.agent.tools.shell")
            throw new UnauthorizedAccessException("Command history is reserved for the Shell package view.");
    }
}
