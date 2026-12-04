using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using OmniAI.Application.Marketing;
using OmniAI.Application.Marketing.Journeys;
using OmniAI.Domain;
using OmniAI.Domain.Customers;
using OmniAI.Domain.Tenants;
using OmniAI.Infrastructure.Persistence.Configurations;

namespace OmniAI.Infrastructure.Persistence.Repositories;

internal sealed partial class CampaignStudio(OmniAiDbContext db, TimeProvider clock, OmniAI.Application.Conversations.SupportActivity supportActivity) : ICampaignStudio
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string[] OpenStatuses = ["pending", "waiting", "temporary"];
    private static readonly string[] AcceptedStatuses = ["delivered", "unknown"];
    private static DomainValidationException Invalid(string message) => new(message) { Code = "marketing.studio.invalid" };
    private static DomainStateException Conflict(string message) => new(message) { Code = "marketing.studio.conflict" };
    private static DateTimeOffset PersistedTime(DateTimeOffset value) => new(value.UtcTicks - value.UtcTicks % 10, TimeSpan.Zero);

    private async Task<IDbContextTransaction> LockAsync(TenantId tenant, CancellationToken token)
    {
        var transaction = await db.Database.BeginTransactionAsync(token).ConfigureAwait(false);
        try
        {
            await StockWaitlistLock.BeforeBatchRunAsync(db, tenant, token).ConfigureAwait(false);
            return transaction;
        }
        catch
        {
            await transaction.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static CampaignSpec Spec(StudioCampaignRow row) => JsonSerializer.Deserialize<CampaignSpec>(row.Spec, Json)!;
    private static CampaignView View(StudioCampaignRow row) => new(row.Id, row.Version, row.Status, Spec(row), row.CreatedAt, row.UpdatedAt, row.ApprovedAt);
    internal static JourneyEvent ToEvent(StudioEventRow row) => new(row.EventId, row.CustomerId?.Value, row.Subject, row.Kind,
        row.OccurredAt, JsonSerializer.Deserialize<JourneyEventData>(row.Data, Json)!);
    internal static StudioEventRow EventRow(TenantId tenant, JourneyEvent input, Guid actor, DateTimeOffset now) => new()
    {
        TenantId = tenant, EventId = input.EventId, CustomerId = input.CustomerId is { } id ? CustomerId.From(id) : null,
        Kind = input.Kind, Subject = input.Subject, OccurredAt = PersistedTime(input.OccurredAt), RecordedAt = now,
        ActorId = actor, Data = JsonSerializer.Serialize(input.Data, Json),
    };

    private async Task<StudioCampaignRow> FindAsync(TenantId tenant, Guid id, CancellationToken token) =>
        await db.Set<StudioCampaignRow>().SingleOrDefaultAsync(c => c.TenantId == tenant && c.Id == id, token).ConfigureAwait(false)
        ?? throw new StudioResourceNotFoundException();

    private void Audit(TenantId tenant, StudioCampaignRow? campaign, Guid? actor, string action, DateTimeOffset now) =>
        db.Add(new StudioAuditRow { TenantId = tenant, Id = Guid.CreateVersion7(), CampaignId = campaign?.Id, Version = campaign?.Version ?? 0,
            ActorId = actor, Action = action, At = now });

    public async Task<StudioContact> CreateContactAsync(Guid tenant, string displayName, CancellationToken token)
    {
        var customer = Customer.Create(TenantId.From(tenant), CustomerDisplayName.Create(displayName), clock.GetUtcNow());
        db.Customers.Add(customer);
        await db.SaveChangesAsync(token).ConfigureAwait(false);
        return new(customer.Id.Value, customer.DisplayName?.Value);
    }

    public async Task<IReadOnlyList<StudioContact>> ContactsAsync(Guid tenant, string? search, CancellationToken token)
    {
        var key = search?.Trim() ?? "";
        if (key.Length > 128) { throw Invalid("The customer search is too long."); }
        return await db.Database.SqlQuery<StudioContact>($"""
            SELECT id AS "CustomerId", display_name AS "DisplayName" FROM customers
            WHERE tenant_id={tenant} AND merged_into_customer_id IS NULL
              AND ({key}='' OR strpos(lower(coalesce(display_name,'')),lower({key}))>0)
            ORDER BY created_at DESC, id LIMIT 100
            """).ToListAsync(token).ConfigureAwait(false);
    }

    public async Task<StudioExample> ExampleAsync(Guid tenantId, string journey, string reference, Guid actor, CancellationToken token)
    {
        var definition = JourneyCatalog.Get(journey);
        if (string.IsNullOrWhiteSpace(reference) || reference.Length > 64 || reference.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
        { throw Invalid("Use 1–64 letters, numbers, underscores or dashes for the example reference."); }
        var tenant = TenantId.From(tenantId);
        await using var tx = await LockAsync(tenant, token).ConfigureAwait(false);
        var saved = await db.Set<StudioExampleRow>().SingleOrDefaultAsync(s => s.TenantId == tenant && s.Reference == reference, token).ConfigureAwait(false);
        if (saved is not null)
        {
            if (saved.Journey != journey) { throw Conflict("This example reference belongs to a different journey."); }
            var existing = await db.Customers.AsNoTracking().SingleAsync(c => c.TenantId == tenant && c.Id == saved.CustomerId, token).ConfigureAwait(false);
            return new(saved.CustomerId.Value, existing.DisplayName?.Value ?? reference, saved.Subject, definition.Channel, journey);
        }
        var demoName = journey switch
        {
            "back-in-stock" => "سلمى · Salma",
            "abandoned-cart" => "كريم · Karim",
            "welcome-offer" => "نور · Nour",
            "seasonal-launch" => "رنا · Rana",
            "replenishment" => "ياسر · Yasser",
            "win-back" => "ليان · Layan",
            "booking-waitlist" => "آدم · Adam",
            "travel-quote" => "لينا · Lina",
            "booking-reminder" => "سامر · Samer",
            "instagram-comment" => "ريم · Reem",
            "messenger-ad" => "عمر · Omar",
            _ => "ميرا · Mira",
        };
        var name = $"{demoName} (Demo {reference[^Math.Min(4, reference.Length)..]})";
        var now = clock.GetUtcNow();
        var customer = Customer.Create(tenant, CustomerDisplayName.Create(name), now);
        var subject = "DEMO-" + reference;
        db.Add(customer);
        db.Add(new StudioExampleRow { TenantId = tenant, Journey = journey, Reference = reference, Subject = subject, CustomerId = customer.Id });
        foreach (var e in JourneyExamples.For(journey, customer.Id.Value, subject, now))
        {
            JourneyRules.ValidateEvent(e);
            db.Add(EventRow(tenant, e, actor, now));
        }
        await db.SaveChangesAsync(token).ConfigureAwait(false);
        await tx.CommitAsync(token).ConfigureAwait(false);
        return new(customer.Id.Value, name, subject, definition.Channel, journey);
    }

    public Task<bool> RecordEventAsync(Guid tenantId, JourneyEvent input, Guid actor, CancellationToken token) =>
        RecordEventCoreAsync(tenantId, input, actor, false, token);

    public Task<bool> RecordMerchantEventAsync(Guid tenantId, JourneyEvent input, CancellationToken token) =>
        RecordEventCoreAsync(tenantId, input, Guid.Empty, true, token);

    private async Task<bool> RecordEventCoreAsync(Guid tenantId, JourneyEvent input, Guid actor, bool merchant, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(input);
        JourneyRules.ValidateEvent(input);
        if (input.EventId.StartsWith("storefront:", StringComparison.OrdinalIgnoreCase)
            || input.Data.Source == StockAlertStore.StorefrontCampaignSource
            || (input.Kind is "consent-granted" or "subscribed" or "stock-requested" &&
                input.Data.Identity?.StartsWith("storefront-sim-", StringComparison.OrdinalIgnoreCase) == true))
        { throw Invalid("Storefront consent must come from the visitor's private waitlist session."); }
        if (merchant)
        {
            if (input.Kind is not ("inventory-updated" or "slot-availability" or "slot-closed" or "feed-unavailable"
                or "purchase-confirmed" or "refund-confirmed" or "cart-verified" or "checkout-started" or "cart-abandoned"
                or "coupon-redeemed" or "offer-published" or "offer-ended" or "booking-confirmed" or "booking-rescheduled"
                or "booking-cancelled" or "attendance-confirmed" or "quote-requested" or "quote-verified" or "quote-withdrawn"))
            { throw Invalid("This source can record commerce or reservation events only."); }
            input = input with { Data = input.Data with { Source = "merchant-feed" } };
        }
        else if (input.Data.Source == "merchant-feed" || input.Data.Revision.HasValue)
        { throw Invalid("Merchant feed revisions require the signed event source."); }
        if (input.EventId.StartsWith("inbox:", StringComparison.OrdinalIgnoreCase)) { throw Invalid("This event reference is reserved for inbox replies."); }
        var now = clock.GetUtcNow();
        if (input.OccurredAt > now.AddSeconds(5)) { throw Invalid("The event occurrence time must not be in the future."); }
        var tenant = TenantId.From(tenantId);
        await using var tx = await LockAsync(tenant, token).ConfigureAwait(false);
        var saved = await db.Set<StudioEventRow>().SingleOrDefaultAsync(r => r.TenantId == tenant && r.EventId == input.EventId, token).ConfigureAwait(false);
        if (saved is not null)
        {
            if (ToEvent(saved) != input with { OccurredAt = PersistedTime(input.OccurredAt) })
            { throw Conflict("The event reference was already used with different details."); }
            return false;
        }
        if (input.CustomerId is { } id && !await db.Customers.AnyAsync(c => c.TenantId == tenant && c.Id == CustomerId.From(id), token).ConfigureAwait(false))
        { throw new StudioResourceNotFoundException(); }
        if (input.CustomerId is { } visitor && (input.Kind is "stock-requested" or "subscribed"
            || input.Kind == "consent-granted" && input.Data.Purpose is "stock-alert" or "welcome-offer") &&
            await db.Set<StockWaitlistSessionRow>().AnyAsync(s => s.TenantId == tenant && s.CustomerId == CustomerId.From(visitor), token).ConfigureAwait(false))
        { throw Invalid("This visitor must select the storefront campaign purpose in their private session."); }
        if (merchant && input.Kind is ("inventory-updated" or "slot-availability" or "slot-closed" or "feed-unavailable"))
        {
            if (input.Data.Revision is null or < 1) { throw Invalid("Supply the increasing source revision for this resource."); }
            var stale = await db.Database.SqlQuery<bool>($"""
                SELECT EXISTS(SELECT 1 FROM marketing_journey_events WHERE tenant_id={tenantId} AND subject={input.Subject}
                  AND customer_id IS NULL AND kind IN ('inventory-updated','slot-availability','slot-closed','feed-unavailable')
                  AND data->>'source'='merchant-feed' AND ((data->>'revision')::bigint >= {input.Data.Revision.Value}
                    OR occurred_at > {PersistedTime(input.OccurredAt)})) AS "Value"
                """).SingleAsync(token).ConfigureAwait(false);
            if (stale) { throw Conflict("A newer or conflicting availability revision already exists."); }
        }
        db.Add(EventRow(tenant, input, actor, now));
        await db.SaveChangesAsync(token).ConfigureAwait(false);
        await tx.CommitAsync(token).ConfigureAwait(false);
        return true;
    }

    public async Task<IReadOnlyList<JourneyEvent>> EventsAsync(Guid tenantId, Guid? customerId, string? subject, CancellationToken token)
    {
        var tenant = TenantId.From(tenantId);
        var q = db.Set<StudioEventRow>().AsNoTracking().Where(e => e.TenantId == tenant);
        if (customerId is { } id) { q = q.Where(e => e.CustomerId == CustomerId.From(id)); }
        if (!string.IsNullOrEmpty(subject)) { q = q.Where(e => e.Subject == subject); }
        return (await q.OrderByDescending(e => e.OccurredAt).ThenBy(e => e.EventId).Take(100).ToListAsync(token).ConfigureAwait(false))
            .Select(ToEvent).ToArray();
    }

    public async Task<CampaignView> SaveAsync(Guid tenantId, Guid? campaign, int? version, CampaignSpec spec, Guid actor, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var definition = JourneyCatalog.Get(spec.Journey);
        if (string.IsNullOrWhiteSpace(spec.Name) || spec.Name.Length > 128 || string.IsNullOrWhiteSpace(spec.Subject) || spec.Subject.Length > 128
            || spec.Subject == "*" || string.IsNullOrWhiteSpace(spec.Message) || spec.Message.Length > 2000 || definition.Channel != spec.Channel
            || spec.DelayMinutes is < 0 or > 525600 || spec.BudgetMinor is < 0 or > 1_000_000_000
            || spec.UnitCostMinor is < 0 or > 1_000_000 || spec.FrequencyCap is < 1 or > 1000 || spec.ChannelCap is < 1 or > 1000
            || spec.QuietStart is < 0 or > 23 || spec.QuietEnd is < 0 or > 23 || spec.HoldoutPercent is < 0 or > 99
            || spec.Language is not ("en" or "ar") || string.IsNullOrWhiteSpace(spec.TemplateVersion) || spec.TemplateVersion.Length > 64
            || spec.Currency is null || spec.Currency.Length != 3 || !spec.Currency.All(char.IsAsciiLetterUpper))
        { throw Invalid("Check the campaign message, reference, channel, language, budget, schedule and limits."); }
        if (!ValidMessage(spec.Message) || (spec.VariantBMessage is { Length: > 0 } second
            && (!ValidMessage(second) || second.Trim() == spec.Message.Trim())))
        { throw Invalid("Use different message versions of up to 2000 characters and supported template variables."); }
        var requestId = spec.RequestId;
        if (requestId == Guid.Empty) { throw Invalid("Supply a valid campaign request ID."); }
        spec = spec with { RequestId = null, Name = spec.Name.Trim(), Subject = spec.Subject.Trim(), Message = spec.Message.Trim(),
            ScheduledAt = spec.ScheduledAt?.ToUniversalTime(), VariantBMessage = string.IsNullOrWhiteSpace(spec.VariantBMessage) ? null : spec.VariantBMessage.Trim() };
        var tenant = TenantId.From(tenantId);
        await using var tx = await LockAsync(tenant, token).ConfigureAwait(false);
        var now = clock.GetUtcNow();
        StudioCampaignRow row;
        if (campaign is { } id)
        {
            row = await FindAsync(tenant, id, token).ConfigureAwait(false);
            CheckVersion(row, version);
            var before = Spec(row);
            if ((before.Currency != spec.Currency || before.Journey != spec.Journey || before.Subject != spec.Subject || before.Channel != spec.Channel)
                && await db.Set<StudioDeliveryRow>().AnyAsync(r => r.TenantId == tenant && r.CampaignId == id, token).ConfigureAwait(false))
            { throw Conflict("An approved audience keeps its original journey, subject, channel and currency. Create a new campaign for a different audience."); }
            row.Version = checked(row.Version + 1);
            row.Status = "draft";
            row.ApprovedAt = null;
            row.NextRunAt = null;
            row.Name = spec.Name;
            row.Spec = JsonSerializer.Serialize(spec, Json);
            await db.Set<StudioDeliveryRow>().Where(r => r.TenantId == tenant && r.CampaignId == id && OpenStatuses.Contains(r.Status))
                .ExecuteUpdateAsync(set => set.SetProperty(r => r.Status, "superseded").SetProperty(r => r.Reason, "version_changed"), token).ConfigureAwait(false);
        }
        else
        {
            if (requestId.HasValue)
            {
                var existing = await db.Set<StudioCampaignRow>().SingleOrDefaultAsync(c => c.TenantId == tenant && c.Id == requestId.Value, token).ConfigureAwait(false);
                if (existing is not null)
                {
                    if (Spec(existing) != spec) { throw Conflict("The campaign request reference already exists with different details."); }
                    return View(existing);
                }
            }
            row = new() { TenantId = tenant, Id = requestId ?? Guid.CreateVersion7(), Version = 1, Status = "draft", Name = spec.Name,
                CreatedAt = now, Spec = JsonSerializer.Serialize(spec, Json) };
            db.Add(row);
        }
        row.UpdatedAt = now;
        Audit(tenant, row, actor, campaign.HasValue ? "edited" : "created", now);
        await db.SaveChangesAsync(token).ConfigureAwait(false);
        await tx.CommitAsync(token).ConfigureAwait(false);
        return View(row);
    }

    private static void CheckVersion(StudioCampaignRow row, int? version)
    {
        if (row.Version != version) { throw Conflict("The campaign changed. Reload the current version."); }
    }

    public async Task<IReadOnlyList<CampaignView>> ListAsync(Guid tenantId, CancellationToken token)
    {
        var tenant = TenantId.From(tenantId);
        return (await db.Set<StudioCampaignRow>().AsNoTracking().Where(c => c.TenantId == tenant)
            .OrderByDescending(c => c.UpdatedAt).ThenBy(c => c.Id).Take(100).ToListAsync(token).ConfigureAwait(false)).Select(View).ToArray();
    }
    public async Task<CampaignView?> GetAsync(Guid tenantId, Guid campaign, CancellationToken token)
    {
        var tenant = TenantId.From(tenantId);
        var row = await db.Set<StudioCampaignRow>().AsNoTracking().SingleOrDefaultAsync(c => c.TenantId == tenant && c.Id == campaign, token).ConfigureAwait(false);
        return row is null ? null : View(row);
    }
    public async Task<StudioSettings> SettingsAsync(Guid tenantId, CancellationToken token)
    {
        var tenant = TenantId.From(tenantId);
        var row = await db.Set<StudioSettingsRow>().AsNoTracking().SingleOrDefaultAsync(s => s.TenantId == tenant, token).ConfigureAwait(false);
        return SettingsView(row ?? new StudioSettingsRow());
    }
    private static StudioSettings SettingsView(StudioSettingsRow row) =>
        new(row.Stopped, row.FrequencyCap, row.ChannelCap, row.DailyBudgetMinor, row.Currency);

    public async Task<StudioSettings> StopAsync(Guid tenantId, StudioSettings settings, Guid actor, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.FrequencyCap is < 1 or > 1000 || settings.ChannelCap is < 1 or > 1000 || settings.DailyBudgetMinor is < 0 or > 1_000_000_000
            || settings.Currency is { } currency && (currency.Length != 3 || !currency.All(char.IsAsciiLetterUpper)))
        { throw Invalid("Check workspace frequency, daily budget and currency."); }
        var stopped = settings.Stopped;
        var tenant = TenantId.From(tenantId);
        await using var tx = await LockAsync(tenant, token).ConfigureAwait(false);
        var row = await db.Set<StudioSettingsRow>().SingleOrDefaultAsync(s => s.TenantId == tenant, token).ConfigureAwait(false);
        if (row is null) { row = new() { TenantId = tenant }; db.Add(row); }
        var prior = SettingsView(row);
        row.FrequencyCap = settings.FrequencyCap ?? row.FrequencyCap;
        row.ChannelCap = settings.ChannelCap ?? row.ChannelCap;
        row.DailyBudgetMinor = settings.ClearBudget ? null : settings.DailyBudgetMinor ?? row.DailyBudgetMinor;
        row.Currency = settings.Currency ?? row.Currency;
        if (SettingsView(row) != prior)
        { Audit(tenant, null, actor, "workspace_limits_changed", clock.GetUtcNow()); }
        if (row.Stopped != stopped)
        {
            row.Stopped = stopped;
            Audit(tenant, null, actor, stopped ? "workspace_stopped" : "workspace_resumed", clock.GetUtcNow());
        }
        await db.SaveChangesAsync(token).ConfigureAwait(false);
        await tx.CommitAsync(token).ConfigureAwait(false);
        return SettingsView(row);
    }
}
