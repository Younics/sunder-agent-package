using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Sunder.App.Bridge;
using Sunder.App.Services;
using Sunder.Runtime.Client;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.LocalState;
using Sunder.Sdk.Abstractions;

// Run on the published App's entry thread. Load the exact Browser projection
// through normal supervision, without starting the user's shell or updater.
internal static class NativeBrowserPanelProbe
{
    private const string Browser = "younics.ai.agent.tools.browser";
    private const string Tabs = Browser + ".tabs";

    private sealed class ProbeApplication : Sunder.App.App
    {
        public ProbeApplication() { }
        public override void OnFrameworkInitializationCompleted() { }
    }

    // The probe window already hosts exactly one package panel. All native
    // tabs, document state and permission references still belong to Browser.
    private sealed class ProbeShell : IPackageShellViewService
    {
        public ValueTask<bool> OpenViewPanelAsync(string viewId, IReadOnlyDictionary<string, string?>? parameters = null,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(viewId == Tabs && parameters?.ContainsKey("sessionId") == true && parameters.ContainsKey("tabId"));
        public IReadOnlyList<PackageHotbarView> ListHotbarViews() => [];
        public bool IsViewInHotbar(string viewId) => false;
        public ValueTask<bool> AddViewToDefaultHotbarAsync(string viewId, bool openPanel, IReadOnlyDictionary<string, string?>? parameters, CancellationToken token)
            => throw new NotSupportedException();
        public ValueTask<bool> AddViewToHotbarAsync(string viewId, PackageViewPlacement placement, int? index, bool openPanel,
            IReadOnlyDictionary<string, string?>? parameters, CancellationToken token) => throw new NotSupportedException();
        public ValueTask<bool> RemoveViewFromHotbarAsync(string viewId, CancellationToken token) => throw new NotSupportedException();
        public ValueTask<bool> CloseViewPanelAsync(string viewId, CancellationToken token) => throw new NotSupportedException();
    }

