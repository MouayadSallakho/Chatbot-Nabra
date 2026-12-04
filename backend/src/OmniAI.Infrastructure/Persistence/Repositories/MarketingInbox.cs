using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OmniAI.Application.Marketing;
using OmniAI.Application.Marketing.Journeys;
using OmniAI.Domain;
using OmniAI.Domain.Conversations;
using OmniAI.Domain.Customers;
using OmniAI.Domain.Tenants;
using OmniAI.Infrastructure.Persistence.Configurations;

namespace OmniAI.Infrastructure.Persistence.Repositories;

internal sealed class MarketingInbox(OmniAiDbContext db, TimeProvider clock) : IMarketingInbox
{
    private sealed record Origin(string Name, string Subject, string Channel, string? Identity, string? Message, string Journey);

    public async Task<PreferenceSummary?> PreferencesAsync(Guid tenantId, DeliveredRecipient recipient, CancellationToken token)
    {
        var origin = await FindOriginAsync(TenantId.From(tenantId), CustomerId.From(recipient.CustomerId), recipient.Source, recipient.Reference, token).ConfigureAwait(false);
        if (origin is null) { return null; }
        var choices = await db.Database.SqlQuery<string>($"""
            SELECT CASE WHEN data->>'purpose' <> '*' THEN 'request' WHEN data->>'channel' = '*' THEN 'all' ELSE 'channel' END AS "Value"
            FROM marketing_journey_events WHERE tenant_id={tenantId} AND customer_id={recipient.CustomerId}
              AND kind='consent-withdrawn' AND data->>'source'='customer-preference'
              AND data->>'reference'={recipient.Reference} AND data->>'relatedReference'={recipient.Source}
            ORDER BY occurred_at DESC,event_id DESC LIMIT 1
            """).ToListAsync(token).ConfigureAwait(false);
        return new(origin.Subject, origin.Channel, JourneyCatalog.Get(origin.Journey).Purpose, origin.Identity is not null, choices.SingleOrDefault());
    }

    public async Task<bool> WithdrawAsync(Guid tenantId, DeliveredRecipient recipient, string scope, Guid requestId, CancellationToken token)
    {
        var tenant = TenantId.From(tenantId);
        var customer = CustomerId.From(recipient.CustomerId);
        await using var tx = await db.Database.BeginTransactionAsync(token).ConfigureAwait(false);
        await StockWaitlistLock.BeforeBatchRunAsync(db, tenant, token).ConfigureAwait(false);
        var origin = await FindOriginAsync(tenant, customer, recipient.Source, recipient.Reference, token).ConfigureAwait(false);
        if (origin is null || scope is not ("request" or "channel" or "all") || (scope == "channel" && origin.Identity is null)) { return false; }
        var subject = scope == "request" ? origin.Subject : "*";
        var key = $"inbox:preference:{customer.Value:N}:{requestId:N}:{scope}";
        var allChannels = scope == "all" || origin.Identity is null;
        var data = new JourneyEventData { Purpose = scope == "request" ? JourneyCatalog.Get(origin.Journey).Purpose : "*",
            Channel = allChannels ? "*" : origin.Channel, Identity = allChannels ? null : origin.Identity,
            Source = "customer-preference", Reference = recipient.Reference, RelatedReference = recipient.Source };
        var existing = await db.Set<StudioEventRow>().SingleOrDefaultAsync(e => e.TenantId == tenant && e.EventId == key, token).ConfigureAwait(false);
        if (existing is not null && (existing.Subject != subject ||
            JsonSerializer.Deserialize<JourneyEventData>(existing.Data, JsonSerializerOptions.Web) != data)) { return false; }
        var now = clock.GetUtcNow();
        var effectiveAt = existing?.OccurredAt ?? now;
        if (existing is null) { Record(key, data); }
        if (scope == "all" && origin.Identity is not null)
        {
            var destinationReceipt = key + ":destination";
            if (!await db.Set<StudioEventRow>().AnyAsync(e => e.TenantId == tenant && e.EventId == destinationReceipt, token).ConfigureAwait(false))
            {
                Record(destinationReceipt, data with { Channel = origin.Channel, Identity = origin.Identity, Source = "customer-preference-destination" });
            }
        }
        await db.SaveChangesAsync(token).ConfigureAwait(false);
        await tx.CommitAsync(token).ConfigureAwait(false);
        return true;

        void Record(string eventId, JourneyEventData evidence) => db.Set<StudioEventRow>().Add(new StudioEventRow
        {
            TenantId = tenant, CustomerId = customer, EventId = eventId, Subject = subject, Kind = "consent-withdrawn",
            OccurredAt = effectiveAt, RecordedAt = now, ActorId = Guid.Empty, Data = JsonSerializer.Serialize(evidence, JsonSerializerOptions.Web),
        });
    }

