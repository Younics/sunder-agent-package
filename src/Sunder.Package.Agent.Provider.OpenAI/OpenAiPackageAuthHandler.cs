using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Authentication;
using Sunder.Sdk.Callbacks;

namespace Sunder.Package.Agent.Provider.OpenAI;

public sealed class OpenAiPackageAuthHandler(
    IPackageContext packageContext,
    Auth.CodexConnectedAuthStrategy codexConnectedAuthStrategy) : IPackageAuthHandler
{
    private readonly IPackageContext _packageContext = packageContext;
    private readonly Auth.CodexConnectedAuthStrategy _codexConnectedAuthStrategy = codexConnectedAuthStrategy;
    private readonly Auth.ChatGptAuthorization _chatGpt = new(packageContext);

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    internal OpenAiPackageAuthHandler(IPackageContext context, Auth.CodexConnectedAuthStrategy legacy,
        Auth.ChatGptAuthorization chatGpt) : this(context, legacy) => _chatGpt = chatGpt;

    public async ValueTask<PackageAuthStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var mode = await _packageContext.Settings.GetValueAsync("auth.mode", cancellationToken) ?? "codex-connected";
        if (!string.Equals(mode, _codexConnectedAuthStrategy.ModeId, StringComparison.OrdinalIgnoreCase))
        {
            return new PackageAuthStatus(
                "younics.ai.agent.provider.openai",
                PackageAuthStatusKind.Unavailable,
                "API-key mode is active. Codex authorization is not required.",
                CanAuthorize: false,
                CanDisconnect: false);
        }

        Auth.ChatGptRegistrations? registrations;
        try { registrations = await _chatGpt.RefreshActiveAsync(cancellationToken); }
        catch (Contracts.Models.AgentChatProviderException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new(_packageContext.PackageId, PackageAuthStatusKind.Failed,
                "The saved ChatGPT connection could not be checked. Try again later.",
                CanAuthorize: true, CanDisconnect: true);
        }
        if (registrations?.Find(registrations.ActiveClientId) is { } active)
            return ChatGptStatus(active);
        var session = registrations?.UsesLegacy == false ? null
            : await _codexConnectedAuthStrategy.TryEnsureAuthenticatedSilentlyAsync(cancellationToken);
        return session is null
            ? new PackageAuthStatus(
                "younics.ai.agent.provider.openai",
                PackageAuthStatusKind.NotConnected,
                "Open OpenAI settings to connect and select an account for chat.",
                CanAuthorize: true,
                CanDisconnect: false)
            : new PackageAuthStatus(
                "younics.ai.agent.provider.openai",
                PackageAuthStatusKind.Connected,
                $"Connected. Session expires at {session.ExpiresAtUtc:O}.",
                CanAuthorize: true,
                CanDisconnect: true);
    }

    public async Task<PackageAuthSessionStartResult?> StartAuthorizationAsync(PackageAuthSessionStartContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (context.CallbackUri.Host == "127.0.0.1")
        {
            // Older process Hosts discard callback parameters on this path. Never guess
            // whether the user meant to add a new account or reauthorize an existing one.
            throw new InvalidOperationException("Update Sunder Runtime Host to use named ChatGPT account connections.");
        }
        var mode = await _packageContext.Settings.GetValueAsync("auth.mode", cancellationToken) ?? "codex-connected";
        if (!string.Equals(mode, _codexConnectedAuthStrategy.ModeId, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var launchUrl = _codexConnectedAuthStrategy.CreateAuthorizationUrl(context.AuthSessionId, context.CallbackUri);
        return new PackageAuthSessionStartResult(
            "younics.ai.agent.provider.openai",
            context.AuthSessionId,
            PackageAuthFlowKind.Browser,
            launchUrl,
            "Browser authorization started. Finish sign-in in the opened browser window."
        );
    }

    public async Task<PackageCallbackStartResult?> StartCallbackAsync(PackageCallbackStartContext context, CancellationToken cancellationToken)
    {
        if (context.Parameters.GetValueOrDefault("sunder.callbackHost") == "127.0.0.1")
        {
            var url = await _chatGpt.StartAsync(context.CallbackSessionId, context.CallbackUri,
                context.Parameters.GetValueOrDefault("clientId"), context.Parameters.GetValueOrDefault("agentName"),
                cancellationToken);
            return new(_packageContext.PackageId, context.CallbackSessionId, PackageCallbackFlowKind.Browser, url,
                "Complete ChatGPT authorization in your browser.");
        }
        var legacy = await StartAuthorizationAsync(new(context.CallbackSessionId, context.CallbackUri), cancellationToken);
        return legacy is null ? null : new(legacy.PackageId, legacy.AuthSessionId, PackageCallbackFlowKind.Browser,
            legacy.LaunchUrl, legacy.Message);
    }

    public async Task<PackageAuthStatus> CompleteAuthorizationAsync(PackageAuthSessionCompletionContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            if (_chatGpt.IsPending(context.AuthSessionId))
                return ChatGptStatus(await _chatGpt.CompleteAsync(context.AuthSessionId, context.QueryValues, cancellationToken));
            var session = await _codexConnectedAuthStrategy.CompleteAuthorizationAsync(context.AuthSessionId, context.QueryValues, cancellationToken);
            return new PackageAuthStatus(
                "younics.ai.agent.provider.openai",
                PackageAuthStatusKind.Connected,
                $"Connected. Session expires at {session.ExpiresAtUtc:O}.",
                CanAuthorize: true,
                CanDisconnect: true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new PackageAuthStatus(
                "younics.ai.agent.provider.openai",
                PackageAuthStatusKind.Failed,
                ex.Message,
                CanAuthorize: true,
                CanDisconnect: false);
        }
    }

    public Task CancelCallbackAsync(
        PackageCallbackCancellationContext context,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _chatGpt.Cancel(context.CallbackSessionId);
        _codexConnectedAuthStrategy.CancelAuthorization(context.CallbackSessionId);
        return Task.CompletedTask;
    }

    public async Task<PackageAuthStatus> DisconnectAsync(CancellationToken cancellationToken = default)
    {
        var registrations = await _chatGpt.ReadAsync(cancellationToken);
        if (registrations?.ActiveClientId is { } client)
        {
            var confirmed = await _chatGpt.DisconnectAsync(client, cancellationToken);
            return new(_packageContext.PackageId, PackageAuthStatusKind.NotConnected, confirmed ? "Signed out of ChatGPT."
                : "Signed out locally. Remote revocation was not confirmed; disconnect the app in ChatGPT Settings.", true, false);
        }
        cancellationToken.ThrowIfCancellationRequested();
        await _codexConnectedAuthStrategy.ClearSessionAsync(cancellationToken);
        return new PackageAuthStatus(
            "younics.ai.agent.provider.openai",
            PackageAuthStatusKind.NotConnected,
            "ChatGPT Plus/Pro OAuth session removed.",
            CanAuthorize: true,
            CanDisconnect: false);
    }

    private PackageAuthStatus ChatGptStatus(Auth.ChatGptRegistration account) => account.Tokens?.CanUsePlan == true
        ? new(_packageContext.PackageId, PackageAuthStatusKind.Connected, "ChatGPT plan usage is authorized.", true, true)
        : new(_packageContext.PackageId, PackageAuthStatusKind.NotConnected, account.Tokens is null
            ? "Sign in again with the saved ChatGPT account." : "Signed in. Enable ChatGPT plan usage or choose API-key billing.",
            true, account.Tokens is not null);
}
