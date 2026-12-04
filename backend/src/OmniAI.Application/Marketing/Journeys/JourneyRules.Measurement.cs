namespace OmniAI.Application.Marketing.Journeys;

public static partial class JourneyRules
{
    /// <summary>
    /// Local attributed outcomes. The caller supplies the exposure boundary for this customer and subject.
    /// Refunds follow their original business order even when they arrive after a later campaign exposure.
    /// </summary>
    public static JourneyMeasurement Measure(string journey, Guid customerId, string subject, IReadOnlyList<JourneyEvent> events,
        DateTimeOffset since, DateTimeOffset now, DateTimeOffset? beforeNextExposure = null)
    {
        ArgumentNullException.ThrowIfNull(events);
        var recipe = JourneyCatalog.Get(journey);
        var relevant = events.Where(x => x.CustomerId == customerId && x.Subject == subject && x.OccurredAt <= now)
            .OrderBy(x => x.OccurredAt).ThenBy(x => x.EventId, StringComparer.Ordinal).DistinctBy(x => x.EventId).ToArray();
        var windowEnd = since.AddDays(recipe.AttributionDays);
        if (beforeNextExposure < windowEnd) { windowEnd = beforeNextExposure.Value; }
        bool Attributed(JourneyEvent e) => e.OccurredAt >= since && e.OccurredAt < windowEnd;
        JourneyEvent[] Unique(string kind) => relevant.Where(x => x.Kind == kind)
            .DistinctBy(x => x.Data.Reference ?? x.EventId).Where(Attributed).ToArray();
        var gross = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var refunds = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var net = new Dictionary<string, decimal>(StringComparer.Ordinal);
        bool monetary = recipe.ConversionKind is "purchase-confirmed" or "booking-confirmed";
        int conversions = 0;
        foreach (var result in Unique(recipe.ConversionKind))
        {
            if (recipe.ConversionKind == "customer-replied" && (IsChannelStop(result.Data.Text) || IsStopAll(result.Data.Text))) { continue; }
            if (!monetary) { conversions++; continue; }
            bool bookingCancelled = recipe.ConversionKind == "booking-confirmed" &&
                relevant.Any(x => x.Kind == "booking-cancelled" && x.OccurredAt >= result.OccurredAt
                    && (x.Data.RelatedReference ?? x.Data.Reference) == result.Data.Reference);
            var reversals = relevant.Where(x => x.Kind == "refund-confirmed" && x.Data.RelatedReference == result.Data.Reference
                && x.OccurredAt >= result.OccurredAt).DistinctBy(x => x.Data.Reference).ToArray();
            if (result.Data.Amount is not decimal amount || result.Data.Currency is not string currency)
            {
                if (!bookingCancelled && !reversals.Any(x => x.Data.Amount is null)) { conversions++; }
                continue;
            }
            decimal returned = reversals.Any(x => x.Data.Amount is null)
                ? amount : Math.Min(amount, reversals.Where(x => x.Data.Currency == currency).Sum(x => x.Data.Amount ?? 0m));
            gross[currency] = gross.GetValueOrDefault(currency) + amount;
            refunds[currency] = refunds.GetValueOrDefault(currency) + returned;
            net[currency] = net.GetValueOrDefault(currency) + amount - returned;
            if (!bookingCancelled && (returned < amount || (amount == 0 && reversals.Length == 0))) { conversions++; }
        }
        int replies = Unique("customer-replied").Count(x => !IsChannelStop(x.Data.Text) && !IsStopAll(x.Data.Text));
        return new(conversions, replies, Unique("human-takeover").Length, net, gross, refunds);
    }
}
