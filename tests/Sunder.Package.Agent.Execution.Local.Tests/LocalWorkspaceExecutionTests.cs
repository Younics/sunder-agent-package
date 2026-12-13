extern alias LocalWorker;

using System.Net;
using System.Net.Sockets;
using LocalWorker::Sunder.Agent.Execution.Common;
using LocalWorker::Sunder.Package.Agent.Execution.Local;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Execution.Local.Tests;
using Xunit;
using LocalWorkerModels = LocalWorker::Sunder.Generated.Packages.Younics_Ai_Agent_Models;
using static Sunder.Package.Agent.Tests.WorkspaceServiceFixture;
using static Sunder.Package.Agent.Tests.WorkspaceStorageFixture;

namespace Sunder.Package.Agent.Tests;

[Collection("Workspace component behavior")]
public sealed class LocalWorkspaceExecutionTests
{
    [Fact]
    public async Task LocalExecutionTarget_RejectsPathEscapes()
    {
        using var scope = TestScope.Create();
        var root = Path.Combine(scope.RootPath, "workspace");
        Directory.CreateDirectory(root);
        var configService = new LocalExecutionWorkspaceConfigService(scope.Context);
        var shellCatalogService = new LocalShellCatalogService(scope.Context);
        var target = new LocalExecutionTarget(scope.Context, configService, shellCatalogService);
        var (workspace, binding) = await CreateLocalWorkspaceAsync(root, configService);

        var result = await target.ReadFileAsync(
            new LocalWorkerModels.CYounics_Ai_Agent_Execution_Target_ExecutionTargetReadFileRequest
            {
                Context = ToLocalExecutionContext(new AgentExecutionTargetContext(null, null, workspace, binding)),
                Request = new() { Path = Path.Combine(scope.RootPath, "outside.txt"), Offset = null, Limit = null },
            });

        Assert.True(result.IsError);
        Assert.Equal(AgentFileReadErrorCodes.OutsideConfiguredScope, result.ErrorCode);
        Assert.Empty(result.Content);
    }

    [Fact]
    public async Task LocalExecutionTarget_RejectsBinaryReads()
    {
        using var scope = TestScope.Create();
        var root = Path.Combine(scope.RootPath, "workspace");
        Directory.CreateDirectory(root);
        var binaryPath = Path.Combine(root, "binary.bin");
        await File.WriteAllBytesAsync(binaryPath, [1, 2, 0, 4]);
        var configService = new LocalExecutionWorkspaceConfigService(scope.Context);
        var shellCatalogService = new LocalShellCatalogService(scope.Context);
        var target = new LocalExecutionTarget(scope.Context, configService, shellCatalogService);
        var (workspace, binding) = await CreateLocalWorkspaceAsync(root, configService);

        var result = await target.ReadFileAsync(
            new LocalWorkerModels.CYounics_Ai_Agent_Execution_Target_ExecutionTargetReadFileRequest
            {
                Context = ToLocalExecutionContext(new AgentExecutionTargetContext(null, null, workspace, binding)),
                Request = new() { Path = binaryPath, Offset = null, Limit = null },
            });

        Assert.True(result.IsError);
        Assert.Equal(AgentFileReadErrorCodes.BinaryFile, result.ErrorCode);
        Assert.Empty(result.Content);
    }

    [Fact]
    public void LocalProcessEnvironment_BuildEffectivePathEntries_AddsMacOsFallbacksAfterInheritedPath()
    {
        var entries = LocalProcessEnvironment.BuildEffectivePathEntries(
            ["/custom/bin"],
            "/usr/bin:/bin",
            "/Users/fredy",
            isWindows: false,
            isMacOS: true).ToArray();

        Assert.Equal("/custom/bin", entries[0]);
        Assert.True(Array.IndexOf(entries, "/opt/homebrew/bin") > Array.IndexOf(entries, "/bin"));
        Assert.Contains("/Users/fredy/.dotnet", entries);
        Assert.Contains("/Users/fredy/.dotnet/tools", entries);
        Assert.Contains("/usr/local/share/dotnet", entries);
        Assert.Contains("/opt/homebrew/bin", entries);

        var resolution = ExecutableResolver.Resolve(
            "dotnet",
            entries,
            path => string.Equals(path, "/opt/homebrew/bin/dotnet", StringComparison.Ordinal),
            isWindows: false);

        Assert.True(resolution.WasResolved);
        Assert.Equal("/opt/homebrew/bin/dotnet", resolution.FileName);
        Assert.Contains("/opt/homebrew/bin/dotnet", resolution.CheckedLocations);
    }

