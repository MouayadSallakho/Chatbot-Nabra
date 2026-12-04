using OmniAI.Application.Marketing;
using OmniAI.Application.WebChat.Persistence;
using OmniAI.Application.WebChat.Protection;
using OmniAI.Domain.WebChat;

namespace OmniAI.Application.WebChat.Hosted;

/// <summary>Proof issued to one browser for one business link.</summary>
public sealed record WaitlistBrowserProof(Guid Id, WebChatAccessTokenHash Hash, DateTimeOffset ExpiresAt);

public sealed class StandaloneStockWaitlistHandler(
    StartWebChatConversationHandler chat, IStockAlertStore alerts, IPublicChatProtection protection, TimeProvider clock)
{
    public Task<PublicWebChatEndpoint?> ResolveAsync(string publicKey, CancellationToken token) =>
        chat.ResolveAsync(publicKey, token);

    public Task<ClientNetworkKey> RequireWriteBudgetAsync(ClientNetworkKey? client, CancellationToken token) =>
        HostedChatWriteGuard.RequireRequestBudgetAsync(protection, client, token);

    public async Task<VisitorStockAlertView?> ReadAsync(PublicWebChatEndpoint endpoint, WaitlistBrowserProof? proof,
        string variant, CancellationToken token)
    {
        var key = StockAlertVariant.Normalize(variant);
        var session = await FindProvenSessionAsync(endpoint, proof, token).ConfigureAwait(false);
        return session is null ? new VisitorStockAlertView(key, "none")
            : await alerts.GetStandaloneAsync(session, key, token).ConfigureAwait(false);
    }

    public async Task<VisitorStockAlertView?> UpdateAsync(PublicWebChatEndpoint endpoint, WaitlistBrowserProof proof,
        ClientNetworkKey client, string variant, bool requestAlert, bool affirmativeConsent, CancellationToken token)
    {
        var key = StockAlertVariant.Normalize(variant);
        var session = await FindProvenSessionAsync(endpoint, proof, token).ConfigureAwait(false);
        var now = clock.GetUtcNow();
        if (!requestAlert)
        {
            return session is null ? new VisitorStockAlertView(key, "none")
                : await alerts.ApplyStandaloneAsync(session, key, StockAlertAction.Withdraw, now, token).ConfigureAwait(false);
        }

        HostedStockWaitlistHandler.RequireConsent(affirmativeConsent);
        if (!StartWebChatConversationHandler.IsServing(endpoint)) { throw new WebChatUnavailableException(); }
        if (session is not null)
        {
            return session.AiAgentId != endpoint.AiAgentId.Value ? null
                : await alerts.ApplyStandaloneAsync(session, key, StockAlertAction.Grant, now, token).ConfigureAwait(false);
        }

        // A new identity costs a customer row. Apply both the network and aggregate start budgets.
        var decision = await protection.AuthoriseConversationStartAsync(client, endpoint.Id, token).ConfigureAwait(false);
        if (!decision.Allowed) { throw new PublicChatRateLimitedException(decision.RetryAfter); }
        return await alerts.GrantStandaloneAsync(proof.Id, endpoint.TenantId.Value, endpoint.Id.Value, endpoint.AiAgentId.Value,
            proof.Hash, key, now, proof.ExpiresAt, token).ConfigureAwait(false);
    }

    public async Task<StockWaitlistSession?> FindProvenSessionAsync(PublicWebChatEndpoint endpoint, WaitlistBrowserProof? proof,
        CancellationToken token)
    {
        var now = clock.GetUtcNow();
        if (proof is null || proof.ExpiresAt <= now) { return null; }
        var session = await alerts.FindWaitlistSessionAsync(proof.Id, token).ConfigureAwait(false);
        return session is not null && session.TenantId == endpoint.TenantId.Value && session.EndpointId == endpoint.Id.Value
            && session.ExpiresAt > now && session.CredentialHash.Equals(proof.Hash) ? session : null;
    }

    public async Task<StorefrontCampaignConsent?> CampaignConsentAsync(PublicWebChatEndpoint endpoint, WaitlistBrowserProof? proof,
        string variant, StorefrontCampaignChoice? change, CancellationToken token)
    {
        var session = await FindProvenSessionAsync(endpoint, proof, token).ConfigureAwait(false);
        if (session is null || session.AiAgentId != endpoint.AiAgentId.Value) { return null; }
        if (change is not null && !StartWebChatConversationHandler.IsServing(endpoint)) { throw new WebChatUnavailableException(); }
        return await alerts.StorefrontConsentAsync(session, StockAlertVariant.Normalize(variant), change, token).ConfigureAwait(false);
    }
}
