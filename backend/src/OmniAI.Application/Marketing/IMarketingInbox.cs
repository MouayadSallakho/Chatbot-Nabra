using OmniAI.Application.Conversations;
using OmniAI.Domain.Conversations;
using OmniAI.Domain.Tenants;

namespace OmniAI.Application.Marketing;

public sealed record MarketingReplyRequest(string Source, string Reference, Guid CustomerId, string EventId, string Text);
public sealed record MarketingReplyResult(Guid ConversationId, Guid MessageId, bool Replayed);
public sealed record MarketingOrigin(string Source, string Name, string Subject);
public sealed record DeliveredRecipient(string Source, string Reference, Guid CustomerId);
public sealed record PreferenceSummary(string Subject, string Channel, string Purpose, bool CanStopChannel, string? LastChoice = null);

public interface IMarketingInbox
{
    Task<PreferenceSummary?> PreferencesAsync(Guid tenantId, DeliveredRecipient recipient, CancellationToken token);
    Task<bool> WithdrawAsync(Guid tenantId, DeliveredRecipient recipient, string scope, Guid requestId, CancellationToken token);
    Task<MarketingReplyResult?> SimulateReplyAsync(Guid tenantId, Guid actorId, MarketingReplyRequest request, CancellationToken token);
}

public sealed class MarketingInboxHandler(IMarketingInbox inbox, IConversationRealtimeNotifier realtime)
{
    public async Task<MarketingReplyResult?> ReplyAsync(TenantId tenant, Guid actor, MarketingReplyRequest request, CancellationToken token)
    {
        var result = await inbox.SimulateReplyAsync(tenant.Value, actor, request, token).ConfigureAwait(false);
        if (result is { Replayed: false })
        {
            await realtime.AnnounceQuietlyAsync(tenant, ConversationId.From(result.ConversationId), token).ConfigureAwait(false);
        }
        return result;
    }
}
