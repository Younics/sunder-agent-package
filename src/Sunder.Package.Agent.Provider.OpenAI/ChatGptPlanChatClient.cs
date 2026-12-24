using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Provider.OpenAI.Auth;
using Sunder.Package.Agent.Provider.OpenAI.Transport;
using Sunder.Package.Agent.Provider.Shared;

namespace Sunder.Package.Agent.Provider.OpenAI;

internal sealed class ChatGptPlanChatClient(AgentChatClientContext context, string clientId,
    ChatGptAuthorization authorization, ChatGptPlanTransport transport) : IChatClient
{
    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default)
        => ProviderChatResponseAggregator.AggregateAsync(GetStreamingResponseAsync(messages, options, cancellationToken),
            options?.ModelId ?? context.ModelId, cancellationToken);

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var account = await authorization.GetActiveAsync(cancellationToken);
        if (account?.ClientId != clientId || account.Tokens?.CanUsePlan != true)
            throw new AgentChatProviderException("The ChatGPT connection changed.",
                "Review your active ChatGPT registration in OpenAI settings before sending again.", "openai-auth-required")
                { FailureKind = AgentChatProviderFailureKind.Authentication };
        await foreach (var update in transport.StreamAsync(account, authorization, context, messages.ToArray(), options, cancellationToken))
            yield return update;
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
        => serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;
    public void Dispose() { }
}
