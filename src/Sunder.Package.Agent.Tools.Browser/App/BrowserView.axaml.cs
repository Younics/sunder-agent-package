using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Avalonia;
using Sunder.Sdk.Packaging;

namespace Sunder.Package.Agent.Tools.Browser;

[SunderPackageView(ViewId, "Browser", IconPath = "Assets/browser-icon.png", DefaultPlacement = PackageViewPlacement.Middle)]
public sealed partial class BrowserView : UserControl, IPackageViewNavigationTarget, IAsyncDisposable
{
    public const string ViewId = "younics.ai.agent.tools.browser.tabs";
    private readonly ObservableCollection<BrowserTabHeader> _headers = [];
    private readonly BrowserPanelOpener? _panel;
    private bool _updating;
    private bool _disposed;
    private BrowserPage? _shown;

    public BrowserView()
    {
        InitializeComponent();
        TabStrip.ItemsSource = _headers;
    }

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    internal BrowserView(BrowserPanelOpener panel) : this() => _panel = panel;

    public ValueTask OnNavigatedToAsync(PackageViewNavigationContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_disposed && _panel is not null)
        {
            if (context.Parameters.GetValueOrDefault("openUrl") is { } url) _panel.OpenLink(url);
            else if (Guid.TryParse(context.Parameters.GetValueOrDefault("tabId"), out var id)
                && Guid.TryParse(context.Parameters.GetValueOrDefault("sessionId"), out var session)
                && _headers.Any(header => header.Key == (session, id))) _panel.Select(id);
        }
        return ValueTask.CompletedTask;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (!_disposed) _panel?.Attach(this);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _panel?.Detach(this);
        base.OnDetachedFromVisualTree(e);
    }

    internal void ClearPage()
    {
        NativePage.Child = null;
        _shown = null;
    }

    internal async Task EnsureDisplayedAsync(BrowserPage page, CancellationToken token)
    {
        UpdateLayout();
        await Dispatcher.UIThread.InvokeAsync(() => UpdateLayout(), DispatcherPriority.Loaded);
        token.ThrowIfCancellationRequested();
        if (_shown != page || !ReferenceEquals(NativePage.Child, page.Native.View) ||
            !page.Native.View.IsEffectivelyVisible || TopLevel.GetTopLevel(page.Native.View) is null)
            throw new InvalidOperationException("The requested tab is not visible.");
    }

    internal void Display(IEnumerable<BrowserPage> pages, BrowserPage? selected)
    {
        _updating = true;
        try
        {
            var tabs = pages.Select(page => page.State).ToArray();
            for (var i = _headers.Count - 1; i >= 0; --i)
                if (!tabs.Any(tab => BrowserTabHeader.KeyOf(tab.Target) == _headers[i].Key)) _headers.RemoveAt(i);
            foreach (var tab in tabs)
            {
                var header = _headers.FirstOrDefault(item => item.Key == BrowserTabHeader.KeyOf(tab.Target));
                if (header is null) _headers.Add(new(tab));
                else header.Update(tab);
            }
            TabStrip.SelectedItem = _headers.FirstOrDefault(item => item.Key.TabId == selected?.Id);
        }
        finally { _updating = false; }

        if (_shown != selected)
        {
            ClearPage();
            _shown = selected;
            NativePage.Child = selected?.Native.View;
            Address.Text = selected?.State.Address;
            Status.Text = null;
        }
        var size = selected?.Size;
        ViewportScroll.HorizontalScrollBarVisibility = ViewportScroll.VerticalScrollBarVisibility =
            size is null ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        NativePage.Width = size?.Width ?? double.NaN;
        NativePage.Height = size?.Height ?? double.NaN;
        EmptyMessage.IsVisible = NoTabs.IsVisible = selected is null;
        var busy = selected?.Native.IsAutomating == true;
        // Reuse the navigation row so taking control won't reflow a page
        // between observing it and sending an input.
        ControlNotice.IsVisible = TakeBackButton.IsVisible = busy && !selected!.UserLink;
        HistoryButtons.IsVisible = GoButton.IsVisible = Address.IsVisible = !ControlNotice.IsVisible;
        ControlledAddress.Text = ControlNotice.IsVisible && selected?.State is { IsPreview: false } site
            ? BrowserContent.PublicAddress(site.Address) : null;
        ControlledAddress.IsVisible = ControlledAddress.Text is not null;
        var canNavigate = selected is { Ready: true, Native.IsNavigating: false } && !busy;
        BackButton.IsEnabled = ForwardButton.IsEnabled = ReloadButton.IsEnabled = canNavigate;
        Address.IsReadOnly = !canNavigate || selected!.State.IsPreview;
        GoButton.IsEnabled = !Address.IsReadOnly;
        if (!Address.IsFocused || Address.IsReadOnly) Address.Text = selected?.State.Address;
    }

    internal void ShowError(string error) => Status.Text = error;

    internal void DisplayRemote(BrowserTabSnapshot? snapshot)
    {
        NativeToolbar.IsVisible = ViewportHost.IsVisible = false;
        RemotePanel.IsVisible = true;
        RemoteStatus.Text = snapshot switch
        {
            null => "Connecting to Browser…",
            { Connected: false } => "Open Sunder Desktop on the Host computer to use Browser tabs.",
            { Tabs.Count: 0 } => "No open tabs. Ask Agent to open a page or preview a workspace file.",
            _ => "Pages run on the Host computer. You can stop an Agent action here.",
        };
        RemoteTabs.ItemsSource = snapshot?.Tabs.Select(tab => new BrowserTabRow(tab)).ToArray();
    }

    private void OnStopAction(object? sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: BrowserTabRow row, IsEnabled: true } button) return;
        button.IsEnabled = false;
        Status.Text = null;
        _panel?.StopAction(row.Activity);
    }

    private void OnTabChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (!_updating && TabStrip.SelectedItem is BrowserTabHeader header) _panel?.Select(header.Key.TabId);
    }

    private void OnCloseTab(object? sender, RoutedEventArgs args)
    {
        args.Handled = true;
        if (sender is Button { DataContext: BrowserTabHeader header } && _panel is not null)
            _panel.Track(RunAsync(() => _panel.CloseAsync(header.Key.TabId)));
    }

    private void OnTakeBack(object? sender, RoutedEventArgs args)
    {
        if (_shown is { } page && _panel is not null)
            _panel.Track(ReturnControlAsync(_panel, page));
    }

    private async Task ReturnControlAsync(BrowserPanelOpener panel, BrowserPage page)
    {
        TakeBackButton.IsEnabled = false;
        TakeBackButton.Content = "Returning control…";
        try { await RunAsync(() => panel.TakeBackAsync(page)); }
        finally
        {
            TakeBackButton.Content = "Take back control";
            TakeBackButton.IsEnabled = true;
        }
    }

    private void OnBack(object? sender, RoutedEventArgs args) => Navigate(PackageBrowserHistoryAction.Back);
    private void OnForward(object? sender, RoutedEventArgs args) => Navigate(PackageBrowserHistoryAction.Forward);
    private void OnReload(object? sender, RoutedEventArgs args) => Navigate(PackageBrowserHistoryAction.Reload);
    private void OnGo(object? sender, RoutedEventArgs args) => Navigate(null);

    private void OnAddressKey(object? sender, KeyEventArgs args)
    {
        if (args.Key != Key.Enter || Address.IsReadOnly) return;
        args.Handled = true;
        Navigate(null);
    }

    private void Navigate(PackageBrowserHistoryAction? action)
    {
        if (_shown is not { Ready: true } page || page.Native.IsAutomating || _panel is null) return;
        if (action is { } history) _panel.Track(RunAsync(() => page.Native.NavigateHistoryAsync(history)));
        else if (!page.State.IsPreview && BrowserContent.IsWebsite(Address.Text?.Trim()))
            _panel.Track(RunAsync(() => page.Native.NavigateAsync(new Uri(Address.Text!.Trim()))));
        else ShowError("Enter an HTTP or HTTPS address without credentials.");
    }

    private async Task RunAsync(Func<Task> operation)
    {
        Status.Text = null;
        try { await operation(); }
        catch (OperationCanceledException) { }
        catch (Exception) { ShowError("Browser could not finish this operation."); }
    }

    public async ValueTask DisposeAsync()
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            _disposed = true;
            _panel?.Detach(this);
        });
    }
}
