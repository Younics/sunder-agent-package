extern alias McpWorker;

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using McpWorker::Sunder.Package.Agent.Mcp.Services;
using Xunit;

namespace Sunder.Package.Agent.Tests;

public sealed class McpJsonRequestTests
{
    [Fact]
    public async Task FirstDispatchHasExactUtf8LengthAndDoesNotReplayOn411()
    {
        var bytes = Encoding.UTF8.GetBytes("""{"message":"漢字 ☃"}""");
        var peer = new LengthCheckingPeer(bytes);
        using var client = new HttpMessageInvoker(new McpJsonRequestHandler(peer));
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://example.invalid/messages") { Content = new StreamingJson(bytes) };
        request.Headers.TransferEncodingChunked = true;
        using var response = await client.SendAsync(request, CancellationToken.None);
        Assert.Equal(HttpStatusCode.LengthRequired, response.StatusCode);
        Assert.Equal(1, peer.Requests);
        Assert.Equal(1, ((StreamingJson)request.Content).Writes);
    }

    [Fact]
    public async Task CancelledSerializationNeverReachesThePeer()
    {
        using var cancel = new CancellationTokenSource();
        var peer = new LengthCheckingPeer([]);
        using var client = new HttpMessageInvoker(new McpJsonRequestHandler(peer));
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://example.invalid/mcp")
            { Content = new StreamingJson([], cancel) };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.SendAsync(request, cancel.Token));
        Assert.Equal(0, peer.Requests);
    }

    private sealed class LengthCheckingPeer(byte[] bytes) : HttpMessageHandler
    {
        internal int Requests { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            Assert.Equal(bytes.LongLength, request.Content!.Headers.ContentLength);
            Assert.NotEqual(true, request.Headers.TransferEncodingChunked);
            Assert.Equal(bytes, await request.Content.ReadAsByteArrayAsync(token));
            return new(HttpStatusCode.LengthRequired);
        }
    }

    private sealed class StreamingJson : HttpContent
    {
        private readonly byte[] _bytes;
        private readonly CancellationTokenSource? _cancel;
        internal int Writes { get; private set; }
        internal StreamingJson(byte[] bytes, CancellationTokenSource? cancel = null)
        {
            _bytes = bytes;
            _cancel = cancel;
            Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        }
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => SerializeToStreamAsync(stream, context, CancellationToken.None);
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token)
        {
            Writes++;
            _cancel?.Cancel();
            token.ThrowIfCancellationRequested();
            await stream.WriteAsync(_bytes, token);
        }
    }
}
