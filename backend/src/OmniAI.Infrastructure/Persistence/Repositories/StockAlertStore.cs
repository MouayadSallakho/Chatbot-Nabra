using System.Data;
using Microsoft.EntityFrameworkCore;
using OmniAI.Application.Marketing;
using OmniAI.Domain;
using OmniAI.Domain.Customers;
using OmniAI.Domain.Tenants;
using OmniAI.Infrastructure.Persistence.Configurations;

namespace OmniAI.Infrastructure.Persistence.Repositories;

internal sealed class StockAlertStore(OmniAiDbContext db) : IStockAlertStore
{
    private const string Granted = "granted";
    private const string Withdrawn = "withdrawn";
    private const string Queued = "queued";
    private const string Simulated = "simulated";
    private const string CancelledMerged = "cancelled_merged";
    private const string GrantProofVersion = "local-stock-alert-v1";

    public async Task<StockAlertView?> GetAsync(
        Guid tenantId, Guid customerId, string variant, CancellationToken cancellationToken)
    {
        var key = NormalizeVariant(variant);
        var tenant = TenantId.From(tenantId);
        var customer = CustomerId.From(customerId);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken).ConfigureAwait(false);
        var merged = await IsMergedAsync(tenant, customer, cancellationToken).ConfigureAwait(false);
        if (!merged.HasValue) { return null; }

        var history = await HistoryAsync(tenant, customer, key, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return View(key, merged.Value, history);
    }

    public async Task<StockAlertView?> ApplyAsync(
        Guid tenantId, Guid customerId, string variant, StockAlertAction action,
        Guid actorId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var key = NormalizeVariant(variant);
        var tenant = TenantId.From(tenantId);
        var customer = CustomerId.From(customerId);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        // Lock the existing customer even before its first consent event. A concurrent
        // withdrawal, merge or second operator cannot invalidate the dispatch decision.
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM customers WHERE tenant_id = {tenantId} AND id = {customerId} FOR UPDATE",
            cancellationToken).ConfigureAwait(false);
        var merged = await IsMergedAsync(tenant, customer, cancellationToken).ConfigureAwait(false);
        if (!merged.HasValue) { return null; }

        var history = await HistoryAsync(tenant, customer, key, cancellationToken).ConfigureAwait(false);
        var current = View(key, merged.Value, history);
        var next = NextAction(current, action, merged.Value);
        if (next is not null)
        {
            var grant = next == Granted;
            var entry = new StockAlertEvent
            {
                TenantId = tenant,
                CustomerId = customer,
                Variant = key,
                Sequence = checked((short)(history.Count + 1)),
                Action = next,
                ActorId = actorId,
                At = now.ToUniversalTime(),
                CaptureMethod = grant ? "staff_local_simulator" : null,
                EvidenceVersion = grant ? GrantProofVersion : null,
                EvidenceTextEn = grant ? "I confirm the customer's request for one simulated stock alert for this variant." : null,
                EvidenceTextAr = grant ? "أؤكد طلب العميل تنبيهاً تجريبياً واحداً عند عودة هذا الصنف." : null,
            };
            db.Set<StockAlertEvent>().Add(entry);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            history.Add(new StockAlertEventView(entry.Action, entry.At, actorId, entry.EvidenceVersion));
            current = View(key, merged.Value, history);
        }
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return current;
    }

    private Task<bool?> IsMergedAsync(TenantId tenant, CustomerId customer, CancellationToken token) =>
        db.Customers.AsNoTracking().Where(c => c.TenantId == tenant && c.Id == customer)
            .Select(c => (bool?)(c.MergedIntoCustomerId != null)).SingleOrDefaultAsync(token);

    private Task<List<StockAlertEventView>> HistoryAsync(TenantId tenant, CustomerId customer, string key, CancellationToken token) =>
        db.Set<StockAlertEvent>().Where(e => e.TenantId == tenant && e.CustomerId == customer && e.Variant == key)
            .OrderBy(e => e.Sequence)
            .Select(e => new StockAlertEventView(e.Action, e.At, e.ActorId, e.EvidenceVersion))
            .ToListAsync(token);

    private static StockAlertView View(string key, bool merged, IReadOnlyList<StockAlertEventView> history)
    {
        bool Has(string action) => history.Any(e => e.Action == action);
        var consent = Has(Withdrawn) ? Withdrawn : Has(Granted) ? Granted : "none";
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

    private static string NormalizeVariant(string? value)
    {
        var key = value?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(key) || key.Length > 64 || key.Any(char.IsControl))
        {
            throw new DomainValidationException("A variant identifier must contain 1 to 64 printable characters.")
            {
                Code = "marketing.variant.invalid",
            };
        }
        return key;
    }
}
