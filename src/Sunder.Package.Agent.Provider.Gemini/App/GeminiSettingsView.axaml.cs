using Avalonia.Controls;

namespace Sunder.Package.Agent.Provider.Gemini;

[Sunder.Sdk.Packaging.SunderPackageSettingsView(ViewModel = typeof(GeminiSettingsViewModel))]
public partial class GeminiSettingsView : UserControl, IDisposable
{
    private int _disposed;

    public GeminiSettingsView()
    {
        InitializeComponent();
    }

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public GeminiSettingsView(GeminiSettingsViewModel viewModel)
        : this()
    {
        DataContext = viewModel;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        DataContext = null;
    }
}
