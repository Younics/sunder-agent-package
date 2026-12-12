using Avalonia;
using Avalonia.Controls;
using Sunder.Generated.Packages.Younics_Ai_Agent_Tools_Shell_Services;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Packaging;
using Sunder.Sdk.Rpc;

namespace Sunder.Package.Agent.Tools.Shell;

[SunderPackageView("younics.ai.agent.tools.shell.commands", "Commands", DefaultPlacement = PackageViewPlacement.LeftBottom)]
public sealed partial class CommandsView : UserControl, IPackageViewNavigationTarget, IDisposable
{
    private readonly ICommandsService? _commands;
    private CancellationTokenSource? _visible;
    private ShellCommandListItem[] _rows = [];
    private Guid? _selected;
    private bool _applying;

    public CommandsView() => InitializeComponent();

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    internal CommandsView(ICommandsService commands) : this() => _commands = commands;

    public ValueTask OnNavigatedToAsync(PackageViewNavigationContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Guid.TryParse(context.Parameters.GetValueOrDefault("commandId"), out var id))
        {
            _selected = id;
            Output.Text = "";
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
                                Status.Text = $"{detail.Item.WorkspaceId} · {DisplayState(detail.Item)} · {id:D}"
                                    + (detail.Item.ExitCode is { } exit ? $" · exit {exit}" : "")
                                    + (detail.WasTruncated ? " · earlier output omitted" : "");
                                if (Output.Text != detail.Output) Output.Text = detail.Output;
                            }
                        }
                    }
                    catch (SunderRpcException) when (!token.IsCancellationRequested) { Status.Text = "Command history is unavailable."; }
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
        => item.State switch
        {
            "starting" => "waiting for launch",
            "unavailable" => "final status unavailable",
            _ => item.State,
        };

    private void ApplyRows(ShellCommandListItem[] rows)
    {
        _applying = true;
        try
        {
            if (!_rows.SequenceEqual(rows))
            {
                _rows = rows;
                Runs.ItemsSource = rows.Select(row => $"{DisplayState(row)} · {row.Command}").ToArray();
            }
            if (!rows.Any(row => row.CommandId == _selected)) _selected = rows.FirstOrDefault()?.CommandId;
            Runs.SelectedIndex = Array.FindIndex(rows, row => row.CommandId == _selected);
            if (_selected is null) { Status.Text = "No commands yet."; Output.Text = ""; }
        }
        finally { _applying = false; }
    }

    private void OnSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (_applying || Runs.SelectedIndex < 0 || Runs.SelectedIndex >= _rows.Length) return;
        _selected = _rows[Runs.SelectedIndex].CommandId;
        Status.Text = DisplayState(_rows[Runs.SelectedIndex]);
        Output.Text = "";
    }

    public void Dispose()
    {
        var visible = _visible;
        _visible = null;
        visible?.Cancel();
    }
}
