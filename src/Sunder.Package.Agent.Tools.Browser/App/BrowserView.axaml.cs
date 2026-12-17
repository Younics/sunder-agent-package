using System.Collections.ObjectModel;
using System.Security.Cryptography;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Sunder.Generated.Packages.Younics_Ai_Agent_Tools_Browser_Services;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Packaging;
using Sunder.Sdk.Rpc;

namespace Sunder.Package.Agent.Tools.Browser;

[SunderPackageView(ViewId, "Browser", IconPath = "Assets/browser-icon.png", DefaultPlacement = PackageViewPlacement.Middle)]
public sealed partial class BrowserView : UserControl, IPackageViewNavigationTarget, IAsyncDisposable
{
    public const string ViewId = "younics.ai.agent.tools.browser";
    private readonly IBrowserSurfaceService? _surface;
    private readonly SemaphoreSlim _inputGate = new(1);
    private readonly ObservableCollection<BrowserTabHeader> _headers = [];
    private readonly List<Task> _operations = [];
    private CancellationTokenSource? _visible;
    private Task? _retirement;
    private IReadOnlyList<BrowserViewTab> _tabs = [];
    private (Guid SessionId, Guid TabId)? _selection;
    private BrowserViewTarget? _frame;
    private string? _frameHash;
    private (Guid Tab, int Width, int Height)? _requestedFit;
    private (int Width, int Height)? _measured;
    private bool _refreshInterrupted;
    private bool _updatingTabStrip;
    private bool _disposed;
    private int _queuedInputs;

    public BrowserView()
    {
        InitializeComponent();
        TabStrip.ItemsSource = _headers;
    }

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    internal BrowserView(IBrowserSurfaceService surface) : this() => _surface = surface;

