namespace OmniAI.Application.Marketing.Journeys;

/// <summary>Evaluates a tenant-scoped local ledger at a specific instant. Sending and resource claims are separate operations.</summary>
public static partial class JourneyRules
{
    public static JourneyDecision Evaluate(string journey, Guid customerId, string subject, string channel,
        IReadOnlyList<JourneyEvent> events, DateTimeOffset now, int? delayMinutes = null)
    {
        ArgumentNullException.ThrowIfNull(events);
        var recipe = JourneyCatalog.Get(journey);
        if (customerId == Guid.Empty || !ValidText(subject, 128) || subject == "*" || delayMinutes is < 0 or > 525600)
        {
            throw Invalid("Supply a customer, a specific business subject and a valid delay.");
        }
        if (recipe.Channel != channel) { return new("excluded", "channel_ineligible", null, null, null, null); }
        // Make arrival order irrelevant. The receipt store rejects conflicting duplicates by event ID.
        var timeline = events.Where(x => x.OccurredAt <= now && (x.CustomerId == customerId || x.CustomerId is null))
            .OrderBy(x => x.OccurredAt).ThenBy(x => x.EventId, StringComparer.Ordinal).DistinctBy(x => x.EventId).ToArray();
        var subjectEvents = timeline.Where(x => x.Subject == subject).ToArray();
        var triggers = subjectEvents.Where(x => x.CustomerId == customerId && x.Kind == recipe.Trigger);
        // Redelivery of an independently identified source message/order must not restart its clock.
        var trigger = journey == "booking-reminder"
            ? triggers.DistinctBy(x => (x.Data.Reference ?? x.EventId, x.Data.ExpiresAt)).LastOrDefault()
            : triggers.DistinctBy(x => x.Data.Reference ?? x.EventId).LastOrDefault();
        if (trigger is null) { return new("waiting", "trigger_missing", null, null, null, null); }
        var delay = TimeSpan.FromMinutes(delayMinutes ?? recipe.DefaultDelayMinutes);
        DateTimeOffset due = journey == "booking-reminder" && trigger.Data.ExpiresAt.HasValue
            ? trigger.Data.ExpiresAt.Value - delay : trigger.OccurredAt + delay;
        var consent = timeline.LastOrDefault(x => x.CustomerId == customerId && x.Kind == "consent-granted"
            && Scope(x, subject) && x.Data.Channel == channel && x.Data.Purpose == recipe.Purpose
            && (trigger.Data.Identity is null || trigger.Data.Identity == x.Data.Identity));
        string? identity = trigger.Data.Identity ?? consent?.Data.Identity;
        bool inbound = channel is "instagram" or "messenger";
        var recipient = inbound ? trigger.Data : consent?.Data;
        JourneyDecision Decision(string status, string reason, string? resource = null, int? capacity = null, DateTimeOffset? resourceExpiry = null) =>
            new(status, reason, due, trigger.EventId, resource, capacity, identity, recipient?.Language, recipient?.TimeZone,
                resourceExpiry, consent?.OccurredAt);
        var withdrawal = timeline.LastOrDefault(x => x.CustomerId == customerId &&
            (x.Kind == "consent-withdrawn" && Scope(x, subject) && (x.Data.Channel == channel || x.Data.Channel == "*")
                && (x.Data.Purpose == recipe.Purpose || x.Data.Purpose == "*")
                && (x.Data.Channel == "*" || identity is null || x.Data.Identity == identity)
             || x.Kind == "customer-replied" && (IsStopAll(x.Data.Text) || IsChannelStop(x.Data.Text) && x.Data.Channel == channel
                 && (identity is null || x.Data.Identity == identity))));
        if (withdrawal is not null && (consent is null || consent.OccurredAt <= withdrawal.OccurredAt)) { return Decision("excluded", "withdrawn"); }
        var identityChange = timeline.LastOrDefault(x => x.CustomerId == customerId && x.Kind == "identity-changed"
            && Scope(x, subject) && (x.Data.Channel is null or "*" || x.Data.Channel == channel));
        var identityProofAt = inbound ? trigger.OccurredAt : consent?.OccurredAt;
        if (identityChange is not null && (identityProofAt is null || identityProofAt <= identityChange.OccurredAt))
        {
            return Decision("excluded", "identity_changed");
        }
        var permissions = timeline.Where(x => Scope(x, subject) && (x.Data.Channel is null or "*" || x.Data.Channel == channel))
            .GroupBy(x => (x.CustomerId, x.Subject, x.Data.Channel));
        if (permissions.Any(scope => Latest(scope, "permission-restored", "permission-revoked")?.Kind == "permission-revoked"))
        {
            return Decision("excluded", "channel_permission_revoked");
        }

        if (!inbound)
        {
            if (consent is null || consent.Data.ExpiresAt <= now) { return Decision("excluded", "consent_required"); }
            if (trigger.Data.Identity is not null && consent.Data.Identity != trigger.Data.Identity) { return Decision("excluded", "identity_changed"); }
            var template = Latest(subjectEvents.Where(x => x.Data.Channel == channel
                && (x.Data.Language is null || string.Equals(x.Data.Language, consent.Data.Language, StringComparison.OrdinalIgnoreCase))), "template-approved", "template-rejected");
            string category = journey == "booking-reminder" ? "utility" : "marketing";
            if (template?.Kind != "template-approved" || template.Data.Purpose != category || template.Data.ExpiresAt <= now
                || !string.Equals(template.Data.Language, consent.Data.Language, StringComparison.OrdinalIgnoreCase))
            {
                return Decision("waiting", "template_unavailable");
            }
        }
        var control = Latest(subjectEvents.Where(x => x.CustomerId == customerId && (x.Data.Channel is null or "*" || x.Data.Channel == channel)
            && (x.Data.Identity is null || x.Data.Identity == identity)), "control-granted", "human-takeover");
        if (control?.Kind == "human-takeover") { return Decision("excluded", "human_takeover"); }
        if (inbound && (control?.Kind != "control-granted" || control.OccurredAt <= identityChange?.OccurredAt))
        {
            return Decision("waiting", "control_unconfirmed");
        }
        var complaint = Latest(timeline.Where(x => x.CustomerId == customerId && Scope(x, subject)), "complaint-resolved", "complaint-opened");
        if (complaint?.Kind == "complaint-opened") { return Decision("excluded", "complaint_open"); }

        bool Since(string kind) => subjectEvents.Any(x => x.Kind == kind && x.OccurredAt >= trigger.OccurredAt);
        JourneyEvent? check;
        string? resource = null;
        int? capacity = null;
        DateTimeOffset? resourceExpiry = null;
        switch (journey)
        {
            case "back-in-stock":
            case "booking-waitlist":
                bool stock = journey == "back-in-stock";
                if (Since(stock ? "purchase-confirmed" : "booking-confirmed")) { return Decision("excluded", stock ? "already_purchased" : "already_booked"); }
                check = Latest(subjectEvents, stock ? "inventory-updated" : "slot-availability", "feed-unavailable", "slot-closed");
                if (check is null || check.Kind == "feed-unavailable" || check.Data.ExpiresAt <= now) { return Decision("waiting", "availability_unverified"); }
                if (check.Kind == "slot-closed" || check.Data.Quantity is null or 0) { return Decision("excluded", stock ? "out_of_stock" : "slot_unavailable"); }
                resource = (stock ? "stock:" : "slot:") + subject;
                capacity = check.Data.Quantity;
                resourceExpiry = check.Data.ExpiresAt;
                break;
            case "abandoned-cart":
            case "travel-quote":
                bool cart = journey == "abandoned-cart";
                if (Since(cart ? "purchase-confirmed" : "booking-confirmed")) { return Decision("excluded", cart ? "already_purchased" : "already_booked"); }
                if (Since(cart ? "cart-abandoned" : "quote-withdrawn")) { return Decision("excluded", cart ? "cart_closed" : "quote_withdrawn"); }
                check = Latest(subjectEvents.Where(x => x.Kind == "feed-unavailable" || x.Data.Reference == trigger.Data.Reference),
                    cart ? "cart-verified" : "quote-verified", "feed-unavailable");
                if (check is null || check.Kind == "feed-unavailable" || check.OccurredAt < trigger.OccurredAt || check.Data.ExpiresAt <= now
                    || trigger.Data.Amount is null || trigger.Data.Currency is null)
                {
                    return Decision("waiting", cart ? "cart_unverified" : "quote_unverified");
                }
                if (check.Data.Quantity is null or 0) { return Decision("excluded", cart ? "out_of_stock" : "slot_unavailable"); }
                if (trigger.Data.Amount.HasValue && (trigger.Data.Amount != check.Data.Amount || trigger.Data.Currency != check.Data.Currency))
                {
                    return Decision("excluded", "price_changed");
                }
                break;
            case "welcome-offer":
            case "seasonal-launch":
            case "win-back":
                if (journey == "welcome-offer" && Since("coupon-redeemed")) { return Decision("excluded", "coupon_redeemed"); }
                if (journey == "seasonal-launch" && Since("interest-removed")) { return Decision("excluded", "interest_removed"); }
                if (journey == "win-back" && Since("purchase-confirmed")) { return Decision("excluded", "already_purchased"); }
                if (journey == "win-back" && Since("customer-replied")) { return Decision("excluded", "customer_replied"); }
                check = Latest(subjectEvents, "offer-published", "offer-ended");
                if (check is null) { return Decision("waiting", "offer_missing"); }
                if (check.Kind == "offer-ended" || check.Data.ExpiresAt <= now) { return Decision("excluded", "offer_expired"); }
                break;
            case "replenishment":
                if (subjectEvents.Any(x => x.Kind == "refund-confirmed" && x.Data.RelatedReference == trigger.Data.Reference))
                {
                    return Decision("excluded", "order_refunded");
                }
                break;
            case "booking-reminder":
                bool changed = subjectEvents.Any(x => x.Kind == "booking-rescheduled" &&
                    (x.OccurredAt > trigger.OccurredAt || x.OccurredAt == trigger.OccurredAt &&
                        (x.Data.ExpiresAt is null || x.Data.ExpiresAt != trigger.Data.ExpiresAt)));
                if (Since("booking-cancelled") || changed) { return Decision("excluded", "booking_changed"); }
                if (trigger.Data.ExpiresAt is null || trigger.Data.ExpiresAt <= now || Since("attendance-confirmed")) { return Decision("excluded", "appointment_ended"); }
                break;
            case "instagram-comment":
                if (Since("comment-deleted") || (trigger.Data.Source == "live-comment" && Since("live-ended"))) { return Decision("excluded", "comment_unavailable"); }
                if (now >= trigger.OccurredAt.AddDays(7) || trigger.Data.ExpiresAt <= now) { return Decision("excluded", "channel_window_closed"); }
                if (Since("customer-replied")) { return Decision("excluded", "customer_replied"); }
                break;
            case "messenger-ad":
                if (now >= trigger.OccurredAt.AddHours(24)) { return Decision("excluded", "channel_window_closed"); }
                if (Since("consultation-accepted") || Since("enquiry-closed")) { return Decision("excluded", "enquiry_closed"); }
                break;
            case "support-feedback":
                if (Since("ticket-reopened")) { return Decision("excluded", "ticket_reopened"); }
                if (Since("feedback-received")) { return Decision("excluded", "feedback_received"); }
                break;
        }
        return due > now ? Decision("waiting", "not_due") : Decision("eligible", "eligible", resource, capacity, resourceExpiry);
    }

