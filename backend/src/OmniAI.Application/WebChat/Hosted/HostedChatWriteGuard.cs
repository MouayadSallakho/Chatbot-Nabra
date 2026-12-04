using OmniAI.Application.AiAgents.Persistence;
using OmniAI.Application.Concurrency;
using OmniAI.Application.WebChat.Persistence;
using OmniAI.Application.WebChat.Protection;
using OmniAI.Domain.AiAgents;
using OmniAI.Domain.WebChat;

namespace OmniAI.Application.WebChat.Hosted;

internal static class HostedChatWriteGuard
{
    /// <summary>
    /// The agent this conversation is bound to, if it may still answer.
    /// </summary>
    /// <exception cref="WebChatUnavailableException">
    /// The endpoint was withdrawn, or the agent is no longer active.
    /// </exception>
    internal static async Task<AiAgent> RequireServingAgentAsync(
        IWebChatEndpointRepository endpoints,
        IAiAgentRepository agents,
        WebChatSession session,
        CancellationToken cancellationToken)
    {
        Versioned<WebChatEndpoint>? endpoint = await endpoints
            .FindAsync(session.TenantId, session.EndpointId, cancellationToken)
            .ConfigureAwait(false);

        if (endpoint is null || !endpoint.Value.IsServingPublicTraffic)
        {
            throw new WebChatUnavailableException();
        }

        // The agent recorded on the session, not the one the endpoint currently
        // names. They are the same today because an endpoint's agent cannot be
        // changed -- and this line is what keeps them the same if that ever
        // becomes possible.
        Versioned<AiAgent>? agent = await agents
            .FindAsync(session.TenantId, session.AiAgentId, cancellationToken)
            .ConfigureAwait(false);

        if (agent is null || agent.Value.Status != AiAgentStatus.Active)
        {
            throw new WebChatUnavailableException();
        }

        return agent.Value;
    }

    internal static async Task<ClientNetworkKey> RequireRequestBudgetAsync(
        IPublicChatProtection protection, ClientNetworkKey? client, CancellationToken token)
    {
        if (client is not { IsEmpty: false } network)
        {
            throw new PublicChatProtectionUnavailableException(
                "No trustworthy client network identity could be established for a public web chat write.");
        }

        var decision = await protection.AuthoriseRequestAsync(network, token).ConfigureAwait(false);
        if (!decision.Allowed)
        {
            throw new PublicChatRateLimitedException(decision.RetryAfter);
        }
        return network;
    }
}
