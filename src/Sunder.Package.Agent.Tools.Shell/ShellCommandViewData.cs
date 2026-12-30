using Sunder.Sdk.Packaging;

namespace Sunder.Package.Agent.Tools.Shell;

public sealed record ShellCommandListItem(Guid CommandId, Guid SessionId, string WorkspaceId, string Command, string State, int? ExitCode);

public sealed record ShellCommandDetail(ShellCommandListItem Item, string Output, bool WasTruncated, bool CanStop);
