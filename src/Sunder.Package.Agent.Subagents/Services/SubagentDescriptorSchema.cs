using System.Text;
using System.Text.Json;
using IBehaviorLoopService = Sunder.Generated.Packages.Younics_Ai_Agent_Services.CYounics_Ai_Agent_Behavior_Loop.IBehaviorLoopService;
using IRuntimeCatalogService = Sunder.Generated.Packages.Younics_Ai_Agent_Services.CYounics_Ai_Agent_Runtime_Catalog.IRuntimeCatalogService;
using Sunder.Sdk.Services;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Subagents.Models;
using Sunder.Package.Agent.Subagents.Runtime;

namespace Sunder.Package.Agent.Subagents.Services;

internal sealed partial class SubagentDescriptorSchema(
    SubagentService subagentService,
    SubagentPermissionStatusAdapter permissionStatusAdapter,
    IServiceProviders<IRuntimeCatalogService> catalogs,
    IServiceProviders<IBehaviorLoopService> behaviorLoops)
{
    internal const string SourceDisplayName = "Subagents";

    private readonly SubagentService _subagentService = subagentService;
    private readonly SubagentPermissionStatusAdapter _permissionStatusAdapter = permissionStatusAdapter;
    public async ValueTask<IReadOnlyList<AgentProfileSelectableCapabilityDescriptor>> ListCapabilitiesAsync(
        AgentProfileRecord? profile,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!await SupportsSubagentFeatureAsync(profile, cancellationToken).ConfigureAwait(false))
        {
            return [];
        }

        var local = await ApprovedAsync(profile!, AgentDelegationProtocol.SelectedWorkspace, cancellationToken).ConfigureAwait(false);
        return local.Concat(_subagentService.ListSubagents())
                .Select(agent => new AgentProfileSelectableCapabilityDescriptor
                {
                    Kind = AgentProfileSelectableCapabilityKinds.Subagent, CapabilityId = agent.SubagentId,
                    SourceId = SubagentConstants.PackageId, DisplayName = agent.DisplayName, Description = agent.Description,
                    StatusText = SubagentService.IsUsable(agent)
                        ? null
                        : "Add a description to enable this subagent.",
                    IsSelectable = SubagentService.IsUsable(agent), SourceDisplayName = SourceDisplayName,
                    GroupId = agent.WorkspaceDigest is null ? SubagentConstants.PackageId : SubagentConstants.PackageId + ".workspace",
                    GroupDisplayName = agent.WorkspaceDigest is not null ? "Workspace subagents" :
                        local.Count > 0 ? "Global subagents" : SourceDisplayName,
                    GroupDescription = "Subagents available for delegated tasks.", GroupSortOrder = agent.WorkspaceDigest is null ? 40 : 39,
                    GroupAllowsBulkSelection = false,
                })
                .ToArray();
    }

    public async ValueTask<IReadOnlyList<AgentToolDescriptor>> ListToolsAsync(
        AgentToolSourceContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var enabledSubagents = await ListEnabledAsync(context.Profile, context.Workspace?.WorkspaceId, true, cancellationToken).ConfigureAwait(false);
        var support = await GetDelegationSupportAsync(context.Profile, cancellationToken).ConfigureAwait(false);
        if (!support.SupportsSubagents || enabledSubagents.Count == 0)
        {
            return [];
        }

        var descriptors = new List<AgentToolDescriptor>
        {
            TaskDescriptor(SubagentConstants.TaskToolId, "Task", BuildTaskToolDescription(enabledSubagents), false,
                BuildTaskArgumentsSchema(enabledSubagents, support.ChildSteering)),
        };

        var readOnlySubagents = new List<SubagentRecord>();
        foreach (var subagent in enabledSubagents)
        {
            if (await _permissionStatusAdapter.IsReadOnlySubagentAsync(subagent, cancellationToken))
            {
                readOnlySubagents.Add(subagent);
            }
        }

        if (readOnlySubagents.Count > 0)
        {
            descriptors.Add(TaskDescriptor(SubagentConstants.DelegateTasksToolId, "Delegate Tasks", BuildDelegateTasksToolDescription(readOnlySubagents),
                true, BuildDelegateTasksArgumentsSchema(readOnlySubagents, support.BackgroundAdmission)));
        }

        return descriptors;
    }

    public async ValueTask<AgentToolReadiness?> GetReadinessAsync(
        string requestedToolId,
        AgentToolSourceContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var hasEnabledSubagents = await SupportsSubagentFeatureAsync(context.Profile, cancellationToken).ConfigureAwait(false)
                                   && (await ListEnabledAsync(context.Profile, context.Workspace?.WorkspaceId, true, cancellationToken).ConfigureAwait(false)).Count > 0;
        if (!hasEnabledSubagents)
        {
            return null;
        }

        return string.Equals(requestedToolId, SubagentConstants.TaskToolId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(requestedToolId, SubagentConstants.DelegateTasksToolId, StringComparison.OrdinalIgnoreCase)
                ? new AgentToolReadiness { ToolId = requestedToolId, Status = AgentToolReadinessStatus.Ready, Message = "Ready." }
                : null;
    }

    public async ValueTask<AgentPromptContextContribution?> ContributeContextAsync(
        AgentPromptContextRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var profile = request.Profile
                       ?? await ResolveProfileAsync(request.Session.ProfileId, cancellationToken).ConfigureAwait(false);
        var enabledSubagents = await ListEnabledAsync(profile, request.Workspace?.WorkspaceId, true, cancellationToken).ConfigureAwait(false);
        if (!await SupportsSubagentFeatureAsync(profile, cancellationToken).ConfigureAwait(false) || enabledSubagents.Count == 0)
        {
            return null;
        }

        return new AgentPromptContextContribution
        {
            Blocks = [new()
            {
                Title = "Subagent Delegation", Content = "Enabled subagents:\n" + FormatSubagentList(enabledSubagents), Priority = 120,
                SourceId = SubagentConstants.PackageId, Provenance = AgentContextProvenance.User, Trust = AgentContextTrust.UserProvided,
                Usage = AgentPromptContextUsage.Reference, Scope = null, Authority = AgentPromptContextAuthority.Reference, HostIdentity = null,
            }],
        };
    }

    private async ValueTask<IReadOnlyList<SubagentRecord>> ApprovedAsync(AgentProfileRecord profile, string id, CancellationToken token)
    {
        var workspace = await SubagentCatalogSelection.WorkspaceAsync(catalogs, id, token).ConfigureAwait(false);
        if (workspace is null || SubagentRecord.IsScoped(profile.ProfileId)
            && !profile.ProfileId.StartsWith($"workspace:{workspace.WorkspaceId}:", StringComparison.Ordinal)) return [];
        return _subagentService.WorkspaceSubagents(workspace, false, token).Subagents ?? [];
    }

    internal async ValueTask<IReadOnlyList<SubagentRecord>> ListEnabledAsync(
        AgentProfileRecord? profile, string? workspaceId, bool requireUsable, CancellationToken token)
    {
        if (profile?.SelectableCapabilityAssignments is null)
        {
            return [];
        }

        var enabledIds = profile.SelectableCapabilityAssignments
            .Where(assignment => string.Equals(assignment.Kind, AgentProfileSelectableCapabilityKinds.Subagent, StringComparison.OrdinalIgnoreCase)
                                 && string.Equals(assignment.SourceId, SubagentConstants.PackageId, StringComparison.OrdinalIgnoreCase))
            .Select(assignment => assignment.CapabilityId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<SubagentRecord> local = !string.IsNullOrWhiteSpace(workspaceId)
            && workspaceId != AgentDelegationProtocol.SelectedWorkspace && enabledIds.Any(SubagentRecord.IsScoped)
            ? await ApprovedAsync(profile, workspaceId, token).ConfigureAwait(false) : [];
        return local.Concat(_subagentService.ListSubagents())
            .Where(agent => enabledIds.Contains(agent.SubagentId)
                            && (!requireUsable || SubagentService.IsUsable(agent)))
            .ToArray();
    }

    internal static SubagentRecord? ResolveEnabledSubagent(IReadOnlyList<SubagentRecord> enabled, string? subagentType)
    {
        if (string.IsNullOrWhiteSpace(subagentType)) return null;
        var exact = enabled.FirstOrDefault(a => string.Equals(a.SubagentId, subagentType, StringComparison.OrdinalIgnoreCase));
        if (exact is not null || SubagentRecord.IsScoped(subagentType)) return exact;
        var matches = enabled.Where(a => string.Equals(a.DisplayName, subagentType, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    internal async ValueTask<bool> StillEnabledAsync(SubagentChildRunEnvironment environment, SubagentRecord original, CancellationToken token)
    {
        var context = environment.Context;
        var provider = (await catalogs.ListAsync(token).ConfigureAwait(false)).Providers.SingleOrDefault(p =>
            SubagentCatalogSelection.IsOwner(p) && p.State == ServiceProviderState.Active);
        if (provider is null) return false;
        var result = await SubagentCatalogSelection.InvokeOptionalAsync(provider, token, async (catalog, cancellation) =>
        {
            var session = await catalog.GetSessionAsync(context.SessionId!.Value, cancellation).ConfigureAwait(false);
            if (session is null || session.WorkspaceId != context.Workspace!.WorkspaceId || session.ProfileId != context.ProfileId)
                return false;
            var parent = await catalog.GetProfileAsync(context.ProfileId!, cancellation).ConfigureAwait(false);
            return parent is not null && parent.UpdatedAtUtc == environment.ParentProfile.UpdatedAtUtc
                && (await ListEnabledAsync(parent, session.WorkspaceId, true, cancellation).ConfigureAwait(false))
                    .Any(row => row.SubagentId == original.SubagentId && row.WorkspaceDigest == original.WorkspaceDigest);
        }).ConfigureAwait(false);
        return result.IsAvailable && result.Value;
    }

    public async ValueTask<bool> SupportsSubagentFeatureAsync(AgentProfileRecord? profile, CancellationToken token)
        => (await GetDelegationSupportAsync(profile, token).ConfigureAwait(false)).SupportsSubagents;

    internal async ValueTask<(bool SupportsSubagents, bool DurableAdmission, bool BackgroundAdmission, bool ChildSteering)> GetDelegationSupportAsync(
        AgentProfileRecord? profile, CancellationToken token)
    {
        if (profile is null)
        {
            return default;
        }

        var requestedLoopId = string.IsNullOrWhiteSpace(profile.BehaviorLoopId)
            ? AgentBehaviorLoopIds.Default
            : profile.BehaviorLoopId.Trim();
        var requestedSourceId = string.IsNullOrWhiteSpace(profile.BehaviorLoopSourceId)
            ? null
            : profile.BehaviorLoopSourceId.Trim();
        var entries = await SubagentCatalogSelection.SnapshotAsync(behaviorLoops, token,
            static (service, cancellation) => service.DescribeAsync(cancellation)).ConfigureAwait(false);
        var selected = entries.FirstOrDefault(entry =>
                               string.Equals(entry.Metadata.LoopId, requestedLoopId, StringComparison.OrdinalIgnoreCase)
                               && (requestedSourceId is null
                                   || string.Equals(entry.Metadata.SourceId, requestedSourceId, StringComparison.OrdinalIgnoreCase)))
                           ?? entries.FirstOrDefault(entry =>
                               string.Equals(entry.Metadata.LoopId, AgentBehaviorLoopIds.Default, StringComparison.OrdinalIgnoreCase));
        var owner = entries.SingleOrDefault(entry => entry.PackageId == "younics.ai.agent" && entry.Provider.ProviderId == "agent.behavior.loop");
        var durable = selected?.PackageId == SubagentConstants.PackageId
            && selected.Provider.ProviderId == "subagents.behavior.loop"
            && selected.Metadata.FeatureKinds?.Contains(AgentDelegationProtocol.OwnerDefaultLoop) == true
            && owner?.Metadata.FeatureKinds?.Contains(AgentDelegationProtocol.DurableAdmission) == true;
        return (selected?.Metadata.FeatureKinds?.Contains(SubagentConstants.FeatureKind, StringComparer.OrdinalIgnoreCase) == true,
            durable, durable && owner?.Metadata.FeatureKinds?.Contains(AgentDelegationProtocol.BackgroundAdmission) == true,
            durable && owner?.Metadata.FeatureKinds?.Contains(AgentDelegationProtocol.ChildSteering) == true);
    }

    internal async ValueTask<AgentProfileRecord?> ResolveProfileAsync(string profileId, CancellationToken token)
    {
        var provider = SubagentCatalogSelection.Preferred(await catalogs.ListAsync(token).ConfigureAwait(false));
        if (provider is null) return null;
        var owner = SubagentCatalogSelection.IsOwner(provider);
        if (!owner && SubagentRecord.IsScoped(profileId)) return null;
        using var invocation = CancellationTokenSource.CreateLinkedTokenSource(token, provider.RetirementToken);
        await provider.EnsureCurrentAsync(invocation.Token).ConfigureAwait(false);
        var profile = await provider.Service.GetProfileAsync(profileId, invocation.Token).ConfigureAwait(false);
        await provider.EnsureCurrentAsync(invocation.Token).ConfigureAwait(false);
        if (!owner && profile?.SelectableCapabilityAssignments?.Any(a => SubagentRecord.IsScoped(a.CapabilityId)) == true)
            return null;
        return profile;
    }

    private static AgentToolDescriptor TaskDescriptor(string id, string displayName, string description, bool readOnly, string schema) => new()
    {
        ToolId = id, DisplayName = displayName, Description = description, IsReadOnly = readOnly, RequiresNetwork = false,
        ArgumentsJsonSchema = schema, SourceKind = "subagent", SourceId = SubagentConstants.PackageId, SourceDisplayName = SourceDisplayName,
        RuntimeInstructions = BuildRuntimeInstructions(), Priority = AgentToolPriority.High,
        ActivationRequirement = new() { CapabilityKind = AgentProfileSelectableCapabilityKinds.Subagent, SourceId = SubagentConstants.PackageId, CapabilityId = null },
        Aliases = null, SelectionScope = AgentToolSelectionScope.Tool, SelectionGroupId = null, SelectionGroupDisplayName = null,
        SelectionGroupDescription = null, SelectionGroupAllowsBulkSelection = true, ConcurrencyMode = AgentToolConcurrencyMode.Sequential,
    };

    private static string BuildTaskToolDescription(IReadOnlyList<SubagentRecord> agents)
        => string.Join("\n", [
            "Launch a specialized subagent for a focused delegated task and return its final result.",
            "Use this tool when the user's request matches one or more enabled subagent descriptions, or when delegating an independent unit of work would improve quality, speed, or context management.",
            "Prefer delegation for specialized work that a listed subagent is explicitly described to handle.",
            "Do not use this tool when no enabled subagent description matches the task, when the task is trivial, or when direct use of a simple tool is enough.",
            "",
            "Enabled subagents:",
            FormatSubagentList(agents),
        ]);

    private static string BuildDelegateTasksToolDescription(IReadOnlyList<SubagentRecord> agents)
        => string.Join("\n", [
            $"Launch 1-{SubagentConstants.MaxBatchDelegationCount} independent read-only subagent tasks concurrently and return their final results.",
            "Use this when multiple enabled read-only subagent descriptions match independent parts of the user's request.",
            "Do not use this for mutating work, dependent tasks, trivial one-step work, or work that no listed subagent is explicitly described to handle.",
            "",
            "Enabled read-only subagents:",
            FormatSubagentList(agents),
        ]);

    private static string BuildRuntimeInstructions()
    {
        var builder = new StringBuilder();
        builder.AppendLine("You are using a profile with delegated subagents.");
        builder.AppendLine("Before doing substantial work yourself, compare the user request against the enabled subagent descriptions.");
        builder.AppendLine("If one or more descriptions clearly match independent parts of the request, call the task tool for those parts.");
        builder.AppendLine("Use the parent agent for coordination, synthesis, final user communication, and direct work that does not match any subagent.");
        builder.AppendLine("Do not invent subagent purposes. Only delegate based on the descriptions listed here.");
        builder.AppendLine("When multiple independent matching read-only subagent tasks are needed and the delegate_tasks tool is available, delegate them together. Otherwise delegate the highest-value matching task first.");
        return builder.ToString().Trim();
    }

    private static string FormatSubagentList(IReadOnlyList<SubagentRecord> agents)
        => string.Join("\n", agents.Select(agent => $"- {agent.DisplayName} (`{agent.SubagentId}`): {agent.Description!.Trim()}"));

    private static string BuildTaskArgumentsSchema(IReadOnlyList<SubagentRecord> agents, bool supportsSteering)
    {
        var properties = TaskProperties(agents);
        if (supportsSteering)
        {
            properties[AgentDelegationProtocol.SteerRunArgument] = new
            {
                type = "string", format = "uuid",
                description = "To update a busy child, copy its steer_run_id here. The prompt reaches that run at its next input boundary. No new run is started.",
            };
        }
        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["required"] = new[] { "description", "prompt", "subagent_type" },
            ["additionalProperties"] = false,
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }

    private static string BuildDelegateTasksArgumentsSchema(IReadOnlyList<SubagentRecord> agents, bool supportsBackground)
    {
        var properties = new Dictionary<string, object?>
        {
            ["tasks"] = new
            {
                type = "array", minItems = 1, maxItems = SubagentConstants.MaxBatchDelegationCount,
                items = new { type = "object", properties = TaskProperties(agents), required = new[] { "description", "prompt", "subagent_type" }, additionalProperties = false },
            },
        };
        if (supportsBackground)
        {
            properties["background"] = new { type = "boolean", description = "Default false: wait for the results. Set true to continue independent work and receive each read-only child's result in this session." };
        }
        return JsonSerializer.Serialize(new { type = "object", properties, required = new[] { "tasks" }, additionalProperties = false });
    }

    private static Dictionary<string, object?> TaskProperties(IReadOnlyList<SubagentRecord> agents)
        => new()
        {
            ["description"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Short task description." },
            ["prompt"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Detailed instructions for the subagent." },
            ["subagent_type"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Enabled subagent id or unique display name. Use one of: " + FormatSubagentTypeOptions(agents) },
            ["task_id"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Optional previous task id." },
            ["command"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Optional command that triggered the delegation." },
        };

    private static string FormatSubagentTypeOptions(IReadOnlyList<SubagentRecord> agents)
        => string.Join(", ", agents.Select(agent => $"{agent.DisplayName} (`{agent.SubagentId}`)"));
}
