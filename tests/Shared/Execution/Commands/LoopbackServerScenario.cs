using System.Net;
using System.Net.Sockets;
using System.Text;
using Xunit;

namespace Sunder.Package.Agent.Tests;

internal static class LoopbackServerScenario
{
    internal static async Task ExerciseAsync(string root, TargetCommandJobs jobs, CommandJobScope owner,
        Func<string, string, int, Guid> reserve, CancellationToken token)
    {
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
        var first = await StartAsync("one");
        var second = await StartAsync("two");
        Assert.Equal("one", await client.GetStringAsync(first.Url, token));
        Assert.Equal("two", await client.GetStringAsync(second.Url, token));
        using var request = new HttpRequestMessage(HttpMethod.Head, first.Url + "index.html?v=2");
        using var head = await client.SendAsync(request, token);
        Assert.Equal(HttpStatusCode.OK, head.StatusCode);
        Assert.Equal(3, head.Content.Headers.ContentLength);
        Assert.Empty(await head.Content.ReadAsByteArrayAsync(token));
        using var wrongHost = new HttpRequestMessage(HttpMethod.Get, first.Url);
        wrongHost.Headers.Host = "example.test";
        using var refused = await client.SendAsync(wrongHost, token);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        var address = new Uri(first.Url);
        var headers = $"GET / HTTP/1.1\r\nHost: {address.Authority}\r\n";
        await ExpectBadRequestAsync(headers + $"Host: {address.Authority}\r\n\r\n");
        await ExpectBadRequestAsync(headers + "Transfer-Encoding: chunked\r\n\r\n");
        // No terminator or EOF: reject as soon as the header budget is exhausted.
        await ExpectBadRequestAsync((headers + "X-Long: ").PadRight(16 * 1024, 'a'));

        // Both listeners stay up while an ordinary command takes the writer.
        var edit = reserve("echo revised > index.html", "two", 10);
        Assert.Equal(0, (await jobs.Start(owner, edit).WaitAsync(token)).ExitCode);
        Assert.Equal("revised", (await client.GetStringAsync(second.Url, token)).Trim());
        using var hidden = await client.GetAsync(first.Url + ".private.json", token);
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        using var put = await client.PutAsync(first.Url + "index.html", new StringContent("replace"), token);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, put.StatusCode);
        Assert.Equal("one", await client.GetStringAsync(first.Url, token));

        // Stop must drain an incomplete client read without waiting for the request deadline.
        using var idle = new TcpClient();
        await idle.ConnectAsync(IPAddress.Loopback, address.Port, token);
        await idle.GetStream().WriteAsync("GET / HTTP/1.1\r\n"u8.ToArray(), token);
        await jobs.CancelAsync(owner, first.Ticket).WaitAsync(TimeSpan.FromSeconds(5), token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.Work);
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetStringAsync(first.Url, token));
        Assert.Equal("revised", (await client.GetStringAsync(second.Url, token)).Trim());
        await jobs.CancelAsync(owner, second.Ticket).WaitAsync(token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.Work);

        async Task ExpectBadRequestAsync(string text)
        {
            using var connection = new TcpClient();
            await connection.ConnectAsync(IPAddress.Loopback, address.Port, token);
            var stream = connection.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes(text), token);
            using var reader = new StreamReader(stream);
            Assert.Equal("HTTP/1.1 400 Bad Request", await reader.ReadLineAsync(token));
        }

        async Task<(Guid Ticket, Task Work, string Url)> StartAsync(string directory)
        {
            var site = Directory.CreateDirectory(Path.Combine(root, directory)).FullName;
            await File.WriteAllTextAsync(Path.Combine(site, "index.html"), directory, token);
            await File.WriteAllTextAsync(Path.Combine(site, ".private.json"), "hidden", token);
            var port = AvailablePort();
            var ticket = reserve($"sunder:serve {port}", directory, 60);
            var work = jobs.Start(owner, ticket);
            var page = await jobs.ReadAsync(owner, ticket, 0, 256, TimeSpan.FromSeconds(20), token);
            if (page.IsComplete) await work;
            var url = $"http://127.0.0.1:{port}/";
            Assert.Contains(url, page.Text);
            return (ticket, work, url);
        }
    }

    private static int AvailablePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
