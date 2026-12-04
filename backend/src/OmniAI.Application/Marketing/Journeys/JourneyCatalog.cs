using OmniAI.Domain;

namespace OmniAI.Application.Marketing.Journeys;

public sealed record JourneyEvent(string EventId, Guid? CustomerId, string Subject, string Kind,
    DateTimeOffset OccurredAt, JourneyEventData Data);

public sealed record JourneyEventData
{
    public long? Revision { get; init; }
    public string? Channel { get; init; }
    public string? Purpose { get; init; }
    public string? Identity { get; init; }
    public string? Evidence { get; init; }
    public string? Source { get; init; }
    public string? Reference { get; init; }
    public string? RelatedReference { get; init; }
    public decimal? Amount { get; init; }
    public string? Currency { get; init; }
    public int? Quantity { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
    public string? TimeZone { get; init; }
    public string? Language { get; init; }
    public string? Text { get; init; }
}

public sealed record JourneyDecision(string Status, string Reason, DateTimeOffset? DueAt,
    string? TriggerEventId, string? ResourceKey, int? Capacity, string? Identity = null, string? Language = null,
    string? TimeZone = null, DateTimeOffset? ResourceExpiresAt = null, DateTimeOffset? ConsentAt = null);

public sealed record JourneyMeasurement(int Conversions, int Replies, int Handoffs, IReadOnlyDictionary<string, decimal> NetRevenue,
    IReadOnlyDictionary<string, decimal> GrossRevenue, IReadOnlyDictionary<string, decimal> Refunds);

public sealed record JourneyDefinition(string Key, string TitleEn, string TitleAr, string Channel, string Purpose,
    string Trigger, int DefaultDelayMinutes, string ConversionKind, IReadOnlyList<string> EventKinds, int AttributionDays = 7);

public static class JourneyCatalog
{
    internal static readonly string[] CommonKinds = ["consent-granted", "consent-withdrawn", "identity-changed",
        "complaint-opened", "complaint-resolved", "template-approved", "template-rejected", "customer-replied",
        "human-takeover", "control-granted", "permission-revoked", "permission-restored"];

    public static IReadOnlyList<JourneyDefinition> All { get; } = Array.AsReadOnly(new[]
    {
        Define("back-in-stock", "Back in stock", "عودة المقاس إلى المخزون", "whatsapp", "stock-alert",
            "stock-requested", 0, "purchase-confirmed", "inventory-updated", "feed-unavailable", "refund-confirmed"),
        Define("abandoned-cart", "Abandoned checkout", "تذكير بالسلة المتروكة", "whatsapp", "cart-reminder",
            "checkout-started", 120, "purchase-confirmed", "cart-verified", "feed-unavailable", "cart-abandoned", "refund-confirmed"),
        Define("welcome-offer", "New subscriber offer", "عرض أول اشتراك", "whatsapp", "welcome-offer",
            "subscribed", 0, "coupon-redeemed", "offer-published", "offer-ended"),
        Define("seasonal-launch", "Product or seasonal launch", "منتج جديد أو عرض موسمي", "whatsapp", "product-news",
            "interest-declared", 0, "purchase-confirmed", "offer-published", "offer-ended", "interest-removed", "refund-confirmed"),
        Define("replenishment", "Product replenishment", "تذكير بإعادة الشراء", "whatsapp", "replenishment",
            "purchase-confirmed", 30 * 1440, "purchase-confirmed", "refund-confirmed"),
        Define("win-back", "Re-engage a customer", "استعادة عميل غائب", "whatsapp", "win-back",
            "activity-recorded", 60 * 1440, "purchase-confirmed", "offer-published", "offer-ended", "refund-confirmed"),
        Define("booking-waitlist", "Booking waitlist", "شاغر في قائمة الحجز", "whatsapp", "slot-alert",
            "slot-requested", 0, "booking-confirmed", "slot-availability", "slot-closed", "feed-unavailable", "booking-cancelled"),
        Define("travel-quote", "Travel quote follow-up", "متابعة عرض سياحي", "whatsapp", "quote-follow-up",
            "quote-requested", 0, "booking-confirmed", "quote-verified", "quote-withdrawn", "feed-unavailable", "booking-cancelled"),
        Define("booking-reminder", "Confirmed booking reminder", "تذكير بحجز مؤكد", "whatsapp", "booking-service",
            "booking-confirmed", 1440, "attendance-confirmed", "booking-rescheduled", "booking-cancelled"),
        Define("instagram-comment", "Private reply to a comment", "الرد الخاص على تعليق إنستغرام", "instagram", "comment-reply",
            "instagram-commented", 0, "customer-replied", "comment-deleted", "live-ended"),
        Define("messenger-ad", "Messenger ad enquiry", "استفسار من إعلان ماسنجر", "messenger", "ad-enquiry",
            "ad-enquiry-received", 0, "consultation-accepted", "enquiry-closed"),
        Define("support-feedback", "Closed support feedback", "تقييم بعد حل طلب الدعم", "whatsapp", "support-feedback",
            "ticket-closed", 0, "feedback-received", "ticket-reopened"),
    });

    public static JourneyDefinition Get(string key) => All.FirstOrDefault(x => x.Key == key)
        ?? throw new DomainValidationException("Unknown marketing journey.") { Code = "marketing.journey.invalid" };

    private static JourneyDefinition Define(string key, string en, string ar, string channel, string purpose,
        string trigger, int delay, string conversion, params string[] other) =>
        new(key, en, ar, channel, purpose, trigger, delay, conversion,
            Array.AsReadOnly(CommonKinds.Concat([trigger, conversion]).Concat(other).Distinct(StringComparer.Ordinal).ToArray()));
}
