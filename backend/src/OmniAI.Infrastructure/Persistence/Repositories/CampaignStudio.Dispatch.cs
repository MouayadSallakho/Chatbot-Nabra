using System.Text.Json;
using OmniAI.Application.Conversations;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using OmniAI.Application.Marketing;
using OmniAI.Application.Marketing.Journeys;
using OmniAI.Domain.Customers;
using OmniAI.Domain.Tenants;
using OmniAI.Infrastructure.Persistence.Configurations;

namespace OmniAI.Infrastructure.Persistence.Repositories;

internal sealed partial class CampaignStudio
{
    private const int BulkPageSize = 100;
    private static readonly TimeSpan BulkInterval = TimeSpan.FromSeconds(15);

    private sealed class Limits
    {
        public long ReservedMinor { get; set; }
        public long WorkspaceSpend { get; set; }
        public required StudioSettings Policy { get; init; }
        public DateTimeOffset Now { get; init; }
        public bool Stopped => Policy.Stopped;
        public HashSet<string> Sources { get; } = new(StringComparer.Ordinal);
        public Dictionary<CustomerId, int> Global { get; } = [];
        public Dictionary<CustomerId, int> Channel { get; } = [];
        public Dictionary<string, int> Resources { get; } = new(StringComparer.Ordinal);
        public HashSet<(CustomerId, string)> Consumed { get; } = [];
        public Dictionary<string, DateTimeOffset> LastOneTimeAlert { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, int> DestinationFrequency { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, HashSet<CustomerId>> DestinationOwners { get; } = new(StringComparer.Ordinal);
        public void Claim(string key, CustomerId customer)
        {
            if (!DestinationOwners.TryGetValue(key, out var owners)) { DestinationOwners[key] = owners = []; }
            owners.Add(customer);
        }
        public void Reserve(CustomerId customer, string? resource, CampaignSpec spec, string? identity)
        {
            if (Destination(spec.Channel, identity) is { } key)
            {
                DestinationFrequency[key] = DestinationFrequency.GetValueOrDefault(key) + 1;
                if (spec.Journey is "booking-waitlist" or "back-in-stock") { LastOneTimeAlert[key] = Now; }
            }
            ReservedMinor += spec.UnitCostMinor;
            WorkspaceSpend += spec.UnitCostMinor;
            Global[customer] = Global.GetValueOrDefault(customer) + 1;
            Channel[customer] = Channel.GetValueOrDefault(customer) + 1;
            if (resource is not null) { Resources[resource] = Resources.GetValueOrDefault(resource) + 1; }
        }
    }

    private async Task<Limits> RuntimeLimitsAsync(TenantId tenant, StudioCampaignRow campaign, CampaignSpec spec, DateTimeOffset now,
        IReadOnlyCollection<Candidate> candidates, CancellationToken token, StudioSettings? currentPolicy = null)
    {
        var q = db.Set<StudioDeliveryRow>().AsNoTracking().Where(r => r.TenantId == tenant);
        var accepted = q.Where(r => AcceptedStatuses.Contains(r.Status));
        var policy = currentPolicy ?? await SettingsAsync(tenant.Value, token).ConfigureAwait(false);
        var cutoff = now.AddDays(-1);
        var limits = new Limits
        {
            Policy = policy,
            Now = now,
            WorkspaceSpend = policy.DailyBudgetMinor is null ? 0 : await accepted.Where(r => r.AttemptedAt > cutoff && r.Currency == policy.Currency)
                .SumAsync(r => (long)r.CostMinor, token).ConfigureAwait(false),
            ReservedMinor = await accepted.Where(r => r.CampaignId == campaign.Id).SumAsync(r => (long)r.CostMinor, token).ConfigureAwait(false),
        };
        var selected = candidates.Select(c => c.Customer).Distinct().ToArray();
        var groups = await accepted.Where(r => r.AttemptedAt > cutoff && selected.Contains(r.CustomerId)).GroupBy(r => new { r.CustomerId, r.Channel })
            .Select(g => new { g.Key.CustomerId, g.Key.Channel, Total = g.Count() }).ToListAsync(token).ConfigureAwait(false);
        foreach (var group in groups)
        {
            limits.Global[group.CustomerId] = limits.Global.GetValueOrDefault(group.CustomerId) + group.Total;
            if (group.Channel == spec.Channel) { limits.Channel[group.CustomerId] = group.Total; }
        }
        if (spec.Journey is "booking-waitlist" or "back-in-stock")
        {
            var resources = await accepted.Where(r => r.Subject == spec.Subject && r.ResourceKey != null && (r.HoldUntil == null || r.HoldUntil > now))
                .GroupBy(r => r.ResourceKey!).Select(g => new { Key = g.Key, Count = g.Count() }).ToListAsync(token).ConfigureAwait(false);
            foreach (var r in resources) { limits.Resources[r.Key] = r.Count; }
            var isStock = spec.Journey == "back-in-stock";
            var resource = (isStock ? "stock:" : "slot:") + spec.Subject;
            var sku = spec.Subject.ToUpperInvariant();
            var legacyHolds = !isStock ? 0 : await db.Database.SqlQuery<int>($"""
                SELECT count(*)::int AS "Value" FROM marketing_stock_alert_events l
                WHERE l.tenant_id={tenant.Value} AND l.variant_key={sku} AND l.action='simulated' AND l.occurred_at BETWEEN
                    (SELECT max(occurred_at) FROM marketing_journey_events WHERE tenant_id={tenant.Value}
                        AND subject={spec.Subject} AND kind='inventory-updated' AND occurred_at<={now}) AND {now}
                """).SingleAsync(token).ConfigureAwait(false);
            var depletion = await db.Database.SqlQuery<long>($"""
                WITH snapshot AS (
                  SELECT max(occurred_at) at FROM marketing_journey_events WHERE tenant_id={tenant.Value} AND customer_id IS NULL
                    AND subject={spec.Subject} AND kind={ (isStock ? "inventory-updated" : "slot-availability") } AND occurred_at<={now}
                ), confirmed AS (
                  SELECT DISTINCT ON (data->>'reference') customer_id,occurred_at,data->>'reference' ref,
                      greatest(coalesce((data->>'quantity')::int,1),1) quantity
                  FROM marketing_journey_events WHERE tenant_id={tenant.Value} AND subject={spec.Subject}
                    AND kind={ (isStock ? "purchase-confirmed" : "booking-confirmed") } AND data->>'reference' IS NOT NULL AND occurred_at<={now}
                  ORDER BY data->>'reference',occurred_at,event_id
                ), active AS (
                  SELECT o.customer_id,sum(o.quantity) quantity FROM confirmed o,snapshot
                  WHERE o.occurred_at>=snapshot.at AND ({isStock} OR NOT EXISTS(
                    SELECT 1 FROM marketing_journey_events c WHERE c.tenant_id={tenant.Value} AND c.subject={spec.Subject} AND c.kind='booking-cancelled'
                      AND coalesce(c.data->>'relatedReference',c.data->>'reference')=o.ref AND c.occurred_at BETWEEN o.occurred_at AND {now}))
                  GROUP BY o.customer_id
                )
                SELECT coalesce(sum(greatest(a.quantity-(SELECT count(*) FROM marketing_campaign_deliveries d
                  WHERE d.tenant_id={tenant.Value} AND d.customer_id=a.customer_id AND d.resource_key={resource}
                    AND d.status IN ('delivered','unknown') AND (d.hold_until IS NULL OR d.hold_until>{now}))
                    -(SELECT count(*) FROM marketing_stock_alert_events l,snapshot WHERE {isStock}
                        AND l.tenant_id={tenant.Value} AND l.customer_id=a.customer_id AND l.variant_key={sku} AND l.action='simulated'
                        AND l.occurred_at BETWEEN snapshot.at AND {now}),0)),0)::bigint AS "Value" FROM active a
                """).SingleAsync(token).ConfigureAwait(false);
            limits.Resources[resource] = (int)Math.Min(int.MaxValue, limits.Resources.GetValueOrDefault(resource) + (long)legacyHolds + depletion);
        }
        var consumed = await q.Where(r => selected.Contains(r.CustomerId) && r.Journey == spec.Journey && r.Subject == spec.Subject
            && (AcceptedStatuses.Contains(r.Status) || r.Status == "control")).Select(r => new { r.CustomerId, r.TriggerEventId }).ToListAsync(token).ConfigureAwait(false);
        foreach (var c in consumed) { limits.Consumed.Add((c.CustomerId, c.TriggerEventId)); }
        var sources = candidates.Where(c => c.SourceReference != null).Select(c => c.SourceReference!).Distinct().ToArray();
        if (sources.Length > 0)
        {
            var consumedSources = await q.Where(r => r.Channel == spec.Channel && r.SourceReference != null && sources.Contains(r.SourceReference) &&
                (AcceptedStatuses.Contains(r.Status) || r.Status == "control")).Select(r => r.SourceReference!).ToListAsync(token).ConfigureAwait(false);
            limits.Sources.UnionWith(consumedSources);
        }
        await ReadDestinationLimitsAsync(tenant, spec, candidates, limits, cutoff, token).ConfigureAwait(false);
        return limits;
    }

    private static JourneyDecision RuntimeDecision(TenantId tenant, CampaignSpec spec, Candidate candidate, Limits limits)
    {
        var decision = candidate.Decision;
        if (decision.Status != "eligible") { return decision; }
        JourneyDecision Wait(string why) => decision with { Status = "waiting", Reason = why, DueAt = null };
        if (limits.Stopped) { return Wait("emergency_stop"); }
        if (limits.Consumed.Contains((candidate.Customer, decision.TriggerEventId!))) { return decision with { Status = "excluded", Reason = "already_consumed" }; }
        if (candidate.SourceReference is { } source && limits.Sources.Contains(source)) { return decision with { Status = "excluded", Reason = "already_consumed" }; }
        var destination = Destination(spec.Channel, decision.Identity);
        bool freshRequest = false;
        if (destination is not null && spec.Journey is ("booking-waitlist" or "back-in-stock")
            && limits.LastOneTimeAlert.TryGetValue(destination, out var previousAlert))
        {
            if (decision.ConsentAt is null || decision.ConsentAt <= previousAlert)
            { return decision with { Status = "excluded", Reason = "consent_consumed" }; }
            freshRequest = true;
        }
        if (!freshRequest && destination is not null && limits.DestinationOwners.TryGetValue(destination, out var owners)
            && (IsOfferJourney(spec.Journey) || owners.Any(o => o != candidate.Customer)))
        { return decision with { Status = "excluded", Reason = "duplicate_destination" }; }
        if (MessageFor(tenant, spec, candidate.Customer).Contains("{{name}}", StringComparison.Ordinal) && string.IsNullOrWhiteSpace(candidate.Name)) { return Wait("missing_variable"); }
        if (decision.ResourceKey is { } key && decision.Capacity <= limits.Resources.GetValueOrDefault(key)) { return Wait("capacity_unavailable"); }
        if (limits.ReservedMinor + spec.UnitCostMinor > spec.BudgetMinor) { return Wait("budget_limit"); }
        if (limits.Policy.DailyBudgetMinor is { } budget &&
            (spec.Currency != limits.Policy.Currency || limits.WorkspaceSpend + spec.UnitCostMinor > budget)) { return Wait("workspace_budget_limit"); }
        if (destination is not null && limits.DestinationFrequency.GetValueOrDefault(destination) >= Math.Min(spec.ChannelCap, limits.Policy.ChannelCap!.Value))
        { return Wait("frequency_limit"); }
        if (limits.Global.GetValueOrDefault(candidate.Customer) >= Math.Min(spec.FrequencyCap, limits.Policy.FrequencyCap!.Value)
            || limits.Channel.GetValueOrDefault(candidate.Customer) >= Math.Min(spec.ChannelCap, limits.Policy.ChannelCap!.Value)) { return Wait("frequency_limit"); }
        return InControl(tenant, spec, candidate.Customer)
            ? decision with { Status = "control", Reason = "comparison_group" } : decision;
    }

    public async Task<CampaignReport> RunAsync(Guid tenantId, Guid campaign, CampaignCommand command, Guid? actor,
        bool reconcile, CancellationToken token)
    {
        await ExecuteAsync(tenantId, campaign, command, actor, reconcile, token).ConfigureAwait(false);
        return await ReportAsync(tenantId, campaign, 0, token).ConfigureAwait(false);
    }

    private async Task ExecuteAsync(Guid tenantId, Guid campaign, CampaignCommand command, Guid? actor,
        bool reconcile, CancellationToken token, SupportActivity.Page? opportunity = null)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Limit is < 1 or > 1000 || command.Outcome is not ("delivered" or "temporary" or "unknown" or "rejected"))
        { throw Invalid("Use a supported simulator outcome and a batch size of 1–1,000."); }
        var tenant = TenantId.From(tenantId);
        await using (var tx = await db.Database.BeginTransactionAsync(token).ConfigureAwait(false))
        {
            if (actor is null && !reconcile)
            {
                if (!await StockWaitlistLock.TryBeforeBatchRunAsync(db, tenant, token).ConfigureAwait(false)) { return; }
            }
            else { await StockWaitlistLock.BeforeBatchRunAsync(db, tenant, token).ConfigureAwait(false); }
            var row = await FindAsync(tenant, campaign, token).ConfigureAwait(false);
            CheckVersion(row, command.Version);
            var now = clock.GetUtcNow();
            var spec = Spec(row);
            var q = db.Set<StudioDeliveryRow>().Where(r => r.TenantId == tenant && r.CampaignId == campaign);
            if (reconcile)
            {
                var unknown = await q.Where(r => r.Status == "unknown").OrderBy(r => r.Id).Take(command.Limit).ToListAsync(token).ConfigureAwait(false);
                var ids = unknown.Select(x => x.Id).ToArray();
                var receipts = await db.Set<StudioReceiptRow>().Where(x => x.TenantId == tenant && ids.Contains(x.DeliveryId))
                    .Select(x => x.DeliveryId).ToListAsync(token).ConfigureAwait(false);
                var accepted = receipts.ToHashSet();
                foreach (var delivery in unknown.Where(d => accepted.Contains(d.Id)))
                {
                    delivery.Status = "delivered"; delivery.Reason = "receipt_reconciled"; delivery.UpdatedAt = now;
                }
                Audit(tenant, row, actor, "reconciled", now);
            }
            else
            {
                if (row.Status != "approved") { throw Conflict("Approve the current campaign version before running it."); }
                var policy = await SettingsAsync(tenant.Value, token).ConfigureAwait(false);
                if (policy.Stopped) { throw Conflict("The workspace has stopped campaigns."); }
                var due = q.AsNoTracking().Where(r => r.Version == row.Version && OpenStatuses.Contains(r.Status)
                    && (r.NextAttemptAt == null || r.NextAttemptAt <= now || (actor != null && r.Status == "waiting")))
                    .OrderBy(r => r.RequestedAt).ThenBy(r => r.CustomerId);
                var audit = db.Set<StudioAuditRow>().AsNoTracking().Where(a => a.TenantId == tenant);
                bool knownBulk = await audit.AnyAsync(a => a.CampaignId == campaign && a.Version == row.Version && a.Action == "bulk_page", token).ConfigureAwait(false);
                int pageSize = Math.Min(command.Limit, BulkPageSize);
                var pending = await due.Take(knownBulk ? pageSize : BulkPageSize + 1).ToListAsync(token).ConfigureAwait(false);
                bool bulk = pending.Count > 0 && (knownBulk || pending.Count > BulkPageSize);
                if (pending.Count > pageSize) { pending.RemoveRange(pageSize, pending.Count - pageSize); }
                if (bulk)
                {
                    var since = now - BulkInterval;
                    var recent = await audit.Where(a => a.CampaignId == null && a.Action == "workspace_bulk_page" && a.At > since)
                        .OrderByDescending(a => a.At).Select(a => new { a.At }).FirstOrDefaultAsync(token).ConfigureAwait(false);
                    if (recent is not null)
                    {
                        var ready = recent.At + BulkInterval;
                        if (actor.HasValue) { throw new StudioCampaignPacedException((int)Math.Ceiling((ready - now).TotalSeconds)); }
                        row.NextRunAt = ready;
                        await db.SaveChangesAsync(token).ConfigureAwait(false);
                        await tx.CommitAsync(token).ConfigureAwait(false);
                        return;
                    }
                }
                if (opportunity is { } beforeRead && !supportActivity.CanContinue(beforeRead)) { return; }
                var selected = await CandidatesAsync(tenant, spec, pending.Select(r => r.CustomerId).ToArray(), now, token, lockHandling: true).ConfigureAwait(false);
                var limits = await RuntimeLimitsAsync(tenant, row, spec, now, selected, token, policy).ConfigureAwait(false);
                var candidates = selected.ToDictionary(c => c.Customer);
                foreach (var delivery in pending)
                {
                    if (!candidates.TryGetValue(delivery.CustomerId, out var c) || c.Decision.TriggerEventId != delivery.TriggerEventId)
                    {
                        delivery.Status = "skipped"; delivery.Reason = "trigger_changed"; delivery.UpdatedAt = now;
                        continue;
                    }
                    var decision = RuntimeDecision(tenant, spec, c, limits);
                    if (decision.Status == "eligible" && delivery.Identity is { } approvedIdentity && approvedIdentity != decision.Identity)
                    { decision = decision with { Status = "excluded", Reason = "identity_changed" }; }
                    delivery.UpdatedAt = now;
                    delivery.Identity ??= decision.Identity;
                    delivery.SourceReference = c.SourceReference;
                    if ((decision.Status == "control" || (decision.Status == "eligible" && command.Outcome is "delivered" or "unknown"))
                        && c.SourceReference is { } origin) { limits.Sources.Add(origin); }
                    if ((decision.Status == "control" || (decision.Status == "eligible" && command.Outcome is "delivered" or "unknown"))
                        && Destination(spec.Channel, decision.Identity) is { } address) { limits.Claim(address, c.Customer); }
                    if (decision.Status != "eligible")
                    {
                        delivery.Status = decision.Status == "excluded" ? "skipped" : decision.Status;
                        delivery.Reason = decision.Reason;
                        delivery.NextAttemptAt = decision.Status == "waiting"
                            ? (decision.DueAt > now ? decision.DueAt : now.AddMinutes(1)) : null;
                        continue;
                    }
                    delivery.Attempts++;
                    delivery.AttemptedAt = now;
                    delivery.Message = RenderedVariables().Replace(MessageFor(tenant, spec, c.Customer),
                        variable => variable.Value == "{{name}}" ? c.Name ?? "" : spec.Subject);
                    delivery.Reason = "simulated_" + command.Outcome;
                    delivery.Status = command.Outcome;
                    delivery.NextAttemptAt = null;
                    if (command.Outcome == "temporary")
                    {
                        if (delivery.Attempts >= 3) { delivery.Status = "rejected"; delivery.Reason = "retry_exhausted"; }
                        else { delivery.NextAttemptAt = now.AddSeconds(30 * delivery.Attempts); }
                    }
                    if (command.Outcome is "delivered" or "unknown")
                    {
                        delivery.CostMinor = spec.UnitCostMinor;
                        delivery.ResourceKey = decision.ResourceKey;
                        delivery.HoldUntil = spec.Journey == "booking-waitlist"
                            ? Earlier(decision.ResourceExpiresAt, now.AddMinutes(15)) : decision.ResourceExpiresAt;
                        limits.Reserve(c.Customer, decision.ResourceKey, spec, decision.Identity);
                        limits.Consumed.Add((c.Customer, delivery.TriggerEventId));
                    }
                }
                if (opportunity is { } beforeWrite && !supportActivity.CanContinue(beforeWrite)) { return; }
                await PersistBatchAsync(tenant, row, pending, now, token).ConfigureAwait(false);
                Audit(tenant, row, actor, "run_" + command.Outcome, now);
                if (bulk)
                {
                    Audit(tenant, row, actor, "bulk_page", now);
                    Audit(tenant, null, actor, "workspace_bulk_page", now);
                }
                if (spec.ScheduledAt is not null)
                {
                    var next = await q.Where(r => r.Version == row.Version && OpenStatuses.Contains(r.Status))
                        .OrderBy(r => r.NextAttemptAt ?? now.AddSeconds(5))
                        .Select(r => new { At = r.NextAttemptAt ?? now.AddSeconds(5) }).FirstOrDefaultAsync(token).ConfigureAwait(false);
                    row.NextRunAt = next is null ? null : bulk && next.At < now + BulkInterval ? now + BulkInterval : next.At;
                }
            }
            await db.SaveChangesAsync(token).ConfigureAwait(false);
            await tx.CommitAsync(token).ConfigureAwait(false);
        }
    }

