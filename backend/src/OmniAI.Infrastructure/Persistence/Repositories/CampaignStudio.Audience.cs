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
    private sealed record Candidate(CustomerId Customer, string? Name, DateTimeOffset At, JourneyDecision Decision, string? SourceReference);
    private sealed record SubjectCustomer(Guid Id, string? Name, bool Merged);
    private sealed record PriorStock(Guid Customer, DateTimeOffset At);
    private sealed record FrozenRecipient(CustomerId Customer, string Trigger, string Status, string Reason, string? Identity);

    private async Task<List<Candidate>> CandidatesAsync(TenantId tenant, CampaignSpec spec, IReadOnlyList<CustomerId>? only, DateTimeOffset now, CancellationToken token, bool lockHandling = false)
    {
        var definition = JourneyCatalog.Get(spec.Journey);
        var events = db.Set<StudioEventRow>().AsNoTracking().Where(e => e.TenantId == tenant);
        var shared = (await events.Where(e => e.CustomerId == null && (e.Subject == spec.Subject || e.Subject == "*"))
            .ToListAsync(token).ConfigureAwait(false)).Select(ToEvent).ToArray();
        List<CustomerId> ids;
        if (only is not null) { ids = only.Distinct().ToList(); }
        else
        {
            ids = await events.Where(e => e.CustomerId != null && e.Subject == spec.Subject && e.Kind == definition.Trigger)
                .Select(e => e.CustomerId!.Value).Distinct().ToListAsync(token).ConfigureAwait(false);
        }

        Dictionary<Guid, DateTimeOffset> legacy = [];
        if (spec.Journey == "back-in-stock")
        {
            var sku = spec.Subject.ToUpperInvariant();
            legacy = await db.Database.SqlQuery<PriorStock>($"""
                SELECT customer_id AS "Customer",max(occurred_at) AS "At" FROM marketing_stock_alert_events
                WHERE tenant_id={tenant.Value} AND variant_key={sku} AND action='simulated' GROUP BY customer_id
                """).ToDictionaryAsync(x => x.Customer, x => x.At, token).ConfigureAwait(false);
        }
        var result = new List<Candidate>(ids.Count);
        var quietEnds = new Dictionary<string, DateTimeOffset?>(StringComparer.Ordinal);
        foreach (var chunk in ids.Chunk(512))
        {
            var plain = chunk.Select(i => i.Value).ToArray();
            var people = await db.Database.SqlQuery<SubjectCustomer>($"""
                SELECT id AS "Id",display_name AS "Name",merged_into_customer_id IS NOT NULL AS "Merged"
                FROM customers WHERE tenant_id={tenant.Value} AND id=ANY({plain})
                """).ToDictionaryAsync(c => c.Id, token).ConfigureAwait(false);
            if (lockHandling)
            {
                // A concurrent return/takeover must commit either before this eligibility read or after the simulated acceptance.
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    SELECT id FROM conversations c WHERE c.tenant_id={tenant.Value} AND c.customer_id=ANY({plain})
                      AND (lower(c.channel)={spec.Channel} OR EXISTS(SELECT 1 FROM marketing_inbox_replies link
                        WHERE link.tenant_id=c.tenant_id AND link.customer_id=c.customer_id AND link.conversation_id=c.id AND link.subject={spec.Subject}))
                    ORDER BY c.id FOR SHARE
                    """, token).ConfigureAwait(false);
            }
            var staffOwned = (await db.Database.SqlQuery<Guid>($"""
                SELECT DISTINCT c.customer_id AS "Value" FROM conversations c
                WHERE c.tenant_id={tenant.Value} AND c.customer_id=ANY({plain}) AND c.status='Open' AND c.handling='Human'
                  AND (lower(c.channel)={spec.Channel} OR EXISTS(SELECT 1 FROM marketing_inbox_replies link
                    WHERE link.tenant_id=c.tenant_id AND link.customer_id=c.customer_id AND link.conversation_id=c.id AND link.subject={spec.Subject}))
                """).ToListAsync(token).ConfigureAwait(false)).ToHashSet();
            var personal = (await db.Set<StudioEventRow>().FromSqlInterpolated($"""
                SELECT * FROM marketing_journey_events WHERE tenant_id={tenant.Value} AND customer_id=ANY({plain})
                  AND (subject={spec.Subject} OR subject='*' OR kind='customer-replied')
                """).AsNoTracking().ToListAsync(token).ConfigureAwait(false)).Select(ToEvent).ToLookup(e => e.CustomerId!.Value);
            foreach (var id in chunk)
            {
                if (!people.TryGetValue(id.Value, out var person)) { continue; }
                var individual = personal[id.Value].ToArray();
                var decision = JourneyRules.Evaluate(spec.Journey, id.Value, spec.Subject, spec.Channel,
                    [.. shared, .. individual], now, spec.DelayMinutes);
                var trigger = individual.FirstOrDefault(e => e.EventId == decision.TriggerEventId);
                if (person.Merged) { decision = decision with { Status = "excluded", Reason = "customer_merged" }; }
                else if (staffOwned.Contains(id.Value)) { decision = decision with { Status = "excluded", Reason = "human_takeover" }; }
                else if (legacy.TryGetValue(id.Value, out var previously) && (trigger?.OccurredAt <= previously || decision.ConsentAt <= previously))
                { decision = decision with { Status = "excluded", Reason = "already_simulated" }; }
                else if (decision.Status == "eligible")
                {
                    if (spec.Channel == "whatsapp")
                    {
                        var template = shared.Where(e => e.Kind == "template-approved" && e.Subject == spec.Subject
                            && e.Data.Channel == spec.Channel && e.Data.Language == spec.Language && e.OccurredAt <= now)
                            .OrderByDescending(e => e.OccurredAt).ThenByDescending(e => e.EventId, StringComparer.Ordinal).FirstOrDefault();
                        if (!spec.TemplateApproved || template?.Data.Reference != spec.TemplateVersion)
                        { decision = decision with { Status = "waiting", Reason = "template_version_changed" }; }
                    }
                    if (decision.Status == "eligible" && decision.Language is { } lang && !string.Equals(lang, spec.Language, StringComparison.OrdinalIgnoreCase))
                    { decision = decision with { Status = "waiting", Reason = "language_mismatch" }; }
                    if (decision.Status == "eligible" && spec.ScheduledAt > now)
                    { decision = decision with { Status = "waiting", Reason = "scheduled", DueAt = spec.ScheduledAt }; }
                    if (decision.Status == "eligible" && spec.QuietStart != spec.QuietEnd)
                    { decision = Quiet(decision, spec, now, quietEnds); }
                }
                result.Add(new(id, person.Name, trigger?.OccurredAt ?? now, decision, BusinessKey(spec, id, trigger?.Data.Reference)));
            }
        }
        await ApplyDestinationWithdrawalsAsync(tenant, spec, result, now, token).ConfigureAwait(false);
        return result.OrderBy(x => x.At).ThenBy(x => x.Customer.Value).ToList();
    }

    private static string? BusinessKey(CampaignSpec spec, CustomerId customer, string? reference)
    {
        if (reference is null) { return null; }
        if (spec.Channel is "instagram" or "messenger") { return "inbound:" + reference; }
        // Length-prefix the two user-supplied values so delimiters in an SKU or order number cannot alias another receipt.
        var value = $"{spec.Journey}/{customer.Value:D}/{spec.Subject.Length}:{spec.Subject}{reference.Length}:{reference}";
        return "event:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }

    private static JourneyDecision Quiet(JourneyDecision decision, CampaignSpec spec, DateTimeOffset now, Dictionary<string, DateTimeOffset?> quietEnds)
    {
        if (string.IsNullOrEmpty(decision.TimeZone) || !TimeZoneInfo.TryFindSystemTimeZoneById(decision.TimeZone, out var zone))
        { return decision with { Status = "waiting", Reason = "timezone_unknown" }; }
        bool IsQuiet(int hour) => spec.QuietStart < spec.QuietEnd
            ? hour >= spec.QuietStart && hour < spec.QuietEnd : hour >= spec.QuietStart || hour < spec.QuietEnd;
        if (!quietEnds.TryGetValue(zone.Id, out var end))
        {
            if (IsQuiet(TimeZoneInfo.ConvertTime(now, zone).Hour))
            {
                var cursor = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMinute)).AddMinutes(1);
                while (IsQuiet(TimeZoneInfo.ConvertTime(cursor, zone).Hour)) { cursor = cursor.AddMinutes(1); }
                end = cursor;
            }
            quietEnds[zone.Id] = end;
        }
        return end.HasValue ? decision with { Status = "waiting", Reason = "quiet_hours", DueAt = end } : decision;
    }

    private static bool InControl(TenantId tenant, CampaignSpec spec, CustomerId customer)
    {
        if (spec.HoldoutPercent == 0) { return false; }
        var key = Encoding.UTF8.GetBytes($"{tenant.Value:D}/{spec.Journey}/{spec.Subject}/{customer.Value:D}");
        return System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(SHA256.HashData(key)) % 100 < spec.HoldoutPercent;
    }

    public async Task<CampaignPreview> PreviewAsync(Guid tenantId, Guid campaign, int offset, CancellationToken token)
    {
        if (offset < 0) { throw Invalid("Use a nonnegative page offset."); }
        var tenant = TenantId.From(tenantId);
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, token).ConfigureAwait(false);
        var row = await FindAsync(tenant, campaign, token).ConfigureAwait(false);
        var spec = Spec(row);
        var now = clock.GetUtcNow();
        var snapshot = row.Status == "draft" ? null : await db.Set<StudioDeliveryRow>()
            .Where(d => d.TenantId == tenant && d.CampaignId == campaign && d.Version == row.Version)
            .Select(d => new FrozenRecipient(d.CustomerId, d.TriggerEventId, d.Status, d.Reason, d.Identity)).ToListAsync(token).ConfigureAwait(false);
        var candidates = await CandidatesAsync(tenant, spec, snapshot?.Select(x => x.Customer).ToArray(), now, token).ConfigureAwait(false);
        var lockedRows = snapshot?.ToLookup(x => x.Customer);
        var counters = await RuntimeLimitsAsync(tenant, row, spec, now, candidates, token).ConfigureAwait(false);
        var tally = new List<CampaignAudienceRow>(candidates.Count);
        foreach (var candidate in candidates)
        {
            var decision = RuntimeDecision(tenant, spec, candidate, counters);
            var prior = lockedRows?[candidate.Customer].FirstOrDefault(d => d.Trigger == candidate.Decision.TriggerEventId);
            if (prior?.Status == "skipped") { decision = decision with { Status = "excluded", Reason = prior.Reason }; }
            else if (decision.Status == "eligible" && prior?.Identity is { } frozenIdentity && frozenIdentity != decision.Identity)
            { decision = decision with { Status = "excluded", Reason = "identity_changed" }; }
            else if (snapshot != null && prior is null) { decision = decision with { Status = "excluded", Reason = "trigger_changed" }; }
            CountCandidate(counters, spec, candidate, decision);
            tally.Add(new(candidate.Customer.Value, candidate.Name, decision.Status, decision.Reason, decision.DueAt, decision.TriggerEventId));
        }
        await tx.CommitAsync(token).ConfigureAwait(false);
        return new(tally.Count, tally.Count(r => r.Status == "eligible"), tally.Count(r => r.Status == "waiting"),
            tally.Count(r => r.Status == "excluded"), tally.Count(r => r.Status == "control"), tally.Skip(offset).Take(100).ToArray());
    }

    private static void CountCandidate(Limits counters, CampaignSpec spec, Candidate candidate, JourneyDecision decision)
    {
        if (decision.Status is not ("eligible" or "control")) { return; }
        if (decision.Status == "eligible") { counters.Reserve(candidate.Customer, decision.ResourceKey, spec, decision.Identity); }
        if (Destination(spec.Channel, decision.Identity) is { } address) { counters.Claim(address, candidate.Customer); }
        if (candidate.SourceReference is { } source) { counters.Sources.Add(source); }
    }

    public async Task<CampaignView> TransitionAsync(Guid tenantId, Guid campaign, int version, string action, Guid actor, CancellationToken token)
    {
        var tenant = TenantId.From(tenantId);
        await using var tx = await LockAsync(tenant, token).ConfigureAwait(false);
        var row = await FindAsync(tenant, campaign, token).ConfigureAwait(false);
        CheckVersion(row, version);
        var now = clock.GetUtcNow();
        var spec = Spec(row);
        if (action == "approve" && row.Status == "draft")
        {
            var eligible = await CandidatesAsync(tenant, spec, null, now, token).ConfigureAwait(false);
            var experimentLimits = spec.HoldoutPercent > 0 || spec.VariantBMessage is not null
                ? await RuntimeLimitsAsync(tenant, row, spec, now, eligible, token).ConfigureAwait(false) : null;
            var prior = await db.Set<StudioDeliveryRow>().Where(e => e.TenantId == tenant && e.CampaignId == campaign)
                .ToDictionaryAsync(e => (e.CustomerId, e.TriggerEventId), token).ConfigureAwait(false);
            foreach (var c in eligible.Where(x => x.Decision.TriggerEventId is not null))
            {
                var trigger = c.Decision.TriggerEventId!;
                var state = c.Decision.Status == "excluded" ? "skipped" : "pending";
                var reason = c.Decision.Status == "excluded" ? c.Decision.Reason : "approved";
                if (prior.TryGetValue((c.Customer, trigger), out var old))
                {
                    if (old.Status != "superseded") { continue; }
                    old.Status = state; old.Reason = reason; old.Version = version; old.UpdatedAt = now;
                    old.NextAttemptAt = null;
                    old.Identity = c.Decision.Identity;
                }
                else
                {
                    db.Add(new StudioDeliveryRow { Id = Guid.CreateVersion7(), TenantId = tenant, CampaignId = campaign,
                        Version = version, CustomerId = c.Customer, Journey = spec.Journey, Subject = spec.Subject, Channel = spec.Channel,
                        TriggerEventId = trigger, Identity = c.Decision.Identity, Status = state, Reason = reason, Currency = spec.Currency, RequestedAt = c.At, CreatedAt = now, UpdatedAt = now });
                }
                if (state != "skipped" && experimentLimits is not null)
                {
                    // A planned send time does not create a second participant at the same proven destination.
                    var enrollment = c.Decision.Reason is "scheduled" or "quiet_hours"
                        ? c with { Decision = c.Decision with { Status = "eligible" } } : c;
                    var admission = RuntimeDecision(tenant, spec, enrollment, experimentLimits);
                    if (admission.Status == "excluded") { continue; }
                    CountCandidate(experimentLimits, spec, enrollment, admission);
                    db.Add(new StudioExperimentMember { TenantId = tenant, CampaignId = campaign, Version = version, CustomerId = c.Customer,
                        AssignedAt = now, Arm = ExperimentArm(tenant, spec, c.Customer) });
                }
            }
            row.ApprovedAt = now;
            row.Status = "approved";
            row.NextRunAt = spec.ScheduledAt;
        }
        else if (action == "pause" && row.Status == "approved")
        {
            row.Status = "paused"; row.NextRunAt = null;
        }
        else if (action == "resume" && row.Status == "paused")
        {
            row.Status = "approved"; row.NextRunAt = spec.ScheduledAt;
        }
        else if ((action == "approve" && row.Status == "approved") || (action == "resume" && row.Status == "approved")
            || (action == "pause" && row.Status == "paused")) { return View(row); }
        else { throw Conflict("This action is unavailable for the current campaign status."); }
        row.UpdatedAt = now;
        Audit(tenant, row, actor, action, now);
        await db.SaveChangesAsync(token).ConfigureAwait(false);
        await tx.CommitAsync(token).ConfigureAwait(false);
        return View(row);
    }
}
