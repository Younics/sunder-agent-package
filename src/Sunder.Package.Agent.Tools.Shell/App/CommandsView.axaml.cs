using Avalonia;
using Avalonia.Controls;
using Sunder.Generated.Packages.Younics_Ai_Agent_Tools_Shell_Services;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Packaging;
using Sunder.Sdk.Rpc;

namespace Sunder.Package.Agent.Tools.Shell;

internal sealed record CommandPreview(string Command, string Status);

[SunderPackageView("younics.ai.agent.tools.shell.commands", "Commands", IconPath = "Assets/commands-icon.png", DefaultPlacement = PackageViewPlacement.LeftBottom)]
public sealed partial class CommandsView : UserControl, IPackageViewNavigationTarget, IDisposable
{
    private readonly ICommandsService? _commands;
    private CancellationTokenSource? _visible;
    private ShellCommandListItem[] _rows = [];
    private Guid? _selected;
    private bool _applying;
    private bool _showDetail;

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
                if (IsEffectivelyVisible)
                {
                    try
                    {
                        var rows = (await _commands!.ListAsync(token)).ToArray();
                        token.ThrowIfCancellationRequested();
                        ApplyRows(rows);
                        if (_selected is { } id)
                        {
                            var detail = await _commands.DetailAsync(id, token);
                            token.ThrowIfCancellationRequested();
                            if (_selected == id && detail?.Item.CommandId == id)
                            {
                                Status.Text = $"{DisplayState(detail.Item)} · {detail.Item.WorkspaceId}"
                                    + (detail.Item.Command is { Length: 513 } command && command.EndsWith('…') ? " · older command may be truncated" : "")
                                    + (detail.WasTruncated ? " · earlier output omitted" : "");
                                if (CommandText.Text != detail.Item.Command) CommandText.Text = detail.Item.Command;
                                if (Output.Text != detail.Output) Output.Text = detail.Output;
                            }
                            else if (_selected == id) ClearDetail("Command no longer available.");
                        }
                    }
                    catch (SunderRpcException) when (!token.IsCancellationRequested)
                    {
                        Empty.Text = Status.Text = "Command history is unavailable.";
                    }
                }
                await Task.Delay(500, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (SunderRpcException) when (token.IsCancellationRequested) { }
        finally { visible.Dispose(); }
    }

    // The panel observes the ticket, not the Agent's Start reply. A reservation
    // can still be waiting for dispatch or for the workspace writer.
    private static string DisplayState(ShellCommandListItem item)
        => (item.State switch
        {
            "starting" => "○ Waiting for launch",
            "running" => "● Running",
            "completed" when item.ExitCode is 0 or null => "✓ Completed",
            "completed" or "failed" => "× Failed",
            "unavailable" => "Final status unavailable",
            _ => item.State,
        }) + (item.ExitCode is { } exit ? $" · exit {exit}" : "");

    private void ApplyRows(ShellCommandListItem[] rows)
    {
        _applying = true;
        try
        {
            if (!_rows.SequenceEqual(rows))
            {
                _rows = rows;
                Runs.ItemsSource = rows.Select(row => new CommandPreview(row.Command, DisplayState(row))).ToArray();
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
        Back.IsVisible = narrow;
        History.IsVisible = !narrow || !_showDetail;
        Details.IsVisible = _selected.HasValue && (!narrow || _showDetail);
        Grid.SetColumnSpan(History, narrow ? 2 : 1);
        Grid.SetColumn(Details, narrow ? 0 : 1);
        Grid.SetColumnSpan(Details, narrow ? 2 : 1);
        Details.Margin = narrow ? default : new Thickness(12, 0, 0, 0);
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
