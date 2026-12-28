using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Microsoft.Extensions.DependencyInjection;
using Sunder.Generated.Packages.Younics_Sunder_Package_Maker_Services;
using Sunder.Package.Agent.Shared.Presentation;
using Sunder.Sdk.Packaging;

namespace Sunder.Package.Agent.Builder;

public sealed class BuilderSettingsViewModel(IBuilderRuntimeService runtime)
{
    internal ValueTask<BuilderPairedProjects> ReadAsync(CancellationToken token)
        => BuilderContent.ReadAsync<BuilderPairedProjects>(runtime.PairedProjectsAsync(token), token);
}

[SunderPackageSettingsView(ViewModel = typeof(BuilderSettingsViewModel))]
public sealed partial class BuilderSettingsView : UserControl, IDisposable
{
    private PresentationTaskScope? _visible;

    public BuilderSettingsView() => InitializeComponent();
    [ActivatorUtilitiesConstructor]
    public BuilderSettingsView(BuilderSettingsViewModel model) : this() => DataContext = model;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _visible ??= new(PresentationTaskScope.PropagateExpectedFailure, PresentationDispatcher.Capture().ShutdownToken);
        Read();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Dispose();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnRefresh(object? sender, RoutedEventArgs e) => Read();

    private void Read()
    {
        if (DataContext is not BuilderSettingsViewModel model || !Refresh.IsEnabled) return;
        _visible?.Run(async token =>
        {
            Refresh.IsEnabled = false;
            try
            {
                var catalog = await model.ReadAsync(token);
                if (token.IsCancellationRequested) return;
                Dotnet.Text = catalog.DotnetSdk ?? "Unavailable";
                Node.Text = catalog.Node is null ? "Unavailable" : $"{catalog.Node} · npm {catalog.Npm}";
            }
            catch (Exception error) when (PresentationExceptionPolicy.IsExpectedOperationFailure(error))
            {
                if (!token.IsCancellationRequested) Dotnet.Text = Node.Text = "Couldn’t reach Package Maker.";
            }
            finally { if (!token.IsCancellationRequested) Refresh.IsEnabled = true; }
        });
    }

    public void Dispose()
    {
        _visible?.Dispose();
        _visible = null;
        Refresh.IsEnabled = true;
    }
}
