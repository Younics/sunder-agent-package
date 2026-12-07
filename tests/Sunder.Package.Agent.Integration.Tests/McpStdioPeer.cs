using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sunder.Package.Agent.Tests;

internal static class McpStdioPeer
{
    internal const string Argument = "--mcp-stdio-peer";

    internal static async Task<int> RunAsync(bool modern)
    {
        if (Environment.GetEnvironmentVariable("MCP_TEST_KEEP") != "kept-canary"
            || Environment.GetEnvironmentVariable("MCP_TEST_REPLACE") != "***"
            || Environment.GetEnvironmentVariable("MCP_TEST_DELETE") != null)
            return 2;

        var capabilities = new { tools = new { } };
        var info = new { name = "stdio-test", version = "1.0.0" };
        var probed = false;
        var initialized = false;
        while (await Console.In.ReadLineAsync() is { } line)
        {
            using var message = JsonDocument.Parse(line);
            var request = message.RootElement;
            if (!request.TryGetProperty("id", out var id)) continue;
            object result;
            switch (request.GetProperty("method").GetString())
            {
                case "server/discover":
                    probed = true;
                    if (!modern) continue; // A silent legacy peer keeps reading the same stdin.
                    result = new { supportedVersions = new[] { "2026-07-28" }, capabilities,
                        _meta = new Dictionary<string, object> { ["io.modelcontextprotocol/serverInfo"] = info } };
                    break;
                case "initialize" when probed && !modern:
                    initialized = true;
                    result = new { protocolVersion = request.GetProperty("params").GetProperty("protocolVersion").GetString(), capabilities, serverInfo = info };
                    break;
                case "tools/list" when probed && (modern || initialized):
                    result = new { tools = new[] { new { name = modern ? "modern_stdio" : "legacy_stdio", inputSchema = new { type = "object" } } } };
                    break;
                default: return 3;
            }
            var payload = JsonSerializer.SerializeToNode(result)!;
            if (modern)
            {
                payload["resultType"] = "complete";
                payload["ttlMs"] = 0;
                payload["cacheScope"] = "private";
            }
            await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result = payload }));
        }
        return 0;
    }
}
