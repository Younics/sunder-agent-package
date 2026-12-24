using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Sdk.Abstractions;

namespace Sunder.Package.Agent.Provider.OpenAI.Auth;

internal sealed class ChatGptAuthorization
{
    private readonly ChatGptRegistrationStore _store;
    private readonly IPackageSettings _settings;
    private readonly CodexSessionStore _legacySessions;
    private readonly ChatGptOAuthClient _oauth;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<string, Pending> _pending = new(StringComparer.Ordinal);

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    internal ChatGptAuthorization(IPackageContext context)
        : this(context, CodexHttpClientFactory.CreateAuthClient, TimeProvider.System) { }

    internal ChatGptAuthorization(IPackageContext context, Func<HttpClient> createClient, TimeProvider clock)
    {
        _store = new(context);
        _settings = context.Settings;
        _legacySessions = new(context.Secrets);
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
            registrations = new($"urn:uuid:{Guid.NewGuid():D}", null, 0, [],
                NoLegacyFallback: await _legacySessions.GetAsync(token) is null);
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

        await using var tokenLock = await _store.LockTokensAsync(client, token);
        var registrations = await _store.ReadAsync(token);
        if (registrations is null || registrations.AuthorizationRevision != pending.Revision)
            throw new InvalidOperationException("Your ChatGPT selection changed. Start sign-in again.");
        var old = registrations.Find(client);
        if (old is not null && pending.ClientId is null)
            throw new InvalidOperationException("Choose the existing ChatGPT registration and sign in again.");
        var account = await _oauth.ExchangeAsync(client, code, pending.Verifier, pending.Redirect, pending.Nonce, old, token);
        // The account lock fences replacement/removal. Merge with the latest
        // document so edits to billing, nicknames or other accounts survive.
        await using var fileLock = await _store.LockAsync(CancellationToken.None);
        registrations = await _store.ReadAsync(CancellationToken.None)
            ?? throw new InvalidDataException("The saved ChatGPT registrations could not be read.");
        account = account with { Nickname = registrations.Find(client)?.Nickname };
        var updated = registrations.WithAccount(account) with
        {
            AuthorizationRevision = registrations.AuthorizationRevision + 1,
        };
        await _store.SaveAsync(updated, CancellationToken.None);
        return account;
    }

    internal async Task<ChatGptRegistration?> GetActiveAsync(CancellationToken token)
    {
        var registrations = await RefreshActiveAsync(token);
        return registrations?.Find(registrations.ActiveClientId);
    }

    // A model lookup can outlive a change of payer, login or billing mode.
    // Recheck the current grant without starting a second token exchange.
    internal async Task<bool> IsCurrentPlanAsync(ChatGptRegistration account, CancellationToken token)
    {
        var current = await _store.ReadAsync(token);
        return current?.ActiveClientId == account.ClientId
            && current.Find(account.ClientId) is { Tokens.CanUsePlan: true } active
            && active.Subject == account.Subject && active.Tokens.AccessToken == account.Tokens?.AccessToken
            && active.Tokens.ExpiresAtUtc > _clock.GetUtcNow()
            && await OpenAiAuthMode.GetSelectedAsync(_settings, token) == OpenAiAuthMode.CodexConnected;
    }

    internal async Task<ChatGptRegistrations?> RefreshActiveAsync(CancellationToken token)
    {
        var registrations = await _store.ReadAsync(token);
        while (registrations?.Find(registrations.ActiveClientId) is { Tokens: { } tokens } account && RequiresRefresh(tokens))
        {
            registrations = await RefreshAccountAsync(account.ClientId, token);
            if (registrations?.ActiveClientId == account.ClientId) break;
        }
        return registrations;
    }