    public async Task<MarketingReplyResult?> SimulateReplyAsync(Guid tenantId, Guid actorId, MarketingReplyRequest request, CancellationToken token)
    {
        var source = request.Source;
        var reference = request.Reference?.Trim();
        var eventId = request.EventId?.Trim();
        var text = request.Text?.Trim();
        if (source is not ("campaign" or "stock-batch") || string.IsNullOrEmpty(reference) || reference.Length > 128 ||
            string.IsNullOrEmpty(eventId) || eventId.Length > 100 || eventId.Any(char.IsControl) ||
            string.IsNullOrEmpty(text) || text.Length > 2000 || request.CustomerId == Guid.Empty)
        {
            throw new DomainValidationException("Supply a delivered alert, a reply reference and a message of up to 2000 characters.")
                { Code = "marketing.reply.invalid" };
        }
        if (source == "campaign")
        {
            if (!Guid.TryParse(reference, out var delivery)) { return null; }
            reference = delivery.ToString("D");
        }
        var tenant = TenantId.From(tenantId);
        var customer = CustomerId.From(request.CustomerId);
        await using var tx = await db.Database.BeginTransactionAsync(token).ConfigureAwait(false);
        await StockWaitlistLock.BeforeBatchRunAsync(db, tenant, token).ConfigureAwait(false);
        var now = clock.GetUtcNow();
        var replies = db.Set<MarketingInboxReply>().Where(r => r.TenantId == tenant);
        var previous = await replies.SingleOrDefaultAsync(r => r.EventId == eventId, token).ConfigureAwait(false);
        if (previous is not null)
        {
            var matches = previous.Source == source && previous.Reference == reference && previous.CustomerId == customer &&
                await db.Set<Message>().AnyAsync(m => m.Id == previous.MessageId && m.Text == text, token).ConfigureAwait(false);
            if (!matches)
            {
                throw new DomainStateException("This reply reference is already used for a different message.") { Code = "marketing.reply.conflict" };
            }
            return new MarketingReplyResult(previous.ConversationId.Value, previous.MessageId.Value, true);
        }
        var origin = await FindOriginAsync(tenant, customer, source, reference, token).ConfigureAwait(false);
        if (origin is null || !await db.Customers.AnyAsync(c => c.TenantId == tenant && c.Id == customer && c.MergedIntoCustomerId == null, token).ConfigureAwait(false))
        {
            return null;
        }

        var threadId = await replies.Where(r => r.Source == source && r.Reference == reference && r.CustomerId == customer)
            .Select(r => (ConversationId?)r.ConversationId).FirstOrDefaultAsync(token).ConfigureAwait(false);
        Conversation thread;
        if (threadId.HasValue)
        {
            thread = await db.Conversations.FromSqlInterpolated(
                $"SELECT c.*, c.xmin FROM conversations c WHERE tenant_id = {tenantId} AND id = {threadId.Value.Value} FOR UPDATE"
                ).SingleAsync(token).ConfigureAwait(false);
            if (thread.CustomerId != customer || thread.Channel != ChannelKind.WebChat) { return null; }
            if (thread.Status == ConversationStatus.Closed) { thread.Reopen(now); }
        }
        else
        {
            // Dedicated local web chat, with no public session or outbound channel binding.
            thread = Conversation.Start(tenant, customer, ChannelKind.WebChat, now);
            db.Conversations.Add(thread);
            await db.SaveChangesAsync(token).ConfigureAwait(false);
            var rule = await InboxRoutingStore.FirstMessageRoleAsync(db, thread, text, now, token).ConfigureAwait(false);
            if (rule is not null) { await InboxRoutingStore.AssignAsync(db, thread, rule, now, token).ConfigureAwait(false); }
            if (!string.IsNullOrWhiteSpace(origin.Message)) { thread.AddSystemMessage(origin.Message, now); }
        }
        var message = thread.AddTextMessage(MessageSender.Customer, text, now);
        db.Set<MarketingInboxReply>().Add(new MarketingInboxReply
        {
            TenantId = tenant, CustomerId = customer, Source = source, Reference = reference, Name = origin.Name,
            Subject = origin.Subject, ConversationId = thread.Id, MessageId = message.Id, EventId = eventId,
        });
        var data = new { channel = origin.Channel, origin.Identity, source = "local-inbox", reference = message.Id.Value.ToString(),
            relatedReference = reference, text };
        void Record(string kind, string key, string subject, object facts) => db.Set<StudioEventRow>().Add(new StudioEventRow
        {
            TenantId = tenant, CustomerId = customer, EventId = key, Subject = subject, Kind = kind, ActorId = actorId,
            OccurredAt = now, RecordedAt = now, Data = JsonSerializer.Serialize(facts, JsonSerializerOptions.Web),
        });
        Record("customer-replied", "inbox:reply:" + eventId, origin.Subject, data);
        bool stopAll = OmniAI.Application.Marketing.Journeys.JourneyRules.IsStopAll(text);
        if (stopAll || OmniAI.Application.Marketing.Journeys.JourneyRules.IsChannelStop(text))
        {
            var global = stopAll || origin.Identity is null;
            Record("consent-withdrawn", "inbox:stop:" + eventId, "*", new { channel = global ? "*" : origin.Channel,
                identity = global ? null : origin.Identity, purpose = "*", source = "local-inbox", reference = message.Id.Value.ToString() });
        }
        await db.SaveChangesAsync(token).ConfigureAwait(false);
        await tx.CommitAsync(token).ConfigureAwait(false);
        return new MarketingReplyResult(thread.Id.Value, message.Id.Value, false);
    }

    private async Task<Origin?> FindOriginAsync(TenantId tenant, CustomerId customer, string source, string reference, CancellationToken token)
    {
        if (source == "stock-batch")
        {
            return await (from r in db.Set<StockAlertBatchRecipient>() join b in db.Set<StockAlertBatch>()
                on new { r.TenantId, r.EventId } equals new { b.TenantId, b.EventId }
                where r.TenantId == tenant && r.CustomerId == customer && r.EventId == reference && r.Status == "simulated"
                select new Origin(b.EventId, b.Variant, "webchat", null, null, "back-in-stock")).SingleOrDefaultAsync(token).ConfigureAwait(false);
        }
        if (source != "campaign" || !Guid.TryParse(reference, out var deliveryId)) { return null; }
        return await (from d in db.Set<StudioDeliveryRow>() join c in db.Set<StudioCampaignRow>()
            on new { d.TenantId, Id = d.CampaignId } equals new { c.TenantId, c.Id }
            where d.TenantId == tenant && d.Id == deliveryId && d.CustomerId == customer && d.Status == "delivered"
            select new Origin(c.Name, d.Subject, d.Channel, d.Identity, d.Message, d.Journey)).SingleOrDefaultAsync(token).ConfigureAwait(false);
    }
}
