using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using OmniAI.Application.Conversations;
using OmniAI.Domain.Authorization;
using OmniAI.Domain.Conversations;
using OmniAI.Domain.Tenants;

namespace OmniAI.Infrastructure.Persistence.Repositories;

internal sealed class InboxTagRoute
{
    public TenantId Tenant { get; init; }
    public required string Key { get; init; }
    public required string Name { get; init; }
    public required string Channel { get; init; }
    public int Priority { get; init; }
    public TenantRoleId Role { get; init; }
}

internal sealed class InboxTagRouteConfiguration : IEntityTypeConfiguration<InboxTagRoute>
{
    public void Configure(EntityTypeBuilder<InboxTagRoute> row)
    {
        row.ToTable("inbox_tag_routes");
        row.HasKey(r => new { r.Tenant, r.Key, r.Channel });
        row.Property(r => r.Tenant).HasColumnName("tenant_id").HasConversion(PersistenceConverters.TenantId);
        row.Property(r => r.Key).HasColumnName("tag_key").HasMaxLength(60);
        row.Property(r => r.Name).HasColumnName("tag_name").HasMaxLength(60);
        row.Property(r => r.Channel).HasColumnName("channel").HasMaxLength(32);
        row.Property(r => r.Priority).HasColumnName("priority");
        row.Property(r => r.Role).HasColumnName("role_id").HasConversion(PersistenceConverters.TenantRoleId);
        row.HasOne<TenantRole>().WithMany().HasForeignKey(r => new { r.Role, r.Tenant })
            .HasPrincipalKey(r => new { r.Id, r.TenantId }).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed partial class InboxRoutingStore
{
    public async Task<bool> SaveTagRuleAsync(TenantId tenant, TagRoutingRule rule, CancellationToken token)
    {
        string key = InboxLabel.Key(rule.Tag);
        int affected = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO inbox_tag_routes (tenant_id, tag_key, tag_name, channel, priority, role_id)
            SELECT tenant_id, {key}, {rule.Tag}, {rule.Channel}, {rule.Priority}, id
            FROM tenant_roles WHERE tenant_id = {tenant.Value} AND id = {rule.RoleId}
            ON CONFLICT (tenant_id, tag_key, channel) DO UPDATE SET
                tag_name = excluded.tag_name, priority = excluded.priority, role_id = excluded.role_id
            """, token).ConfigureAwait(false);
        return affected == 1;
    }

    public Task DeleteTagRuleAsync(TenantId tenant, string tag, string channel, CancellationToken token)
    {
        string key = InboxLabel.Key(tag);
        return db.Set<InboxTagRoute>().Where(r => r.Tenant == tenant && r.Key == key && r.Channel == channel).ExecuteDeleteAsync(token);
    }

    internal static async Task<RoutingDecision> TagRoleAsync(OmniAiDbContext db, Conversation conversation,
        string addedTag, DateTimeOffset now, CancellationToken token)
    {
        string channel = conversation.Channel.ToString();
        var match = await (from rule in db.Set<InboxTagRoute>()
                           join tag in db.Set<ConversationTagRow>() on rule.Key equals tag.Key
                           where rule.Tenant == conversation.TenantId && tag.ConversationId == conversation.Id &&
                                 (rule.Channel == "*" || rule.Channel == channel)
                           orderby rule.Priority, rule.Channel == "*", rule.Key
                           select new { rule.Role, rule.Name }).FirstOrDefaultAsync(token).ConfigureAwait(false);
        if (match is null) { return new RoutingDecision(null, "tag", addedTag); }
        var schedule = await ScheduleAsync(db, conversation.TenantId, token).ConfigureAwait(false);
        if (schedule is not null && !schedule.Schedule.Hours().IsOpen(now, schedule.TimeZone))
        {
            return new RoutingDecision(schedule.Schedule.Destination?.Role, "tag", match.Name, true);
        }
        return new RoutingDecision(match.Role, "tag", match.Name);
    }
}
