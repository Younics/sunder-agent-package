extern alias SkillsApp;
extern alias SkillsWorker;

using System.Runtime.InteropServices;
using System.Text.Json;
using SkillsWorker::Sunder.Package.Agent.Skills.Runtime;
using SkillsWorker::Sunder.Package.Agent.Skills.Services;
using Sunder.Package.Agent.Tests;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Services;
using Xunit;

namespace Sunder.Package.Agent.Skills.Tests;

using SkillAppRuntimeGateway = SkillsApp::Sunder.Package.Agent.Skills.Runtime.SkillAppRuntimeGateway;
using ISkillsManagementService = SkillsApp::Sunder.Generated.Packages.Younics_Ai_Agent_Skills_Services.ISkillsManagementService;

public sealed class SkillsWorkerTopologyTests
{
    [Fact]
    public void Store_DoesNotTouchDurableStorageUntilActivation()
    {
        var root = CreateTemporaryRoot();
        try
        {
            var store = new SkillStore(new SkillRuntimeTransferTests.TestContext(root, NullFileStore.Instance));

            Assert.False(Directory.Exists(store.SkillsRootPath));

            store.Activate();
            store.Activate();

            Assert.True(Directory.Exists(store.SkillsRootPath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void AppGateway_DisposeIsIdempotent()
    {
        var root = CreateTemporaryRoot();
        var gateway = new SkillAppRuntimeGateway(
            new NullOwnerClient(),
            new SkillRuntimeTransferTests.TestContext(root, NullFileStore.Instance));

        try
        {
            gateway.Dispose();
            gateway.Dispose();
        }
        finally
        {
            gateway.Dispose();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task InitialListWaitsForSubscriptionAndOnlySubsequentChangesInvalidateIt()
    {
        var root = CreateTemporaryRoot();
        try
        {
            var client = new DelayedOwnerClient();
            await using var gateway = new SkillAppRuntimeGateway(
                client, new SkillRuntimeTransferTests.TestContext(root, NullFileStore.Instance));
            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            gateway.SkillsChanged += () => changed.TrySetResult();
            var read = gateway.ListAsync();
            Assert.Equal(0, client.Queries);
            using var stop = new CancellationTokenSource();
            var cancelled = gateway.ListAsync(stop.Token);
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);

            client.Subscribed.SetResult();
            Assert.Empty(await read.WaitAsync(TimeSpan.FromSeconds(3)));
            await client.WaitingForChange.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(1, client.Queries);
            Assert.True(gateway.IsOwnerStreamAvailable);
            Assert.False(changed.Task.IsCompleted);
            client.Changed.SetResult();
            await changed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateSubscriptionRefreshesTheListReadWhileObservationWasUnavailable(bool failFirstAttempt)
    {
        var root = CreateTemporaryRoot();
        try
        {
            var client = new DelayedOwnerClient(failFirstAttempt);
            await using var gateway = new SkillAppRuntimeGateway(
                client, new SkillRuntimeTransferTests.TestContext(root, NullFileStore.Instance));
            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            gateway.SkillsChanged += () => changed.TrySetResult();
            var read = gateway.ListAsync();
            // Startup yields off the dispatcher. A failed first subscription
            // must still release the read before the two-second replay timeout.
            if (failFirstAttempt)
            {
                await client.Failed.Task.WaitAsync(TimeSpan.FromSeconds(3));
                await read.WaitAsync(TimeSpan.FromSeconds(1));
            }
            Assert.Empty(await read.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(gateway.IsOwnerStreamAvailable);
            Assert.Equal(1, client.Queries);
            client.Subscribed.SetResult();
            await changed.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(gateway.IsOwnerStreamAvailable);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RetirementReleasesInitialReadersWithoutDispatchingQueries()
    {
        var root = CreateTemporaryRoot();
        try
        {
            var client = new DelayedOwnerClient();
            await using var gateway = new SkillAppRuntimeGateway(
                client, new SkillRuntimeTransferTests.TestContext(root, NullFileStore.Instance));
            var read = gateway.ListAsync();
            await gateway.DisposeAsync();
            await Assert.ThrowsAsync<ObjectDisposedException>(() => read);
            Assert.Equal(0, client.Queries);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task AppGateway_RetiredOwnerReconnectsAndShutsDownObservation()
    {
        var root = CreateTemporaryRoot();
        var client = new ReconnectingOwnerClient();
        var gateway = new SkillAppRuntimeGateway(
            client,
            new SkillRuntimeTransferTests.TestContext(root, NullFileStore.Instance));
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.SkillsChanged += () => changed.TrySetResult();
        try
        {
            using var activation = new CancellationTokenSource();
            gateway.Start(activation.Token);
            Assert.Equal(0, client.SubscriptionCount);
            await gateway.ObserveAsync(CancellationToken.None);
            await client.SecondSubscriptionStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await changed.Task.WaitAsync(TimeSpan.FromSeconds(3));

            Assert.True(gateway.IsOwnerStreamAvailable);
            Assert.Equal(2, client.SubscriptionCount);

            activation.Cancel();
            await gateway.ObservationTask.WaitAsync(TimeSpan.FromSeconds(3));
            await gateway.DisposeAsync();
            Assert.True(gateway.ObservationTask.IsCompletedSuccessfully);
            Assert.False(gateway.IsOwnerStreamAvailable);
        }
        finally
        {
            gateway.Dispose();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ChangeStream_EstablishesSubscriptionBeforeInitialSignal()
    {
        var root = CreateTemporaryRoot();
        try
        {
            var context = new SkillRuntimeTransferTests.TestContext(root, NullFileStore.Instance);
            var store = new SkillStore(context);
            var handler = new SkillRuntimeHandler(
                store,
                new SkillImportService(store, new SkillRuntimeTransferTests.UnusedGitHubClient(), context),
                context);
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await using var enumerator = handler.ChangesAsync(cancellation.Token)
                .GetAsyncEnumerator(cancellation.Token);

            Assert.True(await enumerator.MoveNextAsync());
            store.NotifySkillsImported();
            Assert.True(await enumerator.MoveNextAsync());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    [Trait("Lane", "PackageCompatibility")]
    public void ComposedManifest_ContainsExactRidAppWorkerAndOwnerProvider()
    {
        var composedRoot = ComposedOutputRoot();
        var manifestPath = Path.Combine(composedRoot, "manifest", "sunder-package.json");
        Assert.True(File.Exists(manifestPath), $"Composed manifest was not found: {manifestPath}");
        using var document = JsonDocument.Parse(File.ReadAllBytes(manifestPath));
        var root = document.RootElement;
        var targets = AgentPackageRepositoryInventory.NativeTargets(root);
        var app = Assert.Single(targets, static target => target.GetProperty("role").GetString() == "app");
        var worker = Assert.Single(targets, static target => target.GetProperty("role").GetString() == "runtime");

        Assert.Equal(RuntimeInformation.RuntimeIdentifier, app.GetProperty("rid").GetString());
        Assert.Equal("avalonia", app.GetProperty("kind").GetString());
        Assert.Equal("lib/Sunder.Package.Agent.Skills.App.dll", app.GetProperty("entryPoint").GetString());
        Assert.Equal(RuntimeInformation.RuntimeIdentifier, worker.GetProperty("rid").GetString());
        Assert.Equal("worker", worker.GetProperty("kind").GetString());
        Assert.Contains(
            "worker-protocol.v2",
            worker.GetProperty("requiredHostCapabilities").EnumerateArray()
                .Select(static capability => capability.GetString()));
        Assert.DoesNotContain(
            "theming.v1",
            worker.GetProperty("requiredHostCapabilities").EnumerateArray()
                .Select(static capability => capability.GetString()));

        Assert.Equal(
            ["skills.management", "skills.prompt.context", "skills.selectable.capabilities", "skills.stack", "skills.tools"],
            root.GetProperty("provides").EnumerateArray()
                .Select(static provider => provider.GetProperty("providerId").GetString()));
        var owner = Assert.Single(root.GetProperty("provides").EnumerateArray(), static provider =>
            provider.GetProperty("providerId").GetString() == "skills.management");
        Assert.Equal("owner", owner.GetProperty("audience").GetString());
        Assert.Equal("younics.ai.agent.skills.owner", owner.GetProperty("contractId").GetString());
        var appImport = Assert.Single(root.GetProperty("usesContracts").EnumerateArray(), static contract =>
            contract.GetProperty("role").GetString() == "app");
        Assert.Equal("younics.ai.agent.skills.owner", appImport.GetProperty("contractId").GetString());

        var runtimeRoot = Path.Combine(composedRoot, "payload", "runtime");
        var workerRoot = Path.Combine(runtimeRoot, RuntimeInformation.RuntimeIdentifier, "lib");
        Assert.True(File.Exists(Path.Combine(
            workerRoot,
            "Sunder.Package.Agent.Skills.dll")));
        Assert.DoesNotContain(
            Directory.EnumerateFiles(runtimeRoot, "*", SearchOption.AllDirectories).Select(Path.GetFileName),
            static fileName => fileName?.StartsWith("Avalonia", StringComparison.OrdinalIgnoreCase) == true);
    }

    private static string ComposedOutputRoot()
    {
        var output = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(
            Path.DirectorySeparatorChar,
            Path.AltDirectorySeparatorChar));
        var configuration = output.Parent?.Name ?? "Debug";
        return Path.Combine(
            AgentPackageRepositoryInventory.RepositoryRoot.FullName,
            "src",
            "Sunder.Package.Agent.Skills",
            "bin",
            configuration,
            output.Name,
            "sunder-dev");
    }

    private static string CreateTemporaryRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "sunder-skills-worker-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private class NullOwnerClient : ISkillsManagementService
    {
        public virtual ValueTask<SunderContent> QueryAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromException<SunderContent>(new InvalidOperationException("Runtime is unavailable."));
        public ValueTask<SunderContent> PreviewGitHubAsync(string url, CancellationToken cancellationToken = default)
            => ValueTask.FromException<SunderContent>(new InvalidOperationException("Runtime is unavailable."));
        public ValueTask<SunderContent> PreviewCommonAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromException<SunderContent>(new InvalidOperationException("Runtime is unavailable."));
        public ValueTask<SunderContent> PreviewTransferAsync(string transferId, CancellationToken cancellationToken = default)
            => ValueTask.FromException<SunderContent>(new InvalidOperationException("Runtime is unavailable."));
        public ValueTask<SunderContent> PreviewFileAsync(SunderContent file, CancellationToken cancellationToken = default)
            => QueryAsync(cancellationToken);
        public ValueTask<SunderContent> ApplyImportAsync(Guid id, IReadOnlyList<int> indexes, CancellationToken cancellationToken = default)
            => QueryAsync(cancellationToken);
        public ValueTask DiscardImportAsync(Guid id, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;
        public ValueTask DeleteAsync(string skillId, CancellationToken cancellationToken = default)
            => ValueTask.FromException(new InvalidOperationException("Runtime is unavailable."));
        public virtual async IAsyncEnumerable<long> ChangesAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            yield break;
        }
    }

    private sealed class DelayedOwnerClient(bool failFirstAttempt = false) : NullOwnerClient
    {
        internal TaskCompletionSource Failed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Subscribed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource WaitingForChange { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Changed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Queries { get; private set; }

        public override ValueTask<SunderContent> QueryAsync(CancellationToken cancellationToken = default)
        {
            ++Queries;
            return ValueTask.FromResult(SkillProjectionContent.Create(new([], [])));
        }

        public override async IAsyncEnumerable<long> ChangesAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (failFirstAttempt)
            {
                failFirstAttempt = false;
                Failed.SetResult();
                throw new IOException("Injected initial subscription failure.");
            }
            await Subscribed.Task.WaitAsync(cancellationToken);
            yield return 0;
            WaitingForChange.SetResult();
            await Changed.Task.WaitAsync(cancellationToken);
            yield return 1;
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    private sealed class ReconnectingOwnerClient : NullOwnerClient
    {
        private int _subscriptionCount;

        internal int SubscriptionCount => Volatile.Read(ref _subscriptionCount);
        internal TaskCompletionSource SecondSubscriptionStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async IAsyncEnumerable<long> ChangesAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var subscription = Interlocked.Increment(ref _subscriptionCount);
            yield return subscription;
            if (subscription == 1)
            {
                throw new IOException("Injected owner retirement.");
            }

            SecondSubscriptionStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    private sealed class NullFileStore : IPackageFileStore
    {
        internal static NullFileStore Instance { get; } = new();

        public Task<byte[]?> ReadAsync(string relativePath, CancellationToken cancellationToken = default)
            => Task.FromResult<byte[]?>(null);

        public Task WriteAsync(
            string relativePath,
            ReadOnlyMemory<byte> contents,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteAsync(string relativePath, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }
}
