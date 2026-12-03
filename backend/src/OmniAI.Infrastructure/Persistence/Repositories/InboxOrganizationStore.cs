using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using OmniAI.Application.Conversations;
using OmniAI.Domain.Conversations;
using OmniAI.Domain.Tenants;
using OmniAI.Domain.Users;

namespace OmniAI.Infrastructure.Persistence.Repositories;

internal sealed class ConversationTagRow
{
    public ConversationId ConversationId { get; init; }
    public required string Key { get; init; }
    public required string Name { get; init; }
}

internal sealed class SavedInboxViewRow
{
    public TenantId TenantId { get; init; }
    public UserId UserId { get; init; }
    public required string Key { get; init; }
    public required string Definition { get; init; }
}

internal sealed class ConversationTagConfiguration : IEntityTypeConfiguration<ConversationTagRow>
{
    public void Configure(EntityTypeBuilder<ConversationTagRow> row)
    {
        row.ToTable("conversation_tags");
        row.HasKey(x => new { x.ConversationId, x.Key });
        row.Property(x => x.ConversationId).HasColumnName("conversation_id").HasConversion(PersistenceConverters.ConversationId);
        row.Property(x => x.Key).HasColumnName("tag_key").HasMaxLength(60);
        row.Property(x => x.Name).HasColumnName("name").HasMaxLength(60);
        row.HasOne<Conversation>().WithMany().HasForeignKey(x => x.ConversationId).OnDelete(DeleteBehavior.Cascade);
        row.HasIndex(x => new { x.Key, x.ConversationId });
    }
}
internal sealed class SavedInboxViewConfiguration : IEntityTypeConfiguration<SavedInboxViewRow>
{
    public void Configure(EntityTypeBuilder<SavedInboxViewRow> row)
    {
        row.ToTable("saved_inbox_views");
        row.HasKey(x => new { x.UserId, x.TenantId, x.Key });
        row.Property(x => x.TenantId).HasColumnName("tenant_id").HasConversion(PersistenceConverters.TenantId);
        row.Property(x => x.UserId).HasColumnName("user_id").HasConversion(PersistenceConverters.UserId);
        row.Property(x => x.Key).HasColumnName("view_key").HasMaxLength(60);
        row.Property(x => x.Definition).HasColumnName("definition").HasColumnType("jsonb");
        row.HasOne<TenantMembership>().WithMany().HasForeignKey(x => new { x.UserId, x.TenantId }).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed partial class InboxOrganizationStore(OmniAiDbContext db, TimeProvider clock) : IInboxOrganizationStore
{
    public async Task<IReadOnlyList<string>?> TagsAsync(TenantId tenant, Guid? conversation, CancellationToken token)
    {
        var owned = db.Conversations.Where(c => c.TenantId == tenant);
        if (conversation.HasValue)
        {
            var id = ConversationId.From(conversation.Value);
            owned = owned.Where(c => c.Id == id);
            if (!await owned.AnyAsync(token).ConfigureAwait(false)) { return null; }
        }
        var tags = db.Set<ConversationTagRow>().Where(t => owned.Any(c => c.Id == t.ConversationId));
        return await tags.GroupBy(t => t.Key).Select(g => g.Min(t => t.Name)!).OrderBy(name => name)
            .ToListAsync(token).ConfigureAwait(false);
    }

    public async Task<TagWriteResult> ChangeTagAsync(TenantId tenant, Guid conversation, string name, bool remove, CancellationToken token)
    {
        var id = ConversationId.From(conversation);
        var key = InboxLabel.Key(name);
        var owned = db.Conversations.Where(c => c.Id == id && c.TenantId == tenant);
        await using var tx = await db.Database.BeginTransactionAsync(token).ConfigureAwait(false);
        // Keep the lock order shared with first-turn routing, including when two tag writes race.
        if (!remove) { await InboxRoutingStore.LockWorkspaceAsync(db, tenant, token).ConfigureAwait(false); }
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM conversations WHERE id = {conversation} AND tenant_id = {tenant.Value} FOR UPDATE", token).ConfigureAwait(false);
        var current = await owned.SingleOrDefaultAsync(token).ConfigureAwait(false);
        if (current is null) { return TagWriteResult.NotFound; }
        var result = TagWriteResult.Stored;
        if (remove)
        {
            await db.Set<ConversationTagRow>().Where(t => t.Key == key && owned.Any(c => c.Id == t.ConversationId))
                .ExecuteDeleteAsync(token).ConfigureAwait(false);
        }
        else
        {
            int added = await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO conversation_tags (conversation_id, tag_key, name)
                SELECT id, {key}, {name} FROM conversations WHERE tenant_id = {tenant.Value} AND id = {conversation}
                ON CONFLICT DO NOTHING
                """, token).ConfigureAwait(false);
            if (added != 0 && current.Status == ConversationStatus.Open && current.AssignedTo is null && current.Handling != ConversationHandling.Human)
            {
                var now = clock.GetUtcNow();
                if (await InboxRoutingStore.TagRoleAsync(db, current, now, token).ConfigureAwait(false) is { } role)
                {
                    await InboxRoutingStore.AssignLockedAsync(db, current, role, now, token).ConfigureAwait(false);
                    if (current.AssignedTo is not null)
                    {
                        await db.SaveChangesAsync(token).ConfigureAwait(false);
                        result = TagWriteResult.Assigned;
                    }
                }
            }
        }
        await tx.CommitAsync(token).ConfigureAwait(false);
        return result;
    }

    public async Task<IReadOnlyList<SavedInboxView>> ViewsAsync(TenantId tenant, UserId member, CancellationToken token)
    {
        var rows = await db.Set<SavedInboxViewRow>().Where(v => v.UserId == member && v.TenantId == tenant)
            .OrderBy(v => v.Key).Select(v => v.Definition).ToListAsync(token).ConfigureAwait(false);
        return rows.Select(v => JsonSerializer.Deserialize<SavedInboxView>(v)!).ToArray();
    }

    public async Task SaveAsync(TenantId tenant, UserId member, SavedInboxView view, CancellationToken token)
    {
        string json = JsonSerializer.Serialize(view);
        string key = InboxLabel.Key(view.Name);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO saved_inbox_views (user_id, tenant_id, view_key, definition)
            VALUES ({member.Value}, {tenant.Value}, {key}, CAST({json} AS jsonb))
            ON CONFLICT (user_id, tenant_id, view_key) DO UPDATE SET definition = EXCLUDED.definition
            """, token).ConfigureAwait(false);
    }

    public async Task DeleteAsync(TenantId tenant, UserId member, string name, CancellationToken token)
    {
        string key = InboxLabel.Key(name);
        await db.Set<SavedInboxViewRow>().Where(v => v.UserId == member && v.TenantId == tenant && v.Key == key)
            .ExecuteDeleteAsync(token).ConfigureAwait(false);
    }
}
