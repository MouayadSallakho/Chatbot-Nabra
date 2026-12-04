using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using OmniAI.Application.Marketing;
using OmniAI.Application.Marketing.Journeys;
using OmniAI.Domain;
using OmniAI.Domain.Customers;
using OmniAI.Domain.Tenants;
using OmniAI.Infrastructure.Persistence.Configurations;

namespace OmniAI.Infrastructure.Persistence.Repositories;

internal sealed partial class StockAlertStore
{
    internal const string StorefrontCampaignSource = "storefront-campaign-v1";
    private const string WelcomeSubject = "store-welcome";
    private const string StorefrontReceipt = "storefront-choice-recorded";

    public async Task<StorefrontCampaignConsent?> StorefrontConsentAsync(StockWaitlistSession session, string variant,
        StorefrontCampaignChoice? change, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(session);
        string key = StockAlertVariant.Normalize(variant);
        var tenant = TenantId.From(session.TenantId);
        var customer = CustomerId.From(session.CustomerId);
        await using var tx = await db.Database.BeginTransactionAsync(token).ConfigureAwait(false);
        if (change is null) { await StockWaitlistLock.BeforeCustomerChangeAsync(db, tenant, token).ConfigureAwait(false); }
        else { await StockWaitlistLock.BeforeBatchRunAsync(db, tenant, token).ConfigureAwait(false); }
        await CustomerRepository.LockForMergeAsync(db, customer, token).ConfigureAwait(false);
        var now = clock.GetUtcNow();
        if (session.ExpiresAt <= now || await IsMergedAsync(tenant, customer, token).ConfigureAwait(false) != false) { return null; }
        var stockHistory = db.Set<StockAlertEvent>().Where(e => e.TenantId == tenant && e.CustomerId == customer && e.Variant == key);
        if (!await stockHistory.AnyAsync(e => e.WaitlistSessionId == session.Id && e.Action == VisitorRequested, token).ConfigureAwait(false) ||
            await stockHistory.AnyAsync(e => e.Action == VisitorWithdrawn || e.Action == Withdrawn, token).ConfigureAwait(false)) { return null; }

        string identity = "storefront-sim-" + Digest($"{tenant.Value:D}/{customer.Value:D}");
        var facts = (await db.Set<StudioEventRow>().AsNoTracking().Where(e => e.TenantId == tenant && e.CustomerId == customer &&
            (e.Subject == "*" || e.Subject == key || e.Subject == WelcomeSubject || e.Kind == "customer-replied") &&
            (e.Kind == "consent-granted" || e.Kind == "consent-withdrawn" || e.Kind == "identity-changed" || e.Kind == "customer-replied"))
            .ToListAsync(token).ConfigureAwait(false)).Select(CampaignStudio.ToEvent).Where(e => e.OccurredAt <= now).ToList();
        bool stockSpent = await stockHistory.AnyAsync(e => e.Action == Simulated, token).ConfigureAwait(false) ||
            await db.Set<StudioDeliveryRow>().AnyAsync(d => d.TenantId == tenant && d.Subject == key && d.Journey == "back-in-stock"
                && d.Identity == identity && (d.Status == "delivered" || d.Status == "unknown"), token).ConfigureAwait(false);
        bool stock = !stockSpent && HasStorefrontConsent(facts, identity, key, "stock-alert", now);
        bool welcome = HasStorefrontConsent(facts, identity, WelcomeSubject, "welcome-offer", now);
        if (change is not null)
        {
            if (change.EventId == Guid.Empty || (!change.StockAlert && !change.WelcomeOffers) || change.Language is not ("ar" or "en")
                || string.IsNullOrWhiteSpace(change.TimeZone) || change.TimeZone.Length > 128 || !TimeZoneInfo.TryFindSystemTimeZoneById(change.TimeZone, out _))
            {
                throw new DomainValidationException("Choose a purpose, language, valid time zone and event reference.") { Code = "marketing.storefront.choice.invalid" };
            }
            string operation = $"storefront:{session.Id:N}:{change.EventId:N}";
            var data = new JourneyEventData { Channel = "whatsapp", Identity = identity, Language = change.Language, TimeZone = change.TimeZone,
                Source = StorefrontCampaignSource, Reference = change.EventId.ToString("D") };
            var choiceProof = data with { Evidence = $"stock={change.StockAlert};welcome={change.WelcomeOffers}" };
            var receipt = await db.Set<StudioEventRow>().AsNoTracking().SingleOrDefaultAsync(e =>
                e.TenantId == tenant && e.EventId == operation, token).ConfigureAwait(false);
            if (receipt is not null)
            {
                if (receipt.Subject != key || receipt.CustomerId != customer || CampaignStudio.ToEvent(receipt).Data != choiceProof)
                { throw new DomainStateException("This storefront reference already records another choice.") { Code = "marketing.storefront.choice.conflict" }; }
            }
            else
            {
                db.Add(CampaignStudio.EventRow(tenant, new(operation, customer.Value, key, StorefrontReceipt, now, choiceProof), Guid.Empty, now));
                if (change.StockAlert && !stock && !stockSpent)
                {
                    AddEnrollment("stock-alert", key, "stock-requested", data.Language == "ar"
                        ? "أوافق على تنبيه واتساب تجريبي واحد عند عودة هذا المقاس."
                        : "I agree to one simulated WhatsApp alert when this size returns.");
                    stock = true;
                }
                if (change.WelcomeOffers && !welcome)
                {
                    AddEnrollment("welcome-offer", WelcomeSubject, "subscribed", data.Language == "ar"
                        ? "أوافق على عروض الترحيب التجريبية لهذا المتجر عبر واتساب."
                        : "I agree to simulated WhatsApp welcome offers from this shop.");
                    welcome = true;
                }
                await db.SaveChangesAsync(token).ConfigureAwait(false);
            }

            void AddEnrollment(string purpose, string subject, string trigger, string evidence)
            {
                var proof = data with { Purpose = purpose, Evidence = evidence };
                Add("consent-granted", proof);
                Add(trigger, data with { Reference = $"request-{Digest($"{tenant.Value:D}/{customer.Value:D}/{purpose}/{subject}")}" });
                void Add(string kind, JourneyEventData payload)
                {
                    var e = new JourneyEvent($"{operation}:{purpose}:{kind}", customer.Value, subject, kind, now, payload);
                    JourneyRules.ValidateEvent(e);
                    db.Add(CampaignStudio.EventRow(tenant, e, Guid.Empty, now));
                }
            }
        }
        await tx.CommitAsync(token).ConfigureAwait(false);
        return new(stock, welcome);
    }