    [GeneratedRegex(@"\{\{(?:name|subject)\}\}")]
    private static partial Regex RenderedVariables();

    private async Task PersistBatchAsync(TenantId tenant, StudioCampaignRow campaign, List<StudioDeliveryRow> pending,
        DateTimeOffset now, CancellationToken token)
    {
        if (pending.Count == 0) { return; }
        // Rules and provider outcomes above remain authoritative. Persist the already-decided page in one database round trip.
        var changes = JsonSerializer.Serialize(pending.Select(d => new
        {
            d.Id, d.Status, d.Reason, d.Identity, d.Message, d.Attempts, cost = d.CostMinor, resource = d.ResourceKey,
            source = d.SourceReference, attempted = d.AttemptedAt, next = d.NextAttemptAt, hold = d.HoldUntil,
        }), Json);
        var updated = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE marketing_campaign_deliveries d SET status=u.status,reason=u.reason,identity=u.identity,message=u.message,
                attempts=u.attempts,cost_minor=u.cost,resource_key=u.resource,source_reference=u.source,attempted_at=u.attempted,
                next_attempt_at=u.next,hold_until=u.hold,updated_at={now}
            FROM jsonb_to_recordset({changes}::jsonb) AS u(id uuid,status text,reason text,identity text,message text,attempts integer,
                cost integer,resource text,source text,attempted timestamptz,next timestamptz,hold timestamptz)
            WHERE d.tenant_id={tenant.Value} AND d.campaign_id={campaign.Id} AND d.version={campaign.Version} AND d.id=u.id
                AND d.status IN ('pending','waiting','temporary')
            """, token).ConfigureAwait(false);
        if (updated != pending.Count) { throw Conflict("The selected campaign recipients changed. Retry the current version."); }
        var receipts = pending.Where(d => d.Status is "delivered" or "unknown").Select(d => d.Id).ToArray();
        if (receipts.Length > 0)
        {
            // Accepted and confirmation-lost results have the same provider receipt and commit with these status changes.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO marketing_simulated_provider_receipts(tenant_id,delivery_id,accepted_at)
                SELECT {tenant.Value},id,{now} FROM unnest({receipts}) AS received(id)
                """, token).ConfigureAwait(false);
        }
    }

    private static DateTimeOffset Earlier(DateTimeOffset? a, DateTimeOffset b) => a.HasValue && a < b ? a.Value : b;

    private sealed record DueCampaign(Guid Tenant, Guid Id, int Version, DateTimeOffset DueAt);

    public async Task TickAsync(CancellationToken token)
    {
        var now = clock.GetUtcNow();
        var rows = await db.Database.SqlQuery<DueCampaign>($"""
            SELECT "Tenant","Id","Version",next_run_at AS "DueAt" FROM (
                SELECT DISTINCT ON (tenant_id) tenant_id AS "Tenant",id AS "Id",version AS "Version",next_run_at
                FROM marketing_campaigns c WHERE status='approved' AND next_run_at<={now}
                    AND NOT EXISTS(SELECT 1 FROM marketing_studio_settings s WHERE s.tenant_id=c.tenant_id AND s.stopped)
                ORDER BY tenant_id,next_run_at,id
            ) first_per_workspace ORDER BY next_run_at,"Id" LIMIT 20
            """).ToListAsync(token).ConfigureAwait(false);
        // Give each tenant a turn before draining another page for a large workspace.
        foreach (var row in rows)
        {
            var opportunity = supportActivity.ScheduledPage(row.DueAt, BulkPageSize);
            if (opportunity.Limit == 0) { continue; }
            try { await ExecuteAsync(row.Tenant, row.Id, new(row.Version, Limit: opportunity.Limit), null, false, token, opportunity).ConfigureAwait(false); }
            catch (OmniAI.Domain.DomainStateException) { /* Another manager paused or replaced this revision. */ }
            finally { db.ChangeTracker.Clear(); }
        }
    }
}
