using OmniAI.Application.AiAgents.Persistence;
using OmniAI.Application.Marketing;
using OmniAI.Application.WebChat.Persistence;
using OmniAI.Application.WebChat.Protection;
using OmniAI.Domain;
using OmniAI.Domain.Conversations;
using OmniAI.Domain.WebChat;

namespace OmniAI.Application.WebChat.Hosted;

/// <summary>Exposes only the authenticated visitor's own request for one variant.</summary>
public sealed class HostedStockWaitlistHandler(
    PublicWebChatAccess access, IStockAlertStore alerts, IPublicChatProtection protection,
    IWebChatEndpointRepository endpoints, IAiAgentRepository agents, TimeProvider clock)
{
    public async Task<VisitorStockAlertView?> ReadAsync(
        Guid conversationId, string? credential, string variant, CancellationToken token)
    {
        var session = await AuthoriseAsync(conversationId, credential, token).ConfigureAwait(false);
        return session is null ? null : await alerts.GetVisitorAsync(
            session.TenantId.Value, session.ConversationId.Value, variant, token).ConfigureAwait(false);
    }

    public async Task<VisitorStockAlertView?> UpdateAsync(
        Guid conversationId, string? credential, ClientNetworkKey? network,
        string variant, bool requestAlert, bool affirmativeConsent, CancellationToken token)
    {
        await HostedChatWriteGuard.RequireRequestBudgetAsync(protection, network, token).ConfigureAwait(false);
        var session = await AuthoriseAsync(conversationId, credential, token).ConfigureAwait(false);
        if (session is null)
        {
            return null;
        }

        if (requestAlert)
        {
            RequireConsent(affirmativeConsent);

            // Allow opt-out and status reads even when the business has since closed the chat.
            await HostedChatWriteGuard.RequireServingAgentAsync(endpoints, agents, session, token).ConfigureAwait(false);
        }

        return await alerts.ApplyVisitorAsync(session.TenantId.Value, session.ConversationId.Value, variant,
            requestAlert ? StockAlertAction.Grant : StockAlertAction.Withdraw, clock.GetUtcNow(), token).ConfigureAwait(false);
    }

    internal static void RequireConsent(bool affirmativeConsent)
    {
        if (!affirmativeConsent)
        {
            throw new DomainValidationException("Confirm this one-time stock alert request.")
            {
                Code = "marketing.consent.required",
                Field = "affirmativeConsent",
            };
        }
    }

    private Task<WebChatSession?> AuthoriseAsync(Guid id, string? credential, CancellationToken token) =>
        access.AuthoriseAsync(ConversationId.From(id), credential, WebChatClientMode.Hosted, token);
}
