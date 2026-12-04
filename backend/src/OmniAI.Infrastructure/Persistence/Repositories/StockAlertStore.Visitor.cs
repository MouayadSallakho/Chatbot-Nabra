using Microsoft.EntityFrameworkCore;
using OmniAI.Application.Marketing;
using OmniAI.Domain.Conversations;
using OmniAI.Domain.Customers;
using OmniAI.Domain.Tenants;
using OmniAI.Domain.WebChat;

namespace OmniAI.Infrastructure.Persistence.Repositories;

internal sealed partial class StockAlertStore
{
    private sealed record ConsentProof(string Method, string Version, string English, string Arabic);

    private static readonly ConsentProof StaffProof = new("staff_local_simulator", GrantProofVersion,
        "I confirm the customer's request for one simulated stock alert for this variant.",
        "أؤكد طلب العميل تنبيهاً تجريبياً واحداً عند عودة هذا الصنف.");
    private static readonly ConsentProof VisitorProof = new("hosted_visitor", "hosted-stock-waitlist-v1",
        "Notify me once when this size is back in stock.",
        "أرغب في تنبيه واحد عند عودة هذا المقاس إلى المخزون.");
    private static readonly ConsentProof StorefrontProof = VisitorProof with { Method = "storefront_visitor", Version = "storefront-stock-waitlist-v1" };

    public async Task<VisitorStockAlertView?> GetVisitorAsync(Guid tenantId, Guid conversationId, string variant, CancellationToken cancellationToken)
    {
        var owner = await OriginalCustomerAsync(tenantId, conversationId, cancellationToken).ConfigureAwait(false);
        if (owner is null) { return null; }
        var state = await GetAsync(tenantId, owner.Value.Value, variant, cancellationToken).ConfigureAwait(false);
        return VisitorView(state);
    }

    public async Task<VisitorStockAlertView?> ApplyVisitorAsync(Guid tenantId, Guid conversationId, string variant,
        StockAlertAction action, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (action is not (StockAlertAction.Grant or StockAlertAction.Withdraw))
        {
            throw new ArgumentOutOfRangeException(nameof(action));
        }
        var owner = await OriginalCustomerAsync(tenantId, conversationId, cancellationToken).ConfigureAwait(false);
        if (owner is null) { return null; }
        var state = await ApplyCoreAsync(tenantId, owner.Value.Value, variant, action, null, conversationId, null, now, cancellationToken)
            .ConfigureAwait(false);
        return VisitorView(state);
    }

    private Task<CustomerId?> OriginalCustomerAsync(Guid tenantId, Guid conversationId, CancellationToken token)
    {
        var tenant = TenantId.From(tenantId);
        var conversation = ConversationId.From(conversationId);
        // A staff merge can move a conversation. The authenticated visitor's consent always belongs
        // to the original customer created with this session, never to its current merge target.
        return db.WebChatSessions.Where(s => s.ConversationId == conversation && s.TenantId == tenant && s.Mode == WebChatClientMode.Hosted)
            .Select(s => s.OriginalCustomerId).SingleOrDefaultAsync(token);
    }

    private static VisitorStockAlertView? VisitorView(StockAlertView? state)
    {
        if (state is null) { return null; }
        bool requested = state.History.Any(e => e.Action == VisitorRequested);
        if (state.Reason == "customer_merged" && !requested) { return null; }
        return new VisitorStockAlertView(state.Variant, state.Consent == Withdrawn ? Withdrawn : requested ? Granted : "none");
    }

    private static string? NextVisitorAction(StockAlertView state, StockAlertAction action)
    {
        if (state.Consent == Withdrawn) { return null; }
        bool requested = state.History.Any(e => e.Action == VisitorRequested);
        return action switch
        {
            StockAlertAction.Grant when !requested => VisitorRequested,
            StockAlertAction.Withdraw when requested => VisitorWithdrawn,
            _ => null,
        };
    }
}
