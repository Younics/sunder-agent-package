using System.Net;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Sunder.Package.Agent.Contracts.Models;

namespace Sunder.Package.Agent.Provider.OpenAI.Auth;

internal sealed class ChatGptOAuthClient(Func<HttpClient> createClient, TimeProvider clock)
{
    internal const string Issuer = "https://auth.openai.com";
    internal const string Resource = "https://api.openai.com/v1";
    internal const string BootstrapClientId = "dynamic_agent_client";
    internal const string RequestedScopes = "openid profile email offline_access resource.invoke chatgpt.tokens.use.direct";
    private const string TokenEndpoint = Issuer + "/api/accounts/oauth/token";

    internal async Task<ChatGptRegistration> ExchangeAsync(string clientId, string code, string verifier,
        string redirectUri, string nonce, ChatGptRegistration? previous, CancellationToken token)
        => await RequestTokensAsync(clientId, new()
        {
            ["grant_type"] = "authorization_code", ["code"] = code,
            ["redirect_uri"] = redirectUri, ["code_verifier"] = verifier,
        }, previous, nonce, token);

    internal Task<ChatGptRegistration> RefreshAsync(ChatGptRegistration account, CancellationToken token)
        => RequestTokensAsync(account.ClientId, new()
        {
            ["grant_type"] = "refresh_token", ["refresh_token"] = account.Tokens!.RefreshToken!,
        }, account, nonce: null, token);

