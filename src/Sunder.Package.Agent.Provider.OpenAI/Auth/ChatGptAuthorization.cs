using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Sunder.Sdk.Abstractions;

namespace Sunder.Package.Agent.Provider.OpenAI.Auth;

internal sealed class ChatGptAuthorization
{
    private readonly ChatGptRegistrationStore _store;
    private readonly ChatGptOAuthClient _oauth;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<string, Pending> _pending = new(StringComparer.Ordinal);

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    internal ChatGptAuthorization(IPackageContext context)
        : this(context, CodexHttpClientFactory.CreateAuthClient, TimeProvider.System) { }

    internal ChatGptAuthorization(IPackageContext context, Func<HttpClient> createClient, TimeProvider clock)
    {
        _store = new(context);
        _oauth = new(createClient, clock);
        _clock = clock;
    }

    internal Task<ChatGptRegistrations?> ReadAsync(CancellationToken token) => _store.ReadAsync(token);
    internal bool IsPending(string id) => _pending.ContainsKey(id);
    internal void Cancel(string id) => _pending.TryRemove(id, out _);

    internal async Task<string> StartAsync(string id, Uri redirectUri, string? selectedClient, string? name, CancellationToken token)
    {
        if (!redirectUri.IsAbsoluteUri || redirectUri.Scheme != Uri.UriSchemeHttp || redirectUri.Host != "127.0.0.1"
            || redirectUri.Port < 1 || redirectUri.AbsolutePath != "/auth/callback"
            || redirectUri.UserInfo.Length != 0 || redirectUri.Query.Length != 0 || redirectUri.Fragment.Length != 0)
            throw new InvalidOperationException("Continue with ChatGPT requires a Sunder Host with a numeric loopback callback.");
        name = name?.Trim();
        if (name is { Length: > 64 } || name?.Any(char.IsControl) == true)
            throw new ArgumentException("Use an agent name of up to 64 characters without control characters.");
        await using var fileLock = await _store.LockAsync(token);
        var registrations = await _store.ReadAsync(token);
        if (registrations is null)
        {
            registrations = new($"urn:uuid:{Guid.NewGuid():D}", null, 0, []);
            await _store.SaveAsync(registrations, token);
        }
        var account = registrations.Find(selectedClient);
        if (selectedClient is not null && account is null)
            throw new InvalidOperationException("The selected ChatGPT registration no longer exists.");

        var verifier = RandomUrlToken();
        var nonce = RandomUrlToken();
        var state = id + "." + RandomUrlToken();
        var parameters = new Dictionary<string, string>
        {
            ["response_type"] = "code", ["client_id"] = account?.ClientId ?? ChatGptOAuthClient.BootstrapClientId,
            ["ext_agent_host_id"] = registrations.HostId, ["resource"] = ChatGptOAuthClient.Resource,
            ["scope"] = ChatGptOAuthClient.RequestedScopes, ["redirect_uri"] = redirectUri.AbsoluteUri,
            ["state"] = state, ["nonce"] = nonce, ["code_challenge_method"] = "S256",
            ["code_challenge"] = System.Buffers.Text.Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))),
        };
        if (account is null) parameters["agent_name_hint"] = string.IsNullOrEmpty(name) ? "Sunder Agent" : name;
        else
        {
            if (account.Email is { } email) parameters["login_hint"] = email;
            if (account.Tokens is { } tokens)
            {
                parameters["id_token_hint"] = tokens.IdToken;
                if (!tokens.CanUsePlan) parameters["prompt"] = "consent";
            }
        }
        var url = AuthorizationUrl(parameters);
        if (url.Length > 4096 && parameters.Remove("id_token_hint")) url = AuthorizationUrl(parameters);
        var now = _clock.GetUtcNow();
        foreach (var expired in _pending.Where(pair => pair.Value.ExpiresAt <= now))
            _pending.TryRemove(expired);
        if (!_pending.TryAdd(id, new(state, nonce, verifier, redirectUri.AbsoluteUri, account?.ClientId,
                registrations.AuthorizationRevision, now.AddMinutes(5))))
            throw new InvalidOperationException("This ChatGPT authorization is already pending.");
        return url;
    }

    internal async Task<ChatGptRegistration> CompleteAsync(string id, IReadOnlyDictionary<string, string?> query,
        CancellationToken token)
    {
        if (!_pending.TryGetValue(id, out var pending) || pending.ExpiresAt <= _clock.GetUtcNow()
            || pending.State != query.GetValueOrDefault("state") || !_pending.TryRemove(new(id, pending)))
            throw new InvalidOperationException("This ChatGPT authorization is invalid or expired. Start sign-in again.");
        if (query.ContainsKey("error"))
            throw new InvalidOperationException("ChatGPT authorization was not granted. Your previous connection is unchanged.");
        var code = query.GetValueOrDefault("code");
        var client = query.GetValueOrDefault("client_id") ?? pending.ClientId;
        if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(client) || client.Length > 256
            || client == ChatGptOAuthClient.BootstrapClientId || client.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))
            || (pending.ClientId is not null && client != pending.ClientId))
            throw new InvalidOperationException("ChatGPT did not return the expected registration. Start sign-in again.");

        await using var fileLock = await _store.LockAsync(token);
        var registrations = await _store.ReadAsync(token);
        if (registrations is null || registrations.AuthorizationRevision != pending.Revision)
            throw new InvalidOperationException("Your ChatGPT selection changed. Start sign-in again.");
        var old = registrations.Find(client);
        if (old is not null && pending.ClientId is null)
            throw new InvalidOperationException("Choose the existing ChatGPT registration and sign in again.");
        var account = await _oauth.ExchangeAsync(client, code, pending.Verifier, pending.Redirect, pending.Nonce, old, token);
        var updated = registrations.WithAccount(account) with
        {
            AuthorizationRevision = registrations.AuthorizationRevision + 1,
            ActiveClientId = account.Tokens!.CanUsePlan ? client : registrations.ActiveClientId,
        };
        await _store.SaveAsync(updated, token);
        return account;
    }

    internal async Task<ChatGptRegistration?> GetActiveAsync(CancellationToken token)
    {
        var registrations = await RefreshActiveAsync(token);
        return registrations?.Find(registrations.ActiveClientId);
    }

    internal async Task<ChatGptRegistrations?> RefreshActiveAsync(CancellationToken token)
    {
        var registrations = await _store.ReadAsync(token);
        var account = registrations?.Find(registrations.ActiveClientId);
        if (account?.Tokens is null || !RequiresRefresh(account.Tokens)) return registrations;
        await using var fileLock = await _store.LockAsync(token);
        registrations = await _store.ReadAsync(token);
        if (registrations?.ActiveClientId != account.ClientId)
            return registrations;
        account = registrations.Find(account.ClientId)!;
        if (account.Tokens is null || !RequiresRefresh(account.Tokens)) return registrations;
        ChatGptRegistration refreshed;
        try
        {
            // Once an exchange starts, it owns the rotating token until the new
            // credentials are safely stored. The HTTP client bounds this operation.
            token.ThrowIfCancellationRequested();
            refreshed = account.Tokens.RefreshToken is null
                ? account with { Tokens = null }
                : await OpenAiExceptionMapper.ReadTransportAsync(_oauth.RefreshAsync(account, CancellationToken.None), token);
        }
        catch (ChatGptTokenException ex) when (ex.Unusable)
        {
            refreshed = account with { Tokens = null };
        }
        // Rotation has already occurred. Caller cancellation must not discard the replacement.
        registrations = registrations.WithAccount(refreshed);
        await _store.SaveAsync(registrations, CancellationToken.None);
        token.ThrowIfCancellationRequested();
        return registrations;
    }

    internal async Task<bool> DisconnectAsync(string expectedClientId, CancellationToken token)
    {
        await using var fileLock = await _store.LockAsync(token);
        var registrations = await _store.ReadAsync(token);
        if (registrations?.Find(expectedClientId) is not { } account)
            throw new InvalidOperationException("The selected ChatGPT registration no longer exists.");
        if (account.Tokens is null) return true;
        token.ThrowIfCancellationRequested();
        var confirmed = await _oauth.RevokeAsync(account, CancellationToken.None);
        await _store.SaveAsync(registrations.WithAccount(account with { Tokens = null }) with
        {
            AuthorizationRevision = registrations.AuthorizationRevision + 1,
        }, CancellationToken.None);
        return confirmed;
    }

    private bool RequiresRefresh(ChatGptTokenSet tokens)
    {
        var now = _clock.GetUtcNow();
        return tokens.ExpiresAtUtc <= now || (tokens.RefreshToken is not null
            && tokens.ExpiresAtUtc <= now.AddMinutes(1) && !(tokens.EarliestRefreshAtUtc > now));
    }

    private static string AuthorizationUrl(Dictionary<string, string> parameters)
        => ChatGptOAuthClient.Issuer + "/api/accounts/authorize?" + string.Join('&',
            parameters.Select(pair => pair.Key + "=" + Uri.EscapeDataString(pair.Value)));

    private static string RandomUrlToken() => System.Buffers.Text.Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    private sealed record Pending(string State, string Nonce, string Verifier, string Redirect, string? ClientId,
        long Revision, DateTimeOffset ExpiresAt)
    {
        public override string ToString() => "Pending ChatGPT authorization";
    }
}
