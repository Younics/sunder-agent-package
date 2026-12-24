using Avalonia;
using Avalonia.Controls;
using Sunder.Generated.Packages.Younics_Ai_Agent_Tools_Shell_Services;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Packaging;
using Sunder.Sdk.Rpc;

namespace Sunder.Package.Agent.Tools.Shell;

internal sealed record CommandPreview(ShellCommandListItem Item)
{
    public string Command => Item.Command;
    public bool Done => Item.State == "completed" && Item.ExitCode is null or 0;
    public bool Active => Item.State == "running";
    public bool Error => Item.State is "failed" or "timed-out" || Item.State == "completed" && !Done;
    public bool Canceled => Item.State == "canceled";
    public string Status => (Item.State switch
    {
        "starting" or "queued" => "Waiting for launch",
        "running" => "Running",
        "completed" when Done => "Completed",
        "completed" or "failed" => "Failed",
        "canceled" => "Canceled",
        "timed-out" => "Timed out",
        "unconfirmed" => "Unconfirmed",
        "unavailable" => "Status unavailable",
        _ => Item.State,
    }) + (Item.ExitCode is { } exit ? $" · exit {exit}" : "");
}

[SunderPackageView("younics.ai.agent.tools.shell.commands", "Commands", IconPath = "Assets/commands-icon.png", DefaultPlacement = PackageViewPlacement.LeftBottom)]
public sealed partial class CommandsView : UserControl, IPackageViewNavigationTarget, IDisposable
{
    private readonly ICommandsService? _commands;
    private CancellationTokenSource? _visible;
    private ShellCommandListItem[] _rows = [];
    private Guid? _selected;
    private bool _applying;
    private bool _showDetail;
    private readonly HashSet<Guid> _stopping = [];
    private ShellCommandDetail? _detail;
    private TaskCompletionSource _refresh = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public CommandsView()
    {
        InitializeComponent();
        SizeChanged += (_, _) => UpdateLayoutMode();
        UpdateLayoutMode();
    }

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    internal CommandsView(ICommandsService commands) : this() => _commands = commands;

