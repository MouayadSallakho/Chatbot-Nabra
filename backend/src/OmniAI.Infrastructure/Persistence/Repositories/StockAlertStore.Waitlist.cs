using Microsoft.EntityFrameworkCore;
using OmniAI.Application.Marketing;
using OmniAI.Domain;

namespace OmniAI.Infrastructure.Persistence.Repositories;

internal sealed partial class StockAlertStore
{
    private sealed record WaitlistResult(int Total, int Eligible, Guid? CustomerId, string? DisplayName, DateTimeOffset? RequestedAt, string? Reason);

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
        var result = await db.Database.SqlQuery<WaitlistResult>($"""
            WITH activity AS (
                SELECT customer_id,
                    min(occurred_at) FILTER (WHERE action = 'visitor_requested') AS requested_at,
                    bool_or(action IN ('withdrawn', 'visitor_withdrawn')) AS withdrawn,
                    bool_or(action = 'simulated') AS simulated,
                    bool_or(action = 'cancelled_merged') AS cancelled_merged
                FROM marketing_stock_alert_events
                WHERE tenant_id = {tenantId} AND variant_key = {key}
                GROUP BY customer_id
            ), candidates AS (
                SELECT a.customer_id, c.display_name, a.requested_at,
                    CASE WHEN a.withdrawn THEN 'withdrawn'
                         WHEN c.merged_into_customer_id IS NOT NULL OR a.cancelled_merged THEN 'customer_merged'
                         WHEN a.simulated THEN 'already_simulated'
                         WHEN a.requested_at IS NULL THEN 'staff_simulation' END AS exclusion
                FROM activity a
                JOIN customers c ON c.tenant_id = {tenantId} AND c.id = a.customer_id
            ), ranked AS (
                SELECT candidates.*, count(*) FILTER (WHERE exclusion IS NULL)
                    OVER (ORDER BY requested_at NULLS LAST, customer_id ROWS UNBOUNDED PRECEDING) AS position
                FROM candidates
            ), decided AS (
                SELECT customer_id, display_name, requested_at,
                    CASE WHEN exclusion IS NOT NULL THEN exclusion
                         WHEN position > {quantity} THEN 'insufficient_stock' END AS reason
                FROM ranked
            )
            SELECT counts.total AS "Total", counts.eligible AS "Eligible",
                   member.customer_id AS "CustomerId", member.display_name AS "DisplayName",
                   member.requested_at AS "RequestedAt", member.reason AS "Reason"
            FROM (SELECT count(*)::int AS total, count(*) FILTER (WHERE reason IS NULL)::int AS eligible FROM decided) counts
            LEFT JOIN (
                SELECT * FROM decided ORDER BY (reason IS NOT NULL), requested_at NULLS LAST, customer_id
                LIMIT {pageSize} OFFSET {((long)page - 1) * pageSize}
            ) member ON TRUE
            ORDER BY (member.reason IS NOT NULL), member.requested_at NULLS LAST, member.customer_id
            """).ToListAsync(cancellationToken).ConfigureAwait(false);
        var counts = result[0];
        var items = result.Where(r => r.CustomerId.HasValue)
            .Select(r => new StockWaitlistRow(r.CustomerId!.Value, r.DisplayName, r.RequestedAt, r.Reason)).ToArray();
        return new StockWaitlistView(key, quantity, counts.Total, counts.Eligible, counts.Total - counts.Eligible, page, pageSize, items);
    }
}
