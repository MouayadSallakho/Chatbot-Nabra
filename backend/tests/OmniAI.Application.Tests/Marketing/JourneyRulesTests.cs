using OmniAI.Application.Marketing.Journeys;
using OmniAI.Domain;

namespace OmniAI.Application.Tests.Marketing;

public sealed class JourneyRulesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Customer = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private const string Subject = "demo-38";

    public static IEnumerable<object[]> Scenarios() => JourneyCatalog.All.Select(x => new object[] { x.Key });

    [Fact]
    public void The_latest_verified_stock_revision_wins_even_with_an_equal_source_timestamp()
    {
        var sample = JourneyExamples.For("back-in-stock", Customer, Subject, Now);
        var previous = sample.Single(e => e.Kind == "inventory-updated");
        var closed = previous with { EventId = "z-outage", Kind = "feed-unavailable", Data = new() { Revision = 14 } };
        var reopened = previous with { EventId = "a-recovered", Data = previous.Data with { Quantity = 1, Revision = 15 } };
        var result = Decide("back-in-stock", [.. sample, reopened, closed]);
        Assert.Equal("eligible", result.Status);
        Assert.Equal(1, result.Capacity);
    }

    [Theory]
    [MemberData(nameof(Scenarios))]
    public void Every_recipe_has_a_valid_due_example_and_reordering_or_duplicate_receipts_do_not_change_it(string key)
    {
        var recipe = JourneyCatalog.Get(key);
        var sample = JourneyExamples.For(key, Customer, Subject, Now);
        Assert.All(sample, JourneyRules.ValidateEvent);
        var decision = Decide(key, sample);
        Assert.Equal("eligible", decision.Status);
        Assert.True(decision.DueAt <= Now);
        Assert.Equal("ar", decision.Language);
        Assert.Equal("UTC", decision.TimeZone);
        Assert.Equal("demo-" + Customer.ToString("N"), decision.Identity);
        Assert.Equal(decision, Decide(key, sample.Reverse().Concat(sample)));
        Assert.Equal("trigger_missing", Decide(key, sample.Where(e => e.Kind != recipe.Trigger)).Reason);
        Assert.Equal("channel_ineligible", JourneyRules.Evaluate(key, Customer, Subject, "other", sample, Now).Reason);
    }

    [Theory]
    [InlineData("back-in-stock", "purchase-confirmed", "already_purchased")]
    [InlineData("abandoned-cart", "purchase-confirmed", "already_purchased")]
    [InlineData("welcome-offer", "coupon-redeemed", "coupon_redeemed")]
    [InlineData("seasonal-launch", "interest-removed", "interest_removed")]
    [InlineData("replenishment", "refund-confirmed", "order_refunded")]
    [InlineData("win-back", "customer-replied", "customer_replied")]
    [InlineData("booking-waitlist", "booking-confirmed", "already_booked")]
    [InlineData("travel-quote", "quote-withdrawn", "quote_withdrawn")]
    [InlineData("booking-reminder", "booking-rescheduled", "booking_changed")]
    [InlineData("instagram-comment", "comment-deleted", "comment_unavailable")]
    [InlineData("messenger-ad", "human-takeover", "human_takeover")]
    [InlineData("support-feedback", "ticket-reopened", "ticket_reopened")]
    public void Every_recipe_rechecks_its_own_stopping_event_before_execution(string key, string kind, string reason)
    {
        var definition = JourneyCatalog.Get(key);
        var sample = JourneyExamples.For(key, Customer, Subject, Now);
        var trigger = sample.Single(x => x.Kind == definition.Trigger);
        var stop = new JourneyEvent("new-event", Customer, Subject, kind, Now,
            new() { Reference = "new-source", RelatedReference = trigger.Data.Reference, Channel = definition.Channel, Identity = trigger.Data.Identity });
        JourneyRules.ValidateEvent(stop);
        Assert.Equal(reason, Decide(key, sample.Append(stop)).Reason);
        Assert.Equal("eligible", Decide(key, sample.Append(stop with { CustomerId = Guid.NewGuid() })).Status);
        Assert.Equal("eligible", Decide(key, sample.Append(stop with { OccurredAt = Now.AddHours(1) })).Status);
    }

    [Fact]
    public void Latest_stock_and_slot_snapshots_enforce_capacity_and_expiry()
    {
        foreach (var (key, kind, capacity, reason) in new[] {
            ("back-in-stock", "inventory-updated", 2, "out_of_stock"), ("booking-waitlist", "slot-availability", 1, "slot_unavailable") })
        {
            var sample = JourneyExamples.For(key, Customer, Subject, Now);
            var stock = sample.Single(x => x.Kind == kind);
            var decision = Decide(key, sample);
            Assert.Equal(capacity, decision.Capacity);
            Assert.NotNull(decision.ResourceKey);
            Assert.Equal(stock.Data.ExpiresAt, decision.ResourceExpiresAt);
            var empty = stock with { EventId = "empty", OccurredAt = Now, Data = stock.Data with { Quantity = 0 } };
            Assert.Equal(reason, Decide(key, sample.Append(empty)).Reason);
            var outage = new JourneyEvent("offline", null, Subject, "feed-unavailable", Now, new());
            Assert.Equal("availability_unverified", Decide(key, sample.Append(outage)).Reason);
            Assert.Equal("availability_unverified", Decide(key, sample, stock.Data.ExpiresAt!.Value).Reason);
        }
    }

    [Theory]
    [InlineData("abandoned-cart", "cart-verified")]
    [InlineData("travel-quote", "quote-verified")]
    public void Checkout_and_quote_followups_check_current_price_capacity_and_reference(string key, string kind)
    {
        var sample = JourneyExamples.For(key, Customer, Subject, Now);
        var check = sample.Single(x => x.Kind == kind);
        var price = check with { OccurredAt = Now, EventId = "price", Data = check.Data with { Amount = 101m } };
        Assert.Equal("price_changed", Decide(key, sample.Append(price)).Reason);
        Assert.Equal("eligible", Decide(key, sample.Append(price with { Data = price.Data with { Reference = "other" } })).Status);
        Assert.Equal("waiting", Decide(key, sample.Where(x => x != check)).Status);
    }

    [Fact]
    public void Later_order_resets_replenishment_and_replayed_order_does_not_reset_the_clock()
    {
        const string key = "replenishment";
        var sample = JourneyExamples.For(key, Customer, Subject, Now);
        var original = sample.Single(x => x.Kind == "purchase-confirmed");
        var replay = original with { EventId = "repeated-receipt", OccurredAt = Now };
        Assert.Equal(Decide(key, sample), Decide(key, sample.Append(replay)));
        var next = replay with { EventId = "next", Data = replay.Data with { Reference = "order-2" } };
        var delay = Decide(key, sample.Append(next));
        Assert.Equal("not_due", delay.Reason);
        Assert.Equal(Now.AddDays(30), delay.DueAt);
    }

    [Fact]
    public void Scoped_proof_is_required_and_an_explicit_new_grant_can_follow_a_global_stop()
    {
        const string key = "back-in-stock";
        var sample = JourneyExamples.For(key, Customer, Subject, Now);
        var consent = sample.Single(x => x.Kind == "consent-granted");
        var facts = sample.Where(x => x != consent);
        Assert.Equal("consent_required", Decide(key, facts).Reason);
        Assert.Equal("consent_required", Decide(key, facts.Append(consent with { Data = consent.Data with { Purpose = "product-news" } })).Reason);
        Assert.Equal("consent_required", Decide(key, facts.Append(consent with { Data = consent.Data with { Identity = "another-person" } })).Reason);
        var stop = new JourneyEvent("off", Customer, "*", "consent-withdrawn", Now.AddSeconds(-1),
            new() { Channel = "*", Purpose = "*", Source = "staff" });
        JourneyRules.ValidateEvent(stop);
        Assert.Equal("withdrawn", Decide(key, sample.Append(stop)).Reason);
        var again = consent with { EventId = "on", OccurredAt = stop.OccurredAt };
        Assert.Equal("withdrawn", Decide(key, sample.Append(stop).Append(again)).Reason);
        Assert.Equal("eligible", Decide(key, sample.Append(stop).Append(again with { OccurredAt = Now })).Status);
        Assert.Throws<DomainValidationException>(() => JourneyRules.ValidateEvent(consent with { Data = consent.Data with { Evidence = null } }));
        Assert.Throws<DomainValidationException>(() => JourneyRules.ValidateEvent(consent with { Data = consent.Data with { Source = "import" } }));
    }

    [Theory]
    [InlineData("STOP", "whatsapp", true)]
    [InlineData("إلغاء", "whatsapp", true)]
    [InlineData("Stop All", "instagram", true)]
    [InlineData("أوقف كل العروض", "instagram", true)]
    [InlineData("STOP", "instagram", false)]
    [InlineData("هل يمكن إلغاء طلب الشراء؟", "whatsapp", false)]
    public void Explicit_stop_messages_work_from_another_subject_without_suppressing_an_ordinary_question(string text, string channel, bool stops)
    {
        var sample = JourneyExamples.For("back-in-stock", Customer, Subject, Now);
        var reply = new JourneyEvent("message", Customer, "another-thread", "customer-replied", Now,
            new() { Channel = channel, Identity = "demo-" + Customer.ToString("N"), Reference = "message-124", Text = text });
        Assert.Equal(stops ? "withdrawn" : "eligible", Decide("back-in-stock", sample.Append(reply)).Reason);
    }

    [Theory]
    [InlineData("instagram-comment", 168)]
    [InlineData("messenger-ad", 24)]
    public void Inbound_replies_require_control_and_the_original_source_time_even_if_the_message_is_replayed(string key, int hours)
    {
        var sample = JourneyExamples.For(key, Customer, Subject, Now);
        var source = sample.Single(x => x.Kind == JourneyCatalog.Get(key).Trigger);
        Assert.Equal("control_unconfirmed", Decide(key, sample.Where(x => x.Kind != "control-granted")).Reason);
        var expiry = source.OccurredAt.AddHours(hours);
        Assert.Equal("eligible", Decide(key, sample, expiry.AddSeconds(-1)).Status);
        Assert.Equal("channel_window_closed", Decide(key, sample.Append(source with { EventId = "redelivered", OccurredAt = expiry.AddSeconds(-1) }), expiry).Reason);
    }

    [Fact]
    public void Instagram_live_reply_stops_at_live_end_and_read_only_activity_does_not_extend_any_window()
    {
        var sample = JourneyExamples.For("instagram-comment", Customer, Subject, Now);
        var comment = sample.Single(x => x.Kind == "instagram-commented");
        var live = comment with { Data = comment.Data with { Source = "live-comment", ExpiresAt = Now.AddMinutes(10) } };
        var end = new JourneyEvent("end", null, Subject, "live-ended", Now, new());
        var facts = sample.Where(x => x != comment).Append(live);
        Assert.Equal("eligible", Decide("instagram-comment", facts).Reason);
        Assert.Equal("comment_unavailable", Decide("instagram-comment", facts.Append(end)).Reason);
    }

    [Fact]
    public void Template_language_and_category_are_checked_again_after_a_utility_booking_is_changed()
    {
        const string key = "booking-reminder";
        var sample = JourneyExamples.For(key, Customer, Subject, Now);
        var template = sample.Single(x => x.Kind == "template-approved");
        var wrong = template with { OccurredAt = Now, EventId = "changed", Data = template.Data with { Purpose = "marketing" } };
        Assert.Equal("template_unavailable", Decide(key, sample.Append(wrong)).Reason);
        Assert.Equal("eligible", Decide(key, sample.Append(wrong with { Data = wrong.Data with { Language = "en" } })).Status);
        Assert.Equal("template_unavailable", Decide(key, sample.Append(wrong with { Kind = "template-rejected" })).Reason);
    }

    [Fact]
    public void Conversion_receipts_are_unique_and_later_refunds_belong_to_the_original_exposure_in_the_same_currency()
    {
        static JourneyEvent Order(string id, string kind, DateTimeOffset at, string reference, decimal value, string? related = null, string currency = "USD") =>
            new(id, Customer, Subject, kind, at, new() { Reference = reference, RelatedReference = related, Amount = value, Currency = currency });
        var events = new[] {
            Order("1", "purchase-confirmed", Now, "order-1", 100), Order("2", "purchase-confirmed", Now.AddSeconds(1), "order-1", 100),
            Order("3", "purchase-confirmed", Now, "order-eur", 55, currency:"EUR"),
            Order("4", "purchase-confirmed", Now.AddHours(2), "later-order", 1000),
            Order("5", "refund-confirmed", Now.AddDays(1), "ret-1", 40, "order-1"),
            Order("6", "refund-confirmed", Now.AddDays(1), "ret-1", 40, "order-1"),
            Order("7", "refund-confirmed", Now.AddDays(1), "ret-eur", 55, "order-eur", "EUR"),
        };
        var metrics = JourneyRules.Measure("abandoned-cart", Customer, Subject, events, Now, Now.AddDays(2), Now.AddHours(1));
        Assert.Equal(1, metrics.Conversions);
        Assert.Equal(100m, metrics.GrossRevenue["USD"]);
        Assert.Equal(40m, metrics.Refunds["USD"]);
        Assert.Equal(60m, metrics.NetRevenue["USD"]);
        Assert.Equal(0m, metrics.NetRevenue["EUR"]);
    }

    [Fact]
    public void A_late_order_is_outside_the_declared_window_while_its_predecessors_refund_stays_attributed()
    {
        var order = new JourneyEvent("first", Customer, Subject, "purchase-confirmed", Now,
            new() { Reference = "order-1", Amount = 40, Currency = "USD" });
        var late = order with { EventId = "second", OccurredAt = Now.AddDays(7), Data = order.Data with { Reference = "order-2" } };
        var refund = order with { EventId = "refund", Kind = "refund-confirmed", OccurredAt = Now.AddDays(14),
            Data = order.Data with { Reference = "reversal", RelatedReference = "order-1", Amount = 10 } };
        var result = JourneyRules.Measure("abandoned-cart", Customer, Subject, [order, late, refund], Now, Now.AddDays(20));
        Assert.Equal(1, result.Conversions);
        Assert.Equal(30, result.NetRevenue["USD"]);
    }

    [Theory]
    [InlineData("abandoned-cart", "cart_unverified")]
    [InlineData("travel-quote", "quote_unverified")]
    public void Missing_original_price_prevents_a_follow_up_even_if_the_current_price_is_known(string key, string reason)
    {
        var sample = JourneyExamples.For(key, Customer, Subject, Now);
        var trigger = sample.Single(e => e.Kind == JourneyCatalog.Get(key).Trigger);
        var missing = trigger with { Data = trigger.Data with { Amount = null, Currency = null } };
        Assert.Equal(reason, Decide(key, sample.Where(e => e != trigger).Append(missing)).Reason);
    }

    [Fact]
    public void Changed_inbound_identity_needs_both_a_new_qualifying_message_and_fresh_control()
    {
        const string key = "messenger-ad";
        var sample = JourneyExamples.For(key, Customer, Subject, Now);
        var inbound = sample.Single(e => e.Kind == "ad-enquiry-received");
        var oldControl = sample.Single(e => e.Kind == "control-granted");
        var change = oldControl with { EventId = "change", Kind = "identity-changed", OccurredAt = Now };
        var fresh = inbound with { EventId = "fresh", OccurredAt = Now.AddMinutes(1), Data = inbound.Data with { Reference = "new-message" } };
        var grant = oldControl with { EventId = "new-control", OccurredAt = Now.AddMinutes(2) };
        var history = sample.Append(change);
        Assert.Equal("identity_changed", Decide(key, history).Reason);
        Assert.Equal("control_unconfirmed", Decide(key, history.Append(fresh), fresh.OccurredAt).Reason);
        Assert.Equal("eligible", Decide(key, history.Append(fresh).Append(grant), grant.OccurredAt).Reason);
    }

    [Fact]
    public void Reconfirmed_booking_moves_its_reminder_to_the_new_appointment_and_replays_cannot_move_it_back()
    {
        const string key = "booking-reminder";
        var sample = JourneyExamples.For(key, Customer, Subject, Now);
        var old = sample.Single(e => e.Kind == "booking-confirmed");
        var revised = old with { EventId = "revision", OccurredAt = Now, Data = old.Data with { ExpiresAt = Now.AddDays(3) } };
        var change = revised with { Kind = "booking-rescheduled", EventId = "change" };
        var oldReplay = old with { EventId = "repeat", OccurredAt = Now.AddMinutes(2) };
        var history = sample.Append(change).Append(revised).Append(oldReplay);
        Assert.Equal("booking_changed", Decide(key, sample.Append(change)).Reason);
        var current = Decide(key, history, Now.AddMinutes(10));
        Assert.Equal("not_due", current.Reason);
        Assert.Equal(Now.AddDays(2), current.DueAt);
        Assert.Equal("revision", current.TriggerEventId);
        Assert.Equal("eligible", Decide(key, history, Now.AddDays(2)).Reason);
    }

    [Fact]
    public void One_time_alerts_expose_the_latest_matching_affirmative_grant_time()
    {
        var sample = JourneyExamples.For("back-in-stock", Customer, Subject, Now);
        var original = sample.Single(e => e.Kind == "consent-granted");
        var renewed = original with { EventId = "renewed", OccurredAt = Now };
        var other = renewed with { EventId = "other", OccurredAt = Now.AddMinutes(1), Data = original.Data with { Identity = "different-address" } };
        Assert.Equal(original.OccurredAt, Decide("back-in-stock", sample).ConsentAt);
        Assert.Equal(renewed.OccurredAt, Decide("back-in-stock", sample.Append(renewed).Append(other), other.OccurredAt).ConsentAt);
    }

    [Fact]
    public void Arabic_unsubscribe_commands_are_scoped_and_an_order_question_stays_a_normal_reply()
    {
        Assert.True(JourneyRules.IsChannelStop(" إلغاء الاشتراك! "));
        Assert.True(JourneyRules.IsStopAll("أوقف جميع العروض."));
        Assert.False(JourneyRules.IsStopAll("إلغاء الاشتراك"));
        Assert.False(JourneyRules.IsChannelStop("كيف يمكنني إلغاء الطلب؟"));
    }

    [Theory]
    [InlineData("instagram")]
    [InlineData("*")]
    public void Restoring_one_customers_permission_cannot_override_a_workspace_revocation(string channel)
    {
        var sample = JourneyExamples.For("instagram-comment", Customer, Subject, Now);
        var revoked = new JourneyEvent("global", null, "*", "permission-revoked", Now, new() { Channel = channel });
        var restored = revoked with { Kind = "permission-restored", Subject = Subject, CustomerId = Customer, EventId = "person", OccurredAt = Now.AddSeconds(1) };
        Assert.Equal("channel_permission_revoked", Decide("instagram-comment", sample.Append(revoked).Append(restored), Now.AddSeconds(2)).Reason);
    }

    private static JourneyDecision Decide(string recipe, IEnumerable<JourneyEvent> facts, DateTimeOffset? at = null) =>
        JourneyRules.Evaluate(recipe, Customer, Subject, JourneyCatalog.Get(recipe).Channel, facts.ToArray(), at ?? Now);
}
