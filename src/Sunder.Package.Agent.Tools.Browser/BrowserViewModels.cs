using Sunder.Sdk.Packaging;
using Sunder.Sdk.Services;

namespace Sunder.Package.Agent.Tools.Browser;

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
public sealed record BrowserViewTarget(Guid SessionId, Guid TabId, string Document,
    [property: SunderValueConstraints(Minimum = "200", Maximum = "2048")] int Width,
    [property: SunderValueConstraints(Minimum = "200", Maximum = "2048")] int Height)
{
    internal const int MaximumFrameBytes = 2 * 1024 * 1024;
}

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
public sealed record BrowserViewTab(BrowserViewTarget Target, string Address, bool IsPreview, string? Title = null);

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
public sealed record BrowserPanelRequest(Guid RequestId, Guid SessionId, Guid TabId);

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
public sealed record BrowserViewInput(BrowserViewTarget Target, string Action, int X = 0, int Y = 0,
    int DeltaX = 0, int DeltaY = 0, string? Value = null);