    private async Task<ChatGptRegistration> RequestTokensAsync(string clientId, Dictionary<string, string> form,
        ChatGptRegistration? previous, string? nonce, CancellationToken token)
    {
        form["resource"] = Resource;
        form["client_id"] = clientId;
        using var client = createClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint) { Content = new FormUrlEncodedContent(form) };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        var payload = await CodexOAuthClient.ReadTokenPayloadAsync(response.Content, deadline.Token);
        if (response.StatusCode != HttpStatusCode.OK) throw ChatGptTokenException.From(response, payload);
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !string.Equals(Text(root, "token_type"), "Bearer", StringComparison.OrdinalIgnoreCase)
            || Text(root, "access_token") is not { } access || access.Any(char.IsControl)
            || !root.TryGetProperty("expires_in", out var duration) || duration.ValueKind != JsonValueKind.Number
            || !duration.TryGetInt32(out var seconds)
            || seconds is <= 0 or > 86400)
            throw new InvalidDataException("ChatGPT returned an incomplete access token.");

        var idToken = Text(root, "id_token");
        string subject;
        string? email;
        if (idToken is not null)
            (subject, email) = await ValidateIdentityAsync(client, idToken, clientId, nonce, deadline.Token);
        else if (nonce is null && previous?.Tokens is { } existing)
            (idToken, subject, email) = (existing.IdToken, previous.Subject, previous.Email);
        else
            throw new InvalidDataException("ChatGPT did not return an identity token.");
        if (previous is not null && previous.Subject != subject)
            throw new InvalidDataException("The authorized identity does not match the selected ChatGPT registration.");

        var scopes = Text(root, "scope")?.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            ?? (nonce is null ? previous!.Tokens!.Scopes : []);
        var refresh = Text(root, "refresh_token");
        if (scopes.Contains("offline_access", StringComparer.Ordinal) && refresh is null)
            throw new InvalidDataException("ChatGPT did not return the renewable credential for this registration.");

        DateTimeOffset? earliest = null;
        if (root.TryGetProperty("earliest_refresh_at", out var instant))
        {
            if (instant.ValueKind == JsonValueKind.Number && instant.TryGetInt64(out var epoch))
            {
                if (epoch < DateTimeOffset.MinValue.ToUnixTimeSeconds() || epoch > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
                    throw new InvalidDataException("ChatGPT returned an invalid refresh time.");
                earliest = DateTimeOffset.FromUnixTimeSeconds(epoch);
            }
            else if (instant.ValueKind == JsonValueKind.String && instant.TryGetDateTimeOffset(out var date))
                earliest = date;
        }
        return new(clientId, subject, email, new(idToken, access, refresh, scopes, clock.GetUtcNow().AddSeconds(seconds), earliest),
            previous?.Nickname);
    }

    private static async Task<(string Subject, string? Email)> ValidateIdentityAsync(HttpClient client, string idToken,
        string clientId, string? nonce, CancellationToken token)
    {
        using var keys = await client.GetAsync(Issuer + "/.well-known/jwks.json", HttpCompletionOption.ResponseHeadersRead, token);
        keys.EnsureSuccessStatusCode();
        var keySet = await CodexOAuthClient.ReadTokenPayloadAsync(keys.Content, token);
        JsonWebKeySet jwks;
        try { jwks = new JsonWebKeySet(keySet); }
        catch (ArgumentException) { throw new InvalidDataException("ChatGPT returned an invalid signing key set."); }
        var validation = await new JsonWebTokenHandler { MapInboundClaims = false }.ValidateTokenAsync(idToken, new TokenValidationParameters
        {
            RequireSignedTokens = true, ValidateIssuerSigningKey = true, IssuerSigningKeys = jwks.GetSigningKeys(),
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256], ValidateIssuer = true, ValidIssuer = Issuer,
            ValidateAudience = true, ValidAudience = clientId, IgnoreTrailingSlashWhenValidatingAudience = false,
            RequireExpirationTime = true, ValidateLifetime = true, ClockSkew = TimeSpan.FromSeconds(30),
        });
        if (!validation.IsValid || validation.SecurityToken is not JsonWebToken jwt || string.IsNullOrWhiteSpace(jwt.Subject)
            || (nonce is not null && (!jwt.TryGetPayloadValue<string>("nonce", out var actualNonce) || actualNonce != nonce)))
            throw new InvalidDataException("ChatGPT identity validation failed. Start a new sign-in.");
        var hasParty = jwt.TryGetPayloadValue<string>("azp", out var party);
        if ((hasParty || jwt.Audiences.Skip(1).Any()) && party != clientId)
            throw new InvalidDataException("The ChatGPT identity was issued to a different client.");
        return (jwt.Subject, jwt.TryGetPayloadValue<string>("email", out var email) ? email : null);
    }

    internal async Task<bool> RevokeAsync(ChatGptRegistration account, CancellationToken token)
    {
        if (account.Tokens?.RefreshToken is not { } refresh) return true;
        using var client = createClient();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (attempt > 0) await Task.Delay(TimeSpan.FromMilliseconds(300), token);
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = account.ClientId, ["token_type_hint"] = "refresh_token", ["token"] = refresh,
            });
            try
            {
                using var response = await client.PostAsync(Issuer + "/api/accounts/oauth/revoke", content, token);
                if (response.StatusCode == HttpStatusCode.OK) return true;
                if ((int)response.StatusCode < 500) return false;
            }
            catch (HttpRequestException) { }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        }
        return false;
    }

    internal static string? Text(JsonElement root, string key)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(key, out var field)
            || field.ValueKind != JsonValueKind.String) return null;
        try { return field.GetString() is { } value && !string.IsNullOrWhiteSpace(value) ? value : null; }
        catch (InvalidOperationException) { throw new InvalidDataException("ChatGPT returned invalid Unicode."); }
    }
}

internal sealed class ChatGptTokenException(bool unusable, string message, int statusCode, long? retryAfter) : Exception(message)
{
    internal bool Unusable { get; } = unusable;
    internal int StatusCode { get; } = statusCode;
    internal long? RetryAfterMilliseconds { get; } = retryAfter;

    internal static ChatGptTokenException From(HttpResponseMessage response, string body)
    {
        string? code = null;
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            code = ChatGptOAuthClient.Text(root, "error");
            if (code is null && root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var error))
                code = ChatGptOAuthClient.Text(error, "code");
        }
        catch (Exception error) when (error is JsonException or InvalidDataException) { }
        var unusable = code is "invalid_grant" or "invalid_refresh_token" or "token_expired"
            or "refresh_token_expired" or "refresh_token_invalidated" or "refresh_token_reused";
        var recovery = unusable ? "Sign in again with the saved ChatGPT registration."
            : code == "invalid_client" ? "Check the registered client before signing in again."
            : "The registration was retained. Try again later.";
        var status = (int)response.StatusCode;
        return new(unusable, $"ChatGPT authorization returned HTTP {status}. {recovery}", status,
            AgentProviderFailureClassifier.RetryAfter(
                response.Headers.TryGetValues("retry-after-ms", out var ms) ? ms.FirstOrDefault() : null,
                response.Headers.RetryAfter?.ToString(), DateTimeOffset.UtcNow));
    }
}
