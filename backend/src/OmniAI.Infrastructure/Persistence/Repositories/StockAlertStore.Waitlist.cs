using Microsoft.EntityFrameworkCore;
using OmniAI.Application.Marketing;
using OmniAI.Domain;

namespace OmniAI.Infrastructure.Persistence.Repositories;

internal sealed partial class StockAlertStore
{
    private sealed record WaitlistResult(int Total, int Eligible, Guid? CustomerId, string? DisplayName, DateTimeOffset? RequestedAt, string? Reason);

    // The preview and simulated batches use exactly the same tenant, variant and consent rules.
    private const string CandidatesSql = """
            WITH activity AS (
                SELECT customer_id, max(sequence) AS last_sequence,
                    min(occurred_at) FILTER (WHERE action = 'visitor_requested') AS requested_at,
                    bool_or(action IN ('withdrawn', 'visitor_withdrawn')) AS withdrawn,
                    bool_or(action = 'simulated') AS simulated,
                    bool_or(action = 'cancelled_merged') AS cancelled_merged
                FROM marketing_stock_alert_events
                WHERE tenant_id = {0} AND variant_key = {1}
                GROUP BY customer_id
            ), latest_inventory AS (
                SELECT kind, occurred_at, (data->>'quantity')::int AS units, (data->>'expiresAt')::timestamptz AS valid_until
                FROM marketing_journey_events
                WHERE tenant_id = {0} AND upper(subject) = {1} AND customer_id IS NULL
                  AND kind IN ('inventory-updated','feed-unavailable') AND occurred_at <= {2}
                ORDER BY occurred_at DESC, (data->>'revision')::bigint DESC NULLS LAST, (kind = 'feed-unavailable') DESC,
                         (data->>'quantity')::int ASC NULLS LAST, event_id DESC LIMIT 1
            ), current_stock AS (
                SELECT CASE WHEN kind = 'feed-unavailable' OR valid_until IS NULL OR valid_until <= {2}
                            THEN 0 ELSE greatest(0, units - (
                                SELECT count(*) FROM (
                                    SELECT customer_id FROM marketing_stock_alert_events
                                    WHERE tenant_id = {0} AND variant_key = {1} AND action = 'simulated'
                                      AND occurred_at >= latest_inventory.occurred_at
                                    UNION
                                    SELECT customer_id FROM marketing_campaign_deliveries
                                    WHERE tenant_id = {0} AND upper(subject) = {1} AND journey = 'back-in-stock'
                                      AND status IN ('delivered','unknown') AND (hold_until IS NULL OR hold_until > {2})
                                ) outstanding
                            )) END AS units,
                       (kind = 'feed-unavailable' OR valid_until IS NULL OR valid_until <= {2}) AS unavailable
                FROM latest_inventory
            ), purchases AS (
                SELECT customer_id, max(occurred_at) AS purchased_at FROM marketing_journey_events
                WHERE tenant_id = {0} AND upper(subject) = {1} AND kind = 'purchase-confirmed' AND occurred_at <= {2}
                GROUP BY customer_id
            ), withdrawals AS (
                SELECT customer_id, max(occurred_at) AS withdrawn_at FROM marketing_journey_events
                WHERE tenant_id = {0} AND (subject = '*' OR upper(subject) = {1}) AND kind = 'consent-withdrawn'
                  AND data->>'channel' = '*' AND data->>'purpose' IN ('*','stock-alert') AND occurred_at <= {2}
                GROUP BY customer_id
            ), studio_alerts AS (
                SELECT customer_id, max(attempted_at) AS attempted_at FROM marketing_campaign_deliveries
                WHERE tenant_id = {0} AND upper(subject) = {1} AND journey = 'back-in-stock'
                  AND status IN ('delivered','unknown')
                GROUP BY customer_id
            ), candidates AS (
                SELECT a.customer_id, c.display_name, a.requested_at, a.last_sequence,
                    CASE WHEN a.withdrawn OR w.withdrawn_at >= a.requested_at THEN 'withdrawn'
                         WHEN c.merged_into_customer_id IS NOT NULL OR a.cancelled_merged THEN 'customer_merged'
                         WHEN a.simulated OR s.attempted_at >= a.requested_at THEN 'already_simulated'
                         WHEN a.requested_at IS NULL THEN 'staff_simulation'
                         WHEN p.purchased_at >= a.requested_at THEN 'purchased'
                         WHEN (SELECT unavailable FROM current_stock) THEN 'inventory_unavailable' END AS exclusion
                FROM activity a
                JOIN customers c ON c.tenant_id = {0} AND c.id = a.customer_id
                LEFT JOIN purchases p ON p.customer_id = a.customer_id
                LEFT JOIN withdrawals w ON w.customer_id = a.customer_id
                LEFT JOIN studio_alerts s ON s.customer_id = a.customer_id
            )
            """;

    public async Task<StockWaitlistView> PreviewWaitlistAsync(Guid tenantId, string variant, int quantity, int page, CancellationToken cancellationToken)
    {
        var key = StockAlertVariant.Normalize(variant);
        const int pageSize = 50;
        if (quantity < 0 || page < 1)
        {
            throw new DomainValidationException("Supply a nonnegative restock quantity and a positive page number.")
            {
                Code = "marketing.waitlist.preview.invalid",
            };
        }

        // A single statement gives the counts, FIFO cut-off and page a common database snapshot.
        // Staff attestations are useful for rehearsals but cannot stand in for a visitor's request.
        var result = await db.Database.SqlQueryRaw<WaitlistResult>(CandidatesSql + """
            , ranked AS (
                SELECT candidates.*, count(*) FILTER (WHERE exclusion IS NULL)
                    OVER (ORDER BY requested_at NULLS LAST, customer_id ROWS UNBOUNDED PRECEDING) AS position
                FROM candidates
            ), decided AS (
                SELECT customer_id, display_name, requested_at,
                    CASE WHEN exclusion IS NOT NULL THEN exclusion
                         WHEN position > LEAST({3}, (SELECT units FROM current_stock)) THEN 'insufficient_stock' END AS reason
                FROM ranked
            )
            SELECT counts.total AS "Total", counts.eligible AS "Eligible",
                   member.customer_id AS "CustomerId", member.display_name AS "DisplayName",
                   member.requested_at AS "RequestedAt", member.reason AS "Reason"
            FROM (SELECT count(*)::int AS total, count(*) FILTER (WHERE reason IS NULL)::int AS eligible FROM decided) counts
            LEFT JOIN (
                SELECT * FROM decided ORDER BY (reason IS NOT NULL), requested_at NULLS LAST, customer_id
                LIMIT {4} OFFSET {5}
            ) member ON TRUE
            ORDER BY (member.reason IS NOT NULL), member.requested_at NULLS LAST, member.customer_id
            """, tenantId, key, clock.GetUtcNow(), quantity, pageSize, ((long)page - 1) * pageSize).ToListAsync(cancellationToken).ConfigureAwait(false);
        var counts = result[0];
        var items = result.Where(r => r.CustomerId.HasValue)
            .Select(r => new StockWaitlistRow(r.CustomerId!.Value, r.DisplayName, r.RequestedAt, r.Reason)).ToArray();
        return new StockWaitlistView(key, quantity, counts.Total, counts.Eligible, counts.Total - counts.Eligible, page, pageSize, items);
    }
}
