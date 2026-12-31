extern alias McpApp;

using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using McpApp::Sunder.Package.Agent.Mcp;
using McpApp::Sunder.Package.Agent.Mcp.Runtime;
using McpApp::Sunder.Package.Agent.Mcp.Services;
using Sunder.Sdk.Rpc;
using Xunit;

namespace Sunder.Package.Agent.Tests;

public sealed partial class AgentSourceArtifactMigrationTests
{
    // Only this scenario enables host data frames. The two workers share fixture state/secrets,
    // but get separate processes, temporary directories, content handles and connection pools.
    private sealed class McpProcessStorage
    {
        private readonly Dictionary<string, string> _state = new();
        private readonly Dictionary<string, string> _secrets = new();
        private readonly Dictionary<string, byte[]> _requests = new();
        public int SecretReads { get; private set; }
        internal object Input<T>(T parsed)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(parsed, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var id = "input_" + Guid.NewGuid().ToString("N");
            _requests.Add(id, bytes);
            return JsonSerializer.SerializeToElement(new SunderRpcContentReference(id, bytes.Length,
                Convert.ToHexStringLower(SHA256.HashData(bytes)), "application/json", "server.json",
                DateTimeOffset.UtcNow.AddMinutes(1), SunderRpcContentRepeatability.SingleUse), RegressionTestRpcValues.Json);
        }

        internal bool TryHandle(JsonElement message, string temporary, out object? response)
        {
            response = null;
            var key = message.TryGetProperty("key", out var property) ? property.GetString()! : "";
            switch (message.GetProperty("type").GetString())
            {
                case "worker.content-open":
                    var id = message.GetProperty("reference").GetProperty("id").GetString()!;
                    Assert.True(_requests.Remove(id, out var bytes));
                    var path = Path.Combine(temporary, id);
                    File.WriteAllBytes(path, bytes!);
                    response = new { handleId = id, filePath = path };
                    break;
                case "worker.content-release":
                    var handle = message.GetProperty("handleId").GetString()!;
                    Assert.StartsWith("input_", handle);
                    File.Delete(Path.Combine(temporary, handle));
                    break;
                case "worker.state-list":
                    var prefix = message.GetProperty("prefix").GetString() ?? "";
                    response = new { kind = "inline", keys = _state.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray() };
                    break;
                case "worker.state-get": response = new { kind = "inline", value = _state.GetValueOrDefault(key) }; break;
                case "worker.secrets-get":
                    SecretReads++;
                    response = new { kind = "inline", value = _secrets.GetValueOrDefault(key) };
                    break;
                case "worker.state-set": _state[key] = ReadInline(); break;
                case "worker.secrets-set": _secrets[key] = ReadInline(); break;
                case "worker.secrets-delete": _secrets.Remove(key); break;
                default: return false;
            }
            return true;

            string ReadInline() => message.GetProperty("value").GetProperty("value").GetString()!;
        }
    }

