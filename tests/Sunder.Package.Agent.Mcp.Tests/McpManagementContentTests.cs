extern alias McpWorker;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using McpWorker::Sunder.Package.Agent.Mcp.Runtime;
using IManagementService = McpWorker::Sunder.Generated.Packages.Younics_Ai_Agent_Mcp_Services.IManagementService;
using Sunder.Sdk.Services;
using Xunit;

namespace Sunder.Package.Agent.Tests;

public sealed class McpManagementContentTests
{
    private static readonly JsonSerializerOptions ContentJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelledCatalogRead_PreservesCallerCancellationWhenResponseCloses(bool duringTransfer)
    {
        using var caller = new CancellationTokenSource();
        var pending = new TaskCompletionSource<SunderContent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var read = McpManagementContent.ReadResponseAsync<McpProjection>(new(pending.Task), caller.Token);

        caller.Cancel();
        if (duringTransfer)
            pending.SetException(new ObjectDisposedException(nameof(Stream)));
        else
        {
            var response = McpManagementContent.Create(new McpProjection(Servers: []), "catalog.json");
            await response.DisposeAsync();
            pending.SetResult(response);
        }

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.AsTask());
        Assert.Equal(caller.Token, error.CancellationToken);
        // The SDK checks the caller token before opening delivered content.
        // Preserve a real transport failure only when the transfer itself failed.
        if (duringTransfer) Assert.IsType<ObjectDisposedException>(error.InnerException);
        else Assert.Null(error.InnerException);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => McpManagementContent
            .ReadResponseAsync<McpProjection>(new(pending.Task), CancellationToken.None).AsTask());
    }

    [Fact]
    public async Task GeneratedService_TransfersMultiMiBValuesThroughContentAndEnforcesDigestAndLifetime()
    {
        var provider = new EchoProvider();
        var document = new string('x', (1024 * 1024) + 32 * 1024);
        var requestBytes = Encoding.UTF8.GetBytes(document);
        await using var request = SunderContent.FromBytes(requestBytes, "application/json", "large.json");

        Assert.True(request.Length > 1024 * 1024);
        Assert.Equal(requestBytes.LongLength, request.Length);
        Assert.Equal(Digest(requestBytes), request.Sha256);
        Assert.True(request.IsRepeatable);
        Assert.Null(request.ExpiresAtUtc);

        var response = await provider.PreviewDocumentAsync(request);
        Assert.True(response.Length > 1024 * 1024);
        Assert.True(response.IsRepeatable);
        Assert.Null(response.ExpiresAtUtc);

        var projection = await McpManagementContent.ReadResponseAsync<McpProjection>(
            ValueTask.FromResult(response),
            CancellationToken.None);
        Assert.Equal(document, projection.Document!.Text);
        Assert.Equal(Digest(JsonSerializer.SerializeToUtf8Bytes(projection, ContentJson)), response.Sha256);
        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await McpManagementContent.ReadResponseAsync<McpProjection>(
                ValueTask.FromResult(response),
                CancellationToken.None));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await response.OpenReadAsync());
    }

    private static string Digest(byte[] value)
        => Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant();

    private sealed class EchoProvider : IManagementService
    {
        public ValueTask<SunderContent> PairedCatalogAsync(CancellationToken cancellationToken = default) => Unavailable();
        public ValueTask<SunderContent> SaveDraftAsync(SunderContent draft, CancellationToken cancellationToken = default) => Unavailable();
        public ValueTask<SunderContent> DeleteDraftAsync(SunderContent draft, CancellationToken cancellationToken = default) => Unavailable();
        public ValueTask<SunderContent> PreviewDraftsAsync(SunderContent document, CancellationToken cancellationToken = default) => Unavailable();
        public ValueTask<SunderContent> ApplyDraftsAsync(Guid id, IReadOnlyList<int> indexes, CancellationToken cancellationToken = default) => Unavailable();
        public ValueTask DiscardDraftsAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask<SunderContent> CatalogAsync(
            CancellationToken cancellationToken = default)
            => Unavailable();

        public ValueTask<SunderContent> DocumentAsync(
            string serverId,
            CancellationToken cancellationToken = default)
            => Unavailable();

        public ValueTask<SunderContent> PresentationAsync(
            string serverId,
            CancellationToken cancellationToken = default)
            => Unavailable();

        public ValueTask<SunderContent> InitializeAsync(
            CancellationToken cancellationToken = default)
            => Unavailable();

        public ValueTask<SunderContent> SaveAsync(
            SunderContent configurationDocument,
            CancellationToken cancellationToken = default)
            => Unavailable();

        public ValueTask<SunderContent> DeleteAsync(
            string serverId,
            CancellationToken cancellationToken = default)
            => Unavailable();

        public ValueTask<SunderContent> PreviewCommonAsync(
            CancellationToken cancellationToken = default)
            => Unavailable();

        public ValueTask<SunderContent> ApplyImportAsync(Guid id, IReadOnlyList<int> indexes, CancellationToken cancellationToken = default)
            => Unavailable();
        public ValueTask DiscardImportAsync(Guid id, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;
        public async ValueTask<SunderContent> PreviewDocumentAsync(
            SunderContent document,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return McpManagementContent.Create(
                new McpProjection(Document: new(await McpManagementContent.ReadDocumentAsync(document, cancellationToken), new(), [], [])),
                "mcp-projection.json");
        }

        public ValueTask<SunderContent> DiscoverAsync(
            string serverId,
            bool reconnect,
            CancellationToken cancellationToken = default)
            => Unavailable();

        public ValueTask<SunderContent> DisconnectAsync(
            string serverId,
            CancellationToken cancellationToken = default)
            => Unavailable();

        public ValueTask<SunderContent> ClearAuthorizationAsync(
            string serverId,
            CancellationToken cancellationToken = default)
            => Unavailable();

        public async IAsyncEnumerable<McpChanged> ChangesAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        private static ValueTask<SunderContent> Unavailable()
            => ValueTask.FromException<SunderContent>(new NotSupportedException());
    }
}
