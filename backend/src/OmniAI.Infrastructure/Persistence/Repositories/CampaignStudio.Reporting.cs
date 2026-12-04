using System.Data;
using Microsoft.EntityFrameworkCore;
using OmniAI.Application.Marketing;
using OmniAI.Application.Marketing.Journeys;
using OmniAI.Domain.Tenants;
using OmniAI.Infrastructure.Persistence.Configurations;

namespace OmniAI.Infrastructure.Persistence.Repositories;

internal sealed partial class CampaignStudio
{
    private sealed record Exposure(Guid Campaign, Guid Customer, Guid Delivery, string Status, DateTimeOffset At);
    private sealed record DeliverySummary(string Status, int Total, long Cost);
    public async Task<CampaignReport> ReportAsync(Guid tenantId, Guid campaign, int offset, CancellationToken token)
    {
        if (offset < 0) { throw Invalid("Use a nonnegative page offset."); }
        var tenant = TenantId.From(tenantId);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token).ConfigureAwait(false);
        var row = await FindAsync(tenant, campaign, token).ConfigureAwait(false);
        var spec = Spec(row);
        var deliveries = db.Set<StudioDeliveryRow>().AsNoTracking().Where(r => r.TenantId == tenant && r.CampaignId == campaign);
        var totals = await deliveries.GroupBy(r => r.Status)
            .Select(g => new DeliverySummary(g.Key, g.Count(), g.Sum(r => (long)r.CostMinor))).ToListAsync(token).ConfigureAwait(false);
        var counts = totals.ToDictionary(g => g.Status, StringComparer.Ordinal);
        int N(string key) => counts.GetValueOrDefault(key)?.Total ?? 0;
        var rows = await db.Database.SqlQuery<CampaignDeliveryView>($"""
            SELECT d.id AS "DeliveryId",d.customer_id AS "CustomerId",c.display_name AS "DisplayName",
                d.status AS "Status",d.reason AS "Reason",d.attempts AS "Attempts",d.updated_at AS "At"
            FROM marketing_campaign_deliveries d JOIN customers c ON c.tenant_id=d.tenant_id AND c.id=d.customer_id
            WHERE d.tenant_id={tenantId} AND d.campaign_id={campaign} AND d.status<>'superseded'
            ORDER BY d.requested_at,d.customer_id,d.id LIMIT 100 OFFSET {offset}
            """).ToListAsync(token).ConfigureAwait(false);
        var audit = await db.Set<StudioAuditRow>().AsNoTracking().Where(a => a.TenantId == tenant && (a.CampaignId == campaign || (a.CampaignId == null && a.Action != "workspace_bulk_page")))
            .OrderByDescending(a => a.At).ThenByDescending(a => a.Id).Take(100).Select(a => new CampaignAuditView(a.Action,a.At,a.Version,a.ActorId))
            .ToListAsync(token).ConfigureAwait(false);
        var now = clock.GetUtcNow();
        var net = new Dictionary<string,decimal>(StringComparer.Ordinal);
        int conversions = 0, controlConversions = 0, replies = 0, handoffs = 0;
        decimal revenue = 0, refunds = 0;
        var repliedPeople = new HashSet<Guid>();
        var complaintPeople = new HashSet<Guid>();
        var attributionDays = JourneyCatalog.Get(spec.Journey).AttributionDays;
        // A later matching exposure closes the previous attribution window even if it belongs to a different campaign.
        string[] outcomeKinds = [JourneyCatalog.Get(spec.Journey).ConversionKind, "refund-confirmed", "booking-cancelled", "customer-replied", "human-takeover", "complaint-opened"];
        var peers = JourneyCatalog.All.Where(d => d.ConversionKind == JourneyCatalog.Get(spec.Journey).ConversionKind).Select(d => d.Key).ToArray();
        var exposures = await db.Database.SqlQuery<Exposure>($"""
            SELECT campaign_id AS "Campaign",customer_id AS "Customer",id AS "Delivery",status AS "Status",
                coalesce(attempted_at,updated_at) AS "At"
            FROM marketing_campaign_deliveries m
            WHERE tenant_id={tenantId} AND journey=ANY({peers}) AND subject={spec.Subject} AND status IN ('delivered','control','unknown')
              AND EXISTS(SELECT 1 FROM marketing_journey_events e WHERE e.tenant_id=m.tenant_id AND e.customer_id=m.customer_id
                    AND e.subject={spec.Subject} AND e.kind=ANY({outcomeKinds}))
              AND EXISTS(SELECT 1 FROM marketing_campaign_deliveries d WHERE d.tenant_id=m.tenant_id
                  AND d.customer_id=m.customer_id AND d.campaign_id={campaign} AND d.status IN ('delivered','control'))
            ORDER BY customer_id,"At",id
            """).ToListAsync(token).ConfigureAwait(false);
        foreach (var group in exposures.GroupBy(e => e.Customer).Chunk(512))
        {
            var ids = group.Select(g => g.Key).ToArray();
            var facts = (await db.Set<StudioEventRow>().FromSqlInterpolated($"""
                SELECT * FROM marketing_journey_events WHERE tenant_id={tenant.Value} AND customer_id=ANY({ids})
                  AND subject={spec.Subject} AND kind=ANY({outcomeKinds})
                """).AsNoTracking().ToListAsync(token).ConfigureAwait(false)).Select(ToEvent).ToLookup(e => e.CustomerId!.Value);
            foreach (var customer in group)
            {
                var history = customer.ToList();
                var events = facts[customer.Key].ToArray();
                for (int i = 0; i < history.Count; i++)
                {
                    if (history[i].Campaign != campaign || history[i].Status == "unknown") { continue; }
                    var result = JourneyRules.Measure(spec.Journey, customer.Key, spec.Subject, events, history[i].At, now,
                        i + 1 < history.Count ? history[i+1].At : null);
                    if (history[i].Status == "control") { controlConversions += result.Conversions; continue; }
                    if (result.Replies > 0) { repliedPeople.Add(customer.Key); }
                    var end = history[i].At.AddDays(attributionDays);
                    if (i + 1 < history.Count && history[i+1].At < end) { end = history[i+1].At; }
                    if (events.Any(e => e.Kind == "complaint-opened" && e.OccurredAt >= history[i].At && e.OccurredAt < end && e.OccurredAt <= now))
                    {
                        complaintPeople.Add(customer.Key);
                    }
                    conversions += result.Conversions;
                    replies += result.Replies;
                    handoffs += result.Handoffs;
                    foreach (var pair in result.NetRevenue) { net[pair.Key] = net.GetValueOrDefault(pair.Key) + pair.Value; }
                    revenue += result.GrossRevenue.GetValueOrDefault(spec.Currency);
                    refunds += result.Refunds.GetValueOrDefault(spec.Currency);
                }
            }
        }
        // A staff takeover in an explicitly linked reply conversation is attributable to that delivery alone.
        var linkedHandoffs = await db.Database.SqlQuery<int>($"""
            SELECT count(DISTINCT h.id)::int AS "Value" FROM marketing_campaign_deliveries d
            JOIN marketing_inbox_replies link ON link.tenant_id=d.tenant_id AND link.customer_id=d.customer_id AND link.source='campaign' AND link.reference=d.id::text
            JOIN conversation_handling_events h ON h.conversation_id=link.conversation_id AND h.tenant_id=d.tenant_id AND h.kind='TakenOver'
            WHERE d.tenant_id={tenantId} AND d.campaign_id={campaign} AND d.status='delivered' AND h.occurred_at>=d.attempted_at
              AND h.occurred_at<d.attempted_at+make_interval(days=>{JourneyCatalog.Get(spec.Journey).AttributionDays})
              AND NOT EXISTS(SELECT 1 FROM marketing_journey_events e WHERE e.tenant_id=d.tenant_id AND e.customer_id=d.customer_id
                AND e.subject=d.subject AND e.kind='human-takeover' AND e.data->>'reference'=h.id::text)
            """).SingleAsync(token).ConfigureAwait(false);
        handoffs += linkedHandoffs;
        var experiment = await ExperimentAsync(tenant, campaign, spec, now, token).ConfigureAwait(false);
        var copies = experiment.Where(g => g.Arm is "A" or "B" or "a" or "b")
            .Select(g => g with { Arm = g.Arm.ToUpperInvariant() }).ToArray();
        var service = await ServiceMetricsAsync(tenantId, campaign, now, attributionDays, repliedPeople.Count, complaintPeople.Count, token).ConfigureAwait(false);
        await tx.CommitAsync(token).ConfigureAwait(false);
        int waiting = N("pending") + N("waiting") + N("temporary");
        long spent = counts.GetValueOrDefault("delivered")?.Cost ?? 0L;
        return new(totals.Sum(g => g.Total) - N("superseded"), N("delivered"), N("control"), waiting, N("unknown"),
            N("rejected"), N("skipped"), spent + (counts.GetValueOrDefault("unknown")?.Cost ?? 0L) + (long)waiting * spec.UnitCostMinor,
            spent, conversions, revenue, refunds, rows, audit, controlConversions, replies, handoffs, net, copies, service, HoldoutResults(experiment));
    }

    private Task<CampaignServiceMetrics> ServiceMetricsAsync(Guid tenant, Guid campaign, DateTimeOffset now, int days,
        int repliedPeople, int complaintPeople, CancellationToken token) =>
        db.Database.SqlQuery<CampaignServiceMetrics>($"""
            WITH audience AS (
                SELECT id,customer_id,status,attempts,attempted_at FROM marketing_campaign_deliveries
                WHERE tenant_id={tenant} AND campaign_id={campaign}
            ), links AS (
                SELECT d.customer_id,link.conversation_id,link.message_id,d.id AS delivery_id,d.attempted_at
                FROM marketing_inbox_replies link JOIN audience d ON d.id::text=link.reference AND link.customer_id=d.customer_id
                WHERE link.tenant_id={tenant} AND link.source='campaign' AND d.status='delivered'
            ), first_inbound AS (
                SELECT DISTINCT ON (l.conversation_id) l.conversation_id,m.sent_at,m.ingestion_sequence
                FROM links l JOIN messages m ON m.id=l.message_id AND m.conversation_id=l.conversation_id
                WHERE m.sent_at>=l.attempted_at AND m.sent_at<l.attempted_at+make_interval(days=>{days}) AND m.sent_at<={now}
                ORDER BY l.conversation_id,m.ingestion_sequence
            ), first_responses AS (
                SELECT GREATEST(0,EXTRACT(EPOCH FROM (staff.sent_at-i.sent_at))) AS elapsed
                FROM first_inbound i CROSS JOIN LATERAL (
                    SELECT m.sent_at FROM messages m WHERE m.conversation_id=i.conversation_id AND m.sender='HumanAgent'
                      AND m.ingestion_sequence>i.ingestion_sequence AND m.sent_at<={now}
                    ORDER BY m.ingestion_sequence LIMIT 1
                ) staff
            ), withdrawals AS (
                SELECT e.customer_id FROM marketing_journey_events e JOIN audience d
                    ON d.customer_id=e.customer_id AND d.status='delivered' AND d.id::text=e.data->>'reference'
                WHERE e.tenant_id={tenant} AND e.kind='consent-withdrawn' AND e.data->>'source'='customer-preference'
                    AND e.event_id LIKE 'inbox:preference:%'
                    AND e.data->>'relatedReference'='campaign' AND e.occurred_at>=d.attempted_at AND e.occurred_at<={now}
                    AND e.occurred_at<d.attempted_at+make_interval(days=>{days})
                UNION
                SELECT e.customer_id FROM marketing_journey_events e JOIN links l ON e.customer_id=l.customer_id
                    AND e.data->>'reference'=l.message_id::text
                WHERE e.tenant_id={tenant} AND e.kind='consent-withdrawn' AND e.data->>'source'='local-inbox'
                    AND e.event_id LIKE 'inbox:stop:%'
                    AND e.occurred_at>=l.attempted_at AND e.occurred_at<={now} AND e.occurred_at<l.attempted_at+make_interval(days=>{days})
            )
            SELECT COUNT(DISTINCT customer_id) FILTER (WHERE attempts>0)::int AS "AttemptedPeople",
                COUNT(DISTINCT customer_id) FILTER (WHERE status='delivered')::int AS "DeliveredPeople",
                {repliedPeople} AS "RepliedPeople", (SELECT count(*)::int FROM withdrawals) AS "WithdrawnPeople",
                {complaintPeople} AS "ComplaintPeople", (SELECT count(*)::int FROM first_responses) AS "StaffReplySamples",
                (SELECT avg(elapsed)::double precision FROM first_responses) AS "AverageFirstStaffReplySeconds"
            FROM audience
            """).SingleAsync(token);
}