    [Fact]
    public async Task LocalExecutionTarget_ExecuteProcessAsync_ReportsMissingExecutableInsteadOfWorkingDirectory()
    {
        using var scope = TestScope.Create();
        var root = Path.Combine(scope.RootPath, "workspace");
        Directory.CreateDirectory(root);
        var configService = new LocalExecutionWorkspaceConfigService(scope.Context);
        var shellCatalogService = new LocalShellCatalogService(scope.Context);
        var target = new LocalExecutionTarget(scope.Context, configService, shellCatalogService);
        var (workspace, binding) = await CreateLocalWorkspaceAsync(root, configService);
        const string missingExecutable = "sunder-missing-executable-for-test";

        var result = await target.ExecuteProcessAsync(
            new LocalWorkerModels.CYounics_Ai_Agent_Execution_Target_ExecutionTargetExecuteProcessRequest
            {
                Context = ToLocalExecutionContext(new AgentExecutionTargetContext(null, null, workspace, binding)),
                Request = new()
                {
                    FileName = missingExecutable,
                    Arguments = [],
                    TimeoutSeconds = null,
                    WorkingDirectory = null,
                },
            });

        Assert.Equal(127, result.ExitCode);
        Assert.Contains($"Executable '{missingExecutable}' was not found", result.Output);
        Assert.Contains("Checked PATH locations", result.Output);
        Assert.DoesNotContain("Working directory does not exist", result.Output);
    }

