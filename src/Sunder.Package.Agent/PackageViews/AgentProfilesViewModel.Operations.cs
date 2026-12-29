using CommunityToolkit.Mvvm.Input;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Runtime;
using Sunder.Package.Agent.Shared.Presentation;

namespace Sunder.Package.Agent.PackageViews;

public sealed partial class AgentProfilesViewModel
{
    [RelayCommand(CanExecute = nameof(CanNavigateProfiles))]
    private Task CreateProfileAsync() => AddProfileAsync(null);

    [RelayCommand(CanExecute = nameof(CanNavigateProfiles))]
    private Task CreateWorkspaceProfileAsync() => _workspaceId is { } id && CanCreateHere
        ? AddProfileAsync(id) : Task.CompletedTask;

    private async Task AddProfileAsync(string? workspaceId)
    {
        CancelPendingMutation();
        var intentRevision = _listDetail.ShowNewDetail();
        var mutation = _requests.Begin(MutationChannel, _lifetimeCancellation.Token);
        var operation = BeginOperation(AgentProfileOperation.Create);
        Task hydration = Task.CompletedTask;
        try
        {
            var token = mutation.CancellationToken;
            var created = await (workspaceId is not null ? _profileService.CreateWorkspaceProfileAsync(workspaceId, token)
                : _profileService.CreateProfileAsync("New Agent", token)).WaitAndObserveAsync(token).ConfigureAwait(false);
            DiscardPendingProfileRefresh();
            var profiles = await LoadProfilesAsync(mutation.CancellationToken).ConfigureAwait(false);
            await _uiDispatcher.InvokeAsync(() =>
            {
                if (!_requests.IsCurrent(mutation))
                {
                    return;
                }

                if (!ApplyProfiles(profiles)) return;
                if (_listDetail.TryShowCreatedDetail(created.ProfileId, intentRevision))
                {
                    ClearStatus();
                }
                hydration = _currentDetailLoad;
            }).ConfigureAwait(false);
            await hydration.WaitAsync(mutation.CancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (mutation.CancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            await _uiDispatcher.InvokeAsync(() =>
            {
                if (_requests.IsCurrent(mutation))
                {
                    SetStatus(ex.Message, AgentProfileStatusKind.Error);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            _requests.Complete(mutation);
            await _uiDispatcher.InvokeAsync(() => EndOperation(operation)).ConfigureAwait(false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanEditProfile))]
    private async Task SaveProfileAsync()
    {
        if (!CanEditProfile() || SelectedProfile is null)
        {
            return;
        }

        var operation = BeginOperation(AgentProfileOperation.Save);
        try
        {
            var profileId = SelectedProfile.ProfileId;
            var review = ReviewFile(SelectedProfile);
            var intent = IntentRevision;
            var displayName = string.IsNullOrWhiteSpace(DisplayName) ? "Unnamed Profile" : DisplayName.Trim();
            if (review is not null && !IsDirty)
            {
                // Keep formatting and any unavailable provider options byte-for-byte.
                await _profileService.ApproveWorkspaceProfileAsync(profileId, _lifetimeCancellation.Token).ConfigureAwait(false);
            }
            else
            {
                var embedding = CanConfigureEmbeddings ? EmbeddingBinding.Selection
                    : IsWorkspaceAgent ? CreatePersistedDraft(SelectedProfile).EmbeddingBinding : null;
                var loopSettings = review?.BehaviorLoopSettingsJson ?? SelectedProfile.BehaviorLoopSettingsJson;
                if (IsWorkspaceAgent && (SelectedBehaviorLoop?.LoopId != (review?.BehaviorLoopId ?? SelectedProfile.BehaviorLoopId)
                    || SelectedBehaviorLoop?.SourceId != (review?.BehaviorLoopSourceId ?? SelectedProfile.BehaviorLoopSourceId)))
                    loopSettings = null;
                await _profileService.SaveProfileAsync(
                        profileId,
                        displayName,
                        Normalize(Description),
                        Normalize(Instructions),
                        ChatBinding.SelectedProvider?.Id,
                        ChatBinding.SelectedModel?.Id,
                        embedding?.ProviderId,
                        embedding?.ModelId,
                        Capabilities.Assignments,
                        SelectedBehaviorLoop?.LoopId ?? string.Empty,
                        SelectedBehaviorLoop?.SourceId ?? string.Empty,
                        loopSettings ?? string.Empty,
                        ChatBinding.SettingsJson ?? string.Empty,
                        _lifetimeCancellation.Token)
                    .ConfigureAwait(false);
            }

            DiscardPendingProfileRefresh();
            await _uiDispatcher.InvokeAsync(() =>
            {
                if (_disposed)
                {
                    return;
                }

                _drafts.Remove(profileId);
                OnPropertyChanged(nameof(IsDirty));
                if (IntentRevision != intent) return;
                if (IsCompactLayout)
                {
                    _listDetail.ShowList();
                    ClearStatus();
                }
                else
                {
                    SetStatus("Profile saved.", AgentProfileStatusKind.Success, autoClear: true);
                }
            }).ConfigureAwait(false);
            var profiles = await LoadProfilesAsync(_lifetimeCancellation.Token).ConfigureAwait(false);
            await _uiDispatcher.InvokeAsync(() =>
            {
                if (!_disposed && ApplyProfiles(profiles) && review is not null && IntentRevision == intent && !IsCompactLayout
                    && Profiles.FirstOrDefault(p => p.ProfileId == WorkspaceProfileId.Canonical(profileId)) is { } enabled)
                    _listDetail.ShowExistingDetail(enabled);
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await _uiDispatcher.InvokeAsync(() =>
                SetStatus(ex.Message, AgentProfileStatusKind.Error)).ConfigureAwait(false);
        }
        finally
        {
            await _uiDispatcher.InvokeAsync(() => EndOperation(operation)).ConfigureAwait(false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanEditProfile))]
    private async Task DeleteProfileAsync()
    {
        if (!CanEditProfile() || SelectedProfile is null)
        {
            return;
        }

        var operation = BeginOperation(AgentProfileOperation.Delete);
        try
        {
            var profileId = SelectedProfile.ProfileId;
            var deletedName = SelectedProfile.DisplayName;
            var shouldClearSelection = IsCompactLayout;
            await _profileService.DeleteProfileAsync(profileId, _lifetimeCancellation.Token)
                .ConfigureAwait(false);

            DiscardPendingProfileRefresh();
            await _uiDispatcher.InvokeAsync(() =>
            {
                if (_disposed)
                {
                    return;
                }

                _drafts.Remove(profileId);
                if (shouldClearSelection)
                {
                    _listDetail.ShowList();
                    ClearStatus();
                }
                else
                {
                    SetStatus($"Deleted profile '{deletedName}'.", AgentProfileStatusKind.Success, autoClear: true);
                }
            }).ConfigureAwait(false);
            var profiles = await LoadProfilesAsync(_lifetimeCancellation.Token).ConfigureAwait(false);
            await _uiDispatcher.InvokeAsync(() =>
            {
                if (!_disposed)
                {
                    ApplyProfiles(profiles);
                }
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await _uiDispatcher.InvokeAsync(() =>
                SetStatus(ex.Message, AgentProfileStatusKind.Error)).ConfigureAwait(false);
        }
        finally
        {
            await _uiDispatcher.InvokeAsync(() => EndOperation(operation)).ConfigureAwait(false);
        }
    }

    private bool CanEditProfile() => SelectedProfile is not null && !IsBusy && IsEditorEnabled;

    [RelayCommand(CanExecute = nameof(CanLeaveProfileDetail))]
    private void BackToProfileList()
    {
        UpdateCurrentDraft();
        ShowProfileListFromUserIntent();
    }

    private bool CanLeaveProfileDetail() => !_disposed;

    [RelayCommand]
    private async Task ReloadProfileProvidersAsync()
    {
        if (SelectedProfile is null)
        {
            return;
        }

        var operation = BeginOperation(AgentProfileOperation.ReloadProviders);
        try
        {
            await PresentationWait.WhenAllAsync(_lifetimeCancellation.Token,
                    ChatBinding.RefreshAsync(ChatBinding.Selection, _lifetimeCancellation.Token),
                    EmbeddingBinding.RefreshAsync(EmbeddingBinding.Selection, _lifetimeCancellation.Token))
                .ConfigureAwait(false);
            await _uiDispatcher.InvokeAsync(() =>
            {
                UpdateCurrentDraft();
                ClearStatus();
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await _uiDispatcher.InvokeAsync(() =>
                SetStatus(ex.Message, AgentProfileStatusKind.Error)).ConfigureAwait(false);
        }
        finally
        {
            await _uiDispatcher.InvokeAsync(() => EndOperation(operation)).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private Task OpenSelectedChatProviderSettingsAsync()
        => OpenProviderSettingsAsync(ChatBinding.SelectedProvider?.PackageId);

    [RelayCommand]
    private Task OpenSelectedEmbeddingProviderSettingsAsync()
        => OpenProviderSettingsAsync(EmbeddingBinding.SelectedProvider?.PackageId);

    [RelayCommand]
    private void OpenProfileEditor(AgentProfileRecord? profile)
    {
        if (profile is not null)
        {
            ActivateProfile(profile);
        }
    }

    public void ActivateProfile(AgentProfileRecord profile)
    {
        if (!CanNavigateProfiles)
        {
            return;
        }

        ShowProfileFromUserIntent(profile);
    }

    internal async Task OpenProfileForSetupAsync(string profileId, CancellationToken cancellationToken)
    {
        await _runtimeRefresh.MarkDirty().WaitAsync(cancellationToken).ConfigureAwait(false);
        Task detail = Task.CompletedTask;
        await _uiDispatcher.InvokeAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_disposed) return;
            var profile = Profiles.FirstOrDefault(p => string.Equals(p.ProfileId, profileId, StringComparison.OrdinalIgnoreCase));
            if (profile is null)
            {
                ShowProfileListFromUserIntent();
                SetStatus("The agent selected for this message no longer exists.", AgentProfileStatusKind.Warning);
                return;
            }
            ShowProfileFromUserIntent(profile);
            detail = _currentDetailLoad;
        }).ConfigureAwait(false);
        await detail.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task InitializeCoreAsync(CancellationToken cancellationToken)
    {
        var initializationTask = _profileNotifications is IAgentPresentationInitialization initialization
            ? initialization.InitializeAsync(cancellationToken)
            : Task.CompletedTask;
        // The owner dashboard supplies the list. Only the editor needs the
        // catalog, and a replay can invalidate a speculative catalog read.
        // Independent profile services still need their own readiness check.
        if (_profileNotifications is IAgentPresentationInitialization
            && ReferenceEquals(_profileService, _profileNotifications))
            await initializationTask.WaitAndObserveAsync(cancellationToken).ConfigureAwait(false);
        else
            await PresentationWait.WhenAllAsync(cancellationToken,
                    initializationTask,
                    _profileService.ListInstalledLocalToolsAsync(cancellationToken))
                .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        while (true)
        {
            // Only the shared owner observation covers changes before this read.
            // Independent profile services still need their queued refresh.
            await _uiDispatcher.InvokeAsync(() =>
            {
                if (HasObservedWorkspace) _initializationRefreshPending = false;
            }).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (await TryRefreshProfileListAsync(cancellationToken, initializing: true).ConfigureAwait(false)) break;
        }
        await _currentDetailLoad.WaitAsync(cancellationToken).ConfigureAwait(false);
        var replayPendingRefresh = false;
        var replayPendingCapabilityRefresh = false;
        await _uiDispatcher.InvokeAsync(() =>
        {
            _isInitialized = !_disposed;
            replayPendingRefresh = _initializationRefreshPending;
            replayPendingCapabilityRefresh = _initializationCapabilityRefreshPending;
            _initializationRefreshPending = false;
            _initializationCapabilityRefreshPending = false;
        }).ConfigureAwait(false);
        if (replayPendingRefresh)
        {
            await _runtimeRefresh.MarkDirty().WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        if (replayPendingCapabilityRefresh)
        {
            await RefreshSelectedProfileCapabilitiesOnUiThreadAsync(cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private void DiscardPendingProfileRefresh()
    {
        _runtimeRefresh.DiscardPending();
        _requests.Invalidate(ListRefreshChannel);
    }
}
