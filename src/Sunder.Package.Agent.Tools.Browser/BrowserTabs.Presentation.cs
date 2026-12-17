using System.Security.Cryptography;
using PuppeteerSharp;
using Sunder.Sdk.Services;

namespace Sunder.Package.Agent.Tools.Browser;

public sealed partial class BrowserTabs
{
    private readonly object _panelGate = new();
    private BrowserPanelRequest? _panel;
    private TaskCompletionSource _panelRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void RequestPanel(BrowserTab tab)
    {
        lock (_panelGate)
        {
            if (!tab.IsOpen) return;
            _panel = new(Guid.NewGuid(), tab.SessionId, tab.Id);
            _panelRequested.TrySetResult();
            _panelRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    private void ForgetPanel(BrowserTab tab)
    {
        lock (_panelGate)
        {
            tab.Retire();
            if (_panel?.TabId == tab.Id) _panel = null;
        }
    }

    internal async Task<BrowserPanelRequest?> WaitForPanelAsync(Guid? after, CancellationToken token)
    {
        Task changed;
        lock (_panelGate)
        {
            if (_panel is not null && _panel.RequestId != after) return _panel;
            changed = _panelRequested.Task;
        }
        try { await changed.WaitAsync(TimeSpan.FromSeconds(8), token); }
        catch (TimeoutException) { return null; }
        lock (_panelGate) return _panel;
    }

    internal async Task<IReadOnlyList<BrowserViewTab>> ListViewTabsAsync(CancellationToken token)
    {
        await _registry.WaitAsync(token);
        try { return _tabs.Values.Where(tab => tab.IsOpen).Select(tab => tab.ViewTab()).ToArray(); }
        finally { _registry.Release(); }
    }

    private async Task<BrowserTab> LockViewTabAsync(BrowserViewTarget target, CancellationToken token)
    {
        BrowserTab tab;
        await _registry.WaitAsync(token);
        try { tab = Find(target.SessionId, target.TabId); }
        finally { _registry.Release(); }
        await tab.Actions.WaitAsync(token);
        return tab;
    }

    internal async Task<SunderContent?> ReadFrameAsync(BrowserViewTarget target, string? previousHash, CancellationToken token)
    {
        var tab = await LockViewTabAsync(target, token);
        try
        {
            // A detailed 2048px canvas can exceed the panel budget. Keep the
            // exact viewport for input coordinates and reduce JPEG quality once.
            var jpeg = await CaptureAsync(75);
            if (jpeg.Length > BrowserViewTarget.MaximumFrameBytes) jpeg = await CaptureAsync(40);
            if (jpeg.Length > BrowserViewTarget.MaximumFrameBytes)
                throw new BrowserTabUnavailableException("The browser viewport is too large.");
            if (previousHash is not null && Convert.ToHexStringLower(SHA256.HashData(jpeg)) == previousHash) return null;
            return SunderContent.FromBytes(jpeg, "image/jpeg", "viewport.jpg");
        }
        finally { tab.Actions.Release(); }

        async Task<byte[]> CaptureAsync(int quality)
        {
            token.ThrowIfCancellationRequested();
            tab.RequireViewTarget(target);
            var jpeg = await tab.Page.ScreenshotDataAsync(new() { Type = ScreenshotType.Jpeg, Quality = quality });
            token.ThrowIfCancellationRequested();
            tab.RequireViewTarget(target);
            return jpeg;
        }
    }

    internal async Task SendViewInputAsync(BrowserViewInput input, CancellationToken token)
    {
        var target = input.Target;
        var tab = await LockViewTabAsync(target, token);
        try
        {
            token.ThrowIfCancellationRequested();
            // A user can always close an owned tab, including a failed navigation
            // with no displayable page. Other input addresses the displayed frame.
            if (input.Action == "close")
            {
                await CloseTabAsync(tab, remember: true);
                return;
            }
            tab.RequireViewTarget(target);
            switch (input.Action)
            {
                case "fit-panel" when input.X is >= 200 and <= 2048 && input.Y is >= 200 and <= 2048:
                    await tab.FitPanelAsync(input.X, input.Y);
                    break;
                case "click" or "scroll" when input.X >= 0 && input.X < target.Width && input.Y >= 0 && input.Y < target.Height:
                    if (input.Action == "click") await tab.Page.Mouse.ClickAsync(input.X, input.Y);
                    else
                    {
                        await tab.Page.Mouse.MoveAsync(input.X, input.Y);
                        tab.RequireViewTarget(target);
                        await tab.Page.Mouse.WheelAsync(Math.Clamp(input.DeltaX, -2000, 2000), Math.Clamp(input.DeltaY, -2000, 2000));
                    }
                    break;
                case "text" when input.Value is { Length: > 0 and <= 8192 }:
                    await tab.Page.Keyboard.SendCharacterAsync(input.Value);
                    break;
                case "key" when input.Value is "Enter" or "Backspace" or "Delete" or "Tab" or "Escape"
                    or "ArrowLeft" or "ArrowRight" or "ArrowUp" or "ArrowDown" or "Home" or "End" or "PageUp" or "PageDown":
                    await tab.Page.Keyboard.PressAsync(input.Value);
                    break;
                case "back" or "forward" or "reload" or "navigate":
                    var command = new BrowserCommand(input.Action, target.TabId, Url: input.Value);
                    try { command.Validate(); }
                    catch (ArgumentException error) { throw new BrowserTabUnavailableException(error.Message); }
                    await tab.ApplyAsync(command, target.Document, token);
                    break;
                default: throw new BrowserTabUnavailableException("Unsupported browser view input.");
            }
        }
        finally { tab.Actions.Release(); }
    }
}
