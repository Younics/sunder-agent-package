using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Protocol;
using Sunder.Package.Agent.Shared.PackageViews;
using Sunder.Package.Agent.Shared.Presentation;
using Sunder.Package.Agent.Services;
using Sunder.Package.Agent.Runtime;
using Sunder.Sdk.Abstractions;

namespace Sunder.Package.Agent.PackageViews;

[Sunder.Sdk.Packaging.SunderPackageView("younics.ai.agent.workspaces", "Workspaces",
    IconPath = "assets/workspace-icon.png", DefaultPlacement = PackageViewPlacement.LeftTop)]
public partial class AgentWorkspacesView : UserControl, IDisposable, IPackageViewWarmupTarget, IPackageViewNavigationTarget
{
    private readonly InlineRenameFocusCoordinator<AgentWorkspacePathItemViewModel> _pathFocus;
    private readonly InlineRenameFocusCoordinator<AgentWorkspaceDocumentItemViewModel> _documentFocus;
    private static readonly FilePickerFileType WorkspaceDocumentFileType = new("Workspace documents")
    {
        Patterns = ["*.md", "*.mdx", "*.txt"],
    };

    private AgentWorkspacesViewModel? _viewModel;
    private readonly AdaptiveMasterDetail _adaptiveLayout;
    private readonly AgentWorkspacesViewContext _context;
    private bool _disposed;

    public AgentWorkspacesView()
        : this(new AgentWorkspacesViewContext())
    {
    }

    private AgentWorkspacesView(AgentWorkspacesViewContext context)
    {
        _context = context;
        _pathFocus = new(this, path => path.PathId, path => path.IsEditActive, () => null, "workspace-path-edit-input");
        _documentFocus = new(this, doc => doc.DocumentId, doc => doc.IsEditActive, () => null, "workspace-document-edit-input");
        _context.Failed += OnContextFailed;
        InitializeComponent();
        _adaptiveLayout = new AdaptiveMasterDetail(
            this,
            WorkspaceAdaptiveLayout,
            WorkspaceListPane,
            WorkspaceEditorPane,
            isCompact =>
            {
                var viewModel = _viewModel ?? DataContext as AgentWorkspacesViewModel;
                if (viewModel is not null)
                {
                    viewModel.IsCompactLayout = isCompact;
                }
            });
    }

    public AgentWorkspacesView(
        IAgentWorkspaceGateway workspaceService,
        IAgentExecutionGateway executionGateway,
        Sunder.Sdk.Services.IServiceProviders<Sunder.Generated.Packages.Younics_Ai_Agent_Services.IWorkspaceEditorService> editors,
        IPackageSettingsNavigationService? settingsNavigationService = null,
        AgentWorkspacesViewContext? context = null)
        : this(context ?? new AgentWorkspacesViewContext())
    {
        _viewModel = new AgentWorkspacesViewModel(
            workspaceService,
            executionGateway,
            editors,
            settingsNavigationService);
        DataContext = _viewModel;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _pathFocus.Dispose();
        _documentFocus.Dispose();
        _adaptiveLayout.Dispose();
        _context.Failed -= OnContextFailed;
        _context.Dispose();
        _viewModel?.Dispose();
        DataContext = null;
        _viewModel = null;
    }

