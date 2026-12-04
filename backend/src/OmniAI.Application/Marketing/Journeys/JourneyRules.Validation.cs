using OmniAI.Domain;

namespace OmniAI.Application.Marketing.Journeys;

public static partial class JourneyRules
{
    private static readonly HashSet<string> Kinds = JourneyCatalog.All.SelectMany(j => j.EventKinds).ToHashSet(StringComparer.Ordinal);
    private static readonly HashSet<string> Purposes = JourneyCatalog.All.Select(j => j.Purpose).ToHashSet(StringComparer.Ordinal);

    private static bool ImportedSource(string source)
    {
        var tokens = source.Split(['-', '_', '.', ':', '/', ' '], StringSplitOptions.RemoveEmptyEntries);
        return tokens.Any(t => t.ToUpperInvariant() is "IMPORT" or "IMPORTED" or "CSV" or "UPLOAD" or "MIGRATION" or "CRMIMPORT" or "استيراد");
    }

    public static void ValidateEvent(JourneyEvent entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var data = entry.Data ?? throw Invalid("Event data is required.");
        if (!ValidText(entry.EventId, 128) || !ValidText(entry.Subject, 128) ||
            !Kinds.Contains(entry.Kind) || entry.OccurredAt == default || entry.CustomerId == Guid.Empty)
        {
            throw Invalid("Supply an event identifier, subject, known event type and occurrence time.");
        }

        if (!Optional(data.Reference, 128) || !Optional(data.RelatedReference, 128) ||
            !Optional(data.Identity, 256) || !Optional(data.Source, 128) || !Optional(data.Evidence, 1024) ||
            !Optional(data.Text, 2048) || !Optional(data.Purpose, 64) || !Optional(data.Language, 35) ||
            !Optional(data.TimeZone, 128) || (data.Channel is not null && data.Channel is not ("instagram" or "messenger" or "whatsapp" or "*")))
        {
            throw Invalid("An event field is invalid or too long.");
        }
        bool shared = entry.Kind is "inventory-updated" or "slot-availability" or "slot-closed" or "feed-unavailable"
            or "offer-published" or "offer-ended" or "live-ended" or "template-approved" or "template-rejected";
        if (entry.Kind is not ("permission-restored" or "permission-revoked") && shared != (entry.CustomerId is null))
        {
            throw Invalid(shared ? "This fact belongs to the resource, not a customer." : "This event requires a customer.");
        }
        if (entry.Subject == "*" && entry.Kind is not ("consent-granted" or "consent-withdrawn" or "identity-changed"
            or "complaint-opened" or "complaint-resolved" or "permission-restored" or "permission-revoked"))
        {
            throw Invalid("A business event must name a specific subject.");
        }
        if (data.ExpiresAt.HasValue && data.ExpiresAt <= entry.OccurredAt) { throw Invalid("Expiry must follow the event."); }
        if (data.Quantity < 0 || data.Amount < 0 || data.Amount.HasValue != (data.Currency is not null)
            || (data.Currency is { } currency && (currency.Length != 3 || !currency.All(char.IsAsciiLetterUpper))))
        {
            throw Invalid("Supply nonnegative quantities and a three-letter currency for amounts.");
        }
        if (data.TimeZone is { } timezone && !TimeZoneInfo.TryFindSystemTimeZoneById(timezone, out _))
        {
            throw Invalid("The recipient time zone is unknown.");
        }
        if (data.Language is { } language)
        {
            // Language is data for the local template. Restrict its shape without relying on ICU.
            if (!language.Split('-').All(part => part.Length is > 0 and <= 8 && part.All(char.IsAsciiLetterOrDigit))) { throw Invalid("Invalid language tag."); }
        }
        switch (entry.Kind)
        {
            case "consent-granted":
                if (!Purposes.Contains(data.Purpose ?? "") || data.Channel is null or "*" || data.Identity is null
                    || data.Source is null || data.Evidence is null || ImportedSource(data.Source))
                {
                    throw Invalid("A new opt-in needs a specific purpose, channel, identity, source and affirmative evidence.");
                }
                break;
            case "consent-withdrawn":
                if (data.Channel is null || (data.Purpose != "*" && !Purposes.Contains(data.Purpose ?? "")) || data.Source is null
                    || (data.Channel != "*" && data.Identity is null))
                {
                    throw Invalid("Scope the withdrawal to the customer, purpose and channel, and record its source.");
                }
                break;
            case "inventory-updated":
            case "slot-availability":
                if (!data.Quantity.HasValue || !data.ExpiresAt.HasValue) { throw Invalid("Availability needs a quantity and a freshness deadline."); }
                break;
            case "cart-verified":
            case "quote-verified":
                if (!data.Quantity.HasValue || !data.Amount.HasValue || !data.ExpiresAt.HasValue || data.Reference is null)
                {
                    throw Invalid("The price and capacity check needs a reference, quantity, amount, currency and expiry.");
                }
                break;
            case "template-approved":
                if (data.Channel != "whatsapp" || data.Purpose is not ("marketing" or "utility") || data.Language is null || data.Reference is null)
                {
                    throw Invalid("The local WhatsApp template needs its version, language and category.");
                }
                break;
            case "template-rejected":
                if (data.Channel != "whatsapp") { throw Invalid("Template status must name the WhatsApp channel."); }
                break;
            case "control-granted":
                if (data.Channel is null or "*" || data.Identity is null) { throw Invalid("Confirmed control must name a channel identity."); }
                break;
            case "offer-published":
                if (data.ExpiresAt is null || data.Reference is null) { throw Invalid("An offer needs its reference and expiry."); }
                break;
            case "refund-confirmed":
                if (data.Reference is null || data.RelatedReference is null || data.Reference == data.RelatedReference) { throw Invalid("The refund and original order need distinct references."); }
                break;
            case "instagram-commented":
            case "ad-enquiry-received":
                string channel = entry.Kind == "instagram-commented" ? "instagram" : "messenger";
                if (data.Channel != channel || data.Reference is null || data.Identity is null ||
                    (entry.Kind == "ad-enquiry-received" && data.Source != "ad-message") ||
                    (entry.Kind == "instagram-commented" && (data.Source is not ("comment" or "live-comment")
                        || (data.Source == "live-comment" && data.ExpiresAt is null))))
                {
                    throw Invalid("The inbound event must identify an eligible source, message and channel identity.");
                }
                break;
            case "purchase-confirmed":
            case "coupon-redeemed":
            case "booking-confirmed":
            case "attendance-confirmed":
            case "consultation-accepted":
            case "feedback-received":
            case "customer-replied":
            case "checkout-started":
            case "quote-requested":
                if (data.Reference is null) { throw Invalid("A stable business reference is required."); }
                break;
        }
    }

    internal static bool ValidText(string? value, int limit) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= limit && value.Trim() == value && !value.Any(char.IsControl);

    private static bool Optional(string? value, int limit) => value is null || ValidText(value, limit);
    private static DomainValidationException Invalid(string message) => new(message) { Code = "marketing.journey.event.invalid" };
}