    public async ValueTask OnNavigatedToAsync(PackageViewNavigationContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_disposed && _surface is not null && context.Parameters.GetValueOrDefault("openUrl") is { } url
            && url.Length <= 8192 && Uri.TryCreate(url, UriKind.Absolute, out var link)
            && link.Scheme is "http" or "https" && link.UserInfo.Length == 0 && link.Host.Length > 0)
        {
            Status.Text = $"Opening {link.Host}…";
            try
            {
                var target = await _surface.OpenLinkAsync(url, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                Choose(BrowserTabHeader.KeyOf(target));
                Status.Text = null;
            }
            catch (SunderRpcException) when (!cancellationToken.IsCancellationRequested)
            {
                Status.Text = "Could not open this link in Browser.";
            }
            return;
        }
        if (!_disposed && Guid.TryParse(context.Parameters.GetValueOrDefault("sessionId"), out var session)
            && Guid.TryParse(context.Parameters.GetValueOrDefault("tabId"), out var tab))
            Choose((session, tab));
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_disposed || _visible is not null || _surface is null) return;
        _visible = new();
        Track(DisplayAsync(_visible.Token));
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (!_disposed) StopDisplaying();
        base.OnDetachedFromVisualTree(e);
    }

    private void StopDisplaying()
    {
        var previous = _visible;
        _visible = null;
        if (previous is not null)
        {
            previous.Cancel();
            Track(DisposeVisibilityAsync(previous, Task.WhenAll(_operations)));
        }
        ClearFrame();
    }

    private void Track(Task operation)
    {
        _operations.RemoveAll(static pending => pending.IsCompletedSuccessfully);
        _operations.Add(operation);
    }

    private static async Task DisposeVisibilityAsync(CancellationTokenSource visible, Task operations)
    {
        try { await operations.ConfigureAwait(false); }
        finally { visible.Dispose(); }
    }

    private async Task DisplayAsync(CancellationToken token)
    {
        // Register the loop before it can update controls and trigger detachment.
        await Task.Yield();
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
                        UpdateTabs(tabs);
                        if (CurrentTab() is { } tab)
                        {
                            if (!await FitViewportAsync(tab.Target, token))
                            {
                                await DisplayFrameAsync(tab.Target, token);
                                _refreshInterrupted = false;
                                UpdateNavigationButtons();
                            }
                            delay = 120;
                        }
                    }
                    catch (Exception error) when (IsSurfaceFailure(error))
                    {
                        if (token.IsCancellationRequested) return;
                        // A failed poll is not evidence that the tab was closed.
                        // Retain the last verified image, but require a fresh
                        // target check before accepting more input.
                        _refreshInterrupted = true;
                        UpdateNavigationButtons();
                        if (_frame is null) EmptyMessage.Text = "Waiting for the browser tab…";
                    }
                }
                await Task.Delay(delay, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task<bool> FitViewportAsync(BrowserViewTarget target, CancellationToken token)
    {
        var bounds = ViewportHost.Bounds;
        if (bounds.Width <= 0 || bounds.Height <= 0 || _queuedInputs != 0) return false;
        var scale = Math.Min(2048 / Math.Max(bounds.Width, bounds.Height),
            Math.Max(1, 200 / Math.Min(bounds.Width, bounds.Height)));
        var width = Math.Clamp((int)Math.Round(bounds.Width * scale), 200, 2048);
        var height = Math.Clamp((int)Math.Round(bounds.Height * scale), 200, 2048);
        // Wait for two consistent samples while dragging a splitter. A tab
        // pinned by an explicit viewport command can decline the fit.
        var stable = _measured == (width, height);
        _measured = (width, height);
        if (!stable || _requestedFit == (target.TabId, width, height)) return false;
        if (width == target.Width && height == target.Height) return false;
        _refreshInterrupted = true;
        UpdateNavigationButtons();
        await _surface!.SendInputAsync(new(target, "fit-panel", width, height), token);
        token.ThrowIfCancellationRequested();
        _requestedFit = (target.TabId, width, height);
        return true;
    }

    private async Task DisplayFrameAsync(BrowserViewTarget target, CancellationToken token)
    {
        await using var frame = await _surface!.ReadFrameAsync(target, _frame == target ? _frameHash : null, token);
        if (frame is null) return;
        if (frame.MediaType != "image/jpeg" || frame.Length is not { } length || length is <= 0 or > BrowserViewTarget.MaximumFrameBytes)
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
        UpdateNavigationButtons();
    }

    private void ClearFrame()
    {
        _frame = null;
        _frameHash = null;
        var old = ViewportImage.Source as Bitmap;
        ViewportImage.Source = null;
        old?.Dispose();
        EmptyMessage.IsVisible = true;
        UpdateNavigationButtons();
    }

    private BrowserViewTab? FindTab((Guid SessionId, Guid TabId)? key) =>
        _tabs.FirstOrDefault(tab => BrowserTabHeader.KeyOf(tab.Target) == key);

    private BrowserViewTab? CurrentTab() => FindTab(_selection);

    private void UpdateTabs(IReadOnlyList<BrowserViewTab> tabs)
    {
        var previous = CurrentTab();
        var previousIndex = TabStrip.SelectedIndex;
        var changed = !_tabs.SequenceEqual(tabs);
        _tabs = tabs;
        _updatingTabStrip = true;
        try
        {
            if (changed) ReconcileTabHeaders();
            if (CurrentTab() is null && (_selection is null || previous is not null))
            {
                // Closing the selected tab leaves the nearest remaining tab
                // selected. An agent request for a not-yet-listed tab stays pending.
                _selection = _headers.Count == 0 ? null : _headers[Math.Clamp(previousIndex, 0, _headers.Count - 1)].Key;
                Status.Text = null;
            }
            TabStrip.SelectedItem = _headers.FirstOrDefault(header => header.Key == _selection);
        }
        finally { _updatingTabStrip = false; }
        NoTabs.IsVisible = _headers.Count == 0;
        var selected = CurrentTab();
        if (_frame is { } displayed && (selected is null || BrowserTabHeader.KeyOf(selected.Target) != BrowserTabHeader.KeyOf(displayed)
            || selected.Target.Document != displayed.Document)) ClearFrame();
        if (previous?.Target.TabId != selected?.Target.TabId || previous?.Address != selected?.Address && !Address.IsFocused)
            Address.Text = selected?.Address;
        Address.IsReadOnly = selected is not { IsPreview: false };
        UpdateNavigationButtons();
        EmptyMessage.Text = selected is not null ? "Loading tab…" : tabs.Count == 0
            ? "Open a page or preview from an Agent session to see its tab here." : "Choose an open browser tab.";
    }

    private void ReconcileTabHeaders()
    {
        for (var i = _headers.Count - 1; i >= 0; i--)
            if (FindTab(_headers[i].Key) is null) _headers.RemoveAt(i);

        foreach (var tab in _tabs)
        {
            var key = BrowserTabHeader.KeyOf(tab.Target);
            if (_headers.FirstOrDefault(header => header.Key == key) is { } header)
                header.Update(tab);
            else
                _headers.Add(new(tab));
        }
    }

    private bool CanInteract => !_refreshInterrupted && _frame is not null && CurrentTab()?.Target == _frame;

    private void UpdateNavigationButtons()
    {
        BackButton.IsEnabled = ForwardButton.IsEnabled = ReloadButton.IsEnabled = CanInteract;
        GoButton.IsEnabled = CanInteract && !Address.IsReadOnly;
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
        if (!_disposed && !_updatingTabStrip && TabStrip.SelectedItem is BrowserTabHeader header)
            Choose(header.Key);
    }

    // Input coordinates are relative to the fitted page, not its letterbox or the desktop.
    private bool PagePoint(Point point, out int x, out int y)
    {
        x = y = 0;
        if (!CanInteract || _frame is not { } frame) return false;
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
    private void OnCloseTab(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: BrowserTabHeader header } && FindTab(header.Key) is { } tab)
            Submit("close", target: tab.Target);
    }
    private void OnGo(object? sender, RoutedEventArgs e) => Submit("navigate", Address.Text);
    private void OnAddressKey(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Address.IsReadOnly) return;
        e.Handled = true;
        Submit("navigate", Address.Text);
    }

    private void Submit(string action, string? value = null, int x = 0, int y = 0, int dx = 0, int dy = 0,
        BrowserViewTarget? target = null)
    {
        target ??= _frame;
        if (_visible is not { } visible || target is null || _surface is null) return;
        if (_queuedInputs >= 32) { Status.Text = "Browser input is busy."; return; }
        _queuedInputs++;
        Track(SendAsync(new(target, action, x, y, dx, dy, value), visible.Token));
    }

    private async Task SendAsync(BrowserViewInput input, CancellationToken token)
    {
        await Task.Yield();
        try
        {
            await _inputGate.WaitAsync(token);
            try
            {
                token.ThrowIfCancellationRequested();
                if (!CanSend(input)) return;
                await _surface!.SendInputAsync(input, token);
                if (!token.IsCancellationRequested && CanSend(input)) Status.Text = null;
            }
            finally { _inputGate.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (IsSurfaceFailure(error))
        {
            if (!token.IsCancellationRequested && CanSend(input))
                Status.Text = "The browser did not confirm this input. Check the current page before trying again.";
        }
        finally { _queuedInputs--; }
    }

    private bool CanSend(BrowserViewInput input) => input.Action == "close"
        ? FindTab(BrowserTabHeader.KeyOf(input.Target)) is not null : CanInteract && _frame == input.Target;

    private static bool IsSurfaceFailure(Exception error) =>
        error is SunderRpcException or IOException or InvalidOperationException or ArgumentException or TimeoutException or InvalidDataException;

    public ValueTask DisposeAsync()
        => new(Dispatcher.UIThread.CheckAccess() ? BeginRetirement() : Dispatcher.UIThread.InvokeAsync(BeginRetirement));

    private Task BeginRetirement() => _retirement ??= RetireAsync();

    private async Task RetireAsync()
    {
        _disposed = true;
        StopDisplaying();
        try { await Task.WhenAll(_operations); }
        finally
        {
            _operations.Clear();
            _inputGate.Dispose();
        }
    }
}
