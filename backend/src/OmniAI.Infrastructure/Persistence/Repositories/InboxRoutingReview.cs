using Microsoft.EntityFrameworkCore;
using OmniAI.Application.Conversations;
using OmniAI.Domain.Conversations;
using OmniAI.Domain.Tenants;

namespace OmniAI.Infrastructure.Persistence.Repositories;

internal sealed partial class InboxRoutingStore
{
    private static bool CanRetry(Conversation conversation) => conversation.Status == ConversationStatus.Open &&
        conversation.AssignedTo is null && conversation.Handling == ConversationHandling.Ai && conversation.UnassignedRouting is not null;

    private async Task<RoutingDecision> CurrentDecisionAsync(Conversation conversation, DateTimeOffset now, CancellationToken token)
    {
        var tag = await TagRoleAsync(db, conversation, string.Empty, now, token).ConfigureAwait(false);
        if (tag.Role is not null || tag.AfterHours) { return tag; }
        var first = await db.Set<Message>().Where(m => m.ConversationId == conversation.Id && m.Sender == MessageSender.Customer)
            .OrderBy(m => EF.Property<long>(m, PersistenceSchema.MessageIngestionSequence)).Select(m => m.Text)
            .FirstOrDefaultAsync(token).ConfigureAwait(false);
        return await MessageDecisionAsync(db, conversation, first ?? string.Empty, now, token).ConfigureAwait(false);
    }

    public async Task<RoutingPreview?> PreviewAsync(TenantId tenant, ConversationId id, DateTimeOffset now, CancellationToken token)
    {
        var current = await db.Conversations.Where(c => c.TenantId == tenant && c.Id == id)
            .Select(c => new { Conversation = c, Version = EF.Property<uint>(c, PersistenceSchema.XminConcurrencyToken) })
            .AsNoTracking().SingleOrDefaultAsync(token).ConfigureAwait(false);
        if (current is null || !CanRetry(current.Conversation)) { return null; }
        var decision = await CurrentDecisionAsync(current.Conversation, now, token).ConfigureAwait(false);
        RoutingCandidate? destination = null;
        if (decision.Role is { } role && await CandidateAsync(db, current.Conversation, role, token).ConfigureAwait(false) is { } member)
        {
            var name = await db.TenantRoles.Where(r => r.TenantId == tenant && r.Id == role)
                .Select(r => r.Name).SingleOrDefaultAsync(token).ConfigureAwait(false);
            if (name is not null) { destination = new(role.Value, name.Value, member.UserId, member.DisplayName ?? member.Email); }
        }
        return new RoutingPreview(current.Version, destination);
    }

    public async Task<RoutingConfirmationResult> ConfirmAsync(TenantId tenant, ConversationId id, RoutingConfirmation expected, DateTimeOffset now, CancellationToken token)
    {
        await using var tx = await db.Database.BeginTransactionAsync(token).ConfigureAwait(false);
        await LockWorkspaceAsync(db, tenant, token).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM conversations WHERE tenant_id = {tenant.Value} AND id = {id.Value} FOR UPDATE", token).ConfigureAwait(false);
        var conversation = await db.Conversations.SingleOrDefaultAsync(c => c.TenantId == tenant && c.Id == id, token).ConfigureAwait(false);
        if (conversation is null) { return RoutingConfirmationResult.Missing; }
        if (!CanRetry(conversation) || db.Entry(conversation).Property<uint>(PersistenceSchema.XminConcurrencyToken).CurrentValue != expected.Version)
        { return RoutingConfirmationResult.Changed; }
        var decision = await CurrentDecisionAsync(conversation, now, token).ConfigureAwait(false);
        if (decision.Role?.Value != expected.RoleId) { return RoutingConfirmationResult.Changed; }
        await AssignLockedAsync(db, conversation, decision, now, token, expected.UserId).ConfigureAwait(false);
        if (conversation.AssignedTo?.Value != expected.UserId)
        {
            return RoutingConfirmationResult.Changed;
        }
        await db.SaveChangesAsync(token).ConfigureAwait(false);
        await tx.CommitAsync(token).ConfigureAwait(false);
        return RoutingConfirmationResult.Assigned;
    }
}
