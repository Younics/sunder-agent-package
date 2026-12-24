using System.Text;
using Sunder.Agent.Execution.Common;
using Sunder.Generated.Packages.Younics_Ai_Agent_Models;
using IExecutionTargetService = Sunder.Generated.Packages.Younics_Ai_Agent_Services.CYounics_Ai_Agent_Execution_Target.IExecutionTargetService;
using IPermissionSurfaceService = Sunder.Generated.Packages.Younics_Ai_Agent_Services.CYounics_Ai_Agent_Permission_Surface.IPermissionSurfaceService;
using IPromptContextContributorService = Sunder.Generated.Packages.Younics_Ai_Agent_Services.CYounics_Ai_Agent_Prompt_Context_Contributor.IPromptContextContributorService;
using IToolSourceService = Sunder.Generated.Packages.Younics_Ai_Agent_Services.CYounics_Ai_Agent_Tool_Source.IToolSourceService;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Protocol;
using Sunder.Package.Agent.Shared.Presentation;
using Sunder.Sdk.Rpc;
using Sunder.Sdk.Services;

namespace Sunder.Package.Agent.Tools.Shell;

[SunderServiceProvider(typeof(IToolSourceService), ProviderId = "shell.tools")]
[SunderServiceProvider(typeof(IPermissionSurfaceService), ProviderId = "shell.permissions")]
[SunderServiceProvider(typeof(IPromptContextContributorService), ProviderId = "shell.prompt.context")]
public sealed partial class ShellToolSource : IToolSourceService, IPermissionSurfaceService, IPromptContextContributorService
{
    private readonly ShellCommandRuns? _commands;
    public ShellToolSource() { }

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    internal ShellToolSource(ShellCommandRuns commands) => _commands = commands;

    private static readonly AgentToolDescriptor Descriptor = new()
    {
        ToolId = "shell", DisplayName = "Shell Command", Description = ShellDescription,
        IsReadOnly = false, RequiresNetwork = false,
        ArgumentsJsonSchema = """
        {"type":"object","properties":{"command":{"type":"string"},"workingDirectory":{"type":"string"},"timeoutSeconds":{"type":"integer","minimum":1,"maximum":86400}},"required":["command"],"additionalProperties":false}
        """,
        SourceKind = "workspace", SourceId = "shell", SourceDisplayName = "Workspace Shell",
        Aliases = ["bash"], RuntimeInstructions = ShellInstructions, Priority = AgentToolPriority.Low,
        SelectionScope = AgentToolSelectionScope.Tool, SelectionGroupId = null, SelectionGroupDisplayName = null,
        SelectionGroupDescription = null, SelectionGroupAllowsBulkSelection = true, ActivationRequirement = null, ConcurrencyMode = AgentToolConcurrencyMode.Sequential,
    };

#if SUNDER_AGENT_LIVE_COMMANDS
    private static readonly AgentToolDescriptor LiveDescriptor = Descriptor with
    {
        ArgumentsJsonSchema = """
        {"type":"object","properties":{"command":{"type":"string"},"workingDirectory":{"type":"string"},"timeoutSeconds":{"type":"integer","minimum":1,"maximum":86400},"foregroundWaitSeconds":{"type":"integer","minimum":0,"maximum":60}},"required":["command"],"additionalProperties":false}
        """,
        RuntimeInstructions = ShellInstructions + "\n- foregroundWaitSeconds controls how long to wait for a result; timeoutSeconds controls how long the command may run. Queued commands have not started yet. Check Commands for status and output. Do not launch the same command again.",
    };

    private static readonly AgentToolDescriptor ServerDescriptor = LiveDescriptor with
    {
        RuntimeInstructions = LiveDescriptor.RuntimeInstructions + """

            - For static sites use `sunder:serve PORT` (1024–65535), set workingDirectory to the public assets directory, and use a short foregroundWaitSeconds. This serves that directory read-only at http://127.0.0.1:PORT/ on the host, including for verified Docker workspace mounts. Use a distinct port for each site. Other shell commands hold the workspace writer until exit.
            """,
    };
#endif

