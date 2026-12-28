using CommunityToolkit.Mvvm.ComponentModel;
using Sunder.Package.Agent.Mcp.Services;
using Sunder.Sdk.Packaging;

namespace Sunder.Package.Agent.Mcp;

[SunderPackageCodeRole(SunderPackageCodeRole.App)]
public sealed class McpServerRow(ConfiguredMcpServerRecord server) : ObservableObject
{
    internal ConfiguredMcpServerRecord Server { get; } = server;
    public string ServerId => Server.ServerId;
    public string DisplayName => Server.DisplayName;
    public bool IsEnabled => Server.IsEnabled;
    public string DisabledLabel => Server.SourceKind == Runtime.McpDraftKey.Source ? "Draft · Review on Host" : "Disabled";
    public int PersistenceVersion => Server.PersistenceVersion;
    internal McpConnectionStatusKind WorkerStatus { get; set; }
    public string Status { get; private set; } = "Disconnected";
    public string AccessibleName => $"{DisplayName} — {Status}";
    public bool Connected => Status == "Connected";
    public bool Processing => Status == "Processing";
    public bool Failed => Status == "Failed";

    internal void Update(bool available, bool pending)
    {
        var status = !available ? "Unavailable" : pending ? "Processing" : WorkerStatus switch
        {
            McpConnectionStatusKind.Connecting or McpConnectionStatusKind.DiscoveringTools => "Processing",
            McpConnectionStatusKind.Connected => "Connected",
            McpConnectionStatusKind.Error => "Failed",
            _ => "Disconnected",
        };
        if (Status == status) return;
        Status = status;
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(AccessibleName));
        OnPropertyChanged(nameof(Connected));
        OnPropertyChanged(nameof(Processing));
        OnPropertyChanged(nameof(Failed));
    }
}
