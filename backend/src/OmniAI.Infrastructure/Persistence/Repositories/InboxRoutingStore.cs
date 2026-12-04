using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using OmniAI.Application.Conversations;
using OmniAI.Application.Conversations.Persistence;
using OmniAI.Domain.Authorization;
using OmniAI.Domain.Conversations;
using OmniAI.Domain.Tenants;
using OmniAI.Domain.Users;

namespace OmniAI.Infrastructure.Persistence.Repositories;

internal sealed class InboxRoute
{
    public TenantId Tenant { get; init; }
    public ChannelKind Channel { get; init; }
    public required string Language { get; init; }
    public TenantRoleId Role { get; init; }
}

internal sealed class InboxRouteConfiguration : IEntityTypeConfiguration<InboxRoute>
{
    public void Configure(EntityTypeBuilder<InboxRoute> builder)
    {
        builder.ToTable("inbox_routes");
        builder.HasKey(r => new { r.Tenant, r.Channel, r.Language });
        builder.Property(r => r.Tenant).HasColumnName("tenant_id").HasConversion(PersistenceConverters.TenantId);
        builder.Property(r => r.Channel).HasColumnName("channel").HasConversion<string>().HasMaxLength(32);
        builder.Property(r => r.Language).HasColumnName("language").HasMaxLength(2);
        builder.Property(r => r.Role).HasColumnName("role_id").HasConversion(PersistenceConverters.TenantRoleId);
        builder.HasOne<TenantRole>().WithMany().HasForeignKey(r => new { r.Role, r.Tenant })
            .HasPrincipalKey(r => new { r.Id, r.TenantId }).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed partial class InboxRoutingStore(OmniAiDbContext db) : IInboxRoutingStore
{
    public async Task<RoutingSettings> ReadAsync(TenantId tenant, CancellationToken token)
    {
        var roles = await db.TenantRoles.AsNoTracking().Where(r => r.TenantId == tenant)
            .ToListAsync(token).ConfigureAwait(false);
        var rules = await db.Set<InboxRoute>().AsNoTracking().Where(r => r.Tenant == tenant)
            .OrderBy(r => r.Channel).ThenBy(r => r.Language).ToListAsync(token).ConfigureAwait(false);
        var schedule = await db.Set<InboxSchedule>().AsNoTracking().Include(s => s.Destination)
            .SingleOrDefaultAsync(s => s.Tenant == tenant, token).ConfigureAwait(false);
        var limits = await db.Tenants.Where(t => t.Id == tenant).Select(t => new {
            Target = EF.Property<int>(t, "FirstReplyTargetMinutes"), Delay = EF.Property<int?>(t, "EscalationDelayMinutes")
        }).SingleAsync(token).ConfigureAwait(false);
        var intents = await db.Set<InboxIntentRoute>().AsNoTracking().Where(r => r.Tenant == tenant).OrderBy(r => r.Intent)
            .Select(r => new IntentRoutingRule(r.Intent, r.Role.Value)).ToListAsync(token).ConfigureAwait(false);
        var tagRules = await db.Set<InboxTagRoute>().AsNoTracking().Where(r => r.Tenant == tenant)
            .OrderBy(r => r.Priority).ThenBy(r => r.Channel == "*").ThenBy(r => r.Key).ThenBy(r => r.Channel)
            .Select(r => new TagRoutingRule(r.Name, r.Channel, r.Priority, r.Role.Value)).ToListAsync(token).ConfigureAwait(false);
        return new RoutingSettings([.. rules.Select(r => new RoutingRule(r.Channel.ToString(), r.Language, r.Role.Value))],
            [.. roles.Select(r => new RoutingTeam(r.Id.Value, r.Name.Value)).OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase)],
            schedule?.Hours() ?? RoutingHours.Default, limits.Target, limits.Delay) { TagRules = tagRules, IntentRules = intents };
    }

    internal static Task<int> TargetAsync(OmniAiDbContext db, TenantId tenant, CancellationToken token) =>
        db.Tenants.Where(t => t.Id == tenant).Select(t => EF.Property<int>(t, "FirstReplyTargetMinutes")).SingleAsync(token);

    public Task SetEscalationAsync(TenantId tenant, int? delay, CancellationToken token) =>
        db.Tenants.Where(t => t.Id == tenant).ExecuteUpdateAsync(
            updates => updates.SetProperty(t => EF.Property<int?>(t, "EscalationDelayMinutes"), delay), token);

    public Task SetTargetAsync(TenantId tenant, int minutes, CancellationToken token) =>
        db.Tenants.Where(t => t.Id == tenant).ExecuteUpdateAsync(
            updates => updates.SetProperty(t => EF.Property<int>(t, "FirstReplyTargetMinutes"), minutes), token);

    public async Task<bool> SetHoursAsync(TenantId tenant, RoutingHours hours, CancellationToken token)
    {
        hours.Validate();
        var minutes = Enumerable.Repeat(-1, 14).ToArray();
        foreach (var shift in hours.Shifts)
        {
            minutes[2 * shift.Day] = shift.StartMinute;
            minutes[2 * shift.Day + 1] = shift.EndMinute;
        }
        await using var transaction = await db.Database.BeginTransactionAsync(token).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO inbox_schedules (tenant_id, enabled, minutes) VALUES ({tenant.Value}, {hours.Enabled}, {minutes})
            ON CONFLICT (tenant_id) DO UPDATE SET enabled = excluded.enabled, minutes = excluded.minutes
            """, token).ConfigureAwait(false);
        if (hours.AfterHoursRoleId is { } role)
        {
            int changed = await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO inbox_after_hours_teams (tenant_id, role_id)
                SELECT tenant_id, id FROM tenant_roles WHERE tenant_id = {tenant.Value} AND id = {role}
                ON CONFLICT (tenant_id) DO UPDATE SET role_id = excluded.role_id
                """, token).ConfigureAwait(false);
            if (changed == 0)
            {
                return false;
            }
        }
        else
        {
            await db.Set<AfterHoursTeam>().Where(t => t.Tenant == tenant).ExecuteDeleteAsync(token).ConfigureAwait(false);
        }
        await transaction.CommitAsync(token).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> SetAsync(TenantId tenant, ChannelKind channel, string language, Guid? role, CancellationToken token)
    {
        if (role is null)
        {
            await db.Set<InboxRoute>().Where(r => r.Tenant == tenant && r.Channel == channel && r.Language == language)
                .ExecuteDeleteAsync(token).ConfigureAwait(false);
            return true;
        }
        int affected = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO inbox_routes (tenant_id, channel, language, role_id)
            SELECT tenant_id, {channel.ToString()}, {language}, id FROM tenant_roles WHERE tenant_id = {tenant.Value} AND id = {role.Value}
            ON CONFLICT (tenant_id, channel, language) DO UPDATE SET role_id = excluded.role_id
            """, token).ConfigureAwait(false);
        return affected == 1;
    }

    internal static async Task<RoutingDecision?> FirstMessageRoleAsync(OmniAiDbContext db, Conversation conversation, string text, DateTimeOffset sentAt,
        CancellationToken token)
    {
        if (conversation.AssignedTo is not null || conversation.Handling == ConversationHandling.Human ||
            await db.Set<Message>().AnyAsync(m => m.ConversationId == conversation.Id && m.Sender == MessageSender.Customer, token).ConfigureAwait(false))
        {
            return null;
        }
        return await MessageDecisionAsync(db, conversation, text, sentAt, token).ConfigureAwait(false);
    }

    private static async Task<RoutingDecision> MessageDecisionAsync(OmniAiDbContext db, Conversation conversation,
        string text, DateTimeOffset sentAt, CancellationToken token)
    {
        var schedule = await ScheduleAsync(db, conversation.TenantId, token).ConfigureAwait(false);
        if (schedule is not null && !schedule.Schedule.Hours().IsOpen(sentAt, schedule.TimeZone))
        {
            return new RoutingDecision(schedule.Schedule.Destination?.Role, "firstMessage", null, true);
        }
        if (RoutingIntent.Detect(text) is { } intent)
        {
            var match = await db.Set<InboxIntentRoute>().AsNoTracking().SingleOrDefaultAsync(r =>
                r.Tenant == conversation.TenantId && r.Intent == intent, token).ConfigureAwait(false);
            if (match is not null) { return new RoutingDecision(match.Role, "intent", intent); }
        }
        if (RoutingLanguage.Detect(text) is not { } language)
        {
            return new RoutingDecision(null, "firstMessage", null);
        }
        var rule = await db.Set<InboxRoute>().AsNoTracking().SingleOrDefaultAsync(r => r.Tenant == conversation.TenantId &&
            r.Channel == conversation.Channel && r.Language == language, token).ConfigureAwait(false);
        return rule is null ? new RoutingDecision(null, "firstMessage", null) : new RoutingDecision(rule.Role, "language", language);
    }

    private sealed record ScheduleZone(InboxSchedule Schedule, WorkspaceTimeZone TimeZone);
    private static Task<ScheduleZone?> ScheduleAsync(OmniAiDbContext db, TenantId tenant, CancellationToken token) =>
        (from s in db.Set<InboxSchedule>().AsNoTracking().Include(s => s.Destination)
                              join t in db.Tenants on s.Tenant equals t.Id
                              where s.Tenant == tenant && s.Enabled
                              select new ScheduleZone(s, t.TimeZone)).SingleOrDefaultAsync(token);

    internal static async Task AssignAsync(OmniAiDbContext db, Conversation conversation, RoutingDecision decision, DateTimeOffset now, CancellationToken token)
    {
        if (decision.Role is not null) { await LockWorkspaceAsync(db, conversation.TenantId, token).ConfigureAwait(false); }
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM conversations WHERE id = {conversation.Id.Value} FOR UPDATE", token).ConfigureAwait(false);
        await db.Entry(conversation).ReloadAsync(token).ConfigureAwait(false);
        // A different first turn may have committed while this candidate waited for the lock.
        if (!await db.Set<Message>().AnyAsync(m => m.ConversationId == conversation.Id && m.Sender == MessageSender.Customer, token).ConfigureAwait(false))
        {
            await AssignLockedAsync(db, conversation, decision, now, token).ConfigureAwait(false);
        }
    }

    internal static Task LockWorkspaceAsync(OmniAiDbContext db, TenantId tenant, CancellationToken token) =>
        db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtext('inbox-routing'), hashtext({tenant.Value.ToString()}))", token);

    private static async Task<ConversationMessageAuthor?> CandidateAsync(OmniAiDbContext db, Conversation conversation, TenantRoleId role, CancellationToken token)
    {
        var eligible = await new ConversationInboxStore(db).ListEligibleForRoleAsync(conversation.TenantId, role, token).ConfigureAwait(false);

        var ids = eligible.Select(member => UserId.From(member.UserId)).ToList();
        var candidate = ids.Count == 0 ? null : await db.TenantRoleAssignments.Where(a => a.TenantId == conversation.TenantId &&
                a.TenantRoleId == role && ids.Contains(a.UserId))
            .OrderBy(a => db.Conversations.Count(c => c.TenantId == conversation.TenantId && c.Status == ConversationStatus.Open &&
                c.AssignedTo == a.UserId)).ThenBy(a => a.UserId).FirstOrDefaultAsync(token).ConfigureAwait(false);
        return candidate is null ? null : eligible.Single(m => m.UserId == candidate.UserId.Value);
    }

    internal static async Task AssignLockedAsync(OmniAiDbContext db, Conversation conversation, RoutingDecision decision, DateTimeOffset now, CancellationToken token, Guid? expectedMember = null)
    {
        if (conversation.AssignedTo is not null || conversation.Handling == ConversationHandling.Human || conversation.Status != ConversationStatus.Open)
        {
            return;
        }
        if (decision.Role is not { } role)
        {
            conversation.RecordUnassignedRouting(new UnassignedRoutingAttempt(
                decision.AfterHours ? UnassignedRoutingAttempt.NoOnCallTeam : UnassignedRoutingAttempt.NoMatchingRule, decision.Source, decision.Match, decision.AfterHours, null, now));
            return;
        }
        var member = await CandidateAsync(db, conversation, role, token).ConfigureAwait(false);
        if (expectedMember.HasValue && expectedMember != member?.UserId) { return; }
        if (member is not null)
        {
            // Membership may have been revoked while workloads were read. Either keep the
            // role membership through the commit, or accept this turn in the general inbox.
            var retained = await db.Database.SqlQuery<string>($"""
                SELECT r.name AS "Value" FROM tenant_role_assignments a
                JOIN tenant_roles r ON r.tenant_id = a.tenant_id AND r.id = a.tenant_role_id
                JOIN tenant_memberships m ON m.tenant_id = a.tenant_id AND m.user_id = a.user_id
                WHERE a.tenant_id = {conversation.TenantId.Value} AND a.tenant_role_id = {role.Value} AND a.user_id = {member.UserId}
                FOR KEY SHARE OF a, m
                """).ToListAsync(token).ConfigureAwait(false);
            if (retained.Count != 0 && conversation.AssignTo(UserId.From(member.UserId), now))
            {
                db.Set<AutomaticAssignment>().Add(new AutomaticAssignment
                {
                    ConversationId = conversation.Id, OccurredAt = now, Source = decision.Source, Match = decision.Match,
                    AfterHours = decision.AfterHours, RoleId = role.Value, Team = retained[0],
                    UserId = member.UserId, Member = member.DisplayName ?? member.Email,
                });
                return;
            }
        }
        if (expectedMember.HasValue) { return; }
        var team = await db.TenantRoles.AsNoTracking().Where(r => r.TenantId == conversation.TenantId && r.Id == role)
            .Select(r => r.Name).SingleOrDefaultAsync(token).ConfigureAwait(false);
        conversation.RecordUnassignedRouting(new UnassignedRoutingAttempt(UnassignedRoutingAttempt.NoEligibleMember, decision.Source, decision.Match,
            decision.AfterHours, team?.Value, now));
    }
}
