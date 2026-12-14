using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Sunder.App.Services;
using Sunder.Runtime.Client;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.LocalState;
using Sunder.Sdk.Abstractions;

// Agent's App contribution must materialize from a Runtime-produced snapshot.
// The signed App process retains control of admission and retirement.
internal static class NativeAppSnapshotProbe
{
    // The startup hook runs before Main. Establish the shell's authenticated
    // Runtime state before the first tracked load, under the caller's startup
    // deadline. The supervisor still performs its own live checks for admission.
    internal static async Task<ActivePackageDescriptor> ReadReadyPackageAsync(
        IRuntimeStartupClient runtime, AppRuntimeProcessTransport direct, Guid expectedRuntime,
        PackageUiSnapshotDescriptor source, CancellationToken token)
    {
        var elapsed = Stopwatch.StartNew();
        var state = await runtime.GetRuntimePackageSnapshotAsync(token);
        Console.WriteLine($"native-app: Runtime snapshot in {elapsed.ElapsedMilliseconds} ms");
        var policy = await direct.PolicyTransport.NegotiateAsync(token);
        if (expectedRuntime == Guid.Empty || state.RuntimeInstanceId != expectedRuntime || policy.RuntimeInstanceId != expectedRuntime
            || state.BootstrapState != RuntimeBootstrapState.Ready || state.SessionGeneration != source.SessionGeneration)
            throw new InvalidDataException("The native App snapshot does not belong to the ready Runtime generation.");

        var active = state.ActivePackages.Single(item => item.PackageId == source.PackageId);
        var session = state.SessionPackages.Single(item => item.PackageId == source.PackageId);
        if (!active.IsEnabled || active.Version != source.PolicySubject?.Version
            || string.IsNullOrEmpty(source.SourceContentIdentity) || session.SourceContentIdentity != source.SourceContentIdentity)
            throw new InvalidDataException("The native App snapshot does not match the active package build.");
        Console.WriteLine($"native-app: verified generation {state.SessionGeneration} in {elapsed.ElapsedMilliseconds} ms");
        return active;
    }

    internal static async Task RunAsync(string configPath)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = deadline.Token;
        using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(configPath, token));
        var config = document.RootElement;
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        string Read(string name) => config.GetProperty(name).GetString()!;
        var connection = RuntimeConnectionInfoStore.Load(Read("connectionPath")) ?? throw new InvalidDataException("Missing private snapshot connection.");
        using var gateway = new RuntimeClientTransport(() => connection, RuntimeIpcHttpMessageHandlerFactory.Create(connection.IpcEndpoint!));
        using var direct = new AppRuntimeProcessTransport(gateway);
        await using var policy = new AppProcessPolicySupervisor(direct, () => Environment.Exit(79));
        var snapshot = config.GetProperty("snapshot").Deserialize<PackageUiSnapshotDescriptor>(json)!;
        var uninstall = config.TryGetProperty("uninstall", out var action) && action.GetBoolean();
        if (snapshot.PackageId != "younics.ai.agent" || snapshot.SourceKind != (uninstall ? PackageSourceKind.Installed : PackageSourceKind.Dev))
            throw new InvalidDataException("The snapshot must belong to the selected Agent source.");
        var clients = new RuntimeApiClientFactory(gateway);
        using var runtime = clients.CreateClient<IRuntimeStartupClient>();
        var package = await ReadReadyPackageAsync(runtime, direct, config.GetProperty("runtimeInstanceId").GetGuid(), snapshot, token);
        await using (var host = new PackageViewHostService(new AppPackageViewRegistry(), [], [], [], Read("sessionRoot"),
            getRuntimeConnectionInfo: direct.Transport.GetConnectionInfo,
            downloadPackageUiSnapshotAsync: uninstall ? runtime.DownloadPackageUiSnapshotAsync : async (requested, destination, cancellation) =>
            {
                if (requested != snapshot) throw new InvalidDataException("Unexpected App artifact request.");
                await using var source = File.OpenRead(Read("snapshotPath"));
                await source.CopyToAsync(destination, cancellation);
            }, uiDispatcher: new ImmediateDispatcher(), packagePolicy: policy, runtimeStateRootPath: Read("runtimeRoot")))
        {
            await host.ApplyPackageDeltaAsync([package], [snapshot], cancellationToken: token);
            var active = host.FilterEnabledPackages([package]).Single();
            if (host.LoadedPackageCount != 1 || !active.Views.Any(view => view.ViewId == "younics.ai.agent.chat"))
                throw new InvalidDataException("The exported owner artifact did not activate Agent Chat.");
            Console.WriteLine("agent-family-app: materialized-and-activated");
            if (await Console.OpenStandardInput().ReadAsync(new byte[1], token) != 0)
                throw new InvalidDataException("Unexpected App retirement command.");
            if (uninstall)
#if INSTALLED_ACCEPTANCE
                await UninstallActivePackageAsync(clients, runtime, host, package, snapshot.Target.Rid, Read("sessionRoot"), token);
#else
                throw new InvalidOperationException("Uninstall requires the installed acceptance profile.");
#endif
        }
        Console.WriteLine("agent-family-app: retired");
    }

