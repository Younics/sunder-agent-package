using Microsoft.Extensions.DependencyInjection;
using Sunder.Package.Agent.Mcp.Runtime;
using Sunder.Package.Agent.Shared.Presentation;
using Sunder.Sdk.Abstractions;
using Sunder.Generated.Packages.Younics_Ai_Agent_Mcp_Services;

namespace Sunder.Package.Agent.Mcp
{
    public sealed partial class AgentMcpSettingsViewModel
    {
        [ActivatorUtilitiesConstructor]
        internal AgentMcpSettingsViewModel(McpAppRuntimeGateway gateway, McpSettingsJobs jobs)
            : this((IMcpManagementGateway)gateway, jobs, PresentationDispatcher.Capture()) { }
    }
}

namespace Sunder.Package.Agent.Mcp.Runtime
{
    internal sealed partial class McpAppRuntimeGateway
    {
        [ActivatorUtilitiesConstructor]
        internal McpAppRuntimeGateway(IManagementService client, IPackageContext context)
#if SUNDER_BROWSER
            : this(client, context.Logging.LoggerFactory) { }
#else
            : this(client, context.Callbacks, context.Logging.LoggerFactory) { }
#endif
    }
}