    private static bool HasStorefrontConsent(List<JourneyEvent> facts, string identity, string subject, string purpose, DateTimeOffset now)
    {
        var grant = facts.Where(e => e.Subject == subject && e.Kind == "consent-granted" && e.Data.Identity == identity &&
            e.Data.Channel == "whatsapp" && e.Data.Purpose == purpose && e.Data.Source == StorefrontCampaignSource).MaxBy(e => e.OccurredAt);
        if (grant is null || grant.Data.ExpiresAt <= now) { return false; }
        return !facts.Any(e => e.OccurredAt >= grant.OccurredAt && (
            (e.Kind == "customer-replied" && (JourneyRules.IsStopAll(e.Data.Text) ||
                (e.Data.Channel == "whatsapp" && e.Data.Identity == identity && JourneyRules.IsChannelStop(e.Data.Text))))
            || ((e.Subject == subject || e.Subject == "*") && (
                (e.Kind == "identity-changed" && e.Data.Channel is null or "*" or "whatsapp")
                || (e.Kind == "consent-withdrawn" && (e.Data.Purpose == purpose || e.Data.Purpose == "*") &&
                    (e.Data.Channel == "*" || (e.Data.Channel == "whatsapp" && e.Data.Identity == identity)))))));
    }

    private async Task WithdrawStorefrontCampaignAsync(TenantId tenant, CustomerId customer, string key, DateTimeOffset now, CancellationToken token)
    {
        var existing = await db.Set<StudioEventRow>().AsNoTracking().Where(e => e.TenantId == tenant && e.CustomerId == customer
            && e.Subject == key && e.Kind == "consent-granted" && e.EventId.StartsWith("storefront:")).OrderByDescending(e => e.OccurredAt).FirstOrDefaultAsync(token).ConfigureAwait(false);
        if (existing is null) { return; }
        var proof = CampaignStudio.ToEvent(existing);
        var withdrawal = new JourneyEvent("storefront:withdraw:" + Digest(existing.EventId), customer.Value, key, "consent-withdrawn", now,
            new() { Channel = "whatsapp", Identity = proof.Data.Identity, Purpose = "stock-alert", Source = StorefrontCampaignSource, RelatedReference = proof.EventId });
        JourneyRules.ValidateEvent(withdrawal);
        db.Add(CampaignStudio.EventRow(tenant, withdrawal, Guid.Empty, now));
    }

    private static string Digest(string input) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)))[..32];
}
