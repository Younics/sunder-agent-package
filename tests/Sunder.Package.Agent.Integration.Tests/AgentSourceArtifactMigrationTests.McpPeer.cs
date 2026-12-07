using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Sunder.Package.Agent.Tests;

public sealed partial class AgentSourceArtifactMigrationTests
{
    private sealed class McpLoopbackPeer : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly List<Task> _requests = [];
        private readonly Task _serve;
        private readonly bool _verifyEditedCredentials;
        private readonly bool _legacySse;
        private readonly TaskCompletionSource<Stream> _events = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int LegacyMessagePosts;
        internal int DiscoveryCalls;
        internal int ToolCalls;
        internal TaskCompletionSource BlockedCall { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal string Endpoint { get; }
        internal McpLoopbackPeer(bool verifyEditedCredentials = false, bool legacySse = false)
        {
            _verifyEditedCredentials = verifyEditedCredentials;
            _legacySse = legacySse;
            var reservation = new TcpListener(IPAddress.Loopback, 0);
            reservation.Start();
            var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
            reservation.Stop();
            Endpoint = $"http://127.0.0.1:{port}/mcp";
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            _serve = Serve();
        }
        private async Task Serve()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var context = await _listener.GetContextAsync().WaitAsync(_stop.Token);
                    _requests.Add(Handle(context));
                }
            }
            catch (Exception error) when (_stop.IsCancellationRequested && error is OperationCanceledException or HttpListenerException or ObjectDisposedException) { }
        }
        private async Task Handle(HttpListenerContext context)
        {
            try
            {
                if (_legacySse && context.Request.HttpMethod == "GET")
                {
                    context.Response.ContentType = "text/event-stream";
                    context.Response.SendChunked = true;
                    await SendEvent(context.Response.OutputStream, "endpoint", "/messages");
                    _events.SetResult(context.Response.OutputStream);
                    await Task.Delay(Timeout.InfiniteTimeSpan, _stop.Token);
                    return;
                }
                if (context.Request.HttpMethod != "POST") { context.Response.StatusCode = 405; return; }
                if (context.Request.ContentLength64 < 0) { context.Response.StatusCode = 411; return; }
                if (_verifyEditedCredentials)
                {
                    Assert.Equal("kept-canary", context.Request.Headers["X-Fixture-KEEP"]);
                    Assert.Equal("***", context.Request.Headers["X-Fixture-REPLACE"]);
                    Assert.Null(context.Request.Headers["X-Fixture-DELETE"]);
                }
                else Assert.Equal("test-secret", context.Request.Headers["X-Fixture-Secret"]);
                Assert.StartsWith("application/json", context.Request.ContentType, StringComparison.OrdinalIgnoreCase);
                if (_legacySse && context.Request.Url!.AbsolutePath == "/mcp") { context.Response.StatusCode = 405; return; }
                if (_legacySse) Interlocked.Increment(ref LegacyMessagePosts);
                else Assert.Contains("text/event-stream", context.Request.Headers["Accept"], StringComparison.OrdinalIgnoreCase);
                if (context.Request.ContentLength64 > 1024 * 1024) { context.Response.StatusCode = 413; return; }
                using var received = new MemoryStream();
                await context.Request.InputStream.CopyToAsync(received, _stop.Token);
                Assert.Equal(received.Length, context.Request.ContentLength64);
                using var request = JsonDocument.Parse(received.ToArray());
                var value = request.RootElement;
                if (!value.TryGetProperty("id", out var id)) { context.Response.StatusCode = 202; return; }
                var method = value.GetProperty("method").GetString();
                object result;
                if (method == "server/discover")
                {
                    Assert.Equal("2026-07-28", context.Request.Headers["MCP-Protocol-Version"]);
                    Interlocked.Increment(ref DiscoveryCalls);
                    result = new
                    {
                        supportedVersions = new[] { "2026-07-28" },
                        capabilities = new { tools = new { listChanged = false } },
                        _meta = new Dictionary<string, object>
                        {
                            ["io.modelcontextprotocol/serverInfo"] = new { name = "sunder-artifact-test", version = "1.0.0" },
                        },
                    };
                }
                else if (method == "initialize") result = new
                {
                    protocolVersion = value.GetProperty("params").GetProperty("protocolVersion").GetString(),
                    capabilities = new { tools = new { listChanged = false } }, serverInfo = new { name = "sunder-artifact-test", version = "1.0.0" },
                };
                else if (method == "tools/list") result = new { tools = new[] { new
                {
                    name = "echo", description = "Echo artifact text", inputSchema = new { type = "object", properties = new { message = new { type = "string" } }, required = new[] { "message" } },
                    annotations = new { readOnlyHint = true },
                } } };
                else if (method == "tools/call")
                {
                    Interlocked.Increment(ref ToolCalls);
                    var message = value.GetProperty("params").GetProperty("arguments").GetProperty("message").GetString();
                    if (message == "reject-length") { context.Response.StatusCode = 411; return; }
                    if (message == "wait") { BlockedCall.TrySetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, _stop.Token); }
                    result = new { content = new[] { new { type = "text", text = "artifact:" + message } }, isError = false };
                }
                else throw new InvalidOperationException("Unexpected MCP fixture method: " + method);
                var resultNode = JsonSerializer.SerializeToNode(result)!;
                if (context.Request.Headers["MCP-Protocol-Version"] == "2026-07-28")
                {
                    resultNode["resultType"] = "complete";
                    if (method is "server/discover" or "tools/list")
                    {
                        // Match the SDK server's safe defaults for cacheable
                        // results, without changing legacy initialize responses.
                        resultNode["ttlMs"] = 0;
                        resultNode["cacheScope"] = "private";
                    }
                }
                var bytes = JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id = id.Clone(), result = resultNode });
                if (_legacySse)
                {
                    await SendEvent(await _events.Task.WaitAsync(_stop.Token), "message", Encoding.UTF8.GetString(bytes));
                    context.Response.StatusCode = 202;
                    return;
                }
                context.Response.ContentType = "application/json";
                context.Response.ContentLength64 = bytes.Length;
                await context.Response.OutputStream.WriteAsync(bytes, _stop.Token);
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            finally
            {
                if (_stop.IsCancellationRequested) context.Response.Abort();
                else context.Response.Close();
            }
        }
        private async Task SendEvent(Stream stream, string kind, string data)
        {
            await stream.WriteAsync(Encoding.UTF8.GetBytes($"event: {kind}\ndata: {data}\n\n"), _stop.Token);
            await stream.FlushAsync(_stop.Token);
        }
        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            try { await _serve; await Task.WhenAll(_requests); }
            // Windows response disposal still needs the listener's request queue.
            // Drain every accepted handler before closing that shared handle.
            finally { _listener.Close(); _stop.Dispose(); }
        }
    }
}
