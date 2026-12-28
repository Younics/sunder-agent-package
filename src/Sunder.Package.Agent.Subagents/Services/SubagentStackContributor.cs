using System.Text.Json;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Subagents.Runtime;
using Sunder.Package.Agent.Subagents.Models;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Stacks;
using Sunder.Sdk.Services;
using IChatProviderService = Sunder.Generated.Packages.Younics_Ai_Agent_Services.CYounics_Ai_Agent_Chat_Provider.IChatProviderService;
using ISelectableCapabilityProviderService = Sunder.Generated.Packages.Younics_Ai_Agent_Services.CYounics_Ai_Agent_Selectable_Capability_Provider.ISelectableCapabilityProviderService;

namespace Sunder.Package.Agent.Subagents.Services;

[SunderServiceProvider(typeof(IPackageStackContributor), ProviderId = "subagents.stack")]
internal sealed partial class SubagentStackContributor(
    SubagentService subagentService,
    IPackageContext packageContext,
    IServiceProviders<IChatProviderService> chats,
    IServiceProviders<ISelectableCapabilityProviderService> capabilities) : IPackageStackExporter, IPackageStackImporter, IPackageStackImportAppliedHandler
{
    private const string SchemaId = "younics.ai.agent.subagents/subagent";
    private const string DetailDescription = "description";
    private const string DetailInstructions = "instructions";
    private const string DetailProvider = "provider";
    private const string DetailModel = "model";
    private const string DetailCapabilities = "capabilities";
    private const string DetailModelSettings = "model-settings";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly HashSet<string> CoordinatedFamilyPackageIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "younics.ai.agent",
        "younics.sunder.package.maker",
        "younics.ai.agent.execution.docker",
        "younics.ai.agent.execution.local",
        "younics.ai.agent.mcp",
        "younics.ai.agent.memory.semantic",
        "younics.ai.agent.provider.anthropic",
        "younics.ai.agent.provider.gemini",
        "younics.ai.agent.provider.lmstudio",
        "younics.ai.agent.provider.openai",
        "younics.ai.agent.skills",
        "younics.ai.agent.subagents",
        "younics.ai.agent.tools.files",
        "younics.ai.agent.tools.shell",
        "younics.ai.agent.tools.web",
    };

    public string ContributorId => "younics.ai.agent.subagents.subagents";

    public string DisplayName => "Subagents";

    public ValueTask<IReadOnlyList<StackExportItemDescriptor>> ListExportItemsAsync(
        StackExportDiscoveryContext context,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult<IReadOnlyList<StackExportItemDescriptor>>(subagentService.ListSubagents()
            .OrderBy(subagent => subagent.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(subagent => new StackExportItemDescriptor(
                subagent.SubagentId,
                subagent.DisplayName,
                "subagent",
                Description: null,
                DefaultSelected: true,
                Details: BuildExportDetails(subagent)))
            .ToArray());

    public async ValueTask<StackExportContribution> ExportAsync(
        StackExportRequest request,
        CancellationToken cancellationToken = default)
    {
        var selectedIds = request.ItemSelections
            .Select(selection => selection.ItemId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var subagents = subagentService.ListSubagents()
            .Where(subagent => selectedIds.Contains(subagent.SubagentId))
            .ToArray();
        var payloads = subagents
            .Select(subagent => SubagentStackPayload.FromSubagent(subagent, request))
            .ToArray();
        var fragments = subagents
            .Zip(payloads, (subagent, payload) => new StackFragmentExport(
                FragmentId: "subagent." + SanitizeIdentifier(subagent.SubagentId),
                SchemaId: SchemaId,
                SchemaVersion: 1,
                DisplayName: subagent.DisplayName,
                JsonPayload: JsonSerializer.Serialize(payload, JsonOptions),
                Description: payload.Description,
                DefaultSelected: true,
                SourceItemId: subagent.SubagentId))
            .ToArray();

        return new StackExportContribution(
            fragments,
            fragments.Length == 0 ? [] : await BuildPackageRequirementsAsync(payloads, cancellationToken).ConfigureAwait(false),
            []);
    }

    public ValueTask<StackImportPreview> PreviewImportAsync(
        StackImportPreviewRequest request,
        CancellationToken cancellationToken = default)
    {
        var actions = new List<StackImportAction>();
        var warnings = new List<string>();
        var conflicts = new List<StackImportConflict>();
        foreach (var fragment in request.Fragments)
        {
            if (!TryReadPayload(fragment, warnings, out var payload) || payload is null)
            {
                conflicts.Add(new StackImportConflict("unsupported:" + fragment.FragmentId,
                    $"Selected fragment '{fragment.FragmentId}' has an unsupported or invalid subagent schema ({fragment.SchemaId} v{fragment.SchemaVersion}).",
                    StackImportConflictSeverity.Error, fragment.FragmentId));
                continue;
            }

            var existing = subagentService.GetSubagent(payload.SubagentId);
            actions.Add(new StackImportAction(
                BuildActionId(fragment.FragmentId, payload.SubagentId),
                existing is null ? $"Create subagent '{payload.DisplayName}'" : $"Update subagent '{payload.DisplayName}'",
                existing is null ? StackImportActionKind.Create : StackImportActionKind.Update,
                DefaultSelected: true,
                Description: payload.Description));
        }

        return ValueTask.FromResult(new StackImportPreview(actions, [], conflicts, warnings));
    }

    public ValueTask<StackImportResult> ImportAsync(
        StackImportRequest request,
        CancellationToken cancellationToken = default)
    {
        var selectedActionIds = request.SelectedActionIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var warnings = new List<string>();
        var errors = new List<string>();
        var selectedPayloads = new List<SubagentStackPayload>();
        foreach (var fragment in request.Fragments)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryReadPayload(fragment, warnings, out var payload) || payload is null)
            {
                var actionPrefix = $"subagent:{fragment.FragmentId}:";
                if (selectedActionIds.Any(actionId => actionId.StartsWith(actionPrefix, StringComparison.OrdinalIgnoreCase)))
                {
                    errors.Add($"Selected subagent fragment '{fragment.FragmentId}' is invalid. No subagents were imported.");
                }

                continue;
            }

            var actionId = BuildActionId(fragment.FragmentId, payload.SubagentId);
            if (!selectedActionIds.Contains(actionId))
            {
                continue;
            }

            selectedPayloads.Add(payload);
        }

        if (errors.Count > 0)
        {
            return ValueTask.FromResult(new StackImportResult(StackImportOutcome.Failed, [], new Dictionary<string, string>(), warnings, errors));
        }

        var duplicateId = selectedPayloads
            .GroupBy(payload => payload.SubagentId, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(group => group.Count() > 1)?.Key;
        if (duplicateId is not null)
        {
            errors.Add($"The selected stack fragments contain duplicate subagent id '{duplicateId}'. No subagents were imported.");
            return ValueTask.FromResult(new StackImportResult(StackImportOutcome.Failed, [], new Dictionary<string, string>(), warnings, errors));
        }

        try
        {
            var saved = subagentService.ImportSubagents(selectedPayloads.Select(payload => payload.ToSubagent()).ToArray());
            var imported = saved
                .Select(subagent => new StackImportedItem(subagent.SubagentId, subagent.DisplayName, "subagent"))
                .ToArray();
            return ValueTask.FromResult(new StackImportResult(StackImportOutcome.Completed, imported, new Dictionary<string, string>(), warnings, []));
        }
        catch (Exception ex)
        {
            errors.Add($"Subagent import failed before the atomic store update completed: {ex.Message}");
            return ValueTask.FromResult(new StackImportResult(StackImportOutcome.Failed, [], new Dictionary<string, string>(), warnings, errors));
        }
    }

    public ValueTask OnStackImportAppliedAsync(
        StackImportAppliedContext context,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (context.ImportedItems.Count > 0)
        {
            subagentService.NotifySubagentsImported();
        }

        return ValueTask.CompletedTask;
    }

    private StackPackageRequirement CreatePackageRequirement()
        => new(SubagentConstants.PackageId, CreatedWithVersion: packageContext.Version.ToString(), MinimumVersion: "1.1.0");

    private async ValueTask<IReadOnlyList<StackPackageRequirement>> BuildPackageRequirementsAsync(IReadOnlyList<SubagentStackPayload> payloads, CancellationToken token)
    {
        var packageIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { SubagentConstants.PackageId };
        var providerIds = payloads
            .Select(payload => payload.ChatProviderId)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (providerIds.Count > 0)
        {
            foreach (var contribution in await SubagentCatalogSelection.SnapshotAsync(chats, token,
                         static (provider, cancellation) => provider.DescribeAsync(cancellation)).ConfigureAwait(false))
            {
                if (providerIds.Contains(contribution.Metadata.ProviderId))
                {
                    AddPackageId(packageIds, contribution.PackageId);
                }
            }
        }

        var sourceIds = payloads
            .SelectMany(payload => payload.SelectableCapabilityAssignments ?? [])
            .Select(assignment => assignment.SourceId)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (sourceIds.Count > 0)
        {
            foreach (var contribution in await SubagentCatalogSelection.SnapshotAsync(capabilities, token,
                         static (provider, cancellation) => provider.DescribeAsync(cancellation)).ConfigureAwait(false))
            {
                if (sourceIds.Contains(contribution.Metadata.Id))
                {
                    AddPackageId(packageIds, contribution.PackageId);
                }
            }
        }

        return packageIds
            .OrderBy(packageId => string.Equals(packageId, SubagentConstants.PackageId, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(packageId => packageId, StringComparer.OrdinalIgnoreCase)
            .Select(packageId => string.Equals(packageId, SubagentConstants.PackageId, StringComparison.OrdinalIgnoreCase)
                ? CreatePackageRequirement()
                : new StackPackageRequirement(
                    packageId,
                    MinimumVersion: IsCoordinatedFamilyPackage(packageId) ? "1.1.0" : null))
            .ToArray();
    }

    private static void AddPackageId(ISet<string> packageIds, string? packageId)
    {
        if (!string.IsNullOrWhiteSpace(packageId))
        {
            packageIds.Add(packageId.Trim());
        }
    }

    private static bool IsCoordinatedFamilyPackage(string packageId)
        => CoordinatedFamilyPackageIds.Contains(packageId);

    private static IReadOnlyList<StackExportItemDetail> BuildExportDetails(SubagentRecord subagent)
    {
        var details = new List<StackExportItemDetail>();
        if (!string.IsNullOrWhiteSpace(subagent.Description))
        {
            details.Add(new StackExportItemDetail(
                "Subagent description",
                subagent.Description.Trim(),
                StackValueSensitivity.Public,
                ValueWhenExcluded: "Not exported",
                DetailId: DetailDescription));
        }

        if (!string.IsNullOrWhiteSpace(subagent.Instructions))
        {
            details.Add(new StackExportItemDetail(
                "Subagent instructions",
                subagent.Instructions.Trim(),
                StackValueSensitivity.Public,
                ValueWhenExcluded: "Not exported",
                DetailId: DetailInstructions));
        }

        if (!string.IsNullOrWhiteSpace(subagent.ChatProviderId))
        {
            details.Add(new StackExportItemDetail(
                "Provider connection",
                subagent.ChatProviderId,
                StackValueSensitivity.Public,
                ValueWhenExcluded: "Not exported",
                DetailId: DetailProvider));
        }

        if (!string.IsNullOrWhiteSpace(subagent.ChatModelId))
        {
            details.Add(new StackExportItemDetail(
                "Model choice",
                subagent.ChatModelId,
                StackValueSensitivity.Public,
                ValueWhenExcluded: "Not exported",
                DetailId: DetailModel));
        }

        if (subagent.SelectableCapabilityAssignments is { Count: > 0 } assignments)
        {
            details.Add(new StackExportItemDetail(
                "Capability assignments",
                JsonSerializer.Serialize(assignments, JsonOptions),
                StackValueSensitivity.Public,
                ValueWhenExcluded: "Not exported",
                DetailId: DetailCapabilities,
                IsEditable: false));
        }

        if (!string.IsNullOrWhiteSpace(subagent.ChatModelSettingsJson))
        {
            details.Add(new StackExportItemDetail(
                "Model settings",
                subagent.ChatModelSettingsJson,
                StackValueSensitivity.Public,
                ValueWhenExcluded: "Not exported",
                DetailId: DetailModelSettings,
                IsEditable: false));
        }

        return details;
    }

    private static bool TryReadPayload(StackFragmentImport fragment, ICollection<string> warnings, out SubagentStackPayload? payload)
    {
        payload = null;
        if (!string.Equals(fragment.OwnerPackageId, SubagentConstants.PackageId, StringComparison.Ordinal)
            || !string.Equals(fragment.SchemaId, SchemaId, StringComparison.Ordinal))
        {
            warnings.Add($"Stack fragment '{fragment.FragmentId}' has an unsupported owner or subagent schema.");
            return false;
        }

        if (fragment.SchemaVersion != 1)
        {
            warnings.Add($"Stack fragment '{fragment.FragmentId}' uses unsupported subagent schema version {fragment.SchemaVersion}.");
            return false;
        }

        try
        {
            payload = JsonSerializer.Deserialize<SubagentStackPayload>(fragment.JsonPayload, JsonOptions);
            if (payload is null || string.IsNullOrWhiteSpace(payload.SubagentId) || SubagentRecord.IsScoped(payload.SubagentId)
                || string.IsNullOrWhiteSpace(payload.DisplayName))
            {
                warnings.Add($"Stack fragment '{fragment.FragmentId}' does not contain a valid subagent payload.");
                payload = null;
                return false;
            }

            return true;
        }
        catch (JsonException ex)
        {
            warnings.Add($"Stack fragment '{fragment.FragmentId}' subagent payload could not be parsed: {ex.Message}");
            return false;
        }
    }

    private static string BuildActionId(string fragmentId, string subagentId)
        => $"subagent:{fragmentId}:{subagentId}";

    private static string SanitizeIdentifier(string value)
    {
        var builder = new System.Text.StringBuilder(value.Length);
        var pendingSeparator = false;
        foreach (var character in value.Trim().ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(character))
            {
                builder.Append(character);
                pendingSeparator = false;
                continue;
            }

            if (builder.Length > 0 && !pendingSeparator)
            {
                builder.Append('-');
                pendingSeparator = true;
            }
        }

        var sanitized = builder.ToString().Trim('-');
        return string.IsNullOrWhiteSpace(sanitized) ? "subagent" : sanitized;
    }

    private sealed record SubagentStackPayload(
        string SubagentId,
        string DisplayName,
        string? Description,
        string? Instructions,
        string? ChatProviderId,
        string? ChatModelId,
        IReadOnlyList<AgentProfileSelectableCapabilityAssignmentRecord>? SelectableCapabilityAssignments,
        string? ChatModelSettingsJson)
    {
        public static SubagentStackPayload FromSubagent(SubagentRecord subagent, StackExportRequest request)
        {
            var id = subagent.SubagentId;
            var useDefaults = request.GetItemSelection(id)?.Details is not { Count: > 0 };
            bool Include(string field) => request.IsDetailSelected(id, field, defaultSelected: useDefaults);
            string? Text(string field, string? value) => Include(field)
                ? request.GetDetailValue(id, field, value ?? string.Empty, defaultSelected: useDefaults) : null;
            var model = Include(DetailProvider) && Include(DetailModel);
            return new(
                id,
                subagent.DisplayName,
                Text(DetailDescription, subagent.Description),
                Text(DetailInstructions, subagent.Instructions),
                model ? subagent.ChatProviderId : null,
                model ? subagent.ChatModelId : null,
                Include(DetailCapabilities) ? subagent.SelectableCapabilityAssignments : [],
                model && Include(DetailModelSettings) ? subagent.ChatModelSettingsJson : null);
        }

        public SubagentRecord ToSubagent()
        {
            var now = DateTimeOffset.UtcNow;
            return new SubagentRecord(
                SubagentId,
                DisplayName,
                Description,
                Instructions,
                ChatProviderId,
                ChatModelId,
                SelectableCapabilityAssignments ?? [],
                now,
                now,
                ChatModelSettingsJson);
        }
    }
}
