using System.Text.Json;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Runtime;
using Sunder.Package.Agent.Services;
using Sunder.Package.Agent.Shared.Presentation;

namespace Sunder.Package.Agent.PackageViews;

public sealed partial class AgentProfilesViewModel
{
    private async Task LoadSelectedProfileAsync(
        AgentProfileRecord profile,
        AdaptiveDetailTicket<string> ticket,
        bool background)
    {
        var cancellationToken = ticket.Request.CancellationToken;
        var startEditRevision = _editRevision;
        try
        {
            var hasDraft = _drafts.TryGetValue(profile.ProfileId, out var document);
            var preserveDirtyDraft = hasDraft && document!.IsDirty;
            var draft = preserveDirtyDraft ? document!.Value : CreatePersistedDraft(profile);
            if (!preserveDirtyDraft)
            {
                document = new EditableDocumentState<ProfileEditorDraft>(draft, DraftComparer);
                _drafts[profile.ProfileId] = document;
            }

            _suppressDraftTracking = true;
            try
            {
                DisplayName = draft.DisplayName;
                Description = draft.Description;
                Instructions = draft.Instructions;
            }
            finally
            {
                _suppressDraftTracking = false;
            }

            var catalogTask = LoadEditorCatalogAsync(
                BuildCapabilityRequestProfile(profile, draft),
                cancellationToken);

            await Task.WhenAll(
                    background && ChatBinding.Selection == draft.ChatBinding ? Task.CompletedTask
                        : ChatBinding.RefreshAsync(draft.ChatBinding, cancellationToken),
                    background && EmbeddingBinding.Selection == draft.EmbeddingBinding ? Task.CompletedTask
                        : EmbeddingBinding.RefreshAsync(draft.EmbeddingBinding, cancellationToken),
                    catalogTask)
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
            var catalog = await catalogTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            await _uiDispatcher.InvokeAsync(() =>
            {
                if (!_listDetail.IsCurrentDetail(ticket))
                {
                    return;
                }

                _suppressDraftTracking = true;
                try
                {
                    var latestDraft = background && _editRevision != startEditRevision ? CaptureDraft() : draft;
                    HasEmbeddingConsumers = catalog.HasEmbeddingConsumers;
                    ApplyBehaviorLoopSelection(
                        catalog.BehaviorLoops,
                        latestDraft.BehaviorLoopId,
                        latestDraft.BehaviorLoopSourceId);
                    ApplyCapabilityOptions(
                        catalog.LocalTools,
                        catalog.PackageCapabilities,
                        latestDraft.CapabilityAssignments,
                        preserveCurrent: false);
                }
                finally
                {
                    _suppressDraftTracking = false;
                }

                var current = CaptureDraft();
                if (!preserveDirtyDraft && _editRevision == startEditRevision)
                {
                    _drafts[profile.ProfileId] = new EditableDocumentState<ProfileEditorDraft>(current, DraftComparer);
                }
                else
                {
                    document!.Value = current;
                }

                OnPropertyChanged(nameof(IsDirty));
                _listDetail.TrySetDetailReady(ticket);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await _uiDispatcher.InvokeAsync(() =>
                _listDetail.TryCancelDetailLoad(ticket)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await _uiDispatcher.InvokeAsync(() =>
            {
                if (background ? _listDetail.TrySetDetailReady(ticket) : _listDetail.TrySetDetailError(ticket, ex))
                {
                    SetStatus(ex.Message, AgentProfileStatusKind.Error);
                }
            }).ConfigureAwait(false);
        }
    }

    private async Task<AgentProfileEditorCatalog> LoadEditorCatalogAsync(
        AgentProfileRecord? profile,
        CancellationToken cancellationToken)
    {
        var localToolsTask = _profileService.ListInstalledLocalToolsAsync(cancellationToken);
        var packageCapabilitiesTask = _profileService.ListSelectableProfileCapabilitiesAsync(
            profile,
            cancellationToken);
        var behaviorsTask = _profileService.ListBehaviorLoopDescriptorsAsync(cancellationToken);
        var consumersTask = _profileService.HasProfileCapabilityConsumersAsync(AgentModelCapabilityKinds.Embedding, cancellationToken);
        await Task.WhenAll(localToolsTask, packageCapabilitiesTask, behaviorsTask, consumersTask).ConfigureAwait(false);
        return new AgentProfileEditorCatalog(
            (await behaviorsTask.ConfigureAwait(false)).Select(ToBehaviorLoopOption).ToArray(),
            await localToolsTask.ConfigureAwait(false),
            await packageCapabilitiesTask.ConfigureAwait(false),
            await consumersTask.ConfigureAwait(false));
    }

    private static BehaviorLoopOption ToBehaviorLoopOption(AgentBehaviorLoopDescriptor loop)
        => new(loop.LoopId, loop.SourceId, loop.DisplayName, loop.Description);

    private sealed record AgentProfileEditorCatalog(
        IReadOnlyList<BehaviorLoopOption> BehaviorLoops,
        IReadOnlyList<AgentToolCatalogEntry> LocalTools,
        IReadOnlyList<AgentProfileSelectableCapabilityDescriptor> PackageCapabilities,
        bool HasEmbeddingConsumers);

    private async Task RefreshSelectedProfileCapabilitiesAsync()
    {
        var profile = SelectedProfile;
        if (profile is null)
        {
            return;
        }

        var intentRevision = IntentRevision;
        var request = _requests.Begin(CapabilitiesChannel, _lifetimeCancellation.Token);
        try
        {
            var requestProfile = BuildCapabilityRequestProfile(profile, CaptureDraft());
            var localToolsTask = _profileService.ListInstalledLocalToolsAsync(request.CancellationToken);
            var packageCapabilitiesTask = _profileService.ListSelectableProfileCapabilitiesAsync(
                requestProfile,
                request.CancellationToken);
            await Task.WhenAll(localToolsTask, packageCapabilitiesTask)
                .WaitAsync(request.CancellationToken)
                .ConfigureAwait(false);
            var localTools = await localToolsTask.WaitAsync(request.CancellationToken).ConfigureAwait(false);
            var packageCapabilities = await packageCapabilitiesTask.WaitAsync(request.CancellationToken).ConfigureAwait(false);
            await _uiDispatcher.InvokeAsync(() =>
            {
                if (!_requests.IsCurrent(request)
                    || intentRevision != IntentRevision
                    || !string.Equals(
                        SelectedProfile?.ProfileId,
                        profile.ProfileId,
                        StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                _suppressDraftTracking = true;
                try
                {
                    ApplyCapabilityOptions(
                        localTools,
                        packageCapabilities,
                        Capabilities.Assignments,
                        preserveCurrent: true);
                }
                finally
                {
                    _suppressDraftTracking = false;
                }

                UpdateCurrentDraft();
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.CancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            await _uiDispatcher.InvokeAsync(() =>
            {
                if (_requests.IsCurrent(request)
                    && intentRevision == IntentRevision
                    && string.Equals(
                        SelectedProfile?.ProfileId,
                        profile.ProfileId,
                        StringComparison.OrdinalIgnoreCase))
                {
                    SetStatus(ex.Message, AgentProfileStatusKind.Error);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            _requests.Complete(request);
        }
    }

    private void ApplyCapabilityOptions(
        IReadOnlyList<AgentToolCatalogEntry> localTools,
        IReadOnlyList<AgentProfileSelectableCapabilityDescriptor> packageCapabilities,
        IReadOnlyList<AgentProfileSelectableCapabilityAssignmentRecord> assignments,
        bool preserveCurrent)
    {
        var definitions = localTools.Select(item =>
            {
                var descriptor = item.Descriptor;
                var aliases = descriptor.Aliases?
                    .Where(alias => !string.IsNullOrWhiteSpace(alias))
                    .Select(alias => new AgentProfileSelectableCapabilityAssignmentRecord(
                        AgentProfileSelectableCapabilityKinds.Tool,
                        alias,
                        descriptor.SourceId))
                    .ToArray();
                return new CapabilityOptionDefinition(
                    "local",
                    AgentProfileSelectableCapabilityKinds.Tool,
                    descriptor.ToolId,
                    descriptor.SourceId,
                    descriptor.DisplayName,
                    descriptor.Description,
                    string.Empty,
                    CanSelect: true,
                    CapabilityGrouping.ForTool(descriptor),
                    aliases,
                    AllowUnscopedAssignment: true);
            })
            .Concat(packageCapabilities.Select(capability => new CapabilityOptionDefinition(
                "package",
                capability.Kind,
                capability.CapabilityId,
                capability.SourceId,
                capability.DisplayName,
                capability.Description,
                capability.StatusText ?? string.Empty,
                capability.IsSelectable,
                CapabilityGrouping.ForPackage(capability))))
            .ToArray();
        if (preserveCurrent)
        {
            Capabilities.Reconcile(definitions);
        }
        else
        {
            Capabilities.Load(definitions, assignments);
        }

        Replace(LocalTools, Capabilities.GetOptions("local"));
        Replace(PackageCapabilities, Capabilities.GetOptions("package"));
        Replace(LocalToolGroups, Capabilities.GetGroups("local"));
        Replace(PackageCapabilityGroups, Capabilities.GetGroups("package"));
        Replace(CapabilityGroups, Capabilities.Groups);
        RefreshCapabilitySummaries();
        OnPropertyChanged(nameof(HasLocalTools));
        OnPropertyChanged(nameof(HasPackageCapabilities));
        OnPropertyChanged(nameof(HasToolCallingConfiguration));
    }

    private void ApplyBehaviorLoopSelection(
        IReadOnlyList<BehaviorLoopOption> availableLoops,
        string? selectedLoopId,
        string? selectedSourceId)
    {
        Replace(BehaviorLoops, availableLoops);
        var selected = BehaviorLoops.FirstOrDefault(option =>
                !string.IsNullOrWhiteSpace(selectedLoopId)
                && string.Equals(option.LoopId, selectedLoopId, StringComparison.OrdinalIgnoreCase)
                && (string.IsNullOrWhiteSpace(selectedSourceId)
                    || string.Equals(option.SourceId, selectedSourceId, StringComparison.OrdinalIgnoreCase)));
        if (selected is null && IsWorkspaceAgent && !string.IsNullOrWhiteSpace(selectedLoopId))
        {
            // A checkout can refer to a package installed on another machine.
            selected = new(selectedLoopId, selectedSourceId, $"{selectedLoopId} (unavailable)",
                "Install the behavior provider or select a different behavior.");
            BehaviorLoops.Add(selected);
        }
        SelectedBehaviorLoop = selected
            ?? BehaviorLoops.FirstOrDefault(option => string.Equals(
                option.LoopId,
                "default",
                StringComparison.OrdinalIgnoreCase))
            ?? BehaviorLoops.FirstOrDefault();
    }

    private void RefreshCapabilitySummaries()
    {
        var enabledTools = LocalTools.Where(option => option.IsEnabled).Select(option => option.DisplayName).ToArray();
        ToolSelectionSummary = enabledTools.Length == 0
            ? "No local tools are enabled for this profile."
            : $"Enabled local tools: {string.Join(", ", enabledTools)}";
        var enabledPackages = PackageCapabilities.Where(option => option.IsEnabled).Select(option => option.DisplayName).ToArray();
        PackageCapabilitySelectionSummary = enabledPackages.Length == 0
            ? "No package capabilities are enabled for this profile."
            : $"Enabled package capabilities: {string.Join(", ", enabledPackages)}";
    }

    private static WorkspaceAgentFile? ReviewFile(AgentProfileRecord profile)
        => WorkspaceProfileId.IsReview(profile.ProfileId)
            ? JsonSerializer.Deserialize<WorkspaceAgentFile>(profile.Instructions!, WorkspaceAgentFile.Options)
              ?? throw new InvalidDataException("Refresh Agents to review the current file.")
            : null;

    private ProfileEditorDraft CreatePersistedDraft(AgentProfileRecord profile)
    {
        if (ReviewFile(profile) is { } file)
            return new(file.DisplayName, file.Description ?? "", file.Instructions ?? "",
                new(file.ChatProviderId, file.ChatModelId, file.ChatModelSettingsJson),
                new(file.EmbeddingProviderId, file.EmbeddingModelId),
                file.BehaviorLoopId, file.BehaviorLoopSourceId, file.ResolveCapabilities(profile.ProfileId));
        var chatBinding = FindModelBinding(profile, AgentModelCapabilityKinds.Chat);
        var embeddingBinding = FindModelBinding(profile, AgentModelCapabilityKinds.Embedding);
        return new ProfileEditorDraft(
            profile.DisplayName,
            profile.Description ?? string.Empty,
            profile.Instructions ?? string.Empty,
            new ModelBindingSelection(chatBinding?.ProviderId, chatBinding?.ModelId, chatBinding?.SettingsJson),
            new ModelBindingSelection(embeddingBinding?.ProviderId, embeddingBinding?.ModelId, embeddingBinding?.SettingsJson),
            profile.BehaviorLoopId,
            profile.BehaviorLoopSourceId,
            profile.SelectableCapabilityAssignments ?? []);
    }

    private ProfileEditorDraft CaptureDraft() => new(
        DisplayName,
        Description,
        Instructions,
        ChatBinding.Selection,
        EmbeddingBinding.Selection,
        SelectedBehaviorLoop?.LoopId,
        SelectedBehaviorLoop?.SourceId,
        Capabilities.Assignments);

    private void UpdateCurrentDraft()
    {
        if (_suppressDraftTracking || SelectedProfile is null
            || !_drafts.TryGetValue(SelectedProfile.ProfileId, out var document))
        {
            return;
        }

        var wasDirty = document.IsDirty;
        document.Value = CaptureDraft();
        if (wasDirty != document.IsDirty)
        {
            OnPropertyChanged(nameof(IsDirty));
        }
    }

    private void OnEditorChanged()
    {
        if (_suppressDraftTracking)
        {
            return;
        }

        _listDetail.PromoteSelectionToExplicit();
        _editRevision++;
        UpdateCurrentDraft();
    }

    // Load the installed choices without sending unapproved file contents to extensions.
    private static AgentProfileRecord? BuildCapabilityRequestProfile(
        AgentProfileRecord profile,
        ProfileEditorDraft draft)
        => WorkspaceProfileId.IsReview(profile.ProfileId) ? null : profile with
        {
            SelectableCapabilityAssignments = draft.CapabilityAssignments,
            BehaviorLoopId = draft.BehaviorLoopId ?? profile.BehaviorLoopId,
            BehaviorLoopSourceId = draft.BehaviorLoopSourceId ?? profile.BehaviorLoopSourceId,
        };
}
