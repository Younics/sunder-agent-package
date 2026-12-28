using Microsoft.Extensions.DependencyInjection;
using Sunder.Package.Agent.HistorySearch;
using Sunder.Package.Agent.Protocol;
using Sunder.Package.Agent.Runtime;
using Sunder.Package.Agent.Services;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Notifications;
using Sunder.Sdk.Services;
using AgentServices = Sunder.Generated.Packages.Younics_Ai_Agent_Services;

namespace Sunder.Package.Agent.PackageViews
{
    // Models and the workspace view context remain owned by each view constructor.
    public partial class AgentChatView
    {
        [ActivatorUtilitiesConstructor]
        internal AgentChatView(AgentAppRuntimeGateway gateway, AgentChatSelectionStateService selection,
            AgentToolPresentationService tools, IPackageShellViewService shell, IPackageNotificationService notifications, IPackageContext context)
            : this(gateway, gateway, gateway, gateway, gateway, selection, tools, gateway, shell, gateway, notifications, context) { }
    }

    public partial class AgentWorkspacesView
    {
        [ActivatorUtilitiesConstructor]
        internal AgentWorkspacesView(AgentAppRuntimeGateway gateway, IServiceProviders<AgentServices.IWorkspaceEditorService> editors, IPackageSettingsNavigationService navigation)
            : this(gateway, gateway, editors, navigation) { }
    }

    public partial class AgentProfilesView
    {
        [ActivatorUtilitiesConstructor]
        internal AgentProfilesView(AgentServices.IAgentProfileService profiles, AgentAppRuntimeGateway gateway,
            IPackageSettingsNavigationService navigation, AgentChatSelectionStateService selection)
            : this(OperatingSystem.IsBrowser() ? gateway : profiles, (IAgentProfileGateway)gateway, navigation, selection) { }
    }

    public partial class AgentHistorySearchView
    {
        [ActivatorUtilitiesConstructor]
        internal AgentHistorySearchView(AgentAppRuntimeGateway gateway, AgentChatSelectionStateService selection, IPackageShellViewService shell)
            : this((IAgentHistorySearchGateway)gateway, selection, shell) { }
    }

    public partial class AgentPermissionsView
    {
        [ActivatorUtilitiesConstructor]
        internal AgentPermissionsView(AgentAppRuntimeGateway gateway, IPackageContext context, IPackageNotificationService notifications,
            AgentChatSelectionStateService selection)
            : this((IAgentPermissionGateway)gateway, context, notifications, selection) { }
    }
}

namespace Sunder.Package.Agent.Runtime
{
    internal sealed partial class AgentAppRuntimeGateway
    {
        [ActivatorUtilitiesConstructor]
        internal AgentAppRuntimeGateway(AgentServices.IAgentRuntimeService owner, AgentOwnerResources resources,
            IPackageContext context, AgentChatSelectionStateService selectionState, AgentServices.IAgentProfileService profiles)
            : this(owner, (IAgentOwnerResources)resources, context.Logging.Events, selectionState, profiles) { }
    }
}