    public string SourceId => "workspace-shell";

    public string DisplayName => "Workspace Shell";

    public string SourceKind => "workspace";

    public string SurfaceId => "shell";

    public string ContributorId => SourceId;

    public ValueTask<AgentToolSourceDescriptor> DescribeAsync(CancellationToken token = default)
    { token.ThrowIfCancellationRequested(); return ValueTask.FromResult(new AgentToolSourceDescriptor { SourceId = SourceId, DisplayName = DisplayName, SourceKind = SourceKind }); }

    ValueTask<AgentPermissionSurfaceDescriptor> IPermissionSurfaceService.DescribeAsync(CancellationToken token)
    { token.ThrowIfCancellationRequested(); return ValueTask.FromResult(new AgentPermissionSurfaceDescriptor { SurfaceId = SurfaceId, DisplayName = DisplayName, Actions = ListActions() }); }

    ValueTask<AgentPromptContextContributorDescriptor> IPromptContextContributorService.DescribeAsync(CancellationToken token)
    { token.ThrowIfCancellationRequested(); return ValueTask.FromResult(new AgentPromptContextContributorDescriptor { ContributorId = ContributorId, DisplayName = DisplayName, AcknowledgmentSinkId = null }); }

    public ValueTask<AgentToolPresentation?> PresentationAsync(AgentToolPresentationRequest request, CancellationToken token = default)
    { token.ThrowIfCancellationRequested(); return ValueTask.FromResult(ResolveToolPresentation(request)); }

    private AgentToolPresentation? ResolveToolPresentation(AgentToolPresentationRequest request)
    {
        if (!IsShellToolId(request.ToolId))
        {
            return null;
        }

        var parsed = TryParseShellArgs(request.ArgumentsJson, out var args, out var error);

        var command = parsed ? args.Command : null;
        return new AgentToolPresentation
        {
            HeaderText = request.ResultSummary ?? CompactCommand(command),
            DetailMarkdown = parsed
                ? BuildShellDetailMarkdown(args)
                : AgentToolPresentationMarkdown.BuildRawRequestMarkdown(request.ArgumentsJson, error),
            OutputText = request.TextContent is { } text ? ShellDisplayText.Clean(text) : null,
        };
    }

    public ValueTask<IReadOnlyList<AgentToolDescriptor>> ListToolsAsync(
        AgentToolSourceContext context,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
#if SUNDER_AGENT_LIVE_COMMANDS
        if (_commands is not null && context.Workspace is { } workspace
            && context.ExecutionBinding is { IsEnabled: true } binding && binding.WorkspaceId == workspace.WorkspaceId)
            return ListBoundToolsAsync(_commands, context.ExecutionTarget, binding, cancellationToken);
#endif
        return ValueTask.FromResult<IReadOnlyList<AgentToolDescriptor>>([Descriptor]);
    }

#if SUNDER_AGENT_LIVE_COMMANDS
    private static async ValueTask<IReadOnlyList<AgentToolDescriptor>> ListBoundToolsAsync(
        ShellCommandRuns commands, ServiceReference<IExecutionTargetService>? reference,
        AgentWorkspaceBindingRecord binding, CancellationToken token)
    {
        var target = await AcquireTargetAsync(reference, binding, token).ConfigureAwait(false);
        if (reference is null)
        {
            // Agent omits the execution reference from descriptor discovery.
            // Resolve the same binding using Describe only; dispatch still
            // requires the exact reference supplied by Agent during execution.
            var catalog = await commands.ListExecutionTargetsAsync(token).ConfigureAwait(false);
            foreach (var provider in catalog.Providers)
            {
                if (provider.State != ServiceProviderState.Active) continue;
                target = await AcquireTargetAsync(provider.Reference, binding, token).ConfigureAwait(false);
                if (target is not null) break;
            }
        }
        if (target is null || !ShellCommandRuns.SupportsLiveCommands(target.Descriptor))
            return [Descriptor];

        var live = await InvokeTargetAsync(target, token,
            async (_, _, invocationToken) => await commands.FindLiveIssuerAsync(target.Reference, invocationToken).ConfigureAwait(false) is not null,
            static () => false).ConfigureAwait(false);
        if (!live) return [Descriptor];
        return [SupportsServer(target.Descriptor) ? ServerDescriptor : LiveDescriptor];
    }
#endif

