using Sunder.Sdk.Packaging;

namespace Sunder.Package.Agent;

// Only Agent needs this policy in both roles: the workspace editor in the
// App and the optional provider lookups in the Worker.
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal static partial class AgentProviderAvailability;
