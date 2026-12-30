using CommunityToolkit.Mvvm.Input;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Runtime;
using Sunder.Package.Agent.Services;

namespace Sunder.Package.Agent.PackageViews;

public sealed partial class AgentProfilesViewModel
{
    private readonly AgentChatSelectionStateService? _selection;
    private string? _workspaceId;
    private long _workspaceRevision;
    private bool _workspaceOpen = true, _globalOpen = true;
    public IReadOnlyList<AgentProfileRecord> WorkspaceAgents { get; private set; } = [];
    public IReadOnlyList<AgentProfileRecord> GlobalAgents { get; private set; } = [];
    public bool HasWorkspaceAgents => WorkspaceAgents.Count != 0;
    public bool CanCreateHere { get; private set; }
    public string? WorkspaceWarning { get; private set; }
    public bool ShowWorkspaceWarning => WorkspaceWarning is not null;
    public bool ShowWorkspaceAgents => HasWorkspaceAgents && _workspaceOpen;
    public bool ShowGlobalAgents => !HasWorkspaceAgents || _globalOpen;
    public string WorkspaceHeading => $"{(_workspaceOpen ? "▾" : "▸")}   Workspace   {WorkspaceAgents.Count}";
    public string GlobalHeading => $"{(_globalOpen ? "▾" : "▸")}   Global   {GlobalAgents.Count}";
    public bool IsWorkspaceAgent => WorkspaceProfileId.IsScoped(SelectedProfile?.ProfileId);
    public bool HasFileConflict => SelectedProfile is { } profile && IsWorkspaceAgent
        && _drafts.TryGetValue(profile.ProfileId, out var draft)
        && draft.SourceRevision != WorkspaceProfileId.ForEdit(profile);
    public string? AgentFileName => IsWorkspaceAgent
        ? ".sunder/agents/" + SelectedProfile!.ProfileId.Split('/')[^1].Split(':')[0] + ".json" : null;

    public AgentProfileRecord? SelectedGlobal
    {
        get => IsWorkspaceAgent ? null : SelectedProfile;
        set { if (value is not null) SelectedProfile = value; }
    }

    public AgentProfileRecord? SelectedLocal
    {
        get => IsWorkspaceAgent ? SelectedProfile : null;
        set { if (value is not null) SelectedProfile = value; }
    }

    private void NotifyScopeChanged()
    {
        OnPropertyChanged(nameof(SelectedLocal));
        OnPropertyChanged(nameof(SelectedGlobal));
        OnPropertyChanged(nameof(IsWorkspaceAgent));
        OnPropertyChanged(nameof(AgentFileName));
        OnPropertyChanged(nameof(HasFileConflict));
    }

    [RelayCommand]
    private void DiscardConflictingDraft()
    {
        if (_disposed || IsBusy || !HasFileConflict || SelectedProfile is not { } profile) return;
        _drafts.Remove(profile.ProfileId);
        ClearStatus();
        var ticket = _listDetail.BeginDetailLoad(_lifetimeCancellation.Token);
        _currentDetailLoad = _tasks.Track(_ => LoadSelectedProfileAsync(profile, ticket, background: false));
    }

    [RelayCommand]
    private void ToggleWorkspace()
    {
        _workspaceOpen = !_workspaceOpen;
        OnPropertyChanged(nameof(WorkspaceHeading));
        OnPropertyChanged(nameof(ShowWorkspaceAgents));
    }

    [RelayCommand]
    private void ToggleGlobal()
    {
        _globalOpen = !_globalOpen;
        OnPropertyChanged(nameof(GlobalHeading));
        OnPropertyChanged(nameof(ShowGlobalAgents));
    }

    internal Task RefreshWorkspaceAsync(CancellationToken token) => _selection is null
        ? Task.CompletedTask : _runtimeRefresh.MarkDirty().WaitAsync(token);