    [PlatformTheory(TestPlatform.Windows, "cmd.exe parses a raw command tail, not CRT-escaped argv.")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalShellExecutor_CmdPreservesQuotedRedirectionAndExecutable(bool quotedExecutable)
    {
        using var scope = TestScope.Create();
        var root = Directory.CreateDirectory(Path.Combine(scope.RootPath, "workspace with spaces")).FullName;
        var configService = new LocalExecutionWorkspaceConfigService(scope.Context);
        var (workspace, binding) = await CreateLocalWorkspaceAsync(root, configService);
        var executable = ChildProcessEnvironment.ResolveWindowsCommandProcessor();
        var config = new LocalExecutionRuntimeConfig([root], root)
        {
            SelectedShell = new("cmd", "Command Prompt", executable, AgentShellSyntaxKinds.Cmd, true),
        };
        var executor = new LocalShellExecutor(scope.Context, new LocalShellCatalogService(scope.Context));
        var marker = Path.Combine(root, "quoted & marker.txt");
        var command = (quotedExecutable ? $"\"{executable}\" /d /c " : string.Empty) + $"echo x>>\"{marker}\"";

        var result = await executor.ExecuteShellAsync(config,
            ToLocalExecutionContext(new AgentExecutionTargetContext(null, null, workspace, binding)),
            new() { Command = command, WorkingDirectory = root, TimeoutSeconds = 5 }, CancellationToken.None);

        Assert.True(result.ExitCode == 0 && !result.TimedOut, result.Output);
        Assert.Equal("x", (await File.ReadAllTextAsync(marker)).TrimEnd('\r', '\n'));
        Assert.Equal(marker, Assert.Single(Directory.EnumerateFiles(root)));
    }

    [PlatformFact(TestPlatform.Unix, "The fixture uses a POSIX shell and a file to release the running command.")]
    public async Task LocalShellShowsPartialOutputAndReconnectsToTheSameCommandBeforeExit()
    {
        using var scope = TestScope.Create();
        var root = Directory.CreateDirectory(Path.Combine(scope.RootPath, "command")).FullName;
        var configService = new LocalExecutionWorkspaceConfigService(scope.Context);
        var (workspace, binding) = await CreateLocalWorkspaceAsync(root, configService);
        var executor = new LocalShellExecutor(scope.Context, new LocalShellCatalogService(scope.Context));
        var config = new LocalExecutionRuntimeConfig([root], root)
        {
            SelectedShell = new("sh", "Shell", "/bin/sh", AgentShellSyntaxKinds.PosixSh, true),
        };
        var output = new CommandOutputWindow(128);
        const string prefix = "first  \npartial";
        const string command = "echo start >> launches; printf 'first  \\npartial'; while [ ! -f release ]; do sleep 0.05; done; printf ' done' >&2";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var run = executor.ExecuteShellAsync(config, ToLocalExecutionContext(new AgentExecutionTargetContext(null, null, workspace, binding)),
            new() { Command = command, WorkingDirectory = root, TimeoutSeconds = 12 }, deadline.Token, output).AsTask();
        try
        {
            var page = output.Read(0, 128);
            while (page.EndOffset < prefix.Length)
            {
                await output.WaitForOutputAsync(page.EndOffset, deadline.Token);
                page = output.Read(0, 128);
            }
            Assert.False(run.IsCompleted);
            Assert.Equal(prefix, page.Text);
            Assert.Empty(output.Read(page.NextOffset, 128).Text);
        }
        finally { File.WriteAllText(Path.Combine(root, "release"), "finish"); }

        var result = await run;
        Assert.Equal(0, result.ExitCode);
        var final = output.Read(prefix.Length, 128);
        Assert.Equal(" done", final.Text);
        Assert.True(final.IsComplete);
        await output.WaitForOutputAsync(final.NextOffset, deadline.Token);
        Assert.Equal(prefix + " done", result.Output);
        Assert.Equal(["start"], File.ReadAllLines(Path.Combine(root, "launches")));
    }

    [Fact]
    public async Task CommandTicketReconnectsWithoutRelaunchAndOnlyItsOwnerCanStopIt()
    {
        await using var target = new TargetCommandJobs();
        var owner = new CommandJobScope(Guid.NewGuid(), "workspace", "binding");
        var other = owner with { SessionId = Guid.NewGuid() };
        var started = 0;
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ticket = target.Reserve(owner, async (output, stop) =>
        {
            Interlocked.Increment(ref started);
            output.Append("running");
            try { await Task.Delay(Timeout.InfiniteTimeSpan, stop); }
            finally { stopped.SetResult(); }
            throw new InvalidOperationException("The test command should only finish on cancellation.");
        });
        Assert.Equal(0, started);
        var command = target.Start(owner, ticket);
        Assert.Same(command, target.Start(owner, ticket));
        var first = await target.ReadAsync(owner, ticket, 0, 16, TimeSpan.FromSeconds(5), deadline.Token);
        Assert.Equal("running", first.Text);
        Assert.False(first.IsComplete);
        var next = await target.ReadAsync(owner, ticket, first.NextOffset, 16, TimeSpan.FromMilliseconds(5), deadline.Token);
        Assert.Empty(next.Text);
        Assert.False(command.IsCompleted);

        await Assert.ThrowsAsync<KeyNotFoundException>(() => target.ReadAsync(other, ticket, 0, 16, TimeSpan.Zero, deadline.Token));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => target.CancelAsync(other, ticket));
        Assert.False(stopped.Task.IsCompleted);
        await target.CancelAsync(owner, ticket).WaitAsync(deadline.Token);
        Assert.True(stopped.Task.IsCompletedSuccessfully);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => target.Start(owner, ticket));
        Assert.True((await target.ReadAsync(owner, ticket, next.NextOffset, 16, TimeSpan.Zero, deadline.Token)).IsComplete);
        Assert.Equal(1, started);
    }

    [Fact]
    public async Task OccupiedLoopbackPortDoesNotReportLaunch()
    {
        using var scope = TestScope.Create();
        using var directory = HostSecurePathEngine.OpenRoot(scope.RootPath);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var output = new CommandOutputWindow(256);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LoopbackFileServer.RunAsync(directory, directory.Path, port, 2, output, default).AsTask());
        Assert.False(output.HasStarted);
        Assert.Empty(output.Read(0, 256).Text);
    }

    [PlatformFact(TestPlatform.Unix, "POSIX allows replacing a directory while it is open.")]
    public void LocalLoopbackRetainsTheSelectedDirectoryAcrossReplacement()
    {
        using var scope = TestScope.Create();
        var site = Directory.CreateDirectory(Path.Combine(scope.RootPath, "site")).FullName;
        File.WriteAllText(Path.Combine(site, "index.html"), "original");
        using var workspace = HostSecurePathEngine.OpenRoot(scope.RootPath);
        using var assets = StaticWorkspaceAsset.OpenDirectory(workspace, site, default);
        Directory.Move(site, site + "-old");
        Directory.CreateDirectory(site);
        File.WriteAllText(Path.Combine(site, "index.html"), "replacement");
        using var reader = new StreamReader(StaticWorkspaceAsset.Open(assets, "/", default)!.Content);
        Assert.Equal("original", reader.ReadToEnd());
    }

    [Fact]
    public async Task LocalLoopbackServersShareTheWorkspaceAndStopIndependently()
    {
        using var scope = TestScope.Create();
        var root = Directory.CreateDirectory(Path.Combine(scope.RootPath, "work")).FullName;
        var configs = new LocalExecutionWorkspaceConfigService(scope.Context);
        var (workspace, binding) = await CreateLocalWorkspaceAsync(root, configs);
        await configs.SaveConfigAsync(binding.BindingId, new(OperatingSystem.IsWindows() ? "cmd" : "sh", []));
        await using var target = new LocalExecutionTarget(scope.Context, configs, new(scope.Context));
        var context = ToLocalExecutionContext(new(Guid.NewGuid(), null, workspace, binding));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await LoopbackServerScenario.ExerciseAsync(root, target.CommandJobs, CommandJobScope.From(context),
            (command, directory, timeout) => target.ReserveCommand(context,
                new() { Command = command, WorkingDirectory = directory, TimeoutSeconds = timeout }), deadline.Token);
    }

    [FileSystemFact(TestFileSystemCapability.FileSymbolicLinks, "The static server must not serve through symlinks.")]
    public void LocalLoopbackAssetsAreScopedToTheOriginalDirectory()
    {
        using var scope = TestScope.Create();
        var site = Directory.CreateDirectory(Path.Combine(scope.RootPath, "site")).FullName;
        var secret = Path.Combine(scope.RootPath, "outside.html");
        File.WriteAllText(secret, "private");
        File.CreateSymbolicLink(Path.Combine(site, "link.html"), secret);
        using var root = HostSecurePathEngine.OpenRoot(scope.RootPath);
        using var assets = StaticWorkspaceAsset.OpenDirectory(root, site, default);
        Assert.Null(StaticWorkspaceAsset.Open(assets, "/link.html", default));
        Assert.Null(StaticWorkspaceAsset.Open(assets, "/%2e%2e/outside.html", default));
        Assert.Null(StaticWorkspaceAsset.Open(assets, "/%252e%252e/outside.html", default));
        Assert.Null(StaticWorkspaceAsset.Open(assets, "/..%5coutside.html", default));
    }

    [FileSystemFact(TestFileSystemCapability.HardLinks, "Static asset reads must reject hard links.")]
    public void LocalLoopbackAssetsRejectAliasesAndHiddenRoots()
    {
        using var scope = TestScope.Create();
        var hidden = Directory.CreateDirectory(Path.Combine(scope.RootPath, ".private")).FullName;
        var secret = Path.Combine(hidden, "config.json");
        File.WriteAllText(secret, "private");
        TestFileSystemCapabilities.CreateHardLink(Path.Combine(scope.RootPath, "alias.json"), secret);
        using var root = HostSecurePathEngine.OpenRoot(scope.RootPath);
        Assert.Throws<InvalidOperationException>(() => StaticWorkspaceAsset.OpenDirectory(root, hidden, default));
        Assert.Null(StaticWorkspaceAsset.Open(root, "/alias.json", default));
    }

    [PlatformFact(TestPlatform.Unix, "Uses a POSIX command with a file-controlled exit.")]
    public async Task LocalCommandKeepsWorkspaceWriterAfterReaderDisconnects()
    {
        using var scope = TestScope.Create();
        var root = Directory.CreateDirectory(Path.Combine(scope.RootPath, "work")).FullName;
        var configs = new LocalExecutionWorkspaceConfigService(scope.Context);
        var (workspace, binding) = await CreateLocalWorkspaceAsync(root, configs);
        await configs.SaveConfigAsync(binding.BindingId, new("sh", []));
        await using var target = new LocalExecutionTarget(scope.Context, configs, new(scope.Context));
        var context = ToLocalExecutionContext(new(Guid.NewGuid(), null, workspace, binding));
        var other = context with { SessionId = Guid.NewGuid() };
        var owner = CommandJobScope.From(context);
        var ticket = target.ReserveCommand(context, new() { Command =
            "echo start >> launches; printf ready; while [ ! -f release ]; do sleep 0.05; done",
            WorkingDirectory = root, TimeoutSeconds = 20 });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var run = target.CommandJobs.Start(owner, ticket);
        try
        {
            var page = await target.CommandJobs.ReadAsync(owner, ticket, 0, 32, TimeSpan.FromSeconds(10), deadline.Token);
            Assert.Equal("ready", page.Text);
            using var reader = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            var follow = target.CommandJobs.ReadAsync(owner, ticket, page.NextOffset, 32, TimeSpan.FromSeconds(10), reader.Token);
            await reader.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => follow);

            var write = target.WriteFileAsync(new() { Context = other,
                Request = new() { Path = "after.txt", Content = "written", Overwrite = false, ExpectedContentHash = null } }, deadline.Token).AsTask();
            var reads = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => target.ReadFileAsync(new() { Context = other,
                Request = new() { Path = "launches", Offset = null, Limit = null } }, deadline.Token).AsTask()));
            Assert.All(reads, read => Assert.Equal("start", read.Content.TrimEnd()));
            Assert.False(write.IsCompleted);
            Assert.False(File.Exists(Path.Combine(root, "after.txt")));
            Assert.Same(run, target.CommandJobs.Start(owner, ticket));

            await File.WriteAllTextAsync(Path.Combine(root, "release"), "", deadline.Token);
            Assert.Equal(0, (await run.WaitAsync(deadline.Token)).ExitCode);
            var result = await write.WaitAsync(deadline.Token);
            Assert.False(result.IsError, result.Summary);
            Assert.Equal("written", File.ReadAllText(Path.Combine(root, "after.txt")));
            Assert.Equal(["start"], File.ReadAllLines(Path.Combine(root, "launches")));
        }
        finally { await target.CommandJobs.CancelAsync(owner, ticket); }
    }

    [Fact]
    public async Task LocalReservationRevalidatesApprovedConfigurationAtLaunch()
    {
        using var scope = TestScope.Create();
        var root = Directory.CreateDirectory(Path.Combine(scope.RootPath, "work")).FullName;
        var configs = new LocalExecutionWorkspaceConfigService(scope.Context);
        var (workspace, binding) = await CreateLocalWorkspaceAsync(root, configs);
        await using var target = new LocalExecutionTarget(scope.Context, configs, new(scope.Context));
        var context = ToLocalExecutionContext(new(Guid.NewGuid(), null, workspace, binding));
        context = context with { ExpectedConfigurationGeneration = await target.ConfigurationGenerationAsync(context) };
        var ticket = target.ReserveCommand(context, new() { Command = "echo start > launches", WorkingDirectory = root, TimeoutSeconds = 5 });
        await configs.SaveConfigAsync(binding.BindingId, new(null, [root]));
        var work = target.CommandJobs.Start(CommandJobScope.From(context), ticket);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => work);
        Assert.Contains("reapproval", error.Message);
        Assert.Same(work, target.CommandJobs.Start(CommandJobScope.From(context), ticket));
        Assert.False(File.Exists(Path.Combine(root, "launches")));
    }

    [Fact]
    public async Task CancelledOrRetiredReservationCannotLaunch()
    {
        var target = new TargetCommandJobs();
        var owner = new CommandJobScope(Guid.NewGuid(), "workspace", "binding");
        var ticket = target.Reserve(owner, (_, _) => throw new InvalidOperationException("Must never launch."));
        await target.CancelAsync(owner, ticket);
        await target.CancelAsync(owner, ticket);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => target.Start(owner, ticket));
        await target.DisposeAsync();
        await using var replacement = new TargetCommandJobs();
        await Assert.ThrowsAsync<KeyNotFoundException>(() => replacement.Start(owner, ticket));
    }

    [Fact]
    public void BoundedCommandOutputReportsLostOffsetsAndKeepsCompleteUnicodeScalars()
    {
        var output = new CommandOutputWindow(6);
        output.Append("ab😀cd");
        var first = output.Read(0, 3);
        Assert.Equal(new CommandOutputPage(0, 2, 6, "ab"), first);
        Assert.Equal(new CommandOutputPage(2, 4, 6, "😀"), output.Read(first.NextOffset, 2));
        output.Append("efg");
        Assert.Equal(new CommandOutputPage(4, 9, 9, "cdefg"), output.Read(0, 64));
        Assert.Throws<ArgumentOutOfRangeException>(() => output.Read(10, 64));
    }

    private static Sunder.Sdk.Rpc.SunderRpcOffsetDateTime LocalTime(DateTimeOffset value)
        => new(value.ToString("O", System.Globalization.CultureInfo.InvariantCulture));

    private static LocalWorkerModels.AgentExecutionTargetContext ToLocalExecutionContext(
        AgentExecutionTargetContext context)
        => new()
        {
            SessionId = context.SessionId,
            ProfileId = context.ProfileId,
            Workspace = new()
            {
                WorkspaceId = context.Workspace.WorkspaceId,
                DisplayName = context.Workspace.DisplayName,
                Description = context.Workspace.Description,
                CreatedAtUtc = LocalTime(context.Workspace.CreatedAtUtc),
                UpdatedAtUtc = LocalTime(context.Workspace.UpdatedAtUtc),
                Paths = context.Workspace.Paths.Select(path => new LocalWorkerModels.AgentWorkspacePathRecord
                {
                    PathId = path.PathId,
                    WorkspaceId = path.WorkspaceId,
                    HostPath = path.HostPath,
                    IsDefault = path.IsDefault,
                    SortOrder = path.SortOrder,
                    CreatedAtUtc = LocalTime(path.CreatedAtUtc),
                    UpdatedAtUtc = LocalTime(path.UpdatedAtUtc),
                }).ToArray(),
                Documents = context.Workspace.Documents.Select(document => new LocalWorkerModels.AgentWorkspaceDocumentRecord
                {
                    DocumentId = document.DocumentId,
                    WorkspaceId = document.WorkspaceId,
                    FilePath = document.FilePath,
                    SortOrder = document.SortOrder,
                    CreatedAtUtc = LocalTime(document.CreatedAtUtc),
                    UpdatedAtUtc = LocalTime(document.UpdatedAtUtc),
                }).ToArray(),
            },
            Binding = new()
            {
                BindingId = context.Binding.BindingId,
                WorkspaceId = context.Binding.WorkspaceId,
                ExtensionPointId = context.Binding.ExtensionPointId,
                ContributionId = context.Binding.ContributionId,
                Role = context.Binding.Role,
                IsEnabled = context.Binding.IsEnabled,
                SortOrder = context.Binding.SortOrder,
                CreatedAtUtc = LocalTime(context.Binding.CreatedAtUtc),
                UpdatedAtUtc = LocalTime(context.Binding.UpdatedAtUtc),
            },
            AllowOutsideConfiguredScope = context.AllowOutsideConfiguredScope,
            ApprovedResourceReferences = context.ApprovedResourceReferences,
            ApprovedResourceClaims = [],
            ApprovedResourceCapabilities = context.ApprovedResourceCapabilities,
            ResourceOperation = null,
            CapturePostMutationResource = context.CapturePostMutationResource,
            ExpectedConfigurationGeneration = context.ExpectedConfigurationGeneration,
        };
}
