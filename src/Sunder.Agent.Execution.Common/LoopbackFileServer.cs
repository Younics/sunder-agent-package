#if SUNDER_AGENT_PACKAGE_MODELS
using System.Net;
using System.Net.Sockets;
using System.Text;
using Sunder.Package.Agent.Contracts.Models;

namespace Sunder.Agent.Execution.Common;

/// <summary>Serves static assets through an already verified directory handle for the lifetime of one ticket.</summary>
internal static class LoopbackFileServer
{
    internal static async ValueTask<AgentShellCommandResult> RunAsync(LocalSecureRoot root, string directory,
        int port, long? timeoutSeconds, CommandOutputWindow output, CancellationToken stop)
    {
        if (timeoutSeconds is not (>= 1 and <= ProcessExecutionLimits.MaximumTimeoutSeconds))
            throw new ArgumentOutOfRangeException(nameof(timeoutSeconds));
        stop.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds.Value));
        // Own only the loopback socket, including on Windows where HTTP.sys
        // would require a system URL reservation for the chosen port.
        using var listener = new TcpListener(IPAddress.Loopback, port);
        if (OperatingSystem.IsWindows()) listener.ExclusiveAddressUse = true;
        var address = $"http://127.0.0.1:{port}/";
        try { listener.Start(backlog: 32); }
        catch (SocketException error) when (error.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
        {
            throw new InvalidOperationException($"Cannot listen at {address} Choose another port.", error);
        }
        stop.ThrowIfCancellationRequested();
        output.MarkStarted();
        output.Append($"Serving {address}\n");

        // Bound concurrent reads and drain them before the caller releases the directory.
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => ServeAsync(listener, root, deadline))).ConfigureAwait(false);
        stop.ThrowIfCancellationRequested();
        return new AgentShellCommandResult
        {
            ExitCode = 124, TimedOut = true, WasTruncated = false, WorkingDirectory = directory,
            Output = $"Server at {address} timed out after {timeoutSeconds} seconds.",
        };
    }

    private static async Task ServeAsync(TcpListener listener, LocalSecureRoot root, CancellationTokenSource lifetime)
    {
        var host = listener.LocalEndpoint.ToString()!;
        var buffer = new byte[64 * 1024];
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(lifetime.Token).ConfigureAwait(false); }
                catch (SocketException error) when (error.SocketErrorCode is SocketError.ConnectionAborted or SocketError.ConnectionReset)
                {
                    // A queued client disconnected before accept completed.
                    continue;
                }
                using (client)
                    await ServeClientAsync(client, host, root, buffer, lifetime.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task ServeClientAsync(TcpClient client, string host, LocalSecureRoot root, byte[] buffer, CancellationToken stop)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(stop);
        request.CancelAfter(TimeSpan.FromSeconds(15));
        try { await RespondAsync(client.GetStream(), host, root, buffer, request.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or SocketException)
        {
            // The client disconnected or the file changed during the read.
        }
    }

    private static async Task RespondAsync(NetworkStream stream, string host, LocalSecureRoot root, byte[] buffer, CancellationToken token)
    {
        var request = await LoopbackHttpRequest.ReadAsync(stream, buffer.AsMemory(0, 16 * 1024), host, token).ConfigureAwait(false);
        if (request is null)
        {
            await HeadersAsync("400 Bad Request").ConfigureAwait(false);
            return;
        }
        if (request.Method is not ("GET" or "HEAD"))
        {
            await HeadersAsync("405 Method Not Allowed").ConfigureAwait(false);
            return;
        }
        if (StaticWorkspaceAsset.Open(root, request.Path, token) is not { } asset)
        {
            await HeadersAsync("404 Not Found").ConfigureAwait(false);
            return;
        }

        await using var content = asset.Content;
        var length = content.Length;
        if (length > HostFileSystemLimits.MaxRangedReadBytes)
        {
            await HeadersAsync("413 Content Too Large").ConfigureAwait(false);
            return;
        }
        await HeadersAsync("200 OK", length, asset.ContentType).ConfigureAwait(false);
        if (request.Method == "HEAD") return;
        while (length > 0)
        {
            var chunk = buffer.AsMemory(0, (int)Math.Min(length, buffer.Length));
            await content.ReadExactlyAsync(chunk, token).ConfigureAwait(false);
            await stream.WriteAsync(chunk, token).ConfigureAwait(false);
            length -= chunk.Length;
        }

        ValueTask HeadersAsync(string status, long size = 0, string type = "text/plain")
        {
            var headers = $"HTTP/1.1 {status}\r\nContent-Length: {size}\r\nContent-Type: {type}\r\n"
                + "Allow: GET, HEAD\r\nConnection: close\r\nCache-Control: no-store\r\n"
                + "X-Content-Type-Options: nosniff\r\nCross-Origin-Resource-Policy: same-origin\r\n\r\n";
            return stream.WriteAsync(Encoding.ASCII.GetBytes(headers), token);
        }
    }
}
#endif
