using System.Text.Json;
using System.Text.Json.Nodes;
using Sunder.Generated.Packages.Younics_Ai_Agent_Models;
using Sunder.Package.Agent.Tools.Web.Backends;

namespace Sunder.Package.Agent.Tools.Web.Services;

public sealed class WebSearchService
{
    private readonly IReadOnlyList<IWebSearchBackend> _backends;
    private readonly WebToolsSettingsService _settings;
    private readonly TimeProvider _time = TimeProvider.System;
    private readonly object _gate = new();
    private readonly Dictionary<(string Provider, string Credential), WebSearchFailure> _cooldowns = [];
    private readonly Dictionary<Guid, Preference> _preferred = [];
    private const int MaximumPreferences = 512;

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public WebSearchService(ExaWebSearchBackend exa, ParallelWebSearchBackend parallel, TavilyWebSearchBackend tavily,
        FirecrawlWebSearchBackend firecrawl, TinyFishWebSearchBackend tinyFish, WebToolsSettingsService settings)
    {
        _backends = [parallel, exa, tavily, firecrawl, tinyFish];
        _settings = settings;
    }

    public WebSearchService(ExaWebSearchBackend exa, ParallelWebSearchBackend parallel, WebToolsSettingsService settings)
        : this(exa, parallel, settings, TimeProvider.System, exa.HttpClient) { }

    internal WebSearchService(ExaWebSearchBackend exa, ParallelWebSearchBackend parallel, WebToolsSettingsService settings,
        TimeProvider time, HttpClient http)
        : this(exa, parallel, new TavilyWebSearchBackend(http), new FirecrawlWebSearchBackend(http),
            new TinyFishWebSearchBackend(http), settings) => _time = time;

    public async ValueTask<AgentToolReadiness> GetReadinessAsync(CancellationToken cancellationToken = default)
    {
        var selection = await _settings.GetSearchProviderAsync(cancellationToken);
        var message = selection == "auto"
            ? $"Web search is ready via {string.Join(", ", _backends.Select(b => WebSearchFailure.Name(b.BackendId)))} with automatic rate-limit failover."
            : $"Web search is ready via {WebSearchFailure.Name(selection)}.";
        if (selection == "auto" && !string.IsNullOrWhiteSpace(await _settings.GetExaApiKeyAsync(cancellationToken)))
            message += " New chats prefer your Exa key.";
        return new AgentToolReadiness { ToolId = "web_search", Status = AgentToolReadinessStatus.Ready, Message = message };
    }

