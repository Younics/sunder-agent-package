#if SUNDER_AGENT_PACKAGE_MODELS
using System.Text;

namespace Sunder.Agent.Execution.Common;

// One bounded, origin-form request per connection. Never proxy, upgrade, or
// interpret a body or a second request on the same socket.
internal sealed record LoopbackHttpRequest(string Method, string Path)
{
    internal static async ValueTask<LoopbackHttpRequest?> ReadAsync(Stream stream, Memory<byte> buffer,
        string host, CancellationToken token)
    {
        var used = 0;
        while (used < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer[used..], token).ConfigureAwait(false);
            if (read == 0) return null;
            var start = Math.Max(used - 3, 0);
            used += read;
            var end = buffer.Span[start..used].IndexOf("\r\n\r\n"u8);
            if (end >= 0) return Parse(Encoding.Latin1.GetString(buffer.Span[..(start + end)]), host);
        }
        return null;
    }

    private static LoopbackHttpRequest? Parse(string headers, string host)
    {
        var lines = headers.Split("\r\n");
        if (lines[0].Split(' ') is not [var method, var path, "HTTP/1.1" or "HTTP/1.0"]
            || !path.StartsWith('/') || path.Any(c => c is < '!' or > '~')) return null;

        var foundHost = false;
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0 || line.Any(char.IsControl) || line[..colon].Contains(' ')) return null;
            var name = line[..colon];
            if (name.Equals("Host", StringComparison.OrdinalIgnoreCase))
            {
                if (foundHost || line[(colon + 1)..].Trim() != host) return null;
                foundHost = true;
            }
            if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
                || (method is "GET" or "HEAD" && name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                    && line[(colon + 1)..].Trim() != "0")) return null;
        }
        return foundHost ? new(method, path) : null;
    }
}
#endif
