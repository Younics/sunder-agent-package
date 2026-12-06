using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using AvaloniaEdit.Rendering;
using AvaloniaEdit.TextMate;
using Sunder.Package.Agent.Shared.Presentation;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Notifications;
using TextMateSharp.Grammars;

namespace Sunder.Package.Agent.Mcp;

[Sunder.Sdk.Packaging.SunderPackageSettingsView(ViewModel = typeof(AgentMcpSettingsViewModel))]
public partial class AgentMcpSettingsView : UserControl, IDisposable
{
    private readonly AdaptiveMasterDetail _adaptiveLayout;
    private readonly McpEditorSecretMask _secretMask = new();
    private PresentationOperationObserver _operations;
    private AgentMcpSettingsViewModel? _viewModel;
    private AgentMcpSettingsViewModel? _ownedViewModel;
    private bool _syncingEditor;
    private bool _syncingViewModel;
    private bool _disposed;

    public AgentMcpSettingsView()
    {
        _operations = PresentationOperationObserver.CreateUnreported("MCP config picker");
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        AttachedToVisualTree += OnAttachedToVisualTree;
        ConfigEditor.TextChanged += OnEditorTextChanged;
        _adaptiveLayout = new AdaptiveMasterDetail(
            this,
            McpAdaptiveLayout,
            McpListPane,
            McpEditorPane,
            isCompact =>
            {
                var viewModel = _viewModel ?? DataContext as AgentMcpSettingsViewModel;
                if (viewModel is not null)
                {
                    viewModel.IsCompactLayout = isCompact;
                }
            });
        ConfigureEditor();
    }

    public AgentMcpSettingsView(AgentMcpSettingsViewModel viewModel)
        : this()
    {
        _ownedViewModel = viewModel;
        DataContext = viewModel;
    }

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public AgentMcpSettingsView(
        AgentMcpSettingsViewModel viewModel,
        IPackageContext packageContext,
        IPackageNotificationService notifications)
        : this(viewModel)
    {
        _operations.Dispose();
        _operations = new PresentationOperationObserver(
            packageContext,
            notifications,
            "MCP config picker");
    }

    private void ConfigureEditor()
    {
        ConfigEditor.TextArea.TextView.ElementGenerators.Add(_secretMask);
        ConfigEditor.TextArea.TextView.Bind(TextView.LinkTextForegroundBrushProperty, this.GetResourceObservable("Sunder.Brush.Accent"));
        var registryOptions = new RegistryOptions(ThemeName.DarkPlus);
        var textMateInstallation = ConfigEditor.InstallTextMate(registryOptions);
        var language = registryOptions.GetLanguageByExtension(".json");
        if (language is null)
        {
            return;
        }

        textMateInstallation.SetGrammar(registryOptions.GetScopeByLanguageId(language.Id));
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_viewModel is INotifyPropertyChanged previousViewModel)
        {
            previousViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        _viewModel = DataContext as AgentMcpSettingsViewModel;
        if (_viewModel is INotifyPropertyChanged currentViewModel)
        {
            currentViewModel.PropertyChanged += OnViewModelPropertyChanged;
        }

        ApplyViewModelText();
        RefreshSecretMask();
    }

    private void OnAttachedToVisualTree(object? sender, Avalonia.VisualTreeAttachmentEventArgs e)
    {
        _adaptiveLayout.Apply();
        ApplyViewModelText();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _operations.Dispose();
        _adaptiveLayout.Dispose();
        DataContextChanged -= OnDataContextChanged;
        AttachedToVisualTree -= OnAttachedToVisualTree;
        ConfigEditor.TextChanged -= OnEditorTextChanged;
        ConfigEditor.TextArea.TextView.ElementGenerators.Remove(_secretMask);
        ConfigEditor.Text = string.Empty;
        ConfigEditor.Document.UndoStack.ClearAll();
        if (_viewModel is INotifyPropertyChanged viewModel)
        {
            viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        DataContext = null;
        _viewModel = null;
        _ownedViewModel?.Dispose();
        _ownedViewModel = null;
    }

    private void OnImportConfigFileClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var viewModel = _viewModel ?? DataContext as AgentMcpSettingsViewModel;
        if (viewModel is null)
        {
            return;
        }

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel?.StorageProvider is null)
        {
            return;
        }

        _operations.Submit(
            new PresentationOperation(
                "mcp.pick-config-file",
                "The MCP configuration file could not be selected or imported."),
            async cancellationToken =>
            {
                var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = "Select MCP Config File",
                    AllowMultiple = false,
                    FileTypeFilter =
                    [
                        new FilePickerFileType("MCP config files")
                        {
                            Patterns = ["*.json", "*.jsonc"],
                        },
                    ],
                });
                cancellationToken.ThrowIfCancellationRequested();
                if (_disposed || !ReferenceEquals(DataContext, viewModel))
                {
                    return;
                }

                var file = files.FirstOrDefault();
                if (file is not null)
                {
                    await viewModel.ImportConfigurationFileAsync(file.Path.LocalPath);
                }
            });
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AgentMcpSettingsViewModel.EditorText))
        {
            ApplyViewModelText();
        }
        if (e.PropertyName == nameof(AgentMcpSettingsViewModel.LoadedDocument))
        {
            ConfigEditor.Document.UndoStack.ClearAll();
            RefreshSecretMask();
        }
    }

    private void OnEditorTextChanged(object? sender, EventArgs e)
    {
        RefreshSecretMask();
        if (_viewModel is null || _syncingEditor)
        {
            return;
        }

        var editorText = ConfigEditor.Text ?? string.Empty;
        if (string.Equals(_viewModel.EditorText, editorText, StringComparison.Ordinal))
        {
            return;
        }

        _syncingViewModel = true;
        _viewModel.EditorText = editorText;
        _syncingViewModel = false;
    }

    private void RefreshSecretMask()
    {
        _secretMask.Update(ConfigEditor.Text ?? string.Empty, _viewModel?.LoadedDocument);
        ConfigEditor.TextArea.TextView.Redraw();
    }

    private void ApplyViewModelText()
    {
        if (_viewModel is null || _syncingViewModel)
        {
            return;
        }

        var editorText = _viewModel.EditorText ?? string.Empty;
        if (string.Equals(ConfigEditor.Text, editorText, StringComparison.Ordinal))
        {
            return;
        }

        _syncingEditor = true;
        ConfigEditor.Text = editorText;
        _syncingEditor = false;
    }
}
