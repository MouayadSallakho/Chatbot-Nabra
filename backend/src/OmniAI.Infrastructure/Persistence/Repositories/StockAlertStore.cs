using System.Data;
using Microsoft.EntityFrameworkCore;
using OmniAI.Application.Marketing;
using OmniAI.Domain.Customers;
using OmniAI.Domain.Tenants;
using OmniAI.Infrastructure.Persistence.Configurations;

namespace OmniAI.Infrastructure.Persistence.Repositories;

internal sealed partial class StockAlertStore(OmniAiDbContext db, TimeProvider clock) : IStockAlertStore
{
    private const string Granted = "granted";
    private const string Withdrawn = "withdrawn";
    private const string Queued = "queued";
    private const string Simulated = "simulated";
    private const string CancelledMerged = "cancelled_merged";
    private const string VisitorRequested = "visitor_requested";
    private const string VisitorWithdrawn = "visitor_withdrawn";
    private const string GrantProofVersion = "local-stock-alert-v1";

    public async Task<StockAlertView?> GetAsync(
        Guid tenantId, Guid customerId, string variant, CancellationToken cancellationToken)
    {
        var key = StockAlertVariant.Normalize(variant);
        var tenant = TenantId.From(tenantId);
        var customer = CustomerId.From(customerId);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken).ConfigureAwait(false);
        var merged = await IsMergedAsync(tenant, customer, cancellationToken).ConfigureAwait(false);
        if (!merged.HasValue) { return null; }

        var history = await HistoryAsync(tenant, customer, key, cancellationToken).ConfigureAwait(false);
        var view = await EffectiveViewAsync(tenant, customer, View(key, merged.Value, history), clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return view;
    }

    public Task<StockAlertView?> ApplyAsync(
        Guid tenantId, Guid customerId, string variant, StockAlertAction action,
        Guid actorId, DateTimeOffset now, CancellationToken cancellationToken) =>
        ApplyCoreAsync(tenantId, customerId, variant, action, actorId, null, null, now, cancellationToken);