    public ValueTask OnNavigatedToAsync(PackageViewNavigationContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Guid.TryParse(context.Parameters.GetValueOrDefault("commandId"), out var id))
        {
            Select(id);
        }
        return ValueTask.CompletedTask;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_commands is not null && _visible is null)
        {
            _visible = new();
            _ = DisplayAsync(_visible);
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Dispose();
        base.OnDetachedFromVisualTree(e);
    }

    private async Task DisplayAsync(CancellationTokenSource visible)
    {
        var token = visible.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var refresh = _refresh;
                if (IsEffectivelyVisible)
                {
                    try
                    {
                        var rows = (await _commands!.ListAsync(token)).ToArray();
                        token.ThrowIfCancellationRequested();
                        ApplyRows(rows);
                        if (Details.IsVisible && _selected is { } id && _detail?.Item.CommandId == id
                            && _detail.Item.State is "completed" or "failed" or "timed-out" or "canceled" or "unavailable")
                            ApplyDetail(_detail);
                        else if (Details.IsVisible && _selected is { } selected)
                        {
                            var detail = await _commands.DetailAsync(selected, token);
                            token.ThrowIfCancellationRequested();
                            if (_selected == selected && detail?.Item.CommandId == selected) ApplyDetail(detail);
                            else if (_selected == selected) ClearDetail("Command no longer available.");
                        }
                    }
                    catch (SunderRpcException) when (!token.IsCancellationRequested)
                    {
                        Empty.Text = Status.Text = "History unavailable";
                    }
                }
                var delay = _rows.Any(row => row.State is "starting" or "running" or "queued") ? 500 : 1500;
                await Task.WhenAny(refresh.Task, Task.Delay(delay, token));
                if (refresh == _refresh && refresh.Task.IsCompleted)
                    _refresh = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (SunderRpcException) when (token.IsCancellationRequested) { }
        finally { visible.Dispose(); }
    }

    private void ApplyDetail(ShellCommandDetail detail)
    {
        var preview = new CommandPreview(detail.Item);
        Status.Text = preview.Status;
        Status.Classes.Set("done", preview.Done);
        Status.Classes.Set("active", preview.Active);
        Status.Classes.Set("error", preview.Error);
        Status.Classes.Set("canceled", preview.Canceled);
        Truncation.IsVisible = detail.WasTruncated;
        Stop.IsVisible = detail.CanStop;
        Stop.IsEnabled = !_stopping.Contains(detail.Item.CommandId);
        Stop.Content = Stop.IsEnabled ? "Stop" : "Stopping…";
        if (_detail == detail) return;
        if (CommandText.Text != preview.Command) CommandText.Text = preview.Command;
        if (_detail?.Output != detail.Output) Output.Text = ShellDisplayText.Clean(detail.Output);
        if (!detail.CanStop) Notice.Text = "";
        if (preview.Command is { Length: 513 } && preview.Command.EndsWith('…'))
            Notice.Text = "Older command may be truncated.";
        _detail = detail;
    }

    private async void OnStop(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_commands is null || _visible is not { } visible || _selected is not { } id
            || _detail?.Item.CommandId != id || !Stop.IsVisible || !_stopping.Add(id)) return;
        ApplyDetail(_detail);
        Notice.Text = "";
        var token = visible.Token;
        try
        {
            var stopped = await _commands.StopAsync(id, token);
            if (_selected == id && !token.IsCancellationRequested)
            {
                if (!stopped) Notice.Text = "Stop could not be confirmed.";
                else if (await _commands.DetailAsync(id, token) is { } detail && _selected == id && !token.IsCancellationRequested)
                    ApplyDetail(detail);
            }
        }
        catch (Exception error) when (error is OperationCanceledException or SunderRpcException)
        {
            if (_selected == id && !token.IsCancellationRequested) Notice.Text = "Stop could not be confirmed.";
        }
        finally
        {
            _stopping.Remove(id);
            if (_selected == id && _detail is { } current && !token.IsCancellationRequested) ApplyDetail(current);
            _refresh.TrySetResult();
        }
    }

    private void ApplyRows(ShellCommandListItem[] rows)
    {
        _applying = true;
        try
        {
            if (!_rows.SequenceEqual(rows))
            {
                _rows = rows;
                Runs.ItemsSource = rows.Select(row => new CommandPreview(row)).ToArray();
            }
            if (!rows.Any(row => row.CommandId == _selected))
            {
                _selected = rows.FirstOrDefault()?.CommandId;
                _showDetail = false;
                ClearDetail("");
            }
            Empty.IsVisible = rows.Length == 0;
            Empty.Text = "No commands yet.";
            UpdateLayoutMode();
        }
        finally { _applying = false; }
    }

    private void OnSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (_applying || Runs.SelectedIndex < 0 || Runs.SelectedIndex >= _rows.Length) return;
        Select(_rows[Runs.SelectedIndex].CommandId);
    }

    private void ClearDetail(string status)
    {
        _detail = null;
        Stop.IsVisible = Truncation.IsVisible = false;
        Notice.Text = "";
        Status.Text = status;
        CommandText.Text = "";
        Output.Text = "";
    }

    private void Select(Guid id)
    {
        if (_selected != id) ClearDetail("Loading command…");
        _selected = id;
        _showDetail = true;
        UpdateLayoutMode();
        _refresh.TrySetResult();
    }

    private void OnBack(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        _showDetail = false;
        UpdateLayoutMode();
        Runs.Focus();
    }

    private void UpdateLayoutMode()
    {
        var narrow = Bounds.Width < 640;
        CommandText.MaxHeight = Math.Clamp(Bounds.Height * 0.28, 56, 240);
        Back.IsVisible = narrow;
        History.IsVisible = !narrow || !_showDetail;
        Details.IsVisible = _selected.HasValue && (!narrow || _showDetail);
        Grid.SetColumnSpan(History, narrow ? 2 : 1);
        Grid.SetColumn(Details, narrow ? 0 : 1);
        Grid.SetColumnSpan(Details, narrow ? 2 : 1);
        Details.Margin = default;
        var applying = _applying;
        _applying = true;
        try { Runs.SelectedIndex = Details.IsVisible ? Array.FindIndex(_rows, row => row.CommandId == _selected) : -1; }
        finally { _applying = applying; }
    }

    public void Dispose()
    {
        var visible = _visible;
        _visible = null;
        visible?.Cancel();
    }
}
