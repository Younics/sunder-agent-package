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

    internal async ValueTask<OpenAiAuthOperationResult> GetStatusAsync(
        CancellationToken cancellationToken = default)
    {
        ChatGptRegistrations? registrations = null;
        string? problem = null;
        if (_chatGpt is not null)
        {
            try { registrations = await _chatGpt.RefreshActiveAsync(cancellationToken); }
            catch (Exception ex) when (IsConnectionFailure(ex, cancellationToken))
            {
                registrations = await _chatGpt.ReadAsync(cancellationToken);
                problem = ex is ChatGptTokenException ? ex.Message : "ChatGPT could not refresh the saved connection. Try again later.";
            }
        }
        var options = registrations?.Accounts.Select((a, i) => new OpenAiChatGptAccountOption(a.ClientId,
            $"{a.Email ?? "ChatGPT"} · registration {i + 1}", a.Tokens is not null, a.Tokens?.CanUsePlan == true)).ToArray();
        if (registrations?.ActiveClientId is { } client)
        {
            var active = registrations.Find(client);
            var authorized = problem is null && active?.Tokens?.CanUsePlan == true;
            IReadOnlyList<OpenAiPlanModelOption> models = [];
            if (authorized)
            {
                try
                {
                    models = (await _transport!.ListModelsAsync(active!, cancellationToken))
                        .Select(m => new OpenAiPlanModelOption(m.ModelId, m.DisplayName)).ToArray();
                }
                catch (Exception ex) when (IsConnectionFailure(ex, cancellationToken))
                {
                    problem = $"ChatGPT’s model list is unavailable. {ex.Message}";
                }
            }
            return new(authorized, active?.Tokens is not null, active?.Tokens?.ExpiresAtUtc, problem, client, options, models);
        }
        var activeSession = await authStrategy.TryEnsureAuthenticatedSilentlyAsync(cancellationToken)
            .ConfigureAwait(false);
        var cachedSession = await authStrategy.GetCachedSessionAsync(cancellationToken).ConfigureAwait(false);
        return new OpenAiAuthOperationResult(
            activeSession is not null,
            cachedSession is not null,
            activeSession?.ExpiresAtUtc, Accounts: options);
    }

    private static bool IsConnectionFailure(Exception error, CancellationToken token)
        => error is HttpRequestException or IOException or System.Text.Json.JsonException
            or ChatGptTokenException or Contracts.Models.AgentChatProviderException
            || error is OperationCanceledException && !token.IsCancellationRequested;

    internal async ValueTask<OpenAiAuthOperationResult> DisconnectAsync(
        string? clientId, CancellationToken cancellationToken = default)
    {
        if (_chatGpt is not null && clientId is not null)
        {
            var revoked = await _chatGpt.DisconnectAsync(clientId, cancellationToken);
            return new(false, false, null, revoked ? null :
                "Signed out locally. Remote revocation was not confirmed. Disconnect the app in ChatGPT Settings.");
        }
        await authStrategy.ClearSessionAsync(cancellationToken).ConfigureAwait(false);
        return new OpenAiAuthOperationResult(false, false, null);
    }
}
