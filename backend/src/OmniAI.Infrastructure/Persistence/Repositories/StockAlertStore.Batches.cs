using System.Data;
using Microsoft.EntityFrameworkCore;
using OmniAI.Application.Marketing;
using OmniAI.Domain;
using OmniAI.Domain.Tenants;
using OmniAI.Infrastructure.Persistence.Configurations;

namespace OmniAI.Infrastructure.Persistence.Repositories;

internal sealed partial class StockAlertStore
{
    private sealed record BatchCounts(int Selected, int Simulated, int Skipped);

    public async Task<StockAlertBatchView> PrepareBatchAsync(Guid tenantId, string eventId, string variant, int quantity,
        Guid actorId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var reference = NormalizeRestockId(eventId);
        var key = StockAlertVariant.Normalize(variant);
        if (quantity < 0) { throw InvalidBatch("Supply a nonnegative restock quantity."); }

        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        // The compound primary key also serializes two first receipts on separate servers.
        var created = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO marketing_stock_alert_batches (tenant_id, event_id, variant_key, quantity, prepared_by, prepared_at)
            VALUES ({tenantId}, {reference}, {key}, {quantity}, {actorId}, {now.ToUniversalTime()})
            ON CONFLICT (tenant_id, event_id) DO NOTHING
            """, cancellationToken).ConfigureAwait(false);
        var batch = (await LockBatchAsync(tenantId, reference, cancellationToken).ConfigureAwait(false))!;
        if (batch.Variant != key || batch.Quantity != quantity)
        {
            throw new DomainStateException("This restock reference already exists with different details.")
            {
                Code = "marketing.restock.conflict",
            };
        }
        if (created == 1)
        {
            await db.Database.ExecuteSqlRawAsync(CandidatesSql + "\n" + """
                INSERT INTO marketing_stock_alert_batch_recipients (tenant_id, event_id, customer_id, requested_at, status)
                SELECT {0}, {3}, customer_id, requested_at, 'pending' FROM candidates
                WHERE exclusion IS NULL ORDER BY requested_at, customer_id LIMIT LEAST({4}, (SELECT units FROM current_stock))
                """, [tenantId, key, now.ToUniversalTime(), reference, quantity], cancellationToken).ConfigureAwait(false);
        }
        var view = await BatchViewAsync(batch, 1, created == 0, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return view;
    }

    public async Task<StockAlertBatchView?> RunBatchAsync(Guid tenantId, string eventId, Guid actorId, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var reference = NormalizeRestockId(eventId);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var batch = await LockBatchAsync(tenantId, reference, cancellationToken).ConfigureAwait(false);
        if (batch is null) { return null; }
        var replay = batch.CompletedAt.HasValue;
        if (!replay)
        {
            await StockWaitlistLock.BeforeBatchRunAsync(db, batch.TenantId, cancellationToken).ConfigureAwait(false);
            now = clock.GetUtcNow();
            if (await IsPausedAsync(batch.TenantId, cancellationToken).ConfigureAwait(false))
            {
                throw new DomainStateException("The team has paused marketing simulations.") { Code = "marketing.emergency.paused" };
            }
            // Read committed now sees any opt-out, merge or other simulation that took its lock first.
            // The globally unique 'simulated' event is also the consumption marker for manual simulations.
            await db.Database.ExecuteSqlRawAsync(CandidatesSql + """
                , selected AS (
                    SELECT r.customer_id, r.requested_at, c.last_sequence,
                           CASE WHEN c.customer_id IS NULL OR c.exclusion = 'staff_simulation' THEN 'consent_required'
                                ELSE c.exclusion END AS reason
                    FROM marketing_stock_alert_batch_recipients r
                    LEFT JOIN candidates c ON c.customer_id = r.customer_id
                    WHERE r.tenant_id = {0} AND r.event_id = {3}
                ), decisions AS (
                    SELECT customer_id, last_sequence, CASE WHEN reason IS NOT NULL THEN reason
                        WHEN count(*) FILTER (WHERE reason IS NULL) OVER (ORDER BY requested_at, customer_id)
                            > (SELECT units FROM current_stock) THEN 'insufficient_stock' END AS reason
                    FROM selected
                ), alerts AS (
                    INSERT INTO marketing_stock_alert_events (tenant_id, customer_id, variant_key, sequence, action, actor_id, occurred_at)
                    SELECT {0}, customer_id, {1}, last_sequence + 1, 'simulated', {4}, {2} FROM decisions WHERE reason IS NULL
                    RETURNING customer_id
                )
                UPDATE marketing_stock_alert_batch_recipients r
                SET status = CASE WHEN a.customer_id IS NULL THEN 'skipped' ELSE 'simulated' END, reason = d.reason
                FROM decisions d LEFT JOIN alerts a ON a.customer_id = d.customer_id
                WHERE r.tenant_id = {0} AND r.event_id = {3} AND r.customer_id = d.customer_id
                """, [tenantId, batch.Variant, now.ToUniversalTime(), reference, actorId], cancellationToken).ConfigureAwait(false);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE marketing_stock_alert_batches SET completed_at = {now.ToUniversalTime()}, completed_by = {actorId}
                WHERE tenant_id = {tenantId} AND event_id = {reference}
                """, cancellationToken).ConfigureAwait(false);
            batch = (await LockBatchAsync(tenantId, reference, cancellationToken).ConfigureAwait(false))!;
        }
        var view = await BatchViewAsync(batch, 1, replay, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return view;
    }

    public async Task<StockAlertBatchView?> GetBatchAsync(Guid tenantId, string eventId, int page, CancellationToken cancellationToken)
    {
        var reference = NormalizeRestockId(eventId);
        if (page < 1) { throw InvalidBatch("Supply a positive batch page number."); }
        var tenant = TenantId.From(tenantId);
        // A run can finish while a viewer pages. Header, counts and rows describe one snapshot.
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken).ConfigureAwait(false);
        var batch = await db.Set<StockAlertBatch>().AsNoTracking()
            .SingleOrDefaultAsync(b => b.TenantId == tenant && b.EventId == reference, cancellationToken).ConfigureAwait(false);
        if (batch is null) { return null; }
        var view = await BatchViewAsync(batch, page, false, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return view;
    }

    private Task<StockAlertBatch?> LockBatchAsync(Guid tenantId, string reference, CancellationToken token) =>
        db.Set<StockAlertBatch>().FromSqlInterpolated(
            $"SELECT * FROM marketing_stock_alert_batches WHERE tenant_id = {tenantId} AND event_id = {reference} FOR UPDATE")
            .AsNoTracking().SingleOrDefaultAsync(token);

    private async Task<StockAlertBatchView> BatchViewAsync(StockAlertBatch batch, int page, bool replay, CancellationToken token)
    {
        const int pageSize = 50;
        var counts = await db.Database.SqlQuery<BatchCounts>($"""
            SELECT count(*)::int AS "Selected", count(*) FILTER (WHERE status = 'simulated')::int AS "Simulated",
                   count(*) FILTER (WHERE status = 'skipped')::int AS "Skipped"
            FROM marketing_stock_alert_batch_recipients WHERE tenant_id = {batch.TenantId.Value} AND event_id = {batch.EventId}
            """).SingleAsync(token).ConfigureAwait(false);
        var rows = await db.Database.SqlQuery<StockAlertBatchRow>($"""
            SELECT r.customer_id AS "CustomerId", c.display_name AS "DisplayName", r.requested_at AS "RequestedAt",
                   r.status AS "Status", r.reason AS "Reason"
            FROM marketing_stock_alert_batch_recipients r JOIN customers c ON c.id = r.customer_id AND c.tenant_id = r.tenant_id
            WHERE r.tenant_id = {batch.TenantId.Value} AND r.event_id = {batch.EventId}
            ORDER BY r.requested_at, r.customer_id LIMIT {pageSize} OFFSET {((long)page - 1) * pageSize}
            """).ToListAsync(token).ConfigureAwait(false);
        return new StockAlertBatchView(batch.EventId, batch.Variant, batch.Quantity, batch.CompletedAt.HasValue ? "completed" : "prepared",
            batch.PreparedAt, batch.CompletedAt, counts.Selected, counts.Simulated, counts.Skipped, page, pageSize, replay, rows);
    }

    private static string NormalizeRestockId(string? value)
    {
        var reference = value?.Trim();
        if (string.IsNullOrEmpty(reference) || reference.Length > 128 || reference is "." or ".."
            || reference.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_')))
        {
            throw InvalidBatch("Supply a restock reference of up to 128 letters, digits, dots, dashes or underscores.");
        }
        return reference;
    }

    private static DomainValidationException InvalidBatch(string message) => new(message) { Code = "marketing.restock.invalid" };
}
