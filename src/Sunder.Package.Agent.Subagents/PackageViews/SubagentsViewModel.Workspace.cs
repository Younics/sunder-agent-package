using CommunityToolkit.Mvvm.Input;
using Sunder.Package.Agent.Subagents.Models;
using Sunder.Package.Agent.Subagents.Runtime;

namespace Sunder.Package.Agent.Subagents.PackageViews;

public sealed partial class SubagentsViewModel
{
    private string? _creationScope;
    private bool _initialized;
    private bool _refreshPending;
    private bool IsMutating => _operation.Current is SubagentOperation.Create or SubagentOperation.Save or SubagentOperation.Delete;
    private bool _workspaceOpen = true, _globalOpen = true;
    public IReadOnlyList<SubagentRecord> WorkspaceSubagents { get; private set; } = [];
    public IReadOnlyList<SubagentRecord> GlobalSubagents { get; private set; } = [];
    public bool HasWorkspaceSubagents => WorkspaceSubagents.Count != 0;
    public bool CanCreateHere => _creationScope is not null;
    public string? WorkspaceWarning { get; private set; }
    public bool ShowWorkspaceWarning => WorkspaceWarning is not null;
    public bool ShowWorkspaceSubagents => HasWorkspaceSubagents && _workspaceOpen;
    public bool ShowGlobalSubagents => !HasWorkspaceSubagents || _globalOpen;
    public string WorkspaceHeading => $"{(_workspaceOpen ? "▾" : "▸")}   Workspace   {WorkspaceSubagents.Count}";
    public string GlobalHeading => $"{(_globalOpen ? "▾" : "▸")}   Global   {GlobalSubagents.Count}";
    public bool IsWorkspaceSubagent => SelectedSubagent?.WorkspaceDigest is not null;
    public bool HasFileConflict => SelectedSubagent is { WorkspaceDigest: { } digest } subagent
        && _drafts.TryGetValue(subagent.SubagentId, out var draft) && draft.SourceRevision != digest;
    public string? SubagentFileName => IsWorkspaceSubagent
        ? ".sunder/subagents/" + SelectedSubagent!.SubagentId.Split('/')[^1].Split(':')[0] + ".json" : null;

    public SubagentRecord? SelectedGlobal
    {
        get => IsWorkspaceSubagent ? null : SelectedSubagent;
        set { if (value is not null) SelectedSubagent = value; }
    }

    public SubagentRecord? SelectedLocal
    {
        get => IsWorkspaceSubagent ? SelectedSubagent : null;
        set { if (value is not null) SelectedSubagent = value; }
    }

    private void NotifyScopeChanged()
    {
        OnPropertyChanged(nameof(SelectedLocal));
        OnPropertyChanged(nameof(SelectedGlobal));
        OnPropertyChanged(nameof(IsWorkspaceSubagent));
        OnPropertyChanged(nameof(SubagentFileName));
        OnPropertyChanged(nameof(HasFileConflict));
    }

    [RelayCommand]
    private void DiscardConflictingDraft()
    {
        if (_disposed || IsBusy || !HasFileConflict || SelectedSubagent is not { } subagent) return;
        _drafts.Remove(subagent.SubagentId);
        ClearStatus();
        var ticket = _listDetail.BeginDetailLoad(_lifetimeCancellation.Token);
        _currentDetailLoad = _tasks.Track(_ => LoadSelectedSubagentAsync(subagent, ticket));
    }

    [RelayCommand]
    private void ToggleWorkspace()
    {
        _workspaceOpen = !_workspaceOpen;
        OnPropertyChanged(nameof(WorkspaceHeading));
        OnPropertyChanged(nameof(ShowWorkspaceSubagents));
    }

    [RelayCommand]
    private void ToggleGlobal()
    {
        _globalOpen = !_globalOpen;
        OnPropertyChanged(nameof(GlobalHeading));
        OnPropertyChanged(nameof(ShowGlobalSubagents));
    }

    internal Task RefreshWorkspaceAsync(CancellationToken token) => _runtimeRefresh.MarkDirty().WaitAsync(token);

    [RelayCommand(CanExecute = nameof(CanNavigateSubagents))]
    private Task RefreshSubagentsAsync() => _runtimeRefresh.MarkDirty();

    private void ApplyEditor(SubagentProjection editor)
    {
        // The change stream can announce a save before its reply arrives.
        if (IsMutating)
        {
            _refreshPending = true;
            return;
        }
        if (_creationScope != editor.CreationScope) _workspaceOpen = _globalOpen = true;
        _creationScope = editor.CreationScope;
        WorkspaceWarning = editor.WorkspaceWarning;
        OnPropertyChanged(nameof(CanCreateHere));
        OnPropertyChanged(nameof(WorkspaceWarning));
        OnPropertyChanged(nameof(ShowWorkspaceWarning));
        var rows = editor.Subagents ?? [];
        if (IsWorkspaceSubagent && !rows.Any(r => r.SubagentId == SelectedSubagent!.SubagentId))
            ShowSubagentListFromUserIntent();
        Reconcile(rows);
    }

    private void FlushDeferredRefresh()
    {
        if (!_initialized || !_refreshPending || IsMutating || _disposed) return;
        _refreshPending = false;
        _tasks.Run(_ => _runtimeRefresh.MarkDirty());
    }

    private void Reconcile(IReadOnlyList<SubagentRecord> rows)
    {
        _listDetail.Reconcile(rows);
        var local = Subagents.Where(r => r.WorkspaceDigest is not null).ToArray();
        var global = Subagents.Where(r => r.WorkspaceDigest is null).ToArray();
        if (!WorkspaceSubagents.SequenceEqual(local))
        {
            WorkspaceSubagents = local;
            OnPropertyChanged(nameof(WorkspaceSubagents));
        }
        if (!GlobalSubagents.SequenceEqual(global))
        {
            GlobalSubagents = global;
            OnPropertyChanged(nameof(GlobalSubagents));
        }
        OnPropertyChanged(nameof(HasWorkspaceSubagents));
        OnPropertyChanged(nameof(ShowWorkspaceSubagents));
        OnPropertyChanged(nameof(ShowGlobalSubagents));
        OnPropertyChanged(nameof(WorkspaceHeading));
        OnPropertyChanged(nameof(GlobalHeading));
        NotifyScopeChanged();
    }
}