    [RelayCommand(CanExecute = nameof(CanNavigateProfiles))]
    private async Task RefreshAgentsAsync()
    {
        await _runtimeRefresh.MarkDirty();
        if (_disposed || _workspaceId is null) return;
        try
        {
            // A checkout change has no package mutation to wake an open Chat.
            await _profileService.InvalidateWorkspaceSelectionAsync(_lifetimeCancellation.Token);
        }
        catch (OperationCanceledException) when (_disposed) { }
        catch (Exception error) { ReportRuntimeRefreshFailure(error); }
    }

    private void OnWorkspaceChanged(string? id) => RunOnUiThread(() =>
    {
        if (_disposed || id == _workspaceId && _requestedWorkspace == id) return;
        _requestedWorkspace = id;
        Interlocked.Increment(ref _workspaceRevision);
        // Cancelling the list can synchronously apply its replacement. Retire
        // the old workspace's editor and permissions before that can happen.
        var refresh = _isInitialized;
        if (!refresh) _initializationRefreshPending = true;
        if (IsWorkspaceAgent) ShowProfileListFromUserIntent();
        CanCreateHere = false;
        OnPropertyChanged(nameof(CanCreateHere));
        _requests.Invalidate(ListRefreshChannel);
        if (refresh) OnProfileChanged("");
    });

    private string? _requestedWorkspace;

    private sealed record ProfileList(long Revision, string? Workspace, WorkspaceProfileList Local,
        IReadOnlyList<AgentProfileRecord> Global);

    private bool HasObservedWorkspace => _runtimeAvailability?.IsRuntimeAvailable == true
        && _profileNotifications is IAgentPresentationInitialization
        && _selection is { UsesOwner: true } && ReferenceEquals(_selection, _dashboardLoader?.Chat);

    private async Task<ProfileList> LoadProfilesAsync(CancellationToken token, bool initializing = false)
    {
        var revision = Interlocked.Read(ref _workspaceRevision);
        var observed = initializing && HasObservedWorkspace ? _selection?.CurrentSelection : null;
        var id = observed is not null ? observed.WorkspaceId
            : _selection is null ? null : await _selection.GetSelectedWorkspaceIdAsync(token).ConfigureAwait(false);
        var global = await _profileService.ListProfilesAsync(token).ConfigureAwait(false);
        var local = id is null ? new WorkspaceProfileList(false, [])
            : await _profileService.ListWorkspaceProfilesAsync(id, token).ConfigureAwait(false);
        return new(revision, id, local, global);
    }

    private bool ApplyProfiles(ProfileList list)
    {
        if (list.Revision != Interlocked.Read(ref _workspaceRevision)) return false;
        if (_workspaceId != list.Workspace) _workspaceOpen = _globalOpen = true;
        _requestedWorkspace = _workspaceId = list.Workspace;
        CanCreateHere = list.Local.CanCreate;
        WorkspaceWarning = list.Local.Warning;
        _listDetail.Reconcile([.. list.Local.Profiles, .. list.Global]);
        WorkspaceAgents = Profiles.Where(p => WorkspaceProfileId.IsScoped(p.ProfileId)).ToArray();
        GlobalAgents = Profiles.Where(p => !WorkspaceProfileId.IsScoped(p.ProfileId)).ToArray();
        OnPropertyChanged(nameof(WorkspaceAgents));
        OnPropertyChanged(nameof(GlobalAgents));
        OnPropertyChanged(nameof(HasWorkspaceAgents));
        OnPropertyChanged(nameof(CanCreateHere));
        OnPropertyChanged(nameof(ShowWorkspaceAgents));
        OnPropertyChanged(nameof(ShowGlobalAgents));
        OnPropertyChanged(nameof(WorkspaceHeading));
        OnPropertyChanged(nameof(GlobalHeading));
        OnPropertyChanged(nameof(WorkspaceWarning));
        OnPropertyChanged(nameof(ShowWorkspaceWarning));
        NotifyScopeChanged();
        return true;
    }
}