    /// <summary>Whole-company wording takes precedence over a channel-specific STOP.</summary>
    public static IReadOnlyList<string> GlobalStopWords { get; } = Array.AsReadOnly(new[]
        { "STOP ALL", "UNSUBSCRIBE ALL", "STOP ALL MARKETING", "أوقف كل العروض", "أوقف جميع العروض", "إيقاف جميع العروض", "إلغاء جميع العروض" });
    public static IReadOnlyList<string> ChannelStopWords { get; } = Array.AsReadOnly(new[]
        { "STOP", "UNSUBSCRIBE", "إلغاء", "الغاء", "إيقاف", "إلغاء الاشتراك", "الغاء الاشتراك", "أوقف العروض", "توقف" });
    public static bool IsStopAll(string? text) => StopCommand(text) is { } word && GlobalStopWords.Contains(word, StringComparer.Ordinal);
    public static bool IsChannelStop(string? text) => StopCommand(text) is { } word && ChannelStopWords.Contains(word, StringComparer.Ordinal);

    private static string? StopCommand(string? text) => text?.Trim().TrimEnd('.', '!', '،').TrimEnd().ToUpperInvariant();

    private static bool Scope(JourneyEvent entry, string subject) => entry.Subject == subject || entry.Subject == "*";

    // A verified feed revision breaks equal source timestamps. Without one prefer the restrictive state.
    private static JourneyEvent? Latest(IEnumerable<JourneyEvent> events, params string[] kinds) =>
        events.Where(x => Array.IndexOf(kinds, x.Kind) >= 0)
            .OrderBy(x => x.OccurredAt).ThenBy(x => x.Data.Revision ?? 0L).ThenBy(x => Array.IndexOf(kinds, x.Kind))
            .ThenByDescending(x => x.Data.Quantity).ThenBy(x => x.EventId, StringComparer.Ordinal).LastOrDefault();
}
