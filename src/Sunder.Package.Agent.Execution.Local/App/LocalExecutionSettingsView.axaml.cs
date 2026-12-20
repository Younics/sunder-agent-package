using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Sunder.Package.Agent.Shared.Presentation;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Notifications;

namespace Sunder.Package.Agent.Execution.Local;

[Sunder.Sdk.Packaging.SunderPackageSettingsView(ViewModel = typeof(LocalExecutionSettingsViewModel))]
public partial class LocalExecutionSettingsView : UserControl, IDisposable
{
    private static readonly SystemPermissionTarget Management = new(SystemPermission.AppManagement);
    private readonly IPackageSystemPermissions? _permissions;
    private bool _setupAcknowledged;
    private PresentationOperationObserver _operations;
    private bool _disposed;

    public LocalExecutionSettingsView()
    {
        _operations = PresentationOperationObserver.CreateUnreported("Local executable picker");
        InitializeComponent();
    }

    public LocalExecutionSettingsView(LocalExecutionSettingsViewModel viewModel)
        : this()
    {
        DataContext = viewModel;
    }

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public LocalExecutionSettingsView(
        LocalExecutionSettingsViewModel viewModel,
        IPackageContext packageContext,
        IPackageNotificationService notifications,
        IPackageSystemPermissions permissions)
        : this(viewModel)
    {
        _permissions = permissions;
        _operations.Dispose();
        _operations = new PresentationOperationObserver(
            packageContext,
            notifications,
            "Local execution settings");
    }

    protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_disposed || _permissions is null) return;
        _operations.Submit(new("local-execution.check-management", "Could not check App Management availability."),
            async token => ShowManagement(await _permissions.CheckAsync(Management, token)));
    }

    private void ShowManagement(SystemPermissionResult result)
    {
        if (_disposed) return;
        AppManagementSection.IsVisible = result.CanOpenSettings;
        _setupAcknowledged = result.SetupAcknowledged;
        AppManagementButton.Content = _setupAcknowledged ? "Review in System Settings" : "Set up App Management";
    }

    private void OnAppManagementClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_disposed || _permissions is null || !AppManagementSection.IsVisible || !AppManagementButton.IsEnabled) return;
        _operations.Submit(new("local-execution.manage-apps", "Could not open App Management settings."), async token =>
        {
            AppManagementButton.IsEnabled = false;
            try
            {
                // Done acknowledges the guide. macOS cannot confirm this grant silently.
                if (_setupAcknowledged)
                {
                    if (!await _permissions.OpenSettingsAsync(Management, token))
                        throw new InvalidOperationException("App Management settings are unavailable.");
                }
                else
                {
                    ShowManagement((await _permissions.RequestAsync([Management], cancellationToken: token)).Single());
                }
            }
            finally { if (!_disposed) AppManagementButton.IsEnabled = true; }
        });
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _operations.Dispose();
        DataContext = null;
    }

    private void OnChooseShellExecutableClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: LocalShellRowViewModel shell } || !shell.CanEdit)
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
                "local-execution.pick-shell",
                "The shell executable could not be selected."),
            async cancellationToken =>
            {
                var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = "Select shell executable",
                    AllowMultiple = false,
                });
                cancellationToken.ThrowIfCancellationRequested();
                if (_disposed || !ReferenceEquals((sender as Control)?.DataContext, shell))
                {
                    return;
                }

                var file = files.FirstOrDefault();
                if (file is not null)
                {
                    shell.ApplySelectedExecutablePath(file.Path.LocalPath);
                }
            });
    }
}
