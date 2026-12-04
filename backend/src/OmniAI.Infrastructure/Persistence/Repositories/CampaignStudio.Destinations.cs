using Microsoft.EntityFrameworkCore;
using OmniAI.Application.Marketing;
using OmniAI.Application.Marketing.Journeys;
using OmniAI.Domain.Customers;
using OmniAI.Domain.Tenants;
using OmniAI.Infrastructure.Persistence.Configurations;

namespace OmniAI.Infrastructure.Persistence.Repositories;

internal sealed partial class CampaignStudio
{
    // Match the database's stored destination key. Simulator identities remain opaque and channel-scoped.
    private static string? Destination(string channel, string? identity)
    {
        if (identity is null) { return null; }
        if (channel == "whatsapp" && identity.All(c => char.IsAsciiDigit(c) || c is '+' or '(' or ')' or ' ' or '.' or '-'))
        {
            var digits = string.Concat(identity.Where(char.IsAsciiDigit));
            if (digits.Length is >= 7 and <= 15) { return channel + ":" + digits; }
        }
        return channel + ":" + identity;
    }

    private sealed record DestinationEvidence(string Key, Guid Customer, string Kind, DateTimeOffset Occurred);
    private static readonly string[] GlobalStopWords = [.. JourneyRules.GlobalStopWords];
    private static readonly string[] StopWords = [.. JourneyRules.ChannelStopWords, .. JourneyRules.GlobalStopWords];

    private async Task ApplyDestinationWithdrawalsAsync(TenantId tenant, CampaignSpec spec, List<Candidate> candidates,
        DateTimeOffset now, CancellationToken token)
    {
        // Only a recipient with their own direct channel proof can become eligible. Another CRM profile may only restrict it.
        string purpose = JourneyCatalog.Get(spec.Journey).Purpose;
        var destinations = candidates.Select(c => Destination(spec.Channel, c.Decision.Identity)).OfType<string>()
            .Distinct(StringComparer.Ordinal).ToArray();
        var blocked = new Dictionary<string, (DateTimeOffset Last, bool Unresolved, Dictionary<Guid, DateTimeOffset> Grants)>(StringComparer.Ordinal);
        foreach (var keys in destinations.Chunk(512))
        {
            var evidence = await db.Database.SqlQuery<DestinationEvidence>($"""
                WITH matching AS MATERIALIZED (
                    SELECT destination_key,customer_id,kind,occurred_at,subject,data->>'purpose' purpose
                    FROM marketing_journey_events WHERE tenant_id={tenant.Value} AND customer_id IS NOT NULL
                      AND destination_key=ANY({keys}) AND occurred_at<={now}
                      AND (kind IN ('consent-granted','instagram-commented','ad-enquiry-received','consent-withdrawn')
                           OR (kind='customer-replied' AND upper(btrim(rtrim(btrim(data->>'text'),'.!،')))=ANY({StopWords})))
                )
                SELECT destination_key AS "Key",customer_id AS "Customer",kind AS "Kind",max(occurred_at) AS "Occurred"
                FROM matching WHERE (subject IN ('*',{spec.Subject}) AND kind IN ('consent-withdrawn','consent-granted')
                      AND purpose IN ('*',{purpose})) OR kind='customer-replied'
                GROUP BY destination_key,customer_id,kind
                UNION ALL
                SELECT p.destination_key,p.customer_id,'historical-global-stop',g.last_stop FROM (
                    SELECT destination_key,customer_id,min(occurred_at) first_proof FROM matching
                    WHERE kind IN ('consent-granted','instagram-commented','ad-enquiry-received') GROUP BY destination_key,customer_id
                ) p JOIN LATERAL (
                    SELECT max(w.occurred_at) last_stop FROM marketing_journey_events w
                    WHERE w.tenant_id={tenant.Value} AND w.customer_id=p.customer_id AND w.occurred_at BETWEEN p.first_proof AND {now}
                      AND ((w.kind='consent-withdrawn' AND w.subject IN ('*',{spec.Subject}) AND w.data->>'channel'='*' AND w.data->>'purpose' IN ('*',{purpose}))
                           OR (w.kind='customer-replied' AND upper(btrim(rtrim(btrim(w.data->>'text'),'.!،')))=ANY({GlobalStopWords})))
                ) g ON g.last_stop IS NOT NULL
                """).ToListAsync(token).ConfigureAwait(false);
            foreach (var group in evidence.GroupBy(e => e.Key))
            {
                var withdrawals = group.Where(e => e.Kind != "consent-granted").ToArray();
                if (withdrawals.Length == 0) { continue; }
                var grants = group.Where(e => e.Kind == "consent-granted").ToDictionary(e => e.Customer, e => e.Occurred);
                bool unresolved = withdrawals.Any(w => !grants.TryGetValue(w.Customer, out var next) || next <= w.Occurred);
                blocked[group.Key] = (withdrawals.Max(w => w.Occurred), unresolved, grants);
            }
        }
        for (int i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            var key = Destination(spec.Channel, candidate.Decision.Identity);
            if (key is null || !blocked.TryGetValue(key, out var state)) { continue; }
            if (state.Unresolved || !state.Grants.TryGetValue(candidate.Customer.Value, out var ownGrant) || ownGrant <= state.Last)
            {
                var reason = candidate.Decision.Reason == "withdrawn" ? "withdrawn" : "destination_withdrawn";
                candidates[i] = candidate with { Decision = candidate.Decision with { Status = "excluded", Reason = reason } };
            }
        }
    }

