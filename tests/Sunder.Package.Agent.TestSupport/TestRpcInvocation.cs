using Sunder.Sdk.Rpc;
using Sunder.Sdk.Services;

namespace Sunder.Package.Agent.TestSupport;

// Only the test broker can simulate an authenticated Host response.
public static class TestRpcInvocation
{
    public static SunderRpcException HostError(SunderRpcError error) => new(error, hostAuthenticated: true);

    public static SunderContent ReceivedContent(string mediaType, string fileName, long length, string sha256,
        Func<CancellationToken, ValueTask<Stream>> open) => new(mediaType, fileName, length, sha256, null, true, open);
}
