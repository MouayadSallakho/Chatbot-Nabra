using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using OmniAI.Application.Marketing;
using OmniAI.Application.Marketing.Journeys;
using OmniAI.Domain.Customers;
using OmniAI.Domain.Tenants;
using OmniAI.Infrastructure.Persistence.Configurations;

namespace OmniAI.Infrastructure.Persistence.Repositories;

internal sealed partial class CampaignStudio
{
    private static bool ValidMessage(string message)
    {
        var plain = message.Replace("{{name}}", "", StringComparison.Ordinal).Replace("{{subject}}", "", StringComparison.Ordinal);
        return !string.IsNullOrWhiteSpace(message) && message.Length <= 2000
            && !plain.Contains("{{", StringComparison.Ordinal) && !plain.Contains("}}", StringComparison.Ordinal);
    }

    // Independent from holdout assignment. Retries and revised copy preserve the customer's arm.
    private static string CopyArm(TenantId tenant, CampaignSpec spec, CustomerId person)
    {
        var seed = Encoding.UTF8.GetBytes($"copy/{tenant.Value:D}/{spec.Journey}/{spec.Subject}/{person.Value:D}");
        return (SHA256.HashData(seed)[0] & 1) == 0 ? "A" : "B";
    }
    private static string MessageFor(TenantId tenant, CampaignSpec spec, CustomerId person) =>
        spec.VariantBMessage is { } second && CopyArm(tenant, spec, person) == "B" ? second : spec.Message;

    // Historic A/B-only rows lack a record of controls. Keep the two experiment types identifiable
    // per immutable revision, including when a small new sample happens to have zero controls.
    private static string? ExperimentArm(TenantId tenant, CampaignSpec spec, CustomerId customer)
    {
        if (spec.HoldoutPercent == 0) { return spec.VariantBMessage is null ? null : CopyArm(tenant, spec, customer); }
        if (InControl(tenant, spec, customer)) { return "C"; }
        return spec.VariantBMessage is null ? "T" : CopyArm(tenant, spec, customer).ToLowerInvariant();
    }

    private static CampaignHoldoutResult[] HoldoutResults(IReadOnlyList<CampaignExperimentResult> groups) =>
        groups.Where(g => g.Arm is "T" or "C" or "a" or "b").GroupBy(g => g.Version).Select(revision =>
        {
            var treatment = revision.Where(g => g.Arm != "C").ToArray();
            var control = revision.SingleOrDefault(g => g.Arm == "C");
            return new CampaignHoldoutResult(revision.Key, treatment.Sum(g => g.Assigned), treatment.Sum(g => g.Converted),
                control?.Assigned ?? 0, control?.Converted ?? 0);
        }).ToArray();

    private async Task<IReadOnlyList<CampaignExperimentResult>> ExperimentAsync(TenantId tenant, Guid campaign,
        CampaignSpec spec, DateTimeOffset now, CancellationToken token)
    {
        var members = await db.Set<StudioExperimentMember>().AsNoTracking()
            .Where(m => m.TenantId == tenant && m.CampaignId == campaign).OrderBy(m => m.AssignedAt)
            .ToListAsync(token).ConfigureAwait(false);
        if (members.Count == 0) { return []; }
        var delivered = (await db.Set<StudioDeliveryRow>().Where(d => d.TenantId == tenant && d.CampaignId == campaign && d.Status == "delivered")
            .Select(d => new { d.Version, d.CustomerId }).ToListAsync(token).ConfigureAwait(false)).Select(d => (d.Version,d.CustomerId)).ToHashSet();
        string[] kinds = [JourneyCatalog.Get(spec.Journey).ConversionKind, "refund-confirmed", "booking-cancelled"];
        var converted = new HashSet<(int, CustomerId)>();
        foreach (var group in members.GroupBy(m => m.CustomerId).Chunk(512))
        {
            var ids = group.Select(m => m.Key.Value).ToArray();
            var facts = (await db.Set<StudioEventRow>().FromSqlInterpolated($"""
                SELECT * FROM marketing_journey_events WHERE tenant_id={tenant.Value} AND subject={spec.Subject}
                  AND customer_id=ANY({ids}) AND kind=ANY({kinds})
                """).AsNoTracking().ToListAsync(token).ConfigureAwait(false)).Select(ToEvent).ToLookup(e => e.CustomerId!.Value);
            foreach (var person in group)
            {
                var revisions = person.ToArray();
                var events = facts[person.Key.Value].ToArray();
                if (events.Length == 0) { continue; }
                for (int i = 0; i < revisions.Length; i++)
                {
                    var member = revisions[i];
                    var measurement = JourneyRules.Measure(spec.Journey, person.Key.Value, spec.Subject, events, member.AssignedAt,
                        now, i + 1 < revisions.Length ? revisions[i + 1].AssignedAt : null);
                    if (measurement.Conversions > 0) { converted.Add((member.Version, member.CustomerId)); }
                }
            }
        }
        // The denominator includes every assigned participant, even those skipped after assignment.
        return members.GroupBy(m => new { m.Version, m.Arm }).OrderBy(g => g.Key.Version).ThenBy(g => g.Key.Arm)
            .Select(g => new CampaignExperimentResult(g.Key.Version, g.Key.Arm, g.Count(),
                g.Count(m => delivered.Contains((m.Version, m.CustomerId))), g.Count(m => converted.Contains((m.Version, m.CustomerId))))).ToArray();
    }
}
