using Sunder.Package.Agent.Provider.OpenAI.Auth;
using Sunder.Package.Agent.Provider.OpenAI.Transport;

namespace Sunder.Package.Agent.Provider.OpenAI;

internal sealed class OpenAiAuthOperationHandler(CodexConnectedAuthStrategy authStrategy)
{
    private readonly ChatGptAuthorization? _chatGpt;
    private readonly ChatGptPlanTransport? _transport;

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    internal OpenAiAuthOperationHandler(CodexConnectedAuthStrategy legacy, ChatGptAuthorization chatGpt,
        ChatGptPlanTransport transport) : this(legacy) => (_chatGpt, _transport) = (chatGpt, transport);

    internal async ValueTask<OpenAiAuthOperationResult> GetStatusAsync(CancellationToken cancellationToken = default,
        bool refresh = true)
    {
        var registrations = _chatGpt is null ? null : await _chatGpt.ReadAsync(cancellationToken);
        var failedChecks = new HashSet<string>(StringComparer.Ordinal);
        if (refresh && registrations is not null)
        {
            foreach (var account in registrations.Accounts)
            {
                if (account.Tokens is not { } tokens || !_chatGpt!.RequiresRefresh(tokens)) continue;
                try { await _chatGpt.RefreshAccountAsync(account.ClientId, cancellationToken); }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested && IsConnectionFailure(ex))
                {
                    failedChecks.Add(account.ClientId);
                }
            }
            registrations = await _chatGpt!.ReadAsync(cancellationToken);
        }
        var cached = await authStrategy.GetCachedSessionAsync(cancellationToken);
        var options = AccountOptions(registrations, cached, failedChecks);
        string? problem = null;
        if (registrations?.ActiveClientId is { } client)
        {
            if (failedChecks.Contains(client)) problem = "ChatGPT could not check the saved connection.";
            var active = registrations.Find(client);
            var authorized = problem is null && active?.Tokens?.CanUsePlan == true;
            IReadOnlyList<OpenAiPlanModelOption>? models = null;
            if (refresh && authorized)
            {
                try
                {
                    models = (await _transport!.ListModelsAsync(active!, cancellationToken))
                        .Select(m => new OpenAiPlanModelOption(m.ModelId, m.DisplayName)).ToArray();
                }
                catch (Contracts.Models.AgentChatProviderException ex) when (
                    ex.FailureKind == Contracts.Models.AgentChatProviderFailureKind.Authentication && !cancellationToken.IsCancellationRequested)
                {
                    authorized = false;
                    var index = options.FindIndex(a => a.ClientId == client);
                    options[index] = options[index] with { CanUsePlan = false };
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested && IsConnectionFailure(ex))
                {
                    problem = "The account’s model list could not be checked.";
                }
            }
            return new(authorized, active?.Tokens is not null, active?.Tokens?.ExpiresAtUtc, problem, client, options, models);
        }
        if (registrations?.UsesLegacy == false || cached is null)
            return new(false, false, null, problem, Accounts: options);
        var legacy = refresh ? await authStrategy.TryEnsureAuthenticatedSilentlyAsync(cancellationToken) : cached;
        if (legacy is null)
        {
            cached = await authStrategy.GetCachedSessionAsync(cancellationToken);
            return new(false, cached is not null, null, cached is null ? null : "The saved connection could not be checked.",
                cached is null ? null : OpenAiChatGptAccountOption.LegacyId, AccountOptions(registrations, cached, failedChecks));
        }
        return new(true, true, legacy.ExpiresAtUtc, ActiveClientId: OpenAiChatGptAccountOption.LegacyId,
            Accounts: AccountOptions(registrations, legacy, failedChecks),
            PlanModels: OpenAiModelCatalog.CodexModels.Select(m => new OpenAiPlanModelOption(m.ModelId, m.DisplayName)).ToArray());
    }

    private static List<OpenAiChatGptAccountOption> AccountOptions(ChatGptRegistrations? registrations, OpenAiCodexSession? legacy,
        HashSet<string> failedChecks)
    {
        var accounts = registrations?.Accounts ?? [];
        static string Label(ChatGptRegistration account) => account.Nickname is { Length: > 0 } nickname
            ? $"{nickname} · {account.Email ?? "ChatGPT"}" : account.Email ?? "ChatGPT";
        var labels = accounts.ToLookup(Label, StringComparer.OrdinalIgnoreCase);
        var options = accounts.Select(a =>
        {
            var label = Label(a);
            var matches = labels[label];
            if (matches.Skip(1).Any())
            {
                var suffix = a.ClientId.Length > 6 ? a.ClientId[^6..] : a.ClientId;
                if (matches.Any(other => other.ClientId != a.ClientId && other.ClientId.EndsWith(suffix, StringComparison.Ordinal)))
                    suffix = a.ClientId;
                label = $"{suffix} · {label}";
            }
            return new OpenAiChatGptAccountOption(a.ClientId, label,
                a.Tokens is not null, a.Tokens?.CanUsePlan == true, a.Nickname, a.Tokens?.ExpiresAtUtc <= DateTimeOffset.UtcNow,
                failedChecks.Contains(a.ClientId));
        }).ToList();
        if (legacy is not null)
            options.Add(new(OpenAiChatGptAccountOption.LegacyId, $"Codex · {legacy.ChatGptAccountId}", true, true,
                NeedsCheck: legacy.ExpiresAtUtc <= DateTimeOffset.UtcNow));
        return options;
    }

    internal async ValueTask<OpenAiAuthOperationResult> SelectAccountAsync(string clientId, CancellationToken token)
    {
        if (_chatGpt is null || (clientId == OpenAiChatGptAccountOption.LegacyId && await authStrategy.GetCachedSessionAsync(token) is null))
            throw OpenAiManagementService.AccountError("The saved account is no longer available.");
        await _chatGpt.SelectAccountAsync(clientId, token);
        return await GetStatusAsync(token, refresh: false);
    }

    internal async ValueTask<OpenAiAuthOperationResult> RenameAccountAsync(string clientId, string nickname, CancellationToken token)
    {
        if (_chatGpt is null) throw OpenAiManagementService.AccountError("The account is no longer available.");
        await _chatGpt.RenameAccountAsync(clientId, nickname, token);
        return await GetStatusAsync(token, refresh: false);
    }

    private static bool IsConnectionFailure(Exception error)
        => error is HttpRequestException or IOException or System.Text.Json.JsonException
            or ChatGptTokenException or Contracts.Models.AgentChatProviderException or OperationCanceledException;

    internal async ValueTask<OpenAiAuthOperationResult> DisconnectAsync(
        string? clientId, CancellationToken cancellationToken = default)
    {
        if (_chatGpt is not null && clientId is not null && clientId != OpenAiChatGptAccountOption.LegacyId)
        {
            var revoked = await _chatGpt.DisconnectAsync(clientId, cancellationToken);
            return new(false, false, null, revoked ? null :
                "Signed out locally. Remote revocation was not confirmed. Disconnect the app in ChatGPT Settings.");
        }
        await authStrategy.ClearSessionAsync(cancellationToken).ConfigureAwait(false);
        return new OpenAiAuthOperationResult(false, false, null);
    }
}