#if INSTALLED_ACCEPTANCE
    private static async Task UninstallActivePackageAsync(RuntimeApiClientFactory clients, IRuntimeStartupClient runtime,
        PackageViewHostService host, ActivePackageDescriptor package, string rid, string root, CancellationToken token)
    {
        await using var queue = new BackgroundTaskQueueService();
        var notifications = new NotificationCenterService(Path.Combine(root, "notifications.json"));
        string? successToast = null;
        notifications.ToastQueued += toast => successToast = toast.Title;
        using var operations = new PackageOperationService(queue, clients, async (stamp, cancellation) =>
        {
            var snapshot = await runtime.GetRuntimePackageSnapshotAsync(cancellation);
            var state = await ShellStartupCoordinator.LoadConsistentPackageUiStateAsync(runtime, snapshot,
                ct => runtime.GetActivePackageUiSnapshotsAsync(rid, ct), stamp.RuntimeInstanceId, cancellationToken: cancellation);
            if (state.Snapshot.SessionGeneration != stamp.SessionGeneration || state.Snapshot.ActivePackages.Count != 0)
                throw new InvalidDataException("Uninstall did not publish the expected empty package generation.");
            await host.ApplyPackageDeltaAsync(state.Snapshot.ActivePackages, state.PackageSources, cancellationToken: cancellation);
        }, notifications, confirmUninstall: (plan, _) => Task.FromResult(
            !plan.RequiresCascadeConsent && plan.ExpectedRemovalPackageIds.SequenceEqual([package.PackageId])
            && plan.DataBehavior == PackageUninstallDataBehavior.Retain));
        var job = await operations.EnqueueUninstallAsync(package.PackageId, package.DisplayName, token)
            ?? throw new InvalidDataException("The removal plan did not match the installed Agent.");
        while (job.IsActive)
        {
            await Task.Delay(25, token);
            job = queue.GetTask(job.TaskId) ?? throw new InvalidDataException("The uninstall operation disappeared.");
        }
        if (job.State != BackgroundTaskState.Completed || host.LoadedPackageCount != 0 || successToast != "Package uninstalled")
            throw new InvalidDataException($"Live Agent uninstall: {job.State}, {job.ErrorMessage ?? job.StatusText}; " +
                $"loaded packages: {host.LoadedPackageCount}; toast: {successToast}.");
        Console.WriteLine("agent-family-app: uninstall-applied");
    }
#endif

    private sealed class ImmediateDispatcher : IUiDispatcher
    {
        public bool CheckAccess() => true;
        public Task InvokeAsync(Action action) { action(); return Task.CompletedTask; }
        public Task InvokeAsync(Func<Task> action) => action();
        public Task<T> InvokeAsync<T>(Func<T> action) => Task.FromResult(action());
        public Task<T> InvokeAsync<T>(Func<Task<T>> action) => action();
    }
}