    private static bool IsOfferJourney(string journey) => journey is "welcome-offer" or "seasonal-launch" or "win-back";

    private async Task ReadDestinationLimitsAsync(TenantId tenant, CampaignSpec spec, IReadOnlyCollection<Candidate> candidates,
        Limits limits, DateTimeOffset cutoff, CancellationToken token)
    {
        string[] peers = IsOfferJourney(spec.Journey) ? ["welcome-offer", "seasonal-launch", "win-back"] : [spec.Journey];
        var keys = candidates.Select(c => Destination(spec.Channel, c.Decision.Identity)).OfType<string>().Distinct(StringComparer.Ordinal);
        foreach (var chunk in keys.Chunk(512))
        {
            var deliveries = db.Set<StudioDeliveryRow>().AsNoTracking().Where(d => d.TenantId == tenant &&
                d.DestinationKey != null && chunk.Contains(d.DestinationKey));
            var recent = await deliveries.Where(d => AcceptedStatuses.Contains(d.Status) && d.AttemptedAt > cutoff)
                .GroupBy(d => d.DestinationKey!).Select(g => new { g.Key, Uses = g.Count() }).ToListAsync(token).ConfigureAwait(false);
            foreach (var usage in recent) { limits.DestinationFrequency[usage.Key] = usage.Uses; }
            if (spec.Journey is "booking-waitlist" or "back-in-stock")
            {
                var oneTime = await deliveries.Where(d => d.Subject == spec.Subject && d.Journey == spec.Journey &&
                    d.AttemptedAt != null && AcceptedStatuses.Contains(d.Status)).GroupBy(d => d.DestinationKey!)
                    .Select(g => new { g.Key, Last = g.Max(d => d.AttemptedAt) }).ToListAsync(token).ConfigureAwait(false);
                foreach (var receipt in oneTime) { limits.LastOneTimeAlert[receipt.Key] = receipt.Last!.Value; }
            }
            var consumed = await deliveries.Where(d => d.Subject == spec.Subject && peers.Contains(d.Journey) &&
                (AcceptedStatuses.Contains(d.Status) || d.Status == "control")).Select(d => new { d.DestinationKey, d.CustomerId })
                .Distinct().ToListAsync(token).ConfigureAwait(false);
            foreach (var item in consumed) { limits.Claim(item.DestinationKey!, item.CustomerId); }
        }
    }
}
