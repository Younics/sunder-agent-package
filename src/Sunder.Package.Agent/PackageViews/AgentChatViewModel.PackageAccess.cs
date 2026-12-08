using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sunder.Package.Agent.Runtime;
using Sunder.Package.Agent.Shared.Presentation;

namespace Sunder.Package.Agent.PackageViews;

public sealed partial class AgentChatViewModel
{
    private static readonly PresentationOperation PackageAccessOperation = new("agent-chat.package-access",
        "Package access could not be confirmed. Reopen package access to see the saved settings.");
    private AgentPackageAccessRequest? _packageAccessScope;
    [ObservableProperty] private bool _isPackageAccessVisible;
    [ObservableProperty] private string _packageAccessTitle = "";
    [ObservableProperty] private string _packageAccessSummary = "";
    [ObservableProperty] private string _packageIdForAccess = "";

    private bool CanOpenPackageAccess(AgentSessionListItemViewModel? item) => _sessionService is IAgentPackageAccessGateway
        && item?.Session is { ParentSessionId: null, ProfileId.Length: > 0, WorkspaceId.Length: > 0 };

    [RelayCommand(CanExecute = nameof(CanOpenPackageAccess))]
    private Task OpenPackageAccessAsync(AgentSessionListItemViewModel item)
    {
        var session = item.Session;
        _packageAccessScope = new(session.SessionId, session.WorkspaceId!, session.ProfileId!, AgentPackageAccess.Read);
        PackageAccessTitle = $"Package access · {session.Title}";
        PackageIdForAccess = "";
        PackageAccessSummary = "Loading…";
        IsPackageAccessVisible = true;
        return ManagePackageAccessAsync(_packageAccessScope);
    }

    [RelayCommand]
    private Task SetPackageAccessAsync(string level)
    {
        if (_packageAccessScope is null || !Enum.TryParse<AgentPackageAccess>(level, out var access)) return Task.CompletedTask;
        var package = PackageIdForAccess.Trim();
        return ManagePackageAccessAsync(_packageAccessScope with { Access = access, PackageId = package });
    }

    private Task ManagePackageAccessAsync(AgentPackageAccessRequest request)
    {
        var editor = _packageAccessScope;
        return RunOperationAsync(PackageAccessOperation, async token =>
        {
            var result = await ((IAgentPackageAccessGateway)_sessionService).ManagePackageAccessAsync(request, token).ConfigureAwait(false);
            await InvokeOnUiThreadAsync(() =>
            {
                if (!ReferenceEquals(_packageAccessScope, editor)) return;
                PackageAccessSummary = result.Grants.Count == 0 ? "No packages have access."
                    : string.Join("\n", result.Grants.Select(grant => $"{grant.PackageId} — {(grant.AllowSteer ? "queue and steer" : "queue only")}"));
            }).ConfigureAwait(false);
        }, cancellationToken: _lifetimeCancellation.Token);
    }

    [RelayCommand]
    private void ClosePackageAccess()
    {
        _packageAccessScope = null;
        IsPackageAccessVisible = false;
    }
}
