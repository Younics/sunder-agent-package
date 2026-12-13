using Sunder.Agent.Execution.Common;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Sdk.Abstractions;

namespace Sunder.Package.Agent.Execution.Docker;

internal sealed class DockerCommandRunner(IPackageContext packageContext, DockerCliRunner dockerCliRunner) : IDockerCommandExecutor
{
    // Docker's attached stdin belongs only to the supervisor. On EOF it signals
    // its own verified process group. The leading record separator on fd 3
    // acknowledges this supervisor's launch, not just the local Docker CLI's.
    private const string CommandSupervisor = """
        IFS=' ' read -r pid name state parent group rest < /proc/self/stat || exit 125
        if [ "$pid" != "$$" ] || [ "$group" != "$$" ]; then
            echo 'Could not establish a dedicated command process group.' >&5
            exit 125
        fi
        (IFS= read -r unused <&4; kill -KILL 0) </dev/null >&2 &
        printf '\036' >&3
        "$@" </dev/null >&3 2>&5 3>&- 4<&- 5>&-
        printf '%s' "$?"
        kill -KILL 0
        """;

    // fd 3 carries user stdout, fd 4 the control channel, and fd 5 user stderr.
    // Only the supervisor writes the captured status. Its final group signal
    // cleans up ordinary background children even after the command shell exits.
    private const string AttachedCommand = """
        exec 3>&1 4<&0 5>&2
        code=$(
            exec 2>/dev/null
            setsid /bin/sh -c "$1" sunder-command "$2" -c "$3" <&4 &
            wait "$!"
        )
        status=$?
        case "$code" in
            '') exit "$status" ;;
            *[!0-9]*) exit 125 ;;
            *) exit "$code" ;;
        esac
        """;

    private readonly AsyncLocal<DockerExecutionRuntimeConfig?> _executionConfiguration = new();

    public IDisposable UseConfiguration(DockerExecutionRuntimeConfig config)
    {
        var previous = _executionConfiguration.Value;
        _executionConfiguration.Value = config;
        return new ConfigurationScope(
            _executionConfiguration,
            previous,
            dockerCliRunner.UseExecutablePath(
                config.DockerCliPath
                ?? throw new InvalidOperationException("Docker CLI configuration was not captured for this operation.")));
    }

    public async ValueTask<AgentShellCommandResult> ExecuteShellAsync(
        DockerExecutionRuntimeConfig config,
        string containerName,
        AgentExecutionTargetContext context,
        AgentShellCommandRequest request,
        CancellationToken cancellationToken,
        CommandOutputWindow? liveOutput = null)
    {
        var workingDirectory = DockerPathResolver.ResolveWorkingDirectory(config, request.WorkingDirectory, context.AllowOutsideConfiguredScope);
        string[] args = ["exec", "-i", "-w", workingDirectory, containerName, "/bin/sh", "-c", AttachedCommand,
            "sunder-exec", CommandSupervisor, ResolveShellPath(config), ApplyPathEntries(request.Command, config.PathEntries)];
        var timeoutSeconds = checked((int?)request.TimeoutSeconds) ?? await ResolveDefaultTimeoutSecondsAsync(cancellationToken);
        var result = await dockerCliRunner.RunAttachedCommandAsync(args, timeoutSeconds, liveOutput, cancellationToken);
        return new AgentShellCommandResult { ExitCode = result.ExitCode, Output = result.Output, TimedOut = result.TimedOut,
            WorkingDirectory = workingDirectory, WasTruncated = result.WasTruncated };
    }

