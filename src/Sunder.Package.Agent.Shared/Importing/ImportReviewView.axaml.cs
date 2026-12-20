using Avalonia.Controls;
using Sunder.Sdk.Packaging;

namespace Sunder.Package.Agent.Shared.Importing;

[SunderPackageCodeRole(SunderPackageCodeRole.App)]
public sealed partial class ImportReviewView : UserControl
{
    public ImportReviewView() => InitializeComponent();
}
