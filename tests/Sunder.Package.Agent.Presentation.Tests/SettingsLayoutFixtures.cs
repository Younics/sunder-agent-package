extern alias BuilderApp;
extern alias McpApp;
extern alias SkillsApp;

using BuilderApp::Sunder.Package.Agent.Builder;
using Mcp = McpApp::Sunder.Package.Agent.Mcp;
using McpPreview = McpApp::Sunder.Package.Agent.Shared.Importing.ImportPreview;
using SkillPreview = SkillsApp::Sunder.Package.Agent.Shared.Importing.ImportPreview;
using ParsedMcpServerConfiguration = McpApp::Sunder.Package.Agent.Mcp.ParsedMcpServerConfiguration;
using McpApp::Sunder.Package.Agent.Mcp.Runtime;
using McpApp::Sunder.Package.Agent.Mcp.Services;
using SkillsApp::Sunder.Package.Agent.Skills.Runtime;
using SkillsApp::Sunder.Package.Agent.Skills.Services;

namespace Sunder.Package.Agent.Presentation.Tests;

// Observation-only fixtures: no live Runtime, files, network, SDK jobs or project mutations.
internal static class SettingsLayoutFixtures
{
    internal sealed class McpGateway : IMcpManagementGateway, McpApp::Sunder.Package.Agent.Shared.Presentation.IOwnerStreamAvailability
    {
        public event Action? ServersChanged { add { } remove { } }
        public event Action? StatusChanged { add { } remove { } }
        public int CommonImports { get; private set; }
        public int FileImports { get; private set; }
        public IReadOnlyList<Mcp.ConfiguredMcpServerRecord> Servers { get; set; } = [];
        public McpConnectionPresentation? DiscoveryResult { get; set; }
        internal Task? HoldReads { get; set; }
        public Func<Mcp.ConfiguredMcpServerRecord, CancellationToken, Task>? BeforeConnect { get; init; }
        public bool IsOwnerStreamAvailable { get; private set; } = true;
        public event Action<bool>? OwnerStreamAvailabilityChanged;
        internal void SetAvailable(bool available)
        {
            IsOwnerStreamAvailable = available;
            OwnerStreamAvailabilityChanged?.Invoke(available);
        }
        public bool SignedIn { get; private set; }
        private bool _connected;
        public IReadOnlyList<McpCatalogDiagnostic> Diagnostics => [];
        public Task<IReadOnlyList<McpServerSummary>> ListAsync(CancellationToken cancellationToken = default)
            => ReturnSnapshot<IReadOnlyList<McpServerSummary>>(Servers.Select(server => new McpServerSummary(server,
                _connected ? DiscoveryResult?.Status.Kind ?? McpConnectionStatusKind.Connected : McpConnectionStatusKind.Idle)).ToArray());
        private async Task<T> ReturnSnapshot<T>(T value)
        {
            if (HoldReads is { } release) await release;
            return value;
        }
        public Task<McpConfigurationImportResult> InitializeAsync(CancellationToken cancellationToken = default) => Task.FromResult(new McpConfigurationImportResult(0, 0, []));
        public IReadOnlyList<int>? Imported { get; private set; }
        public int Discards { get; private set; }
        public Task<McpPreview> PreviewCommonAsync(CancellationToken cancellationToken = default)
        {
            CommonImports++;
            return ReturnSnapshot(new McpPreview(Guid.NewGuid(), [
                new("calendar", "calendar", ".claude/mcp.json", false),
                new("docs", "docs", "opencode/opencode.jsonc", true)
            ], 1, true));
        }
        public Task<McpPreview> PreviewFileAsync(string filePath, CancellationToken cancellationToken = default)
        {
            FileImports++;
            return Task.FromResult(new McpPreview(Guid.NewGuid(), [new("local", "local", "config.json", false)]));
        }
        public Task<McpConfigurationImportResult> ApplyImportAsync(Guid id, IReadOnlyList<int> indexes, CancellationToken cancellationToken = default)
        {
            Imported = indexes;
            return Task.FromResult(new McpConfigurationImportResult(indexes.Count, 0, []));
        }
        public Task DiscardImportAsync(Guid id, CancellationToken cancellationToken = default) { Discards++; return Task.CompletedTask; }
        public Task<McpEditorDocument> LoadDocumentAsync(string serverId, CancellationToken cancellationToken = default)
        {
            var server = Servers.Single(server => server.ServerId == serverId);
            return ReturnSnapshot(new McpEditorDocument(Mcp.McpConfigurationDocument.BuildRedactedEditorText(server), server, [], []));
        }
        public Task<McpEditorDocument> SaveAsync(ParsedMcpServerConfiguration parsed, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteAsync(string serverId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public async Task<McpConnectionPresentation> DiscoverAsync(Mcp.ConfiguredMcpServerRecord server, bool reconnect, CancellationToken cancellationToken)
        {
            if (BeforeConnect != null) await BeforeConnect(server, cancellationToken);
            _connected = true;
            return await GetPresentationAsync(server, cancellationToken);
        }
        public Task<McpConnectionPresentation> DisconnectAsync(string serverId, CancellationToken cancellationToken = default)
        {
            _connected = false;
            return GetPresentationAsync(Servers.Single(server => server.ServerId == serverId), cancellationToken);
        }
        public Task<McpConnectionPresentation> GetPresentationAsync(Mcp.ConfiguredMcpServerRecord server, CancellationToken cancellationToken = default)
        {
            if (_connected && DiscoveryResult is { } result)
            {
                return ReturnSnapshot(result with { HasAuthorization = SignedIn, Revision = Mcp.McpServerRevision.Of(server) });
            }
            return ReturnSnapshot(new McpConnectionPresentation(
                new(server.ServerId, _connected ? McpConnectionStatusKind.Connected : McpConnectionStatusKind.Idle,
                    _connected ? "Connected" : "Not connected", _connected ? 1 : 0, ToolCount: _connected ? 1 : null, ToolNames: _connected ? ["echo"] : null),
                _connected ? "1 tool available." : string.Empty, string.Empty) { HasAuthorization = SignedIn, Revision = Mcp.McpServerRevision.Of(server) });
        }
        public Task AuthorizeAsync(Mcp.ConfiguredMcpServerRecord server, CancellationToken cancellationToken)
        {
            SignedIn = true;
            return Task.CompletedTask;
        }
        public Task<McpConnectionPresentation> ClearAuthorizationAsync(Mcp.ConfiguredMcpServerRecord server, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    internal sealed class SkillGateway : ISkillManagementGateway
    {
        public event Action? SkillsChanged { add { } remove { } }
        public Task<IReadOnlyList<InstalledSkillRecord>> ListAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<InstalledSkillRecord>>([]);
        public Task<SkillPreview> PreviewCommonAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new SkillPreview(Guid.NewGuid(), [
                new("docs", "Documentation", "~/.agents/skills/docs", true),
                new("docs", "Documentation", "~/.claude/skills/docs", true),
                new("charts", "Charts", "~/.config/opencode/skills/charts", false)]));
        public Task<SkillPreview> PreviewGitHubAsync(string url, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SkillPreview> PreviewLocalAsync(string folderPath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<InstalledSkillRecord>> ApplyImportAsync(Guid id, IReadOnlyList<int> indexes, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task DiscardImportAsync(Guid id, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteAsync(string skillId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    internal sealed class SdkBackend : IBuilderBackend
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Checks;
        public async Task<BuilderToolchainStatus> GetToolchainsAsync(BuilderProjectKind kind, bool checkUpdates, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref Checks) == 2) Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            var version = kind == BuilderProjectKind.Dotnet ? "10.0.204" : "24.18.1";
            return new(kind, [new() { Kind = kind, Version = version, ExecutablePath = "/synthetic/sdk/" + (kind == BuilderProjectKind.Dotnet ? "dotnet" : "node"),
                RootPath = "/synthetic/sdk", IsHealthy = true, IsManaged = false, NpmVersion = kind == BuilderProjectKind.Node ? "11.0.0" : null }],
                version, DateTimeOffset.UtcNow, false, null);
        }
        public Task<IReadOnlyList<BuilderProjectInspection>> DiscoverAsync(string folder, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<BuilderProjectInspection> InspectAsync(string entryPoint, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<BuilderRecordedJobRecovery?> RecoverRecordedJobAsync(BuilderJobReservation reservation, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