    private async Task<StockAlertView?> ApplyCoreAsync(
        Guid tenantId, Guid customerId, string variant, StockAlertAction action,
        Guid? actorId, Guid? visitorConversationId, Guid? waitlistSessionId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var key = StockAlertVariant.Normalize(variant);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var result = await ApplyInTransactionAsync(tenantId, customerId, key, action, actorId, visitorConversationId,
            waitlistSessionId, now, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    private async Task<StockAlertView?> ApplyInTransactionAsync(
        Guid tenantId, Guid customerId, string key, StockAlertAction action, Guid? actorId, Guid? visitorConversationId,
        Guid? waitlistSessionId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var tenant = TenantId.From(tenantId);
        var customer = CustomerId.From(customerId);
        var visitor = visitorConversationId.HasValue || waitlistSessionId.HasValue;
        if (action == StockAlertAction.Run)
        {
            await StockWaitlistLock.BeforeBatchRunAsync(db, tenant, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await StockWaitlistLock.BeforeCustomerChangeAsync(db, tenant, cancellationToken).ConfigureAwait(false);
        }
        // Share the CRM merge lock before consulting the immutable original customer.
        await CustomerRepository.LockForMergeAsync(db, customer, cancellationToken).ConfigureAwait(false);
        // Keep the customer row present until its event commits.
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM customers WHERE tenant_id = {tenantId} AND id = {customerId} FOR UPDATE",
            cancellationToken).ConfigureAwait(false);
        var merged = await IsMergedAsync(tenant, customer, cancellationToken).ConfigureAwait(false);
        if (!merged.HasValue || (visitor && merged.Value && action == StockAlertAction.Grant)) { return null; }

        var history = await HistoryAsync(tenant, customer, key, cancellationToken).ConfigureAwait(false);
        now = clock.GetUtcNow();
        var current = await EffectiveViewAsync(tenant, customer, View(key, merged.Value, history), now, cancellationToken).ConfigureAwait(false);
        var next = visitor ? NextVisitorAction(current, action) : NextAction(current, action, merged.Value);
        if (next is not null)
        {
            var proof = next switch
            {
                Granted => StaffProof,
                VisitorRequested => waitlistSessionId.HasValue ? StorefrontProof : VisitorProof,
                _ => null,
            };
            var entry = new StockAlertEvent
            {
                TenantId = tenant,
                CustomerId = customer,
                Variant = key,
                Sequence = checked((short)(history.Count + 1)),
                Action = next,
                ActorId = actorId,
                VisitorConversationId = visitorConversationId,
                WaitlistSessionId = waitlistSessionId,
                At = now.ToUniversalTime(),
                CaptureMethod = proof?.Method,
                EvidenceVersion = proof?.Version,
                EvidenceTextEn = proof?.English,
                EvidenceTextAr = proof?.Arabic,
            };
            db.Set<StockAlertEvent>().Add(entry);
            if (next is VisitorWithdrawn or Withdrawn)
            {
                await WithdrawStorefrontCampaignAsync(tenant, customer, key, now, cancellationToken).ConfigureAwait(false);
            }
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            history.Add(new StockAlertEventView(entry.Action, entry.At, actorId, entry.EvidenceVersion));
            current = await EffectiveViewAsync(tenant, customer, View(key, merged.Value, history), now, cancellationToken).ConfigureAwait(false);
        }
        return current;
    }

    private Task<bool?> IsMergedAsync(TenantId tenant, CustomerId customer, CancellationToken token) =>
        db.Customers.AsNoTracking().Where(c => c.TenantId == tenant && c.Id == customer)
            .Select(c => (bool?)(c.MergedIntoCustomerId != null)).SingleOrDefaultAsync(token);

    private Task<bool> IsPausedAsync(TenantId tenant, CancellationToken token) =>
        db.Set<StudioSettingsRow>().AnyAsync(s => s.TenantId == tenant && s.Stopped, token);

    private async Task<StockAlertView> EffectiveViewAsync(TenantId tenant, CustomerId customer, StockAlertView state,
        DateTimeOffset now, CancellationToken token)
    {
        if (state.Reason is not null) { return state; }
        var reason = (await db.Database.SqlQueryRaw<string?>(CandidatesSql + """
            SELECT CASE WHEN w.withdrawn_at IS NOT NULL AND (c.requested_at IS NULL OR w.withdrawn_at >= c.requested_at) THEN 'withdrawn'
                        WHEN p.purchased_at >= COALESCE(c.requested_at, first_event.at) THEN 'purchased'
                        WHEN s.attempted_at >= COALESCE(c.requested_at, first_event.at) THEN 'already_simulated'
                        WHEN (SELECT unavailable FROM current_stock) THEN 'inventory_unavailable'
                        WHEN (SELECT units FROM current_stock) = 0 THEN 'insufficient_stock'
                        ELSE NULLIF(c.exclusion,'staff_simulation') END AS "Value"
            FROM candidates c CROSS JOIN LATERAL (
                SELECT min(occurred_at) AS at FROM marketing_stock_alert_events
                WHERE tenant_id = {0} AND variant_key = {1} AND customer_id = {3}
            ) first_event
            LEFT JOIN withdrawals w ON w.customer_id = c.customer_id
            LEFT JOIN purchases p ON p.customer_id = c.customer_id
            LEFT JOIN studio_alerts s ON s.customer_id = c.customer_id
            WHERE c.customer_id = {3}
            """, tenant.Value, state.Variant, now, customer.Value).ToListAsync(token).ConfigureAwait(false)).SingleOrDefault();
        if (reason == "withdrawn")
        {
            return state with { Consent = Withdrawn, Reason = reason, Delivery = state.Delivery == "pending" ? "cancelled" : state.Delivery };
        }
        if (reason is null && await IsPausedAsync(tenant, token).ConfigureAwait(false)) { reason = "marketing_paused"; }
        return state with { Reason = reason };
    }

    private Task<List<StockAlertEventView>> HistoryAsync(TenantId tenant, CustomerId customer, string key, CancellationToken token) =>
        db.Set<StockAlertEvent>().Where(e => e.TenantId == tenant && e.CustomerId == customer && e.Variant == key)
            .OrderBy(e => e.Sequence)
            .Select(e => new StockAlertEventView(e.Action, e.At, e.ActorId, e.EvidenceVersion))
            .ToListAsync(token);

    private static StockAlertView View(string key, bool merged, IReadOnlyList<StockAlertEventView> history)
    {
        bool Has(string action) => history.Any(e => e.Action == action);
        var consent = Has(Withdrawn) || Has(VisitorWithdrawn) ? Withdrawn : Has(Granted) || Has(VisitorRequested) ? Granted : "none";
        var delivery = Has(Simulated) ? Simulated
            : Has(CancelledMerged) || (consent == Withdrawn && Has(Queued)) ? "cancelled"
            : Has(Queued) ? "pending" : "none";
        var reason = merged || Has(CancelledMerged) ? "customer_merged"
            : consent == Withdrawn ? Withdrawn
            : delivery == Simulated ? "already_simulated"
            : consent == "none" ? "consent_required" : null;
        return new StockAlertView(key, consent, delivery, reason, history);
    }

    private static string? NextAction(StockAlertView state, StockAlertAction requested, bool merged) =>
        requested switch
        {
            StockAlertAction.Withdraw when state.Consent != Withdrawn => Withdrawn,
            StockAlertAction.Run when merged && state.Delivery == "pending" => CancelledMerged,
            StockAlertAction.Grant when !merged && state.Consent == "none" => Granted,
            StockAlertAction.Queue when state.Reason is null && state.Delivery == "none" => Queued,
            StockAlertAction.Run when state.Reason is null && state.Delivery == "pending" => Simulated,
            _ => null,
        };

}
