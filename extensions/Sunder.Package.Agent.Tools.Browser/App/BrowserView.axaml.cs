using System.Security.Cryptography;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Sunder.Generated.Packages.Younics_Ai_Agent_Tools_Browser_Services;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Packaging;
using Sunder.Sdk.Rpc;

namespace Sunder.Package.Agent.Tools.Browser;

[SunderPackageView(ViewId, "Browser", DefaultPlacement = PackageViewPlacement.Middle)]
public sealed partial class BrowserView : UserControl, IPackageViewNavigationTarget, IDisposable
{
    public const string ViewId = "younics.ai.agent.tools.browser";
    private readonly IBrowserSurfaceService? _surface;
    private readonly SemaphoreSlim _inputGate = new(1);
    private CancellationTokenSource? _visible;
    private IReadOnlyList<BrowserViewTab> _tabs = [];
    private (Guid SessionId, Guid TabId)? _selection;
    private BrowserViewTarget? _frame;
    private string? _frameHash;
    private bool _updatingPicker;
    private bool _disposed;
    private int _queuedInputs;

    public BrowserView() => InitializeComponent();

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    internal BrowserView(IBrowserSurfaceService surface) : this() => _surface = surface;

    public ValueTask OnNavigatedToAsync(PackageViewNavigationContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Guid.TryParse(context.Parameters.GetValueOrDefault("sessionId"), out var session)
            && Guid.TryParse(context.Parameters.GetValueOrDefault("tabId"), out var tab))
            Choose((session, tab));
        return ValueTask.CompletedTask;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_disposed || _visible is not null || _surface is null) return;
        _visible = new();
        _ = DisplayAsync(_visible);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        StopDisplaying();
        base.OnDetachedFromVisualTree(e);
    }

    private void StopDisplaying()
    {
        var previous = _visible;
        _visible = null;
        previous?.Cancel();
        ClearFrame();
    }

    private async Task DisplayAsync(CancellationTokenSource visible)
    {
        var token = visible.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var delay = 500;
                if (IsEffectivelyVisible)
                {
                    try
                    {
                        var tabs = await _surface!.ListTabsAsync(token);
                        token.ThrowIfCancellationRequested();
                        UpdatePicker(tabs);
                        if (CurrentTab() is { } tab)
                        {
                            await DisplayFrameAsync(tab.Target, token);
                            delay = 120;
                        }
                    }
                    catch (Exception error) when (!token.IsCancellationRequested && IsSurfaceFailure(error))
                    {
                        ClearFrame();
                        EmptyMessage.Text = "Waiting for the browser tab…";
                    }
                }
                await Task.Delay(delay, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (SunderRpcException) when (token.IsCancellationRequested) { }
        finally { visible.Dispose(); }
    }

    private async Task DisplayFrameAsync(BrowserViewTarget target, CancellationToken token)
    {
        if (_frame != target) ClearFrame();
        await using var frame = await _surface!.ReadFrameAsync(target, _frameHash, token);
        if (frame is null) return;
        if (frame.MediaType != "image/jpeg" || frame.Length is not { } length || length is <= 0 or > 2 * 1024 * 1024)
            throw new InvalidDataException("Invalid browser frame.");
        await using var stream = await frame.OpenReadAsync(token);
        var data = new byte[(int)length];
        await stream.ReadExactlyAsync(data, token);
        if (await stream.ReadAsync(new byte[1], token) != 0 || Convert.ToHexStringLower(SHA256.HashData(data)) != frame.Sha256)
            throw new InvalidDataException("Incomplete browser frame.");
        token.ThrowIfCancellationRequested();
        if (CurrentTab()?.Target != target) return;
        using var encoded = new MemoryStream(data, writable: false);
        var bitmap = new Bitmap(encoded);
        var old = ViewportImage.Source as Bitmap;
        ViewportImage.Source = bitmap;
        old?.Dispose();
        _frame = target;
        _frameHash = frame.Sha256;
        EmptyMessage.IsVisible = false;
    }

    private void ClearFrame()
    {
        _frame = null;
        _frameHash = null;
        var old = ViewportImage.Source as Bitmap;
        ViewportImage.Source = null;
        old?.Dispose();
        EmptyMessage.IsVisible = true;
    }

    private BrowserViewTab? CurrentTab() => _tabs.FirstOrDefault(tab => (tab.Target.SessionId, tab.Target.TabId) == _selection);

    private void UpdatePicker(IReadOnlyList<BrowserViewTab> tabs)
    {
        var previous = CurrentTab();
        var changed = !_tabs.SequenceEqual(tabs);
        _tabs = tabs;
        if (_selection is null && tabs.FirstOrDefault() is { } first) _selection = (first.Target.SessionId, first.Target.TabId);
        var selected = CurrentTab();
        _updatingPicker = true;
        try
        {
            if (changed)
                TabPicker.ItemsSource = tabs.Select(tab => $"{tab.Address}  ·  {tab.Target.TabId.ToString("N")[..8]}").ToArray();
            TabPicker.SelectedIndex = selected is null ? -1 : Enumerable.Range(0, tabs.Count).First(i => tabs[i] == selected);
        }
        finally { _updatingPicker = false; }
        if (selected?.Target != _frame && _frame is not null) ClearFrame();
        if (previous?.Target.TabId != selected?.Target.TabId || previous?.Address != selected?.Address && !Address.IsFocused)
            Address.Text = selected?.Address;
        Address.IsReadOnly = selected is not { IsPreview: false };
        GoButton.IsEnabled = !Address.IsReadOnly;
        EmptyMessage.Text = selected is not null ? "Loading tab…" : tabs.Count == 0
            ? "Open a page or preview from an Agent session to see its tab here." : "Choose an open browser tab.";
    }

    private void Choose((Guid SessionId, Guid TabId) selection)
    {
        if (_selection == selection) return;
        _selection = selection;
        ClearFrame();
        Address.Text = CurrentTab()?.Address;
        Status.Text = null;
    }

    private void OnTabChanged(object? sender, SelectionChangedEventArgs args)
    {
        var index = TabPicker.SelectedIndex;
        if (!_updatingPicker && index >= 0 && index < _tabs.Count)
            Choose((_tabs[index].Target.SessionId, _tabs[index].Target.TabId));
    }

    // Input coordinates are relative to the fitted page, not its letterbox or the desktop.
    private bool PagePoint(Point point, out int x, out int y)
    {
        x = y = 0;
        if (_frame is not { } frame) return false;
        var bounds = ViewportHost.Bounds;
        var scale = Math.Min(bounds.Width / frame.Width, bounds.Height / frame.Height);
        if (scale <= 0) return false;
        x = (int)Math.Floor((point.X - (bounds.Width - frame.Width * scale) / 2) / scale);
        y = (int)Math.Floor((point.Y - (bounds.Height - frame.Height * scale) / 2) / scale);
        return x >= 0 && y >= 0 && x < frame.Width && y < frame.Height;
    }

    private void OnPagePressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(ViewportHost).Properties.IsLeftButtonPressed
            || !PagePoint(e.GetPosition(ViewportHost), out var x, out var y)) return;
        ViewportHost.Focus();
        e.Handled = true;
        Submit("click", x: x, y: y);
    }

    private void OnPageWheel(object? sender, PointerWheelEventArgs e)
    {
        if (!PagePoint(e.GetPosition(ViewportHost), out var x, out var y)) return;
        e.Handled = true;
        Submit("scroll", x: x, y: y, dx: (int)(-e.Delta.X * 100), dy: (int)(-e.Delta.Y * 100));
    }

    private void OnPageText(object? sender, TextInputEventArgs e)
    {
        if (e.Text is not { Length: > 0 } text) return;
        e.Handled = true;
        Submit("text", text);
    }

    private void OnPageKey(object? sender, KeyEventArgs e)
    {
        var key = e.Key switch
        {
            Key.Left or Key.Right or Key.Up or Key.Down => "Arrow" + e.Key,
            Key.Back => "Backspace",
            Key.Enter or Key.Delete or Key.Tab or Key.Escape or Key.Home or Key.End or Key.PageUp or Key.PageDown => e.Key.ToString(),
            _ => null,
        };
        if (key is null || e.KeyModifiers != KeyModifiers.None) return;
        e.Handled = true;
        Submit("key", key);
    }

    private void OnBack(object? sender, RoutedEventArgs e) => Submit("back");
    private void OnForward(object? sender, RoutedEventArgs e) => Submit("forward");
    private void OnReload(object? sender, RoutedEventArgs e) => Submit("reload");
    private void OnClose(object? sender, RoutedEventArgs e) => Submit("close");
    private void OnGo(object? sender, RoutedEventArgs e) => Submit("navigate", Address.Text);
    private void OnAddressKey(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Address.IsReadOnly) return;
        e.Handled = true;
        Submit("navigate", Address.Text);
    }

    private void Submit(string action, string? value = null, int x = 0, int y = 0, int dx = 0, int dy = 0)
    {
        var target = action == "close" ? CurrentTab()?.Target : _frame;
        if (_visible is not { } visible || target is null || _surface is null) return;
        if (_queuedInputs >= 32) { Status.Text = "Browser input is busy."; return; }
        _queuedInputs++;
        _ = SendAsync(new(target, action, x, y, dx, dy, value), visible.Token);
    }

    private async Task SendAsync(BrowserViewInput input, CancellationToken token)
    {
        try
        {
            await _inputGate.WaitAsync(token);
            try
            {
                if (input.Action == "close" ? CurrentTab()?.Target.TabId != input.Target.TabId : _frame != input.Target) return;
                await _surface!.SendInputAsync(input, token);
                if (!token.IsCancellationRequested && _frame == input.Target) Status.Text = null;
            }
            finally { _inputGate.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (IsSurfaceFailure(error))
        {
            if (!token.IsCancellationRequested && _frame == input.Target)
                Status.Text = "The browser did not confirm this input. Check the current page before trying again.";
        }
        finally { _queuedInputs--; }
    }

    private static bool IsSurfaceFailure(Exception error) =>
        error is SunderRpcException or IOException or InvalidOperationException or ArgumentException or TimeoutException or InvalidDataException;

    public void Dispose()
    {
        _disposed = true;
        StopDisplaying();
    }
}
