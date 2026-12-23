using System.Security.Cryptography;
using System.Text;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Provider.OpenAI.Auth;
using AgentModelDescriptor = Sunder.Generated.Packages.Younics_Ai_Agent_Models.AgentModelDescriptor;

namespace Sunder.Package.Agent.Provider.OpenAI.Transport;

internal sealed partial class ChatGptPlanTransport
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly object _gate = new();
    private Discovery? _pending;
    private Snapshot? _snapshot;

    private readonly record struct AccountKey(string Client, string Subject, long Revision, string TokenDigest);
    private sealed record Snapshot(AccountKey Key, long Created, IReadOnlyList<AgentModelDescriptor> Models);

    private sealed class Discovery
    {
        internal AccountKey Key { get; }
        internal CancellationTokenSource Lifetime { get; }
        internal Lazy<Task<IReadOnlyList<AgentModelDescriptor>>> Request { get; }
        internal int Readers;

        internal Discovery(AccountKey key, ChatGptPlanTransport owner, ChatGptRegistration account)
        {
            Key = key;
            Lifetime = new(CatalogTimeout, owner._clock);
            Request = new(() => owner.FetchAsync(account, Lifetime.Token));
        }
    }

    // Readiness, the model picker and optional background work share discovery
    // only. StreamAsync still validates the live account and model before a POST.
    internal async Task<IReadOnlyList<AgentModelDescriptor>> DiscoverModelsAsync(
        ChatGptRegistration account, long revision, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var key = new AccountKey(account.ClientId, account.Subject, revision,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(account.Tokens!.AccessToken))));
        Discovery lookup;
        lock (_gate)
        {
            if (_snapshot is { } saved && saved.Key == key
                && _clock.GetElapsedTime(saved.Created) < TimeSpan.FromSeconds(10))
                return saved.Models;
            _snapshot = null;
            if (_pending is { } pending && pending.Key == key)
                lookup = pending;
            else lookup = _pending = new(key, this, account);
            lookup.Readers++;
        }
        // HTTP runs outside the lock. Each reader may stop independently.
        var request = lookup.Request.Value;
        try
        {
            return await OpenAiExceptionMapper.ReadTransportAsync(request.WaitAsync(token), token);
        }
        finally
        {
            bool last;
            lock (_gate)
            {
                last = --lookup.Readers == 0;
                if (last && _pending == lookup)
                {
                    _pending = null;
                    if (request.IsCompletedSuccessfully && request.Result.Count > 0 && !lookup.Lifetime.IsCancellationRequested)
                        _snapshot = new(key, _clock.GetTimestamp(), request.Result);
                }
            }
            if (last)
            {
                if (!request.IsCompleted) lookup.Lifetime.Cancel();
                lookup.Lifetime.Dispose();
            }
        }
    }

    private async Task<IReadOnlyList<AgentModelDescriptor>> FetchAsync(ChatGptRegistration account, CancellationToken token)
    {
        // Only the idempotent discovery GET has a local retry. Both attempts
        // share one deadline. Leave rate limits and server backoff alone.
        try { return await ListModelsAsync(account, token); }
        catch (AgentChatProviderException error) when (!token.IsCancellationRequested
            && error.RetryAfterMilliseconds is null && error.StatusCode is null or 408 or >= 500
            && error.FailureKind is AgentChatProviderFailureKind.Transient or AgentChatProviderFailureKind.Timeout
                or AgentChatProviderFailureKind.Overloaded)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250), token);
            return await ListModelsAsync(account, token);
        }
    }
}
