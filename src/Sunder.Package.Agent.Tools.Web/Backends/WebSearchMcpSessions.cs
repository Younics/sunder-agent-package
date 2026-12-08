using System.Security.Cryptography;
using System.Text;

namespace Sunder.Package.Agent.Tools.Web.Backends;

// Each backend owns its cache. A negotiated MCP session belongs to one chat
// and one credential. Cache entries hold only protocol state, never an API key.
internal sealed class WebSearchMcpSessions
{
    private const int MaximumSessions = 128;
    private readonly Dictionary<Guid, Session> _sessions = [];

    internal static string CredentialIdentity(string? key) => string.IsNullOrWhiteSpace(key)
        ? string.Empty : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    internal Session For(Guid? conversation, string? key)
    {
        var identity = CredentialIdentity(key);
        var now = DateTimeOffset.UtcNow;
        if (conversation is not { } id) return new(identity, now);
        lock (_sessions)
        {
            if (_sessions.TryGetValue(id, out var current) && current.Identity == identity && current.Expires > now)
                return current;
            if (_sessions.Count >= MaximumSessions && !_sessions.ContainsKey(id))
                _sessions.Remove(_sessions.MinBy(pair => pair.Value.Expires).Key);
            return _sessions[id] = new Session(identity, now);
        }
    }

    internal sealed class Session(string identity, DateTimeOffset created)
    {
        internal string Identity { get; } = identity;
        internal DateTimeOffset Expires { get; } = created.AddMinutes(10);
        internal SemaphoreSlim Gate { get; } = new(1, 1);
        internal string? Version { get; set; }
        internal string? Id { get; set; }
        internal bool ListCanChange { get; set; }
        internal int LastRequestId { get; set; }
    }
}