    private static bool SupportsServer(AgentExecutionTargetDescriptor descriptor)
#if SUNDER_AGENT_LIVE_COMMANDS
        => ShellCommandRuns.SupportsLiveCommands(descriptor)
            && descriptor.Facets.Contains(AgentExecutionFacetIds.LoopbackServer, StringComparer.Ordinal);
#else
        => false;
#endif

    public async ValueTask<AgentPromptContextContribution?> ContributeAsync(
        AgentPromptContextRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request.Workspace is null
            || request.ExecutionBinding is null
            || !request.AvailableTools.Any(tool => IsShellToolId(tool.ToolId)))
        {
            return null;
        }
        var targetLease = await AcquireTargetAsync(
                request.ExecutionTarget,
                request.ExecutionBinding,
                cancellationToken)
            .ConfigureAwait(false);
        if (targetLease is null)
        {
            return null;
        }

        return await InvokeTargetAsync(
            targetLease,
            cancellationToken,
            async (target, _, invocationToken) =>
            {
                var shell = await target.ShellAsync(
                    TargetContext(request.Session.SessionId, request.Profile?.ProfileId, request.Workspace, request.ExecutionBinding),
                    invocationToken);
                return new AgentPromptContextContribution
                {
                    Blocks = [new()
                    {
                        Title = "Selected Executor Shell", Content = shell.Description, Priority = 70, SourceId = SourceId,
                        Provenance = AgentContextProvenance.Extension, Trust = AgentContextTrust.Untrusted,
                        Usage = AgentPromptContextUsage.Reference, Authority = AgentPromptContextAuthority.Reference, Scope = null, HostIdentity = null,
                    }],
                };
            },
            static () => (AgentPromptContextContribution?)null);
    }

    public async ValueTask<AgentToolReadiness?> GetReadinessAsync(
        CYounics_Ai_Agent_Tool_Source_ToolSourceGetReadinessRequest request,
        CancellationToken cancellationToken = default)
    {
        var (toolId, context) = (request.ToolId, request.Context);
        if (!IsShellToolId(toolId))
        {
            return null;
        }

        if (context.Workspace is null)
        {
            return new() { ToolId = toolId, Status = AgentToolReadinessStatus.Failed, Message = "Shell tools require a selected workspace." };
        }

        if (context.ExecutionBinding is null)
        {
            return new() { ToolId = toolId, Status = AgentToolReadinessStatus.Failed, Message = "The selected workspace is not bound to an installed execution target." };
        }
        var targetLease = await AcquireTargetAsync(
                context.ExecutionTarget,
                context.ExecutionBinding,
                cancellationToken)
            .ConfigureAwait(false);
        if (targetLease is null)
        {
            return new() { ToolId = toolId, Status = AgentToolReadinessStatus.Failed, Message = "The selected workspace is not bound to an installed execution target." };
        }

        return await InvokeTargetAsync(
            targetLease,
            cancellationToken,
            async (target, descriptor, invocationToken) =>
            {
                var readiness = await target.ReadinessAsync(
                    TargetContext(context.SessionId, context.Profile?.ProfileId, context.Workspace, context.ExecutionBinding) with
                    {
                        ExpectedConfigurationGeneration = context.ExecutionTargetConfigurationGeneration,
                    },
                    invocationToken);
                var ready = readiness.Status == AgentExecutionTargetReadinessStatus.Ready && descriptor.SupportsShell;
                return new AgentToolReadiness { ToolId = toolId, Status = ready ? AgentToolReadinessStatus.Ready : AgentToolReadinessStatus.Failed,
                    Message = ready ? "Workspace shell is ready." : readiness.Message };
            },
            () => new AgentToolReadiness { ToolId = toolId, Status = AgentToolReadinessStatus.Failed,
                Message = "The selected execution target became unavailable while readiness was being checked." });
    }

    public async ValueTask<AgentToolResult> ExecuteAsync(
        CYounics_Ai_Agent_Tool_Source_ToolSourceExecuteRequest invocation,
        CancellationToken cancellationToken = default)
    {
        var (context, request) = (invocation.Context, invocation.Request);
        if (context.Workspace is null)
        {
            return Error(request.ToolId, "Shell tools require a selected workspace.", "shell-workspace-required");
        }

        if (context.ExecutionBinding is null)
        {
            return Error(request.ToolId, "The selected workspace is not bound to an installed execution target.", "shell-target-required");
        }
        var targetLease = await AcquireTargetAsync(
                context.ExecutionTarget,
                context.ExecutionBinding,
                cancellationToken)
            .ConfigureAwait(false);
        if (targetLease is null)
        {
            return Error(request.ToolId, "The selected workspace is not bound to an installed execution target.", "shell-target-required");
        }

        if (!TryParseShellArgs(request.ArgumentsJson, out var args, out var error))
        {
            return Error(request.ToolId, error!, "shell-arguments-invalid");
        }

        return await InvokeTargetAsync(
            targetLease,
            cancellationToken,
            async (target, descriptor, invocationToken) =>
            {
                var commands = ShellCommandRuns.HasRunIdentity(context) ? _commands : null;
                if (args.Server is not null && (commands is null || !SupportsServer(descriptor)
                    || context.ResourceOperation?.ActionId != AgentShellCommandReservation.ReserveAction))
                    return Error(request.ToolId, "The selected target has no managed static server for this run.", "shell-live-unavailable");
                var targetContext = TargetContext(context.SessionId, context.ProfileId, context.Workspace, context.ExecutionBinding) with
                    {
                        AllowOutsideConfiguredScope = context.AllowOutsideConfiguredScope,
                        ApprovedResourceReferences = context.ApprovedResourceReferences,
                        ApprovedResourceClaims = context.ApprovedResourceClaims,
                        ApprovedResourceCapabilities = context.ApprovedResourceCapabilities,
                        ResourceOperation = context.ResourceOperation,
                        ExpectedConfigurationGeneration = context.ExecutionTargetConfigurationGeneration,
                    };
                var command = new AgentShellCommandRequest { Command = args.Command, WorkingDirectory = args.WorkingDirectory, TimeoutSeconds = args.TimeoutSeconds };
                if (commands is not null)
                    return await commands.ExecuteAsync(context, request, targetLease.Reference, descriptor, targetContext, command,
                        args.ForegroundWaitSeconds, invocationToken).ConfigureAwait(false);
                if (args.ForegroundWaitSeconds is not null)
                    return Error(request.ToolId, "A foreground wait requires a live command target and a durable Agent run.", "shell-live-unavailable");
                var result = await target.ExecuteShellAsync(new() { Context = targetContext, Request = command }, invocationToken);
                return Completed(request.ToolId, descriptor, result);
            },
            () => Error(
                request.ToolId,
                "The selected execution target became unavailable while the command was running.",
                AgentToolResultErrorCodes.PackageUnavailable),
            preserveDispatchFailure: true);
    }

    internal static AgentToolResult Completed(string toolId, AgentExecutionTargetDescriptor descriptor, AgentShellCommandResult result)
        => new()
        {
            ToolId = toolId, Summary = result.TimedOut ? "Shell command timed out" : $"Shell command exited with code {result.ExitCode}",
            Content = string.IsNullOrWhiteSpace(result.Output) ? $"Command exited with code {result.ExitCode} and no output." : result.Output,
            WasTruncated = result.WasTruncated, IsError = result.ExitCode != 0,
            ErrorCode = result.ExitCode == 0 ? null : result.TimedOut ? AgentToolResultErrorCodes.ShellTimeout : AgentToolResultErrorCodes.ShellNonZeroExit,
            BackendId = $"{descriptor.TargetKind}:{descriptor.TargetId}", StructuredPayloadJson = null, Sources = null, PresentationPayloadJson = null,
            RequiresPromptContextRefresh = true,
        };

    public ValueTask<AgentPermissionRequest?> PermissionAsync(
        CYounics_Ai_Agent_Tool_Source_ToolSourcePermissionRequest invocation,
        CancellationToken cancellationToken = default)
    {
        var (context, request) = (invocation.Context, invocation.Request);
        cancellationToken.ThrowIfCancellationRequested();
        var command = TryParseShellArgs(request.ArgumentsJson, out var args, out _) ? args.Command : null;

        return ValueTask.FromResult<AgentPermissionRequest?>(new AgentPermissionRequest
        {
            ActionId = "shell.execute", BoundaryId = "selected-execution-target",
            Summary = args.Server is { } server
                ? $"Serve static files from {server.Directory} at http://127.0.0.1:{server.Port}/ on the host"
                : string.IsNullOrWhiteSpace(command) ? "Execute shell command" : command,
            ToolId = request.ToolId, Command = command, WorkspaceId = context.Workspace?.WorkspaceId,
            BindingId = context.ExecutionBinding?.BindingId, IsMutation = true, Path = null,
            ResourceDisplayName = null, ResourceReference = null, ResourceClaims = [], ResourceCapabilities = [],
            ResourceReferences = [], ScopeClassificationBasis = AgentPermissionScopeClassificationBasis.Unspecified,
        });
    }

    public IReadOnlyList<AgentPermissionActionDescriptor> ListActions()
        =>
        [
            new()
            {
                ActionId = "shell.execute", DisplayName = "Execute shell commands", Description = "Run shell commands inside the selected workspace execution target.",
                Boundaries = [new()
                {
                    BoundaryId = "selected-execution-target", DisplayName = "Commands in selected workspace target",
                    Description = "Commands run by the selected execution target and working directory.", DefaultDecision = AgentPermissionDecision.Ask,
                }],
            },
        ];

    public ValueTask<AgentToolResult?> ValidateArgumentsAsync(AgentToolRequest request, CancellationToken token = default)
    { token.ThrowIfCancellationRequested(); return ValueTask.FromResult<AgentToolResult?>(null); }

    public ValueTask<AgentToolResult?> PreflightAsync(CYounics_Ai_Agent_Tool_Source_ToolSourcePreflightRequest request, CancellationToken token = default)
    { token.ThrowIfCancellationRequested(); return ValueTask.FromResult<AgentToolResult?>(null); }

    public ValueTask AcknowledgeAsync(AgentPromptContextReceipt request, CancellationToken token = default)
    { token.ThrowIfCancellationRequested(); return ValueTask.CompletedTask; }

    private static async ValueTask<ShellTarget?> AcquireTargetAsync(
        ServiceReference<IExecutionTargetService>? selectedReference,
        AgentWorkspaceBindingRecord binding,
        CancellationToken cancellationToken)
    {
        if (selectedReference is null)
        {
            return null;
        }

        var retirementToken = selectedReference.RetirementToken;
        using var invocation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            retirementToken);
        try
        {
            await selectedReference.EnsureCurrentAsync(invocation.Token).ConfigureAwait(false);
            var descriptor = await selectedReference.Service.DescribeAsync(invocation.Token).ConfigureAwait(false);
            if (retirementToken.IsCancellationRequested || !IsBindingMatch(descriptor, binding))
            {
                return null;
            }

            return new(selectedReference, descriptor);
        }
        catch (Exception exception) when (IsTargetUnavailable(
            exception,
            retirementToken,
            cancellationToken))
        {
            return null;
        }
    }

    private static bool IsBindingMatch(
        AgentExecutionTargetDescriptor descriptor,
        AgentWorkspaceBindingRecord binding)
        => string.Equals(descriptor.TargetId, binding.ContributionId, StringComparison.OrdinalIgnoreCase)
           || string.Equals(descriptor.TargetKind, binding.ContributionId, StringComparison.OrdinalIgnoreCase);

    private static async ValueTask<TResult> InvokeTargetAsync<TResult>(
        ShellTarget target,
        CancellationToken cancellationToken,
        Func<IExecutionTargetService, AgentExecutionTargetDescriptor, CancellationToken, ValueTask<TResult>> callback,
        Func<TResult> unavailableResult,
        bool preserveDispatchFailure = false)
    {
            var retirementToken = target.Reference.RetirementToken;
            using var invocation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                retirementToken);
            var callbackCompleted = false;
            try
            {
                var result = await callback(target.Reference.Service, target.Descriptor, invocation.Token).ConfigureAwait(false);
                callbackCompleted = true;
                cancellationToken.ThrowIfCancellationRequested();
                await target.Reference.EnsureCurrentAsync(invocation.Token).ConfigureAwait(false);
                if (retirementToken.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    if (preserveDispatchFailure)
                    {
                        retirementToken.ThrowIfCancellationRequested();
                    }
                    return unavailableResult();
                }
                return result;
            }
            catch (Exception exception) when (IsTargetUnavailable(
                exception,
                retirementToken,
                cancellationToken)
                && (!preserveDispatchFailure || !callbackCompleted && exception is SunderRpcException
                {
                    Error.DispatchState: SunderRpcDispatchState.NotDispatched,
                    Error.RetrySafety: SunderRpcRetrySafety.Safe,
                }))
            {
                // Mutating calls must preserve uncertain dispatch for Agent's ambiguity boundary.
                return unavailableResult();
            }
    }

    private sealed record ShellTarget(ServiceReference<IExecutionTargetService> Reference, AgentExecutionTargetDescriptor Descriptor);

    private static AgentExecutionTargetContext TargetContext(Guid? sessionId, string? profileId, AgentWorkspaceRecord workspace, AgentWorkspaceBindingRecord binding) => new()
    {
        SessionId = sessionId, ProfileId = profileId, Workspace = workspace, Binding = binding,
        AllowOutsideConfiguredScope = false, ApprovedResourceReferences = [], ApprovedResourceClaims = [], ApprovedResourceCapabilities = [],
        ResourceOperation = null, CapturePostMutationResource = false, ExpectedConfigurationGeneration = null,
    };

    private static bool IsTargetUnavailable(
        Exception exception,
        CancellationToken retirementToken,
        CancellationToken callerCancellationToken)
        => !callerCancellationToken.IsCancellationRequested
           && (exception is SunderRpcException
               {
                   Error.Kind: SunderRpcErrorKind.StaleEndpoint or SunderRpcErrorKind.Unavailable,
               }
               || retirementToken.IsCancellationRequested
               && (exception is OperationCanceledException
                   || exception is SunderRpcException { Error.Kind: SunderRpcErrorKind.Cancelled }));

    private static bool IsShellToolId(string toolId)
        => string.Equals(toolId, Descriptor.ToolId, StringComparison.OrdinalIgnoreCase)
           || (Descriptor.Aliases?.Any(alias => string.Equals(alias, toolId, StringComparison.OrdinalIgnoreCase)) ?? false);

    internal static AgentToolResult Error(string toolId, string message, string code)
        => new()
        {
            ToolId = toolId, Summary = message, Content = AgentToolPresentationMarkdown.BuildFailureMarkdown("Shell tool failed", message),
            IsError = true, ErrorCode = code, StructuredPayloadJson = null, Sources = null, WasTruncated = false,
            BackendId = null, PresentationPayloadJson = null, RequiresPromptContextRefresh = false,
        };

    private static string? CompactCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return null;
        }

        var normalized = command.Replace("\r\n", "\n").Trim();
        var lines = normalized.Split('\n');
        if (lines.Length > 2)
        {
            return $"command: {FormatCount(lines.Length, "line")}";
        }

        return normalized.Length > 160
            ? $"command: {FormatCount(normalized.Length, "char")}"
            : normalized;
    }

    private static bool TryParseShellArgs(string argumentsJson, out ShellArgs args, out string? error)
    {
        args = new ShellArgs(string.Empty);
        if (!AgentToolArgumentObject.TryParse(argumentsJson, out var arguments, out error)
            || !arguments!.TryReadRequiredString("command", out var command, out error)
            || !arguments.TryReadOptionalString("workingDirectory", out var workingDirectory, out error)
            || !arguments.TryReadOptionalInt32("timeoutSeconds", out var timeoutSeconds, out error)
            || !arguments.TryReadOptionalInt32("foregroundWaitSeconds", out var foregroundWait, out error))
        {
            error = $"Invalid shell arguments: {error ?? "arguments were empty or invalid."}";
            return false;
        }

        if (!BoundedValue.IsInRange(timeoutSeconds, 1, ProcessExecutionLimits.MaximumTimeoutSeconds))
        {
            error = $"Invalid shell arguments: timeoutSeconds must be between 1 and {ProcessExecutionLimits.MaximumTimeoutSeconds}.";
            return false;
        }

        if (!BoundedValue.IsInRange(foregroundWait, 0, 60))
        {
            error = "Invalid shell arguments: foregroundWaitSeconds must be between 0 and 60.";
            return false;
        }
        try
        {
            args = new ShellArgs(command!, workingDirectory, timeoutSeconds, foregroundWait,
                LoopbackServerCommand.Parse(command!, workingDirectory));
            return true;
        }
        catch (ArgumentException)
        {
            error = LoopbackServerCommand.Usage;
            return false;
        }
    }

    private static string BuildShellDetailMarkdown(ShellArgs args)
    {
        var builder = new StringBuilder();
        builder.AppendLine(AgentToolPresentationMarkdown.BuildFencedMarkdown("Command", "sh", args.Command));
        if (!string.IsNullOrWhiteSpace(args.WorkingDirectory) || args.TimeoutSeconds is not null || args.ForegroundWaitSeconds is not null)
        {
            builder.AppendLine();
            builder.AppendLine("**Options**");
            if (!string.IsNullOrWhiteSpace(args.WorkingDirectory))
            {
                builder.Append("- Working directory: `").Append(args.WorkingDirectory).AppendLine("`");
            }

            if (args.TimeoutSeconds is not null)
            {
                builder.Append("- Timeout: `").Append(args.TimeoutSeconds.Value).AppendLine("s`");
            }
            if (args.ForegroundWaitSeconds is { } wait)
                builder.Append("- Foreground wait: `").Append(wait).AppendLine("s`");
        }

        return builder.ToString().Trim();
    }

    private static string FormatCount(int count, string noun)
        => count == 1 ? $"1 {noun}" : $"{count} {noun}s";

    private sealed record ShellArgs(string Command, string? WorkingDirectory = null, int? TimeoutSeconds = null,
        int? ForegroundWaitSeconds = null, LoopbackServerCommand? Server = null);

    private const string ShellDescription = "Execute a non-interactive command in the selected workspace executor.";

    private const string ShellInstructions = """
        Use this low-priority tool only when the task requires command execution or higher-priority tools do not fit.

        Usage:
        - Good uses include build commands, tests, package manager commands, git commands, process/runtime checks, and other executor-specific operations.
        - Do not use shell for file discovery, content search, reading, or file edits when higher-priority tools can perform the task.
        - Keep browser interactions in Sunder's Browser tool. Never use shell to launch or control a separate browser, access personal browser profiles or send desktop input as a fallback, even after a Browser error.
        - Keep commands non-interactive.
        - Use the workingDirectory parameter instead of changing directories inside the command when possible.
        - Quote paths that contain spaces.
        - Capture the command output and report relevant failures.
        - Scoped AGENTS.md mutation preflight applies only to structured Files tools. Shell command paths cannot be inferred safely, so do not claim that shell mutations are instruction-enforced. Shell completion refreshes workspace-root and previously known scoped claims for the next provider cycle.
        """;
}
