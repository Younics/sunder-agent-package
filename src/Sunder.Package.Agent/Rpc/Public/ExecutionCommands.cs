using Sunder.Package.Agent.Contracts.Models;
using Sunder.Sdk.Services;

namespace Sunder.Package.Agent.Rpc.Public;

/// <summary>Optional live commands for an execution target. Its provider is the target provider's
/// ID followed by ".commands", on the same package activation. A reservation starts no process.</summary>
[SunderService(SunderServiceExposure.Public, ContractId = "younics.ai.agent.execution.commands", ServiceId = "execution-commands", IncludeSchemaDialect = true)]
[SunderServiceError("agent.execution.command-unavailable", Description = "The command is unavailable in the supplied session, workspace, binding or target activation.")]
[SunderRuntimeUse(Actions = ["discover", "invoke"])]
public interface ExecutionCommandsService
{
    ValueTask<AgentCommandTicket> ReserveCommandAsync(AgentExecutionTargetContext context, AgentShellCommandRequest request,
        CancellationToken cancellationToken = default);

    [SunderMethod(Idempotency = SunderServiceIdempotency.Idempotent, Errors = ["agent.execution.command-unavailable"])]
    ValueTask StartCommandAsync(AgentCommandTicket ticket, CancellationToken cancellationToken = default);

    [SunderMethod(Idempotency = SunderServiceIdempotency.Idempotent, Errors = ["agent.execution.command-unavailable"])]
    ValueTask<AgentCommandPage> ReadCommandAsync(AgentCommandTicket ticket,
        [SunderValueConstraints(Minimum = "0")] long offset,
        [SunderValueConstraints(Minimum = "2", Maximum = "51200")] int maximumCharacters,
        [SunderValueConstraints(Minimum = "0", Maximum = "20000")] int waitMilliseconds, CancellationToken cancellationToken = default);

    [SunderMethod(Idempotency = SunderServiceIdempotency.Idempotent, Errors = ["agent.execution.command-unavailable"])]
    ValueTask CancelCommandAsync(AgentCommandTicket ticket, CancellationToken cancellationToken = default);
}
