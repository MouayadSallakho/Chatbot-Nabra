using System.Security.Cryptography;
using System.Text;

namespace OmniAI.Application.Marketing.Journeys;

/// <summary>Fictional input timeline for a deliberately selected local rehearsal.</summary>
public static class JourneyExamples
{
    public static IReadOnlyList<JourneyEvent> For(string journey, Guid customerId, string subject, DateTimeOffset now)
    {
        var recipe = JourneyCatalog.Get(journey);
        var events = new List<JourneyEvent>();
        var triggerAt = now.AddMinutes(-recipe.DefaultDelayMinutes - 5);
        string prefix = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{journey}/{customerId:D}/{subject}")))[..24];
        string identity = $"demo-{customerId:N}";
        var channel = new JourneyEventData { Channel = recipe.Channel, Source = "local-example", Identity = identity, Language = "ar", TimeZone = "UTC" };
        void Add(string kind, Guid? person, DateTimeOffset at, JourneyEventData data)
        {
            var entry = new JourneyEvent($"example-{prefix}-{kind}", person, subject, kind, at, data);
            JourneyRules.ValidateEvent(entry);
            events.Add(entry);
        }
        if (recipe.Channel == "whatsapp")
        {
            Add("consent-granted", customerId, triggerAt.AddMinutes(-2),
                channel with { Purpose = recipe.Purpose, Evidence = "Synthetic opt-in for this purpose, channel and subject." });
            Add("template-approved", null, triggerAt.AddMinutes(-1),
                new() { Channel = recipe.Channel, Language = "ar", Purpose = journey == "booking-reminder" ? "utility" : "marketing", Reference = "local-template-v1" });
        }
        else
        {
            Add("control-granted", customerId, triggerAt.AddMinutes(-1), channel);
        }
        var trigger = channel with { Reference = $"source-{prefix}" };
        switch (journey)
        {
            case "back-in-stock":
                Add("inventory-updated", null, now.AddMinutes(-1), new() { Quantity = 2, ExpiresAt = now.AddDays(1) });
                break;
            case "abandoned-cart":
            case "travel-quote":
                trigger = trigger with { Amount = 100m, Currency = "USD" };
                Add(journey == "abandoned-cart" ? "cart-verified" : "quote-verified", customerId, now.AddMinutes(-1),
                    trigger with { Quantity = 1, ExpiresAt = now.AddDays(1) });
                break;
            case "welcome-offer":
            case "seasonal-launch":
            case "win-back":
                Add("offer-published", null, now.AddMinutes(-1), new() { Reference = "local-offer", ExpiresAt = now.AddDays(1) });
                break;
            case "booking-waitlist":
                Add("slot-availability", null, now.AddMinutes(-1), new() { Quantity = 1, ExpiresAt = now.AddHours(1) });
                break;
            case "booking-reminder":
                trigger = trigger with { ExpiresAt = now.AddHours(23) };
                break;
            case "instagram-comment":
                trigger = trigger with { Source = "comment" };
                break;
            case "messenger-ad":
                trigger = trigger with { Source = "ad-message" };
                break;
        }
        Add(recipe.Trigger, customerId, triggerAt, trigger);
        return events.OrderBy(x => x.OccurredAt).ThenBy(x => x.EventId, StringComparer.Ordinal).ToArray();
    }
}