    public async ValueTask WarmupAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if ((_viewModel ?? DataContext as AgentWorkspacesViewModel) is { } viewModel)
        {
            await viewModel.InitializeAsync(cancellationToken);
        }
    }

    public ValueTask OnNavigatedToAsync(
        PackageViewNavigationContext context,
        CancellationToken cancellationToken = default)
        => WarmupAsync(cancellationToken);

    private void OnAddEditorPathItemClick(object? sender, RoutedEventArgs e)
        => _context.Run(cancellationToken => AddEditorPathItemAsync(sender, cancellationToken));

    private async Task AddEditorPathItemAsync(object? sender, CancellationToken cancellationToken)
    {
        if ((sender as Control)?.DataContext is not AgentEditorPathListFieldViewModel field)
        {
            return;
        }

        if (!field.UseFolderPicker)
        {
            field.AddDefaultItem();
            return;
        }

        if (await PickFolderAsync("Select workspace path", cancellationToken) is { } path)
            field.AddItem(path);
    }

    private void OnAddWorkspacePathClick(object? sender, RoutedEventArgs e)
        => _context.Run(AddWorkspacePathAsync);

    private async Task AddWorkspacePathAsync(CancellationToken cancellationToken)
    {
        var model = _viewModel ?? DataContext as AgentWorkspacesViewModel;
        if (model?.SelectedWorkspace is not { } workspace) return;
        if (model.UsesHostPaths)
        {
            model.WorkspacePaths.FirstOrDefault(p => p.IsEditActive)?.SaveEdit();
            model.AddWorkspacePath("");
            var item = model.WorkspacePaths.First(p => p.HostPath == "");
            model.BeginEditWorkspacePathCommand.Execute(item);
            _pathFocus.Request(item, false);
            return;
        }
        if (await PickFolderAsync("Select workspace path", cancellationToken) is { } path
            && workspace.WorkspaceId == model.SelectedWorkspace?.WorkspaceId)
            model.AddWorkspacePath(path);
    }

    private void OnAddWorkspaceDocumentClick(object? sender, RoutedEventArgs e)
        => _context.Run(AddWorkspaceDocumentsAsync);

    private async Task AddWorkspaceDocumentsAsync(CancellationToken cancellationToken)
    {
        var model = _viewModel ?? DataContext as AgentWorkspacesViewModel;
        if (model?.SelectedWorkspace is not { } workspace) return;
        if (model.UsesHostPaths)
        {
            model.WorkspaceDocuments.FirstOrDefault(d => d.IsEditActive)?.SaveEdit();
            model.AddWorkspaceDocument("");
            var item = model.WorkspaceDocuments.First(d => d.FilePath == "");
            model.BeginEditWorkspaceDocumentCommand.Execute(item);
            _documentFocus.Request(item, false);
            return;
        }
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Select workspace docs",
            AllowMultiple = true,
            FileTypeFilter = [WorkspaceDocumentFileType, FilePickerFileTypes.All],
        });
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (workspace.WorkspaceId != model.SelectedWorkspace?.WorkspaceId) return;
            foreach (var file in files.Where(file => file.Path.IsFile))
                model.AddWorkspaceDocument(file.Path.LocalPath);
        }
        finally
        {
            foreach (var file in files) file.Dispose();
        }
    }

    private void OnWorkspacePathDragOver(object? sender, DragEventArgs e)
        => UpdateWorkspaceDrop(e, requireDirectory: true);

    private void OnWorkspacePathDrop(object? sender, DragEventArgs e)
        => UpdateWorkspaceDrop(e, requireDirectory: true, add: true);

    private void OnWorkspaceDocumentDragOver(object? sender, DragEventArgs e)
        => UpdateWorkspaceDrop(e, requireDirectory: false);

    private void OnWorkspaceDocumentDrop(object? sender, DragEventArgs e)
        => UpdateWorkspaceDrop(e, requireDirectory: false, add: true);

    private void OnWorkspacePathActionsClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button { DataContext: AgentWorkspacePathItemViewModel path } button
            || (_viewModel ?? DataContext as AgentWorkspacesViewModel) is not { } model) return;

        var setDefaultItem = new MenuItem
        {
            Header = path.IsDefault ? "Default" : "Set as default",
            IsEnabled = !path.IsDefault,
        };
        setDefaultItem.Click += (_, _) => model.SetWorkspacePathAsDefaultCommand.Execute(path);
        ShowItemActions(button, () => model.BeginEditWorkspacePathCommand.Execute(path),
            () => _pathFocus.Request(path, false), () => model.DeleteWorkspacePathCommand.Execute(path), setDefaultItem);
    }

    private void OnWorkspaceDocumentActionsClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button { DataContext: AgentWorkspaceDocumentItemViewModel doc } button
            || (_viewModel ?? DataContext as AgentWorkspacesViewModel) is not { } model) return;
        ShowItemActions(button, () => model.BeginEditWorkspaceDocumentCommand.Execute(doc),
            () => _documentFocus.Request(doc, false), () => model.DeleteWorkspaceDocumentCommand.Execute(doc));
    }

    private static void ShowItemActions(Button button, Action edit, Action focus, Action remove, MenuItem? setDefault = null)
    {
        var editItem = new MenuItem { Header = "Edit" };
        var shouldFocusEdit = false;
        editItem.Click += (_, _) =>
        {
            shouldFocusEdit = true;
            edit();
        };

        var removeItem = new MenuItem { Header = "Remove" };
        removeItem.Click += (_, _) => remove();

        var flyout = new MenuFlyout();
        flyout.Closed += (_, _) => { if (shouldFocusEdit) focus(); };
        flyout.Items.Add(editItem);
        if (setDefault is not null) flyout.Items.Add(setDefault);
        flyout.Items.Add(removeItem);
        flyout.ShowAt(button);
    }

    private void OnWorkspaceEditKeyDown(object? sender, KeyEventArgs e)
    {
        var model = _viewModel ?? DataContext as AgentWorkspacesViewModel;
        if (model is null || e.Handled || e.Key is not (Key.Enter or Key.Escape)) return;
        var save = e.Key == Key.Enter;
        if (sender is TextBox { DataContext: AgentWorkspacePathItemViewModel path })
            (save ? model.SaveWorkspacePathEditCommand : model.CancelWorkspacePathEditCommand).Execute(path);
        else if (sender is TextBox { DataContext: AgentWorkspaceDocumentItemViewModel doc })
            (save ? model.SaveWorkspaceDocumentEditCommand : model.CancelWorkspaceDocumentEditCommand).Execute(doc);
        else return;
        e.Handled = true;
    }

    private void OnWorkspaceInlineEditInputInteraction(object? sender, RoutedEventArgs e)
        => e.Handled = true;

    private void OnWorkspacePathEditTextBoxAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
        => _pathFocus.TryFocusAttached(sender as TextBox);

    private void OnWorkspacePathEditTextBoxLayoutUpdated(object? sender, EventArgs e)
        => _pathFocus.TryFocusAttached(sender as TextBox);

    private void OnWorkspaceDocumentEditTextBoxAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
        => _documentFocus.TryFocusAttached(sender as TextBox);

    private void OnWorkspaceDocumentEditTextBoxLayoutUpdated(object? sender, EventArgs e)
        => _documentFocus.TryFocusAttached(sender as TextBox);

    private void UpdateWorkspaceDrop(DragEventArgs e, bool requireDirectory, bool add = false)
    {
        var model = _viewModel ?? DataContext as AgentWorkspacesViewModel;
        e.DragEffects = DragDropEffects.None;
        e.Handled = true;
        if (model is null || model.UsesHostPaths) return;
        foreach (var item in e.DataTransfer.TryGetFiles() ?? [])
        {
            if (item.Path is not { IsAbsoluteUri: true, IsFile: true } uri) continue;
            if (!(requireDirectory ? Directory.Exists(uri.LocalPath) : File.Exists(uri.LocalPath))) continue;
            e.DragEffects = DragDropEffects.Copy;
            if (!add) return;
            if (requireDirectory) model.AddWorkspacePath(uri.LocalPath);
            else model.AddWorkspaceDocument(uri.LocalPath);
        }
    }

    private void OnSetSelectedEditorPathItemAsDefaultClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is AgentEditorPathListFieldViewModel field)
        {
            field.SetSelectedItemAsDefault();
        }
    }

    private void OnDeleteSelectedEditorPathItemClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is AgentEditorPathListFieldViewModel field)
        {
            field.DeleteSelectedItem();
        }
    }

    private void OnPickEditorPathItemSecondaryFolderClick(object? sender, RoutedEventArgs e)
        => _context.Run(cancellationToken => PickEditorPathItemSecondaryFolderAsync(sender, cancellationToken));

    private async Task PickEditorPathItemSecondaryFolderAsync(object? sender, CancellationToken cancellationToken)
    {
        if ((sender as Control)?.DataContext is not AgentEditorPathListItemViewModel item)
        {
            return;
        }

        if (await PickFolderAsync("Select host folder", cancellationToken) is { } path)
            item.SecondaryValue = path;
    }

    private async Task<string?> PickFolderAsync(string title, CancellationToken token)
    {
        if (OperatingSystem.IsBrowser() || TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return null;
        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, AllowMultiple = false });
        try
        {
            token.ThrowIfCancellationRequested();
            return folders.FirstOrDefault()?.Path is { IsAbsoluteUri: true, IsFile: true } uri ? uri.LocalPath : null;
        }
        finally
        {
            foreach (var folder in folders) folder.Dispose();
        }
    }

    private void OnEditorActionClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is AgentEditorActionViewModel action)
        {
            var viewModel = _viewModel ?? DataContext as AgentWorkspacesViewModel;
            if (viewModel is not null)
            {
                _context.Run(cancellationToken =>
                    viewModel.ExecuteEditorActionAsync(action, cancellationToken));
            }
        }
    }

    private void OnWorkspaceItemTapped(object? sender, TappedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not AgentWorkspaceRecord workspace)
        {
            return;
        }

        var viewModel = _viewModel ?? DataContext as AgentWorkspacesViewModel;
        viewModel?.ActivateWorkspace(workspace);
        if (viewModel?.IsCompactLayout == true)
        {
            FocusWorkspaceDisplayName();
        }
    }

    private void FocusWorkspaceDisplayName()
    {
        _context.Queue(
            () => WorkspaceDisplayNameTextBox.Focus(),
            DispatcherPriority.Background);
    }

    private void OnContextFailed(Exception exception)
        => (_viewModel ?? DataContext as AgentWorkspacesViewModel)?.ReportPresentationFailure(exception);
}
