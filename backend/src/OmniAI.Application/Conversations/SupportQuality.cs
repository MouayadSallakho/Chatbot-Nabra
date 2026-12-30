using OmniAI.Application.Authorization;
using OmniAI.Application.WebChat.Hosted;
using OmniAI.Application.WebChat.Protection;
using OmniAI.Domain.Authorization;
using OmniAI.Domain.Conversations;
using OmniAI.Domain.Tenants;
using OmniAI.Domain.WebChat;

namespace OmniAI.Application.Conversations;

public sealed record RateReply(Guid MessageId, bool? Helpful);
public sealed record QualityItem(Guid ConversationId, string Reason, DateTimeOffset OccurredAt);

public interface ISupportQualityStore
{
    Task<bool> RateAsync(Guid conversation, Guid message, bool helpful, DateTimeOffset now, CancellationToken token);
    Task<IReadOnlyList<QualityItem>> QueueAsync(Guid tenant, DateTimeOffset now, CancellationToken token);
}

public sealed class RateReplyHandler(PublicWebChatAccess access, ISupportQualityStore store,
    IPublicChatProtection protection, TimeProvider clock)
{
    public async Task<bool> HandleAsync(Guid id, string? credential, WebChatClientMode mode,
        ClientNetworkKey? network, RateReply input, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(input);
        await HostedChatWriteGuard.RequireRequestBudgetAsync(protection, network, token).ConfigureAwait(false);
        if (input.Helpful is not bool helpful || input.MessageId == Guid.Empty ||
            await access.AuthoriseAsync(ConversationId.From(id), credential, mode, token).ConfigureAwait(false) is null)
        {
            return false;
        }

        return await store.RateAsync(id, input.MessageId, helpful, clock.GetUtcNow(), token).ConfigureAwait(false);
    }
}

public sealed class SupportQualityHandler(TenantAuthorizer authorizer, ISupportQualityStore store, TimeProvider clock)
{
    public async Task<IReadOnlyList<QualityItem>?> QueueAsync(Guid tenant, CancellationToken token) =>
        await authorizer.RequireAsync(TenantId.From(tenant), PlatformPermissions.ConversationsView, token).ConfigureAwait(false)
            ? await store.QueueAsync(tenant, clock.GetUtcNow(), token).ConfigureAwait(false)
            : null;
}