    internal static int Start(string config) => AppBuilder.Configure<ProbeApplication>().UsePlatformDetect().AfterSetup(builder =>
    {
        var desktop = (IClassicDesktopStyleApplicationLifetime)builder.Instance!.ApplicationLifetime!;
        desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        desktop.Startup += (_, _) => Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                await RunAsync(config, desktop).WaitAsync(TimeSpan.FromSeconds(120));
                Console.WriteLine("browser-panel: owner-stream; native-document; hand-back; reattached; screenshot; page-keys; retired");
                desktop.Shutdown(0);
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                foreach (var entry in AppSessionLog.Snapshot()) Console.Error.WriteLine(entry.Message + Environment.NewLine + entry.ExceptionText);
                desktop.Shutdown(1);
            }
        });
    }).StartWithClassicDesktopLifetime([]);

    private static async Task RunAsync(string path, IClassicDesktopStyleApplicationLifetime desktop)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = deadline.Token;
        using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(path, token));
        var config = document.RootElement;
        string Read(string name) => config.GetProperty(name).GetString()!;
        var snapshot = config.GetProperty("snapshot").Deserialize<PackageUiSnapshotDescriptor>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Require(snapshot.PackageId == Browser, "The native probe requires the selected Browser package.");
        var connection = RuntimeConnectionInfoStore.Load(Read("connectionPath")) ?? throw new InvalidDataException("Missing Browser connection.");
        using var gateway = new RuntimeClientTransport(() => connection, RuntimeIpcHttpMessageHandlerFactory.Create(connection.IpcEndpoint!));
        using var direct = new AppRuntimeProcessTransport(gateway);
        await using var policy = new AppProcessPolicySupervisor(direct, () => Environment.Exit(79));
        using var runtime = new RuntimeApiClientFactory(gateway).CreateClient<IRuntimeStartupClient>();
        var active = await NativeAppSnapshotProbe.ReadReadyPackageAsync(runtime, direct, config.GetProperty("runtimeInstanceId").GetGuid(), snapshot, token);
        var host = new PackageViewHostService(new AppPackageViewRegistry(), [], [], [], Read("sessionRoot"),
            shellViewService: new ProbeShell(),
            getRuntimeConnectionInfo: direct.Transport.GetConnectionInfo, downloadPackageUiSnapshotAsync: runtime.DownloadPackageUiSnapshotAsync,
            packagePolicy: policy, runtimeStateRootPath: Read("runtimeRoot"));
        await using (host)
        {
            await host.ApplyPackageDeltaAsync([active], [snapshot], cancellationToken: token);
            var view = host.GetOrCreateView(Tabs) ?? throw new InvalidDataException("The Browser panel was unavailable.");
            var window = new Window { Content = view, Width = 720, Height = 520 };
            desktop.MainWindow = window;
            window.Show();
            try
            {
                await ExerciseAsync(host, view, window, token);
                var original = ShownTab(view);
                Console.WriteLine("browser-panel: ready for Agent");
                while (!File.Exists(path + ".done")) await Task.Delay(25, token);
                Require(ShownTab(view) == original && !original.IsAutomating, "The Agent changed or closed the user's tab.");
            }
            finally { window.Content = null; window.Close(); }
        }
        Require(host.BrowserSessionCount == 0 && host.RetirementFailureCount == 0, "Browser retirement left a live native profile or failed cleanup.");
    }

    private static async Task<TcpClient> AcceptRequestAsync(TcpListener server, CancellationToken token)
    {
        // A browser can open a spare connection before sending the navigation
        // on another socket. Only ignore connections that sent no request bytes.
        var firstByte = new byte[1];
        while (true)
        {
            var client = await server.AcceptTcpClientAsync(token);
            try
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
                idle.CancelAfter(TimeSpan.FromSeconds(2));
                if (await client.Client.ReceiveAsync(firstByte, SocketFlags.Peek, idle.Token) != 0)
                    return client;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            catch (SocketException error) when (error.SocketErrorCode == SocketError.ConnectionReset) { }
            catch { client.Dispose(); throw; }
            client.Dispose();
        }
    }

    private static async Task ExerciseAsync(PackageViewHostService host, Control view, Window window, CancellationToken token)
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var endpoint = (IPEndPoint)server.LocalEndpoint;
        var url = $"http://127.0.0.1:{endpoint.Port}/shared";
        // Exercise an unused preconnection even when the engine opens only one socket.
        using (var spare = new TcpClient()) await spare.ConnectAsync(endpoint, token);
        // A Chat link goes through open-link -> Worker watch -> App automation
        // -> complete. Hold the HTTP response until we observe input ownership.
        await host.NotifyViewNavigatedAsync(Tabs, new Dictionary<string, string?> { ["openUrl"] = url }, token);
        using var client = await AcceptRequestAsync(server, token);
        var stream = client.GetStream();
        using var reader = new StreamReader(stream);
        Require(await reader.ReadLineAsync(token) is "GET /shared HTTP/1.1" or "GET /shared HTTP/1.0", "Expected a Browser GET for /shared.");
        while ((await reader.ReadLineAsync(token) ?? throw new EndOfStreamException("Incomplete Browser request.")).Length != 0) { }
        var tab = ShownTab(view);
        var slot = view.FindControl<Border>("NativePage")!;
        var address = view.FindControl<TextBox>("Address")!;
        Require(tab.IsAutomating && address.IsReadOnly && slot.Child == tab.View, "The open request did not own the visible tab.");
        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nConnection: close\r\n\r\n<!doctype html><title>Shared</title><link rel='icon' href='data:,'><button onclick='this.textContent = \"done\"'>ready</button>"u8.ToArray(), token);
        client.Client.Shutdown(SocketShutdown.Send);
        while (tab.IsAutomating || address.IsReadOnly) await Task.Delay(25, token);
        Require(tab.Address?.AbsoluteUri == url && address.Text == url, "Browser handed back a different document.");
        var revision = tab.DocumentRevision;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = tab.AutomateAsync(async (owner, stop) =>
        {
            Require(await owner.EvaluateAsync(revision, "(document.querySelector('button').click(),document.querySelector('button').textContent)") == "\"done\"",
                "The native document did not receive the click.");
            entered.SetResult();
            try { await Task.Delay(Timeout.Infinite, stop); }
            finally { await release.Task; }
            return true;
        }, token);
        try
        {
            if (await Task.WhenAny(entered.Task, operation).WaitAsync(token) == operation) await operation;
            var handBack = tab.TakeBackControlAsync();
            Require(!handBack.IsCompleted && tab.IsAutomating && address.IsReadOnly, "Browser released input before accepted work settled.");
            release.SetResult();
            await handBack.WaitAsync(token);
            try { await operation; throw new InvalidDataException("Revoked automation returned success."); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        }
        finally { release.TrySetResult(); }
        Require(!tab.IsAutomating && !address.IsReadOnly, "Browser did not restore user navigation.");
        window.Content = null;
        window.UpdateLayout();
        Require(slot.Child is null, "The native tab remained on the detached panel.");
        window.Content = view;
        window.UpdateLayout();
        await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Loaded);
        Require(ShownTab(view) == tab && slot.Child == tab.View && await tab.AutomateAsync(
            (owner, _) => owner.EvaluateAsync(revision, "document.querySelector('button').textContent"), token) == "\"done\"",
            "Reattaching the Browser replaced the live document.");
    }

    private static IAppNativeBrowserTabV1 ShownTab(Control view)
    {
        // Observe the real tab without adding test APIs to the package or
        // granting another caller access to its owner-only service.
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var page = view.GetType().GetField("_shown", flags)?.GetValue(view);
        var adapter = page?.GetType().GetProperty("Native", flags)?.GetValue(page);
        return adapter?.GetType().GetProperty("Inner", flags)?.GetValue(adapter) as IAppNativeBrowserTabV1
            ?? throw new InvalidDataException("The Browser did not expose its visible native tab to the probe.");
    }

    private static void Require(bool condition, string message) { if (!condition) throw new InvalidDataException(message); }
}