    public async ValueTask<AgentShellCommandResult> ExecuteProcessAsync(
        DockerExecutionRuntimeConfig config,
        string containerName,
        AgentExecutionTargetContext context,
        AgentProcessCommandRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.FileName))
        {
            return new AgentShellCommandResult { ExitCode = 1, Output = "Command file name cannot be empty.", TimedOut = false, WorkingDirectory = null, WasTruncated = false };
        }

        var workingDirectory = DockerPathResolver.ResolveWorkingDirectory(config, request.WorkingDirectory, context.AllowOutsideConfiguredScope);
        var dockerArgs = new List<string> { "exec", "-w", workingDirectory, containerName, ResolveShellPath(config), "-c", ApplyPathEntries(BuildProcessCommand(request), config.PathEntries) };
        var result = await RunAsync(dockerArgs, checked((int?)request.TimeoutSeconds) ?? await ResolveDefaultTimeoutSecondsAsync(cancellationToken), cancellationToken);
        return new AgentShellCommandResult { ExitCode = result.ExitCode, Output = result.Output, TimedOut = result.TimedOut,
            WorkingDirectory = workingDirectory, WasTruncated = result.WasTruncated };
    }

    public async Task<DockerCliRunResult> RunAsync(
        IReadOnlyList<string> args,
        int timeoutSeconds,
        CancellationToken cancellationToken,
        string? standardInput = null)
        => await dockerCliRunner.RunAsync(args, timeoutSeconds, cancellationToken, standardInput).ConfigureAwait(false);

    public async Task<int> ResolveDefaultTimeoutSecondsAsync(CancellationToken cancellationToken = default)
        => _executionConfiguration.Value?.DefaultTimeoutSeconds
           ?? await DockerExecutionConfiguration.ResolveDefaultTimeoutSecondsAsync(
               packageContext,
               cancellationToken);

    public static AgentExecutionShellDescriptor GetShellDescriptor(DockerExecutionWorkspaceConfig config)
    {
        var shellPath = ResolveShellPath(config);
        var displayName = ResolveShellDisplayName(shellPath);
        return new AgentExecutionShellDescriptor
        {
            ShellId = displayName.ToLowerInvariant().Replace(' ', '-'), DisplayName = displayName, ExecutablePath = shellPath,
            SyntaxKind = AgentShellSyntaxKinds.PosixSh,
            Description = $"Run POSIX commands with {shellPath} inside the selected Docker container. Use Linux/POSIX shell syntax.",
        };
    }

    public static string ResolveShellPath(DockerExecutionWorkspaceConfig config)
        => string.IsNullOrWhiteSpace(config.ShellPath)
            ? DockerExecutionWorkspaceConfigService.DefaultShellPath
            : config.ShellPath;

    public static string ResolveShellPath(DockerExecutionRuntimeConfig config)
        => string.IsNullOrWhiteSpace(config.ShellPath)
            ? DockerExecutionWorkspaceConfigService.DefaultShellPath
            : config.ShellPath;

    public static string Quote(string value) => "'" + value.Replace("'", "'\\''") + "'";

    private static string ResolveShellDisplayName(string shellPath)
    {
        var shellName = shellPath.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
        return string.IsNullOrWhiteSpace(shellName) ? "POSIX shell" : shellName switch
        {
            "bash" => "Bash",
            "sh" => "POSIX sh",
            "zsh" => "Zsh",
            _ => shellName,
        };
    }

    private static string ApplyPathEntries(string command, IReadOnlyList<string>? pathEntries)
    {
        var entries = pathEntries?
            .Where(entry => !string.IsNullOrWhiteSpace(entry))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (entries is null || entries.Length == 0)
        {
            return command;
        }

        var pathPrefix = string.Join(':', entries);
        return $"export PATH={Quote(pathPrefix)}:$PATH; {command}";
    }

    private static string BuildProcessCommand(AgentProcessCommandRequest request)
        => string.Join(' ', new[] { Quote(request.FileName) }.Concat(request.Arguments.Select(Quote)));

    private sealed class ConfigurationScope(
        AsyncLocal<DockerExecutionRuntimeConfig?> configuration,
        DockerExecutionRuntimeConfig? previous,
        IDisposable executablePathScope) : IDisposable
    {
        private AsyncLocal<DockerExecutionRuntimeConfig?>? _configuration = configuration;

        public void Dispose()
        {
            executablePathScope.Dispose();
            var current = Interlocked.Exchange(ref _configuration, null);
            if (current is not null)
            {
                current.Value = previous;
            }
        }
    }
}