    private static async Task VerifyRestartedMcpCredentials(string root, string runtimeRoot, string workspace, JsonElement manifest)
    {
        await using var remote = new McpLoopbackPeer(verifyEditedCredentials: true);
        await using var sse = new McpLoopbackPeer(verifyEditedCredentials: true, legacySse: true);
        var storage = new McpProcessStorage();
        var ids = new[] { "modern", "legacy", "remote", "sse" };
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        McpDraftKey draftKey;
        await using (var writer = new PackageWorkerPeer(root, runtimeRoot, workspace, manifest, mcpStorage: storage))
        {
            await writer.Prepare();
            await writer.Activate();
            foreach (var id in ids)
            {
                var http = id is "remote" or "sse";
                var section = http ? "headers" : "env";
                var prefix = http ? "X-Fixture-" : "MCP_TEST_";
                var config = http ? new JsonObject { ["type"] = "remote", ["url"] = id == "sse" ? sse.Endpoint : remote.Endpoint }
                    : new JsonObject { ["type"] = "local", ["discoveryTimeout"] = 5000, ["command"] = new JsonArray(
                        BuilderSourceMigrationTests.DotnetBuildHost, typeof(McpStdioPeer).Assembly.Location, McpStdioPeer.Argument, id) };
                config[section] = new JsonObject
                {
                    [prefix + "KEEP"] = "kept-canary", [prefix + "REPLACE"] = "old-canary", [prefix + "DELETE"] = "deleted-canary",
                };
                var initial = McpConfigurationDocument.Parse(id, id, config.ToJsonString());
                await Project(writer, "save", storage.Input(initial));
                var reopened = (await Project(writer, "document", id)).Document!;
                var edited = JsonNode.Parse(reopened.Text)!;
                Assert.All(edited[section]!.AsObject(), entry => Assert.Equal("", (string?)entry.Value));
                Assert.Equal(3, (http ? reopened.SavedHeaders : reopened.SavedEnvironment).Length);
                edited[section]![prefix + "REPLACE"] = "***";
                edited[section]![prefix + "DELETE"] = null;
                var update = McpConfigurationDocument.Parse(id, id, edited.ToJsonString(), reopened.Server);
                await Project(writer, "save", storage.Input(update));
                var stale = await writer.InvokeError("mcp.management", "management", "save", storage.Input(update));
                Assert.Equal("mcp.management.failed", stale.GetProperty("code").GetString());
            }
            var draft = new McpDraftEdit("paired", """
                {"type":"remote","url":"https://example.invalid/mcp","enabled":true,"headers":{"X-Test":"draft-canary"}}
                """, null);
            var saved = (await Project(writer, "save-draft", storage.Input(draft))).Document!;
            Assert.False(saved.Server.IsEnabled);
            Assert.Equal(["X-Test"], saved.SavedHeaders);
            draftKey = McpDraftKey.Of(saved.Server);
            await writer.Shutdown();
        }
        await using var restarted = new PackageWorkerPeer(root, runtimeRoot, workspace, manifest, mcpStorage: storage);
        await restarted.Prepare();
        await restarted.Activate();
        var reads = storage.SecretReads;
        var paired = (await Project(restarted, "paired-catalog", new { })).Servers!;
        var restored = Assert.Single(paired, item => item.Server.Name == "paired").Server;
        Assert.Equal(draftKey, McpDraftKey.Of(restored));
        Assert.False(restored.IsEnabled);
        Assert.Equal(McpDraftKey.Source, restored.SourceKind);
        Assert.Equal(["X-Test"], restored.HeaderNames);
        Assert.All(paired.Where(item => item.Server != restored), item =>
        {
            Assert.Empty(item.Server.CommandParts);
            Assert.Null(item.Server.EndpointUrl);
            Assert.Empty(item.Server.HeaderNames);
            Assert.Empty(item.Server.EnvironmentVariableNames);
        });
        var disabled = await restarted.InvokeError("mcp.management", "management", "discover",
            new { serverId = restored.ServerId, reconnect = false });
        Assert.Equal("mcp.management.failed", disabled.GetProperty("code").GetString());
        Assert.Equal(reads, storage.SecretReads);
        var rows = (await Project(restarted, "catalog", new { })).Servers!;
        Assert.Equal(ids.Length + 1, rows.Count);
        Assert.All(rows.Where(row => row.Server.ServerId != restored.ServerId),
            row => Assert.Equal(McpConnectionStatusKind.Idle, row.Kind));
        Assert.Equal(reads, storage.SecretReads);
        var local = (await Project(restarted, "document", restored.ServerId)).Document!;
        Assert.Equal(["X-Test"], local.SavedHeaders);
        var adopted = (await Project(restarted, "save", storage.Input(McpConfigurationDocument.Parse(
            restored.ServerId, restored.Name, local.Text, local.Server)))).Document!;
        Assert.Null(adopted.Server.SourceKind);
        Assert.False(adopted.Server.IsEnabled);
        Assert.Equal(["X-Test"], adopted.SavedHeaders);
        var denied = await restarted.InvokeError("mcp.management", "management", "delete-draft",
            storage.Input(McpDraftKey.Of(adopted.Server)));
        Assert.Equal("mcp.management.failed", denied.GetProperty("code").GetString());
        var managed = Assert.Single((await Project(restarted, "paired-catalog", new { })).Servers!,
            item => item.Server.ServerId == adopted.Server.ServerId).Server;
        Assert.Null(managed.EndpointUrl);
        Assert.Empty(managed.HeaderNames);
        foreach (var id in ids)
        {
            var doc = (await Project(restarted, "document", id)).Document!;
            var http = id is "remote" or "sse";
            Assert.Equal(2, (http ? doc.SavedHeaders : doc.SavedEnvironment).Length);
            var result = (await Project(restarted, "discover", new { serverId = id, reconnect = false })).Presentation!;
            Assert.True(result.Status.Kind == McpConnectionStatusKind.Connected, result.Diagnostics);
            Assert.Equal(http ? "echo" : id + "_stdio", Assert.Single(result.Status.ToolNames!));
        }
        Assert.True(sse.LegacyMessagePosts >= 2);
        await restarted.Shutdown();

        async Task<McpProjection> Project(PackageWorkerPeer worker, string method, object request)
        {
            int before = worker.RegisteredContent.Count;
            await worker.Invoke("mcp.management", "management", method, request);
            var projection = Assert.Single(worker.RegisteredContent.Skip(before));
            Assert.DoesNotContain("canary", projection.GetRawText(), StringComparison.Ordinal);
            return projection.Deserialize<McpProjection>(json)!;
        }
    }
}