    public async Task<WebSearchBackendResult> SearchAsync(string query, int maxResults, Guid? sessionId,
        CancellationToken cancellationToken = default)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30), _time);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
        var selection = await _settings.GetSearchProviderAsync(deadline.Token);
        var candidates = new List<Candidate>();
        foreach (var backend in _backends.Where(b => selection == "auto" || selection == b.BackendId))
        {
            var key = await _settings.GetApiKeyAsync(backend.BackendId, deadline.Token);
            candidates.Add(new(backend, string.IsNullOrWhiteSpace(key) ? null : key, WebSearchMcpSessions.CredentialIdentity(key)));
        }
        var signature = string.Join('|', candidates.Select(c => c.Identity));
        var previous = new List<WebSearchFailure>();
        foreach (var candidate in OrderedCandidates(candidates, sessionId, signature))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var id = candidate.Backend.BackendId;
            var scope = candidate.Scope;
            lock (_gate)
            {
                if (_cooldowns.TryGetValue(scope, out var cooling) && cooling.RetryAt > _time.GetUtcNow())
                {
                    previous.Add(cooling);
                    continue;
                }
            }
            try
            {
                deadline.Token.ThrowIfCancellationRequested();
                var result = await candidate.Backend.SearchAsync(query, maxResults, sessionId, candidate.Key, deadline.Token);
                deadline.Token.ThrowIfCancellationRequested();
                if (selection == "auto" && sessionId is { } session)
                    Remember(session, id, signature, scope);
                return previous.Count == 0 ? result : WithRouting(result, previous);
            }
            catch (WebSearchException ex) when (ex.Failure.CanFailOver)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var now = _time.GetUtcNow();
                var failure = ex.WithRetryTime(now);
                lock (_gate)
                {
                    foreach (var expired in _cooldowns.Where(pair => pair.Value.RetryAt <= now).Select(pair => pair.Key).ToArray())
                        _cooldowns.Remove(expired);
                    if (_cooldowns.TryGetValue(scope, out var current) && current.RetryAt > failure.RetryAt)
                        failure = current;
                    _cooldowns[scope] = failure;
                }
                previous.Add(failure);
            }
            catch (WebSearchException ex)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new WebSearchException(ex.Failure) { Providers = [.. previous, ex.Failure] };
            }
            catch (Exception ex) when (ex is TimeoutException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                var stage = ex is WebSearchCanceledException cancelled ? cancelled.Stage : "search";
                var failure = new WebSearchFailure(id, stage, "web-search-timeout", $"{WebSearchFailure.Name(id)} search timed out.");
                throw new WebSearchException(failure) { Providers = [.. previous, failure] };
            }
            catch (Exception ex) when (ex is JsonException or IOException or InvalidDataException or HttpRequestException or FormatException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var stage = id == "tavily" ? "search" : "tools/call";
                var reason = ex is HttpRequestException or IOException ? "could not be reached" : "returned an invalid search response";
                var failure = new WebSearchFailure(id, stage, "web-search-http", $"{WebSearchFailure.Name(id)} {reason}.");
                throw new WebSearchException(failure) { Providers = [.. previous, failure] };
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        var final = previous.Count == 1 ? previous[0] : new WebSearchFailure("auto", "search",
            WebSearchFailure.RateLimited, "All available web search providers have reached a limit.",
            RetryAt: previous.Min(f => f.RetryAt));
        throw new WebSearchException(final) { Providers = previous };
    }

    private IEnumerable<Candidate> OrderedCandidates(List<Candidate> candidates, Guid? sessionId, string signature)
    {
        string? preferred = null;
        HashSet<string> cooling;
        lock (_gate)
        {
            if (sessionId is { } id && _preferred.TryGetValue(id, out var choice) && choice.Signature == signature)
                preferred = choice.Provider;
            var now = _time.GetUtcNow();
            cooling = candidates.Where(c => _cooldowns.TryGetValue(c.Scope, out var limit) && limit.RetryAt > now)
                .Select(c => c.Backend.BackendId).ToHashSet();
        }

        // Rotate within each eligible tier, so a cooling provider or a key for
        // a different tier doesn't send most new chats to the next provider.
        var tiers = candidates.GroupBy(c => (Cooling: cooling.Contains(c.Backend.BackendId),
            Sticky: c.Backend.BackendId == preferred, ExaKey: c.Backend.BackendId == "exa" && c.Key is not null, Keyed: c.Key is not null))
            .OrderBy(group => group.Key.Cooling).ThenByDescending(group => group.Key.Sticky)
            .ThenByDescending(group => group.Key.ExaKey).ThenByDescending(group => group.Key.Keyed);
        foreach (var group in tiers)
        {
            var peers = group.ToArray();
            var offset = (int)((uint)sessionId.GetValueOrDefault().GetHashCode() % (uint)peers.Length);
            for (var index = 0; index < peers.Length; index++)
                yield return peers[(offset + index) % peers.Length];
        }
    }

    private void Remember(Guid id, string provider, string signature, (string, string) scope)
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            if (_cooldowns.TryGetValue(scope, out var cooling) && cooling.RetryAt > now) return;
            if (_preferred.Count >= MaximumPreferences && !_preferred.ContainsKey(id))
                _preferred.Remove(_preferred.MinBy(pair => pair.Value.LastUsed).Key);
            _preferred[id] = new(provider, signature, now);
        }
    }

    private static WebSearchBackendResult WithRouting(WebSearchBackendResult result, List<WebSearchFailure> previous)
    {
        var payload = JsonNode.Parse(result.StructuredPayloadJson)!.AsObject();
        payload["routing"] = JsonSerializer.SerializeToNode(previous, JsonSerializerOptions.Web);
        return result with
        {
            Summary = $"Search completed with {WebSearchFailure.Name(result.BackendId)}"
                + (result.Sources.Count == 0 ? " (no sources returned)." : "."),
            StructuredPayloadJson = payload.ToJsonString(),
        };
    }

    private sealed record Candidate(IWebSearchBackend Backend, string? Key, string Identity)
    {
        internal (string Provider, string Credential) Scope => (Backend.BackendId, Identity);
    }
    private sealed record Preference(string Provider, string Signature, DateTimeOffset LastUsed);
}
