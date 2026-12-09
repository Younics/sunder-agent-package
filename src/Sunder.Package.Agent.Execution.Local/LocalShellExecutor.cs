using System.Diagnostics;
using Sunder.Agent.Execution.Common;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Sdk.Abstractions;

namespace Sunder.Package.Agent.Execution.Local;

internal sealed class LocalShellExecutor(IPackageContext packageContext, LocalShellCatalogService shellCatalogService)
{
    public async Task<AgentExecutionShellDescriptor> GetShellAsync(
        LocalExecutionWorkspaceConfig config,
        CancellationToken cancellationToken = default)
        => GetShellDescriptor(
            await shellCatalogService.ResolveShellAsync(config.SelectedShellId, cancellationToken));

    public static AgentExecutionShellDescriptor GetShellDescriptor(LocalShellDefinition shell)
        => new() { ShellId = shell.ShellId, DisplayName = shell.DisplayName, ExecutablePath = shell.ExecutablePath,
            SyntaxKind = shell.SyntaxKind, Description = BuildShellDescription(shell) };

    public async ValueTask<AgentShellCommandResult> ExecuteShellAsync(
        LocalExecutionRuntimeConfig config,
        AgentExecutionTargetContext context,
        AgentShellCommandRequest request,
        CancellationToken cancellationToken,
        CommandOutputWindow? liveOutput = null)
    {
        if (string.IsNullOrWhiteSpace(request.Command))
        {
            return new AgentShellCommandResult { ExitCode = 1, Output = "Command cannot be empty.", TimedOut = false, WorkingDirectory = null, WasTruncated = false };
        }

        var shell = config.SelectedShell
                    ?? await shellCatalogService.ResolveShellAsync(config.SelectedShellId, cancellationToken);
        var workingDirectory = LocalPathResolver.ResolveWorkingDirectory(config, request.WorkingDirectory, context.AllowOutsideConfiguredScope);
        var pathEntries = LocalProcessEnvironment.BuildEffectivePathEntries(config.PathEntries);
        var startInfo = BuildShellStartInfo(shell, request.Command, workingDirectory);
        LocalCommandRunner.ApplyPathEnvironment(startInfo, pathEntries);
        return await LocalCommandRunner.ExecuteAsync(
            startInfo,
            checked((int?)request.TimeoutSeconds)
            ?? config.DefaultTimeoutSeconds
            ?? await LocalExecutionConfiguration.ResolveDefaultTimeoutSecondsAsync(packageContext, cancellationToken),
            workingDirectory,
            executableResolution: null,
            cancellationToken,
            liveOutput);
    }

    private static ProcessStartInfo BuildShellStartInfo(LocalShellDefinition shell, string command, string workingDirectory)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = shell.ExecutablePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory,
        };

        switch (shell.SyntaxKind)
        {
            case AgentShellSyntaxKinds.PowerShell:
                startInfo.ArgumentList.Add("-NoLogo");
                startInfo.ArgumentList.Add("-NoProfile");
                startInfo.ArgumentList.Add("-NonInteractive");
                startInfo.ArgumentList.Add("-ExecutionPolicy");
                startInfo.ArgumentList.Add("Bypass");
                startInfo.ArgumentList.Add("-Command");
                startInfo.ArgumentList.Add(command);
                break;

            case AgentShellSyntaxKinds.Cmd:
                // cmd.exe parses a command tail, not CRT argv: ArgumentList
                // backslash-escapes embedded quotes and corrupts redirection or
                // quoted executables. /s removes only this outer quote pair.
                startInfo.Arguments = "/d /s /c \"" + command + "\"";
                break;

            case AgentShellSyntaxKinds.PosixSh:
                startInfo.ArgumentList.Add("-c");
                startInfo.ArgumentList.Add(command);
                break;

            default:
                startInfo.ArgumentList.Add(command);
                break;
        }

        return startInfo;
    }

    private static string BuildShellDescription(LocalShellDefinition shell)
        => shell.SyntaxKind switch
        {
            AgentShellSyntaxKinds.PowerShell => $"Run PowerShell commands with {shell.DisplayName} on the local machine. Use PowerShell syntax such as Get-ChildItem, $HOME, and Join-Path.",
            AgentShellSyntaxKinds.Cmd => $"Run Windows Command Prompt commands with {shell.DisplayName} on the local machine. Use cmd.exe syntax such as dir and %USERPROFILE%.",
            AgentShellSyntaxKinds.PosixSh => $"Run POSIX shell commands with {shell.DisplayName} on the local machine. Use sh-compatible syntax.",
            _ => $"Run commands with custom shell {shell.DisplayName}. Follow its configured syntax kind.",
        };

}
