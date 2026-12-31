using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;

namespace Sunder.Package.Agent.Shared.PackageViews;

[Sunder.Sdk.Packaging.SunderPackageCodeRole(Sunder.Sdk.Packaging.SunderPackageCodeRole.App)]
internal static partial class ViewPolling
{
    internal static Task WaitAsync(TaskCompletionSource refresh, TimeSpan interval, CancellationToken token)
        => WaitAsync(refresh, interval, token, OperatingSystem.IsBrowser() ? RequestFrame : null);

    internal static async Task WaitAsync(TaskCompletionSource refresh, TimeSpan interval, CancellationToken token,
        Action<Action<double>>? requestFrame)
    {
        await Task.WhenAny(refresh.Task, Task.Delay(interval, token));
        token.ThrowIfCancellationRequested();
        if (refresh.Task.IsCompleted || requestFrame is null) return;

        // A parked iframe stays attached and Avalonia may still tick. Wait for
        // the frame's own paint cycle, unless explicitly refreshed or retired.
        // A late callback can only signal this iteration's completion source.
        requestFrame(_ => refresh.TrySetResult());
        await refresh.Task.WaitAsync(token);
    }

    [SupportedOSPlatform("browser")]
    private static void RequestFrame(Action<double> callback) => RequestAnimationFrame(callback);

    [JSImport("globalThis.requestAnimationFrame")]
    static partial void RequestAnimationFrame([JSMarshalAs<JSType.Function<JSType.Number>>] Action<double> callback);
}
