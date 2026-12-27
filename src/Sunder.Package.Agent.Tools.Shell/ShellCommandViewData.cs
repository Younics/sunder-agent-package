using Sunder.Sdk.Packaging;

namespace Sunder.Package.Agent.Tools.Shell;

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
public sealed record ShellCommandListItem(Guid CommandId, Guid SessionId, string WorkspaceId, string Command, string State, int? ExitCode);

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
public sealed record ShellCommandDetail(ShellCommandListItem Item, string Output, bool WasTruncated, bool CanStop);