    internal async Task<ChatGptRegistrations?> RefreshAccountAsync(string clientId, CancellationToken token)
    {
        await using var rotation = await _store.LockTokensAsync(clientId, token);
        var registrations = await _store.ReadAsync(token);
        var account = registrations?.Find(clientId);
        if (account?.Tokens is null || !RequiresRefresh(account.Tokens)) return registrations;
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
        catch (ChatGptTokenException ex)
        {
            token.ThrowIfCancellationRequested();
            throw new AgentChatProviderException("ChatGPT could not refresh the saved connection.", ex.Message, "openai-refresh-rejected")
            {
                StatusCode = ex.StatusCode,
                FailureKind = AgentProviderFailureClassifier.Classify(null, ex.StatusCode),
                RetryAfterMilliseconds = ex.RetryAfterMilliseconds,
            };
        }
        catch (Exception error) when (error is InvalidDataException or JsonException or DecoderFallbackException)
        {
            // Only translate the issuer's response here. Failures reading or
            // persisting protected state must still reach the worker.
            token.ThrowIfCancellationRequested();
            throw new AgentChatProviderException("ChatGPT returned an invalid refresh response.",
                "The saved ChatGPT connection could not be verified. Try again later.", "openai-refresh-invalid")
                { FailureKind = AgentChatProviderFailureKind.InvalidRequest };
        }
        // Rotation has already occurred. Caller cancellation must not discard the replacement.
        // Only token operations on this account wait for the exchange. A payer
        // switch or local rename made while it was in flight must survive.
        await using var fileLock = await _store.LockAsync(CancellationToken.None);
        registrations = await _store.ReadAsync(CancellationToken.None);
        if (registrations?.Find(account.ClientId) is not { } latest) return registrations;
        registrations = registrations.WithAccount(refreshed with { Nickname = latest.Nickname });
        await _store.SaveAsync(registrations, CancellationToken.None);
        token.ThrowIfCancellationRequested();
        return registrations;
    }

    internal async Task<bool> DisconnectAsync(string expectedClientId, CancellationToken token)
    {
        await using var rotation = await _store.LockTokensAsync(expectedClientId, token);
        ChatGptRegistration account;
        await using (await _store.LockAsync(token))
        {
            var registrations = await _store.ReadAsync(token);
            if (registrations?.Find(expectedClientId) is not { } saved) return true;
            account = saved;
            var removingPayer = registrations.ActiveClientId == expectedClientId;
            await _store.SaveAsync(registrations with
            {
                Accounts = registrations.Accounts.Where(a => a.ClientId != expectedClientId).ToArray(),
                ActiveClientId = removingPayer ? null : registrations.ActiveClientId,
                NoLegacyFallback = removingPayer || registrations.NoLegacyFallback,
                AuthorizationRevision = registrations.AuthorizationRevision + 1,
            }, token);
        }
        return await _oauth.RevokeAsync(account, CancellationToken.None);
    }

    internal async Task SelectAccountAsync(string clientId, CancellationToken token)
    {
        await using var fileLock = await _store.LockAsync(token);
        var registrations = await _store.ReadAsync(token);
        var legacy = clientId == OpenAiChatGptAccountOption.LegacyId;
        if (!legacy && registrations?.Find(clientId)?.Tokens?.CanUsePlan != true)
            throw OpenAiManagementService.AccountError("This account needs to sign in before it can pay for chat.");
        if (registrations is null || (legacy ? registrations.UsesLegacy : registrations.ActiveClientId == clientId)) return;
        await _store.SaveAsync(registrations with
        {
            ActiveClientId = legacy ? null : clientId,
            NoLegacyFallback = !legacy,
        }, token);
    }

    internal async Task RenameAccountAsync(string clientId, string nickname, CancellationToken token)
    {
        nickname = nickname.Trim();
        if (nickname.Length > 64 || nickname.Any(char.IsControl))
            throw OpenAiManagementService.AccountError("Use a nickname of up to 64 characters without control characters.");
        await using var fileLock = await _store.LockAsync(token);
        var registrations = await _store.ReadAsync(token);
        if (registrations?.Find(clientId) is not { } account)
            throw OpenAiManagementService.AccountError("The account is no longer saved.");
        if (nickname.Length > 0 && registrations.Accounts.Any(a => a.ClientId != clientId
                && string.Equals(a.Email, account.Email, StringComparison.OrdinalIgnoreCase)
                && string.Equals(a.Nickname, nickname, StringComparison.OrdinalIgnoreCase)))
            throw OpenAiManagementService.AccountError("Use a different nickname for this email.");
        await _store.SaveAsync(registrations.WithAccount(account with { Nickname = nickname.Length == 0 ? null : nickname }), token);
    }

    internal bool RequiresRefresh(ChatGptTokenSet tokens)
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
