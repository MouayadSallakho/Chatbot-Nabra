using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using OmniAI.Application.Conversations;
using OmniAI.Domain.Authorization;
using OmniAI.Domain.Conversations;
using OmniAI.Domain.Tenants;

namespace OmniAI.Infrastructure.Persistence.Repositories;

internal sealed record RoutingDecision(TenantRoleId? Role, string Source, string? Match, bool AfterHours = false);

internal sealed class AutomaticAssignment
{
    public long Id { get; init; }
    public ConversationId ConversationId { get; init; }
    public DateTimeOffset OccurredAt { get; init; }
    public required string Source { get; init; }
    public string? Match { get; init; }
    public bool AfterHours { get; init; }
    public Guid RoleId { get; init; }
    public required string Team { get; init; }
    public Guid UserId { get; init; }
    public required string Member { get; init; }
}

internal sealed class AutomaticAssignmentConfiguration : IEntityTypeConfiguration<AutomaticAssignment>
{
    public void Configure(EntityTypeBuilder<AutomaticAssignment> b)
    {
        b.ToTable("conversation_automatic_assignments");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
        b.Property(x => x.ConversationId).HasColumnName("conversation_id").HasConversion(PersistenceConverters.ConversationId);
        b.Property(x => x.OccurredAt).HasColumnName("occurred_at");
        b.Property(x => x.Source).HasColumnName("source").HasMaxLength(20);
        b.Property(x => x.Match).HasColumnName("rule_value").HasMaxLength(60);
        b.Property(x => x.AfterHours).HasColumnName("after_hours");
        b.Property(x => x.RoleId).HasColumnName("role_id");
        b.Property(x => x.Team).HasColumnName("team_name");
        b.Property(x => x.UserId).HasColumnName("user_id");
        b.Property(x => x.Member).HasColumnName("member_name");
        b.HasIndex(x => new { x.ConversationId, x.Id });
        b.HasOne<Conversation>().WithMany().HasForeignKey(x => x.ConversationId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed partial class InboxOrganizationStore
{
    public async Task<AssignmentHistoryPage?> HistoryAsync(TenantId tenant, Guid conversation, long? before, CancellationToken token)
    {
        var id = ConversationId.From(conversation);
        var owned = db.Conversations.Where(c => c.Id == id && c.TenantId == tenant);
        if (!await owned.AnyAsync(token).ConfigureAwait(false)) { return null; }
        var events = db.Set<AutomaticAssignment>().Where(e => owned.Any(c => c.Id == e.ConversationId));
        if (before.HasValue) { events = events.Where(e => e.Id < before.Value); }
        const int pageSize = 20;
        var rows = await events.OrderByDescending(e => e.Id).Take(pageSize + 1)
            .Select(e => new AssignmentHistoryItem(e.Id, e.OccurredAt, e.Source, e.Match, e.AfterHours, e.Team, e.Member))
            .ToListAsync(token).ConfigureAwait(false);
        var items = rows.Take(pageSize).ToArray();
        return new AssignmentHistoryPage(items, rows.Count > pageSize ? items[^1].Id : null);
    }
}
