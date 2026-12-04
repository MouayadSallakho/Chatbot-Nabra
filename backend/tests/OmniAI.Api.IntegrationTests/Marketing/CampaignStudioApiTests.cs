using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OmniAI.Api.IntegrationTests.WebChat;
using OmniAI.Application.Marketing;
using OmniAI.Application.Marketing.Journeys;

namespace OmniAI.Api.IntegrationTests.Marketing;

public sealed class CampaignStudioApiTests(WebChatApiFixture fixture) : IClassFixture<WebChatApiFixture>
{
    private static Uri Route(Guid tenant, string path) =>
        WebChatApiFixture.Relative($"/api/tenants/{tenant}/marketing/studio/{path}");

    private static async Task<T> PostAsync<T>(HttpClient client, Guid tenant, string path, object payload)
    {
        using var result = await client.PostAsJsonAsync(Route(tenant, path), payload);
        result.EnsureSuccessStatusCode();
        return await result.Content.ReadFromJsonAsync<T>() ?? throw new InvalidOperationException("Missing response.");
    }

    private static async Task<T> GetAsync<T>(HttpClient client, Guid tenant, string path) =>
        await client.GetFromJsonAsync<T>(Route(tenant, path)) ?? throw new InvalidOperationException("Missing response.");

    private static CampaignSpec Spec(StudioExample example) =>
        new("Test campaign", example.Journey, example.Subject, example.Channel, "مرحبا {{name}}", TemplateApproved: true);

    private static async Task<Guid> RegisterAsync(HttpClient owner, Guid tenant, string journey, string subject, string identity, string name)
    {
        var client = await PostAsync<StudioContact>(owner, tenant, "contacts", new { displayName = name });
        foreach (var e in JourneyExamples.For(journey, client.CustomerId, subject, DateTimeOffset.UtcNow))
        {
            await PostAsync<JsonElement>(owner, tenant, "events", e.Data.Identity is null ? e : e with { Data = e.Data with { Identity = identity } });
        }
        return client.CustomerId;
    }

    [Fact]
    public async Task Approved_identity_change_is_visible_in_preview_and_excluded_again_at_execution()
    {
        var (owner, tenant, _) = await fixture.CreateOwnerAsync();
        const string journey = "welcome-offer";
        const string subject = "checkout";
        var contact = await PostAsync<StudioContact>(owner, tenant, "contacts", new { displayName = "Fictional shopper" });
        var facts = JourneyExamples.For(journey, contact.CustomerId, subject, DateTimeOffset.UtcNow);
        foreach (var e in facts)
        {
            // A merchant's signup identifies the CRM contact; the destination comes from the independently proven opt-in.
            await PostAsync<JsonElement>(owner, tenant, "events", e.Kind == JourneyCatalog.Get(journey).Trigger
                ? e with { Data = e.Data with { Identity = null } } : e);
        }
        var spec = new CampaignSpec("First order", journey, subject, "whatsapp", "Welcome", TemplateApproved: true);
        var c = await PostAsync<CampaignView>(owner, tenant, "campaigns", spec);
        int start = DateTimeOffset.UtcNow.Hour;
        var quiet = await PostAsync<CampaignView>(owner, tenant, "campaigns", spec with { QuietStart = start, QuietEnd = (start + 2) % 24, HoldoutPercent = 99 });
        var suppressed = Assert.Single((await GetAsync<CampaignPreview>(owner, tenant, $"campaigns/{quiet.Id}/preview")).Rows);
        Assert.Equal("quiet_hours", suppressed.Reason);
        Assert.True(suppressed.DueAt > DateTimeOffset.UtcNow);
        var noBudget = await PostAsync<CampaignView>(owner, tenant, "campaigns", spec with { BudgetMinor = 0, HoldoutPercent = 99 });
        Assert.Equal("budget_limit", Assert.Single((await GetAsync<CampaignPreview>(owner, tenant, $"campaigns/{noBudget.Id}/preview")).Rows).Reason);
        string path = $"campaigns/{c.Id}";
        await PostAsync<CampaignView>(owner, tenant, path + "/approve", new CampaignCommand(1));
        var grant = facts.Single(e => e.Kind == "consent-granted");
        await PostAsync<JsonElement>(owner, tenant, "events", grant with
        {
            EventId = "different-address", OccurredAt = DateTimeOffset.UtcNow, Data = grant.Data with { Identity = "+12025550182" },
        });
        Assert.Equal("identity_changed", Assert.Single((await GetAsync<CampaignPreview>(owner, tenant, path + "/preview")).Rows).Reason);
        var run = await PostAsync<CampaignReport>(owner, tenant, path + "/run", new CampaignCommand(1));
        Assert.Equal("identity_changed", Assert.Single(run.Rows).Reason);
        Assert.Equal(0, run.Rows[0].Attempts);
    }

    [Fact]
    public async Task Shared_number_receives_one_welcome_offer_and_obeys_frequency_across_profiles_but_not_across_workspaces()
    {
        var (owner, tenant, _) = await fixture.CreateOwnerAsync();
        const string subject = "FIRST-PURCHASE";
        const string address = "+1 (202) 555-0166";
        const string formatted = "12025550166";
        await RegisterAsync(owner, tenant, "welcome-offer", subject, address, "Fictional {{subject}} A");
        await RegisterAsync(owner, tenant, "welcome-offer", subject, formatted, "Fictional {{subject}} B");
        var spec = new CampaignSpec("Welcome", "welcome-offer", subject, "whatsapp", "Welcome {{name}} for {{subject}}", TemplateApproved: true);
        var scheduled = await PostAsync<CampaignView>(owner, tenant, "campaigns", spec with { HoldoutPercent = 40, ScheduledAt = DateTimeOffset.UtcNow.AddDays(1) });
        await PostAsync<CampaignView>(owner, tenant, $"campaigns/{scheduled.Id}/approve", new CampaignCommand(1));
        var comparison = Assert.Single((await GetAsync<CampaignReport>(owner, tenant, $"campaigns/{scheduled.Id}/report")).Holdout!);
        Assert.Equal(1, comparison.TreatmentAssigned + comparison.ControlAssigned);
        var c = await PostAsync<CampaignView>(owner, tenant, "campaigns", spec);
        var path = $"campaigns/{c.Id}";
        var preview = await GetAsync<CampaignPreview>(owner, tenant, path + "/preview");
        Assert.Equal((1, 1), (preview.Eligible, preview.Excluded));
        Assert.Contains(preview.Rows, row => row.Reason == "duplicate_destination");
        await PostAsync<CampaignView>(owner, tenant, path + "/approve", new CampaignCommand(1));
        await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => PostAsync<CampaignReport>(owner, tenant, path + "/run", new CampaignCommand(1, "unknown", 1))));
        var done = await PostAsync<CampaignReport>(owner, tenant, path + "/reconcile", new CampaignCommand(1));
        Assert.Equal((1, 1, 1), (done.Delivered, done.Skipped, done.Rows.Sum(x => x.Attempts)));
        await using var db = fixture.CreateDbContext();
        var copy = await db.Database.SqlQuery<string>($"""
            SELECT message AS "Value" FROM marketing_campaign_deliveries WHERE tenant_id={tenant} AND campaign_id={c.Id} AND status='delivered'
            """).SingleAsync();
        Assert.Contains("Fictional {{subject}}", copy, StringComparison.Ordinal);
        Assert.EndsWith("for FIRST-PURCHASE", copy, StringComparison.Ordinal);
        await PostAsync<StudioSettings>(owner, tenant, "settings", new StudioSettings(false, ChannelCap: 1));
        await RegisterAsync(owner, tenant, "seasonal-launch", "AUTUMN", formatted, "Fictional shopper C");
        var season = await PostAsync<CampaignView>(owner, tenant, "campaigns", spec with { Journey = "seasonal-launch", Subject = "AUTUMN" });
        Assert.Equal("frequency_limit", Assert.Single((await GetAsync<CampaignPreview>(owner, tenant, $"campaigns/{season.Id}/preview")).Rows).Reason);

        var (otherOwner, otherTenant, _) = await fixture.CreateOwnerAsync();
        await RegisterAsync(otherOwner, otherTenant, "welcome-offer", subject, formatted, "Independent workspace");
        var independent = await PostAsync<CampaignView>(otherOwner, otherTenant, "campaigns", spec);
        Assert.Equal(1, (await GetAsync<CampaignPreview>(otherOwner, otherTenant, $"campaigns/{independent.Id}/preview")).Eligible);
    }

    [Fact]
    public async Task Campaign_quality_counts_people_once_and_times_only_the_first_actual_staff_answer()
    {
        var (owner, tenant, _) = await fixture.CreateOwnerAsync();
        const string subject = "QUALITY-SAMPLE";
        var first = await RegisterAsync(owner, tenant, "welcome-offer", subject, "+12025550134", "First");
        var second = await RegisterAsync(owner, tenant, "welcome-offer", subject, "+12025550135", "Second");
        var spec = new CampaignSpec("Service measures", "welcome-offer", subject, "whatsapp", "Welcome", TemplateApproved: true);
        var campaign = await PostAsync<CampaignView>(owner, tenant, "campaigns", spec);
        string path = $"campaigns/{campaign.Id}";
        await PostAsync<CampaignView>(owner, tenant, path + "/approve", new CampaignCommand(1));
        var sent = await PostAsync<CampaignReport>(owner, tenant, path + "/run", new CampaignCommand(1));
        Assert.Equal(new CampaignServiceMetrics(2, 2, 0, 0, 0, 0, null), sent.Service);
        async Task<MarketingReplyResult> ReplyAsync(Guid customer, string id, string text)
        {
            var receipt = sent.Rows.Single(r => r.CustomerId == customer);
            using var response = await owner.PostAsJsonAsync(WebChatApiFixture.Relative($"/api/tenants/{tenant}/marketing/inbox/replies"),
                new MarketingReplyRequest("campaign", receipt.DeliveryId.ToString(), customer, id, text));
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<MarketingReplyResult>())!;
        }
        var thread = await ReplyAsync(first, "one", "Can I collect this?");
        await ReplyAsync(first, "two", "Tomorrow morning?");
        await ReplyAsync(second, "stop", "STOP");
        await ReplyAsync(second, "stop", "STOP");
        foreach (var id in new[] { "complaint-1", "complaint-2" })
        {
            await PostAsync<JsonElement>(owner, tenant, "events", new JourneyEvent(id, first, subject, "complaint-opened", DateTimeOffset.UtcNow, new()));
        }
        await PostAsync<JsonElement>(owner, tenant, "events", new JourneyEvent("separate-subject", second, "UNRELATED", "complaint-opened", DateTimeOffset.UtcNow, new()));
        var detail = $"/api/tenants/{tenant}/conversations/{thread.ConversationId}";
        using var state = await owner.GetAsync(WebChatApiFixture.Relative(detail));
        using var takeover = new HttpRequestMessage(HttpMethod.Post, WebChatApiFixture.Relative(detail + "/take-over"));
        takeover.Headers.TryAddWithoutValidation("If-Match", state.Headers.ETag!.ToString());
        using var acknowledged = await owner.SendAsync(takeover);
        acknowledged.EnsureSuccessStatusCode();
        var waiting = await GetAsync<CampaignReport>(owner, tenant, path + "/report");
        Assert.Equal(new CampaignServiceMetrics(2, 2, 1, 1, 1, 0, null), waiting.Service);
        foreach (var key in new[] { "first", "follow-up" })
        {
            using var answer = await owner.PostAsJsonAsync(WebChatApiFixture.Relative(detail + "/messages"),
                new { clientMessageId = key, text = "Yes, we can reserve it." });
            answer.EnsureSuccessStatusCode();
        }
        var service = (await GetAsync<CampaignReport>(owner, tenant, path + "/report")).Service!;
        Assert.Equal(1, service.StaffReplySamples);
        Assert.True(service.AverageFirstStaffReplySeconds >= 0);
    }

    [Fact]
    public async Task Public_stop_all_covers_another_previously_proven_channel_under_a_duplicate_but_not_a_later_unrelated_address()
    {
        var (owner, tenant, _) = await fixture.CreateOwnerAsync();
        const string known = "ig-past-proof";
        var example = await PostAsync<StudioExample>(owner, tenant, "examples/welcome-offer", new { reference = "public-all" });
        var c = await PostAsync<CampaignView>(owner, tenant, "campaigns", Spec(example));
        string path = $"campaigns/{c.Id}";
        await PostAsync<CampaignView>(owner, tenant, path + "/approve", new CampaignCommand(1));
        var receipt = Assert.Single((await PostAsync<CampaignReport>(owner, tenant, path + "/run", new CampaignCommand(1))).Rows);
        foreach (var e in JourneyExamples.For("instagram-comment", example.CustomerId, "OLD-IG", DateTimeOffset.UtcNow))
        {
            await PostAsync<JsonElement>(owner, tenant, "events", e with { Data = e.Data with { Identity = known } });
        }
        var link = WebChatApiFixture.Relative($"/api/tenants/{tenant}/marketing/preferences/link");
        using var issued = await owner.PostAsJsonAsync(link, new DeliveredRecipient("campaign", receipt.DeliveryId.ToString(), example.CustomerId));
        issued.EnsureSuccessStatusCode();
        var proof = (await issued.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        using var browser = await fixture.CreateVisitorAsync();
        var action = new { token = proof, scope = "all", requestId = Guid.NewGuid() };
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using var saved = await browser.PostAsJsonAsync(WebChatApiFixture.Relative("/api/public/marketing/preferences/withdraw"), action);
            Assert.Equal(HttpStatusCode.NoContent, saved.StatusCode);
        }
        Assert.Equal(1, (await GetAsync<CampaignReport>(owner, tenant, path + "/report")).Service!.WithdrawnPeople);
        await RegisterAsync(owner, tenant, "instagram-comment", "DUP-IG", known, "Fictional duplicate");
        var spec = new CampaignSpec("Reply to comment", "instagram-comment", "DUP-IG", "instagram", "Thank you");
        var duplicate = await PostAsync<CampaignView>(owner, tenant, "campaigns", spec);
        Assert.Equal("destination_withdrawn", Assert.Single((await GetAsync<CampaignPreview>(owner, tenant, $"campaigns/{duplicate.Id}/preview")).Rows).Reason);

        // A later identity proof must not retroactively link the old STOP to a previously unknown person's account.
        const string later = "ig-new-identity";
        foreach (var e in JourneyExamples.For("instagram-comment", example.CustomerId, "LATER-IG", DateTimeOffset.UtcNow))
        {
            await PostAsync<JsonElement>(owner, tenant, "events", e with { OccurredAt = DateTimeOffset.UtcNow, Data = e.Data with { Identity = later } });
        }
        await RegisterAsync(owner, tenant, "instagram-comment", "INDEPENDENT", later, "Fictional independent recipient");
        var fresh = await PostAsync<CampaignView>(owner, tenant, "campaigns", spec with { Subject = "INDEPENDENT" });
        Assert.Equal(1, (await GetAsync<CampaignPreview>(owner, tenant, $"campaigns/{fresh.Id}/preview")).Eligible);
    }

    [Fact]
    public async Task Destination_withdrawal_survives_duplicate_contact_import_and_suppresses_an_approved_batch()
    {
        var (owner, tenant, _) = await fixture.CreateOwnerAsync();
        const string destination = "+12025550181";
        const string subject = "SPRING";
        var first = await RegisterAsync(owner, tenant, "welcome-offer", subject, destination, "Shopper");
        await RegisterAsync(owner, tenant, "welcome-offer", subject, "1 (202) 555-0181", "Duplicate");
        var c = await PostAsync<CampaignView>(owner, tenant, "campaigns",
            new CampaignSpec("Opt-out", "welcome-offer", subject, "whatsapp", "Spring", TemplateApproved: true));
        var path = $"campaigns/{c.Id}";
        await PostAsync<CampaignView>(owner, tenant, path + "/approve", new CampaignCommand(1));
        var stop = new JourneyEvent("visitor-stop", first, "*", "consent-withdrawn", DateTimeOffset.UtcNow,
            new() { Identity = destination, Channel = "whatsapp", Purpose = "*", Source = "preference-center" });
        await PostAsync<JsonElement>(owner, tenant, "events", stop);
        var another = await RegisterAsync(owner, tenant, "welcome-offer", subject, destination, "Imported duplicate");
        var proof = new JourneyEvent("imported-proof", another, subject, "consent-granted", DateTimeOffset.UtcNow,
            new() { Identity = destination, Channel = "whatsapp", Purpose = JourneyCatalog.Get("welcome-offer").Purpose, Evidence = "Imported checkbox", Source = "crm-csv-import" });
        using var rejected = await owner.PostAsJsonAsync(Route(tenant, "events"), proof);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        // Even a later grant on a different profile cannot erase another profile's active withdrawal.
        await PostAsync<JsonElement>(owner, tenant, "events", proof with { EventId = "other-checkout", Data = proof.Data with { Source = "checkout" } });
        var preview = await GetAsync<CampaignPreview>(owner, tenant, path + "/preview");
        Assert.Equal((0, 2), (preview.Eligible, preview.Excluded));
        Assert.Contains(preview.Rows, x => x.Reason == "destination_withdrawn");
        var run = await PostAsync<CampaignReport>(owner, tenant, path + "/run", new CampaignCommand(1));
        Assert.Equal((0, 2, 0), (run.Delivered, run.Skipped, run.Rows.Sum(x => x.Attempts)));
    }

    [Fact]
    public async Task A_new_seat_request_needs_fresh_consent_after_lost_confirmation()
    {
        var (owner, tenant, _) = await fixture.CreateOwnerAsync();
        var example = await PostAsync<StudioExample>(owner, tenant, "examples/booking-waitlist", new { reference = "single-use" });
        var first = await PostAsync<CampaignView>(owner, tenant, "campaigns", Spec(example));
        string path = $"campaigns/{first.Id}";
        await PostAsync<CampaignView>(owner, tenant, path + "/approve", new CampaignCommand(1));
        await PostAsync<CampaignReport>(owner, tenant, path + "/run", new CampaignCommand(1, "unknown"));
        var events = await GetAsync<JourneyEvent[]>(owner, tenant, $"events?subject={example.Subject}");
        var trigger = events.Single(e => e.Kind == JourneyCatalog.Get(example.Journey).Trigger);
        var now = DateTimeOffset.UtcNow;
        await PostAsync<JsonElement>(owner, tenant, "events", trigger with { EventId = "new-request", OccurredAt = now, Data = trigger.Data with { Reference = "new-slot-request" } });
        await PostAsync<JsonElement>(owner, tenant, "events", new JourneyEvent("more-seats", null, example.Subject, "slot-availability", now,
            new() { Quantity = 10, ExpiresAt = now.AddHours(1) }));
        var second = await PostAsync<CampaignView>(owner, tenant, "campaigns", Spec(example) with { DelayMinutes = 0 });
        string previewPath = $"campaigns/{second.Id}/preview";
        Assert.Equal("consent_consumed", Assert.Single((await GetAsync<CampaignPreview>(owner, tenant, previewPath)).Rows).Reason);
        var grant = events.Single(e => e.Kind == "consent-granted");
        await PostAsync<JsonElement>(owner, tenant, "events", grant with { EventId = "fresh-proof", OccurredAt = DateTimeOffset.UtcNow });
        Assert.Equal(1, (await GetAsync<CampaignPreview>(owner, tenant, previewPath)).Eligible);
        var alias = await RegisterAsync(owner, tenant, example.Journey, example.Subject, grant.Data.Identity!, "Fictional duplicate traveller");
        await PostAsync<JsonElement>(owner, tenant, "events", grant with
        {
            EventId = "fresh-proof-duplicate", CustomerId = alias, OccurredAt = DateTimeOffset.UtcNow,
        });
        now = DateTimeOffset.UtcNow;
        await PostAsync<JsonElement>(owner, tenant, "events", new JourneyEvent("seats-still-available", null, example.Subject, "slot-availability", now,
            new() { Quantity = 10, ExpiresAt = now.AddHours(1) }));
        var newest = await GetAsync<CampaignPreview>(owner, tenant, previewPath);
        Assert.Equal(1, newest.Eligible);
        Assert.Equal(alias, Assert.Single(newest.Rows, row => row.Status == "eligible").CustomerId);
        Assert.Equal(1, newest.Excluded);
    }

    [Fact]
    public async Task Temporary_failure_observes_backoff_and_ends_after_three_attempts()
    {
        var (owner, tenant, _) = await fixture.CreateOwnerAsync();
        var example = await PostAsync<StudioExample>(owner, tenant, "examples/travel-quote", new { reference = "retry" });
        var c = await PostAsync<CampaignView>(owner, tenant, "campaigns", Spec(example));
        var path = $"campaigns/{c.Id}";
        await PostAsync<CampaignView>(owner, tenant, path + "/approve", new CampaignCommand(1));
        var first = await PostAsync<CampaignReport>(owner, tenant, path + "/run", new CampaignCommand(1, "temporary"));
        Assert.Equal(1, Assert.Single(first.Rows).Attempts);
        var premature = await PostAsync<CampaignReport>(owner, tenant, path + "/run", new CampaignCommand(1));
        Assert.Equal("temporary", Assert.Single(premature.Rows).Status);
        await using var db = fixture.CreateDbContext();
        for (int attempt = 2; attempt <= 3; attempt++)
        {
            // Advance this test record's retry deadline; the worker's policy continues to see the real current time.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE marketing_campaign_deliveries SET next_attempt_at=now()-interval '1 second'
                WHERE tenant_id={tenant} AND campaign_id={c.Id} AND status='temporary'
                """);
            var run = await PostAsync<CampaignReport>(owner, tenant, path + "/run", new CampaignCommand(1, "temporary"));
            Assert.Equal(attempt, Assert.Single(run.Rows).Attempts);
            if (attempt == 3) { Assert.Equal("retry_exhausted", run.Rows[0].Reason); Assert.Equal(1, run.Rejected); }
        }
        Assert.Equal(0, await db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM marketing_simulated_provider_receipts WHERE tenant_id={tenant}
            """).SingleAsync());
    }

    private async Task<CampaignView> BulkCampaignAsync(HttpClient owner, Guid tenant, string reference)
    {
        var seed = await PostAsync<StudioExample>(owner, tenant, "examples/welcome-offer", new { reference });
        await using var db = fixture.CreateDbContext();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH people AS (
                INSERT INTO customers (id,tenant_id,display_name,created_at,updated_at)
                SELECT gen_random_uuid(),{tenant},'Pacing example '||n,now(),now() FROM generate_series(1,101)n RETURNING id
            )
            INSERT INTO marketing_journey_events(tenant_id,event_id,customer_id,subject,kind,occurred_at,recorded_at,actor_id,data)
            SELECT e.tenant_id,p.id::text||'-'||e.kind,p.id,e.subject,e.kind,e.occurred_at,e.recorded_at,e.actor_id,
                e.data || jsonb_build_object('identity','fake-'||p.id,'reference','source-'||p.id)
            FROM people p CROSS JOIN marketing_journey_events e WHERE e.tenant_id={tenant} AND e.customer_id={seed.CustomerId}
            """);
        var c = await PostAsync<CampaignView>(owner, tenant, "campaigns", Spec(seed));
        return await PostAsync<CampaignView>(owner, tenant, $"campaigns/{c.Id}/approve", new CampaignCommand(1));
    }

    [Fact]
    public async Task Concurrent_large_manual_pages_share_a_persisted_cooldown_including_the_final_tail()
    {
        var (owner, tenant, _) = await fixture.CreateOwnerAsync();
        var a = await BulkCampaignAsync(owner, tenant, "large-a");
        var b = await BulkCampaignAsync(owner, tenant, "large-b");
        var single = await PostAsync<StudioExample>(owner, tenant, "examples/welcome-offer", new { reference = "small-independent" });
        var small = await PostAsync<CampaignView>(owner, tenant, "campaigns", Spec(single));
        await PostAsync<CampaignView>(owner, tenant, $"campaigns/{small.Id}/approve", new CampaignCommand(1));
        var both = await Task.WhenAll(new[] { a.Id, b.Id }.Select(async id =>
            (Id: id, Result: await owner.PostAsJsonAsync(Route(tenant, $"campaigns/{id}/run"), new CampaignCommand(1, Limit: 1000)))));
        var winner = Assert.Single(both, item => item.Result.IsSuccessStatusCode);
        var delayed = Assert.Single(both, item => item.Result.StatusCode == HttpStatusCode.TooManyRequests);
        Assert.InRange(delayed.Result.Headers.RetryAfter!.Delta!.Value.TotalSeconds, 1, 15);
        var detail = await delayed.Result.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("marketing.bulk.paced", detail.GetProperty("code").GetString());
        var first = await winner.Result.Content.ReadFromJsonAsync<CampaignReport>();
        Assert.Equal((100, 2), (first!.Delivered, first.Waiting));
        string path = $"campaigns/{winner.Id}";
        using var earlyTail = await owner.PostAsJsonAsync(Route(tenant, path + "/run"), new CampaignCommand(1));
        Assert.Equal(HttpStatusCode.TooManyRequests, earlyTail.StatusCode);
        Assert.Equal(1, (await PostAsync<CampaignReport>(owner, tenant, $"campaigns/{small.Id}/run", new CampaignCommand(1))).Delivered);
        Assert.Equal(100, (await PostAsync<CampaignReport>(owner, tenant, path + "/reconcile", new CampaignCommand(1))).Delivered);
        await using var db = fixture.CreateDbContext();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE marketing_campaign_audit SET at=now()-interval '16 seconds' WHERE tenant_id={tenant} AND action='workspace_bulk_page'
            """);
        var tail = await PostAsync<CampaignReport>(owner, tenant, path + "/run", new CampaignCommand(1));
        Assert.Equal((102, 0), (tail.Delivered, tail.Waiting));
        Assert.Equal(102, (await PostAsync<CampaignReport>(owner, tenant, path + "/run", new CampaignCommand(1))).Delivered);
        foreach (var item in both) { item.Result.Dispose(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Worker_yields_to_an_actual_inflight_support_turn_then_makes_bounded_progress(bool teamReply)
    {
        var (merchant, tenant, _) = await fixture.CreateOwnerAsync();
        var campaign = await BulkCampaignAsync(merchant, tenant, "support-priority");
        var (team, supportTenant, _) = await fixture.CreateOwnerAsync();
        var (key, _) = await WebChatApiFixture.PublishChatAsync(team, supportTenant, "Priority rehearsal");
        using var visitor = await fixture.CreateVisitorAsync();
        using var started = await visitor.PostAsync(WebChatApiFixture.Relative($"/api/public/webchat/{key}/conversations"), content: null);
        started.EnsureSuccessStatusCode();
        var thread = (await started.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("conversationId").GetGuid();
        var agent = fixture.ResetGenerator();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var verify = fixture.CreateDbContext();
        await using var holder = fixture.CreateDbContext();
        await using var lease = teamReply ? await holder.Database.BeginTransactionAsync() : null;
        Task<HttpResponseMessage> supportRequest;
        async Task WaitAsync(Func<Task<bool>> condition)
        {
            var end = DateTime.UtcNow.AddSeconds(35);
            while (!await condition())
            {
                Assert.True(DateTime.UtcNow < end, "The expected support or scheduled-worker boundary was not reached.");
                await Task.Delay(TimeSpan.FromMilliseconds(100));
            }
        }
        async Task<int> ReceiptsAsync() => await verify.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM marketing_simulated_provider_receipts WHERE tenant_id={tenant}
            """).SingleAsync();
        if (teamReply)
        {
            string detail = $"/api/tenants/{supportTenant}/conversations/{thread}";
            using var state = await team.GetAsync(WebChatApiFixture.Relative(detail));
            state.EnsureSuccessStatusCode();
            using var takeover = new HttpRequestMessage(HttpMethod.Post, WebChatApiFixture.Relative(detail + "/take-over"));
            takeover.Headers.TryAddWithoutValidation("If-Match", state.Headers.ETag!.ToString());
            using var taken = await team.SendAsync(takeover);
            taken.EnsureSuccessStatusCode();
            byte[] bytes = thread.ToByteArray();
            long conversationKey = BitConverter.ToInt64(bytes, 0) ^ BitConverter.ToInt64(bytes, 8);
            await holder.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({conversationKey})");
            int pid = await holder.Database.SqlQuery<int>($"""SELECT pg_backend_pid() AS "Value" """).SingleAsync();
            supportRequest = team.PostAsJsonAsync(WebChatApiFixture.Relative(detail + "/messages"),
                new { clientMessageId = "priority-human", text = "Your agent is here." });
            // Wait until the authorized human reply genuinely holds foreground priority and is waiting on this lock.
            await WaitAsync(() => verify.Database.SqlQuery<bool>($"""
                SELECT EXISTS(SELECT 1 FROM pg_stat_activity a WHERE a.datname=current_database() AND {pid}=ANY(pg_blocking_pids(a.pid))) AS "Value"
                """).SingleAsync());
        }
        else
        {
            agent.HoldUntil = release.Task;
            supportRequest = visitor.PostAsJsonAsync(WebChatApiFixture.Relative($"/api/public/webchat/conversations/{thread}/messages"),
                new { clientMessageId = "priority-customer", text = "I need help." });
            await WaitAsync(() => Task.FromResult(agent.Calls == 1));
        }
        try
        {
            await verify.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE marketing_campaigns SET next_run_at=now(),spec=jsonb_set(spec,ARRAY['scheduledAt'],to_jsonb(now()))
                WHERE tenant_id={tenant} AND id={campaign.Id}
                """);
            await Task.Delay(TimeSpan.FromSeconds(3));
            Assert.Equal(0, await ReceiptsAsync());
            // Advance this due timestamp instead of making a blocked human/visitor wait for the full thirty seconds.
            await verify.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE marketing_campaigns SET next_run_at=now()-interval '31 seconds' WHERE tenant_id={tenant} AND id={campaign.Id}
                """);
            await WaitAsync(async () => await ReceiptsAsync() >= 5);
            Assert.Equal(5, await ReceiptsAsync());
        }
        finally
        {
            release.TrySetResult();
            if (lease is not null) { await lease.RollbackAsync(); }
            agent.HoldUntil = null;
        }
        using var completed = await supportRequest;
        completed.EnsureSuccessStatusCode();
        // Clear only the private test fixture's page interval; subsequent work still executes through the real worker.
        await verify.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE marketing_campaign_audit SET at=now()-interval '16 seconds' WHERE tenant_id={tenant} AND action='workspace_bulk_page'
            """);
        await verify.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE marketing_campaigns SET next_run_at=now() WHERE tenant_id={tenant} AND id={campaign.Id}
            """);
        await WaitAsync(async () => await ReceiptsAsync() == 102);
    }

    [Fact]
    public async Task Busy_workspaces_do_not_delay_another_workspaces_scheduled_dispatch()
    {
        var (busyOwner, busyTenant, _) = await fixture.CreateOwnerAsync();
        var (smallOwner, smallTenant, _) = await fixture.CreateOwnerAsync();
        async Task<CampaignView> ScheduleAsync(HttpClient client, Guid tenant)
        {
            var example = await PostAsync<StudioExample>(client, tenant, "examples/welcome-offer", new { reference = "worker" });
            var c = await PostAsync<CampaignView>(client, tenant, "campaigns", Spec(example) with { ScheduledAt = DateTimeOffset.UtcNow.AddHours(1) });
            return await PostAsync<CampaignView>(client, tenant, $"campaigns/{c.Id}/approve", new CampaignCommand(1));
        }
        var busy = await ScheduleAsync(busyOwner, busyTenant);
        var small = await ScheduleAsync(smallOwner, smallTenant);
        await using var holding = fixture.CreateDbContext();
        await using var lease = await holding.Database.BeginTransactionAsync();
        await holding.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({0x4E425741},hashtext({busyTenant.ToString()}))");
        // Stage both existing schedules as due at the same instant, with the locked workspace first.
        await using var setup = fixture.CreateDbContext();
        await setup.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE marketing_campaigns SET next_run_at=now()-CASE WHEN tenant_id={busyTenant} THEN interval '2 hour' ELSE interval '1 hour' END,
                spec=jsonb_set(spec,ARRAY['scheduledAt'],to_jsonb(now()-interval '1 hour'))
            WHERE (tenant_id={busyTenant} AND id={busy.Id}) OR (tenant_id={smallTenant} AND id={small.Id})
            """);
        async Task<CampaignReport> WaitForDeliveryAsync(HttpClient owner, Guid tenant, Guid id)
        {
            var deadline = DateTime.UtcNow.AddSeconds(45);
            CampaignReport report;
            do
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500));
                report = await GetAsync<CampaignReport>(owner, tenant, $"campaigns/{id}/report");
            } while (report.Waiting > 0 && DateTime.UtcNow < deadline);
            return report;
        }
        Assert.Equal(1, (await WaitForDeliveryAsync(smallOwner, smallTenant, small.Id)).Delivered);
        Assert.Equal(0, (await GetAsync<CampaignReport>(busyOwner, busyTenant, $"campaigns/{busy.Id}/report")).Delivered);
        await lease.RollbackAsync();
        Assert.Equal(1, (await WaitForDeliveryAsync(busyOwner, busyTenant, busy.Id)).Delivered);
    }

    [Fact]
    public async Task Scheduled_worker_drains_a_due_approved_version_while_manual_pause_protects_it()
    {
        var (owner, tenant, _) = await fixture.CreateOwnerAsync();
        var example = await PostAsync<StudioExample>(owner, tenant, "examples/replenishment", new { reference = "timer" });
        var c = await PostAsync<CampaignView>(owner, tenant, "campaigns", Spec(example) with { ScheduledAt = DateTimeOffset.UtcNow.AddSeconds(3) });
        var path = $"campaigns/{c.Id}";
        await PostAsync<CampaignView>(owner, tenant, path + "/approve", new CampaignCommand(1));
        await PostAsync<CampaignView>(owner, tenant, path + "/pause", new CampaignCommand(1));
        using var paused = await owner.PostAsJsonAsync(Route(tenant, path + "/run"), new CampaignCommand(1));
        Assert.Equal(HttpStatusCode.Conflict, paused.StatusCode);
        await PostAsync<CampaignView>(owner, tenant, path + "/resume", new CampaignCommand(1));
        var deadline = DateTime.UtcNow.AddSeconds(45);
        CampaignReport report;
        do
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500));
            report = await GetAsync<CampaignReport>(owner, tenant, path + "/report");
        } while (report.Waiting > 0 && DateTime.UtcNow < deadline);
        Assert.Equal(1, report.Delivered);
        Assert.Equal(1, Assert.Single(report.Rows).Attempts);
    }

    [Fact]
    public async Task A_native_inbox_takeover_blocks_the_approved_instagram_reply_at_execution()
    {
        var (owner, tenant, _) = await fixture.CreateOwnerAsync();
        var example = await PostAsync<StudioExample>(owner, tenant, "examples/instagram-comment", new { reference = "human" });
        var c = await PostAsync<CampaignView>(owner, tenant, "campaigns", Spec(example));
        var path = $"campaigns/{c.Id}";
        await PostAsync<CampaignView>(owner, tenant, path + "/approve", new CampaignCommand(1));
        await using var db = fixture.CreateDbContext();
        var thread = OmniAI.Domain.Conversations.Conversation.Start(OmniAI.Domain.Tenants.TenantId.From(tenant),
            OmniAI.Domain.Customers.CustomerId.From(example.CustomerId), OmniAI.Domain.Conversations.ChannelKind.Instagram, DateTimeOffset.UtcNow);
        db.Conversations.Add(thread);
        await db.SaveChangesAsync();
        var conversation = $"/api/tenants/{tenant}/conversations/{thread.Id.Value}";
        using var detail = await owner.GetAsync(WebChatApiFixture.Relative(conversation));
        detail.EnsureSuccessStatusCode();
        using var request = new HttpRequestMessage(HttpMethod.Post, WebChatApiFixture.Relative(conversation + "/take-over"));
        request.Headers.TryAddWithoutValidation("If-Match", detail.Headers.ETag!.ToString());
        using var takeover = await owner.SendAsync(request);
        takeover.EnsureSuccessStatusCode();
        var run = await PostAsync<CampaignReport>(owner, tenant, path + "/run", new CampaignCommand(1));
        Assert.Equal("human_takeover", Assert.Single(run.Rows).Reason);
        Assert.Equal((0, 1, 0), (run.Delivered, run.Skipped, run.Rows[0].Attempts));
    }

    [Fact]
    public async Task Shared_slot_is_consumed_by_an_existing_booking_and_reopens_only_after_verified_cancellation()
    {
        var (owner, tenant, _) = await fixture.CreateOwnerAsync();
        var example = await PostAsync<StudioExample>(owner, tenant, "examples/booking-waitlist", new { reference = "one-seat" });
        var c = await PostAsync<CampaignView>(owner, tenant, "campaigns", Spec(example));
        var paid = await PostAsync<StudioContact>(owner, tenant, "contacts", new { displayName = "Confirmed traveller" });
        var booking = new JourneyEvent("confirmed-order", paid.CustomerId, example.Subject, "booking-confirmed", DateTimeOffset.UtcNow, new() { Reference = "booking-A" });
        await PostAsync<JsonElement>(owner, tenant, "events", booking);
        await PostAsync<JsonElement>(owner, tenant, "events", booking with { EventId = "confirmed-again" });
        var path = $"campaigns/{c.Id}";
        Assert.Equal("capacity_unavailable", Assert.Single((await GetAsync<CampaignPreview>(owner, tenant, path + "/preview")).Rows).Reason);
        await PostAsync<JsonElement>(owner, tenant, "events", new JourneyEvent("cancelled-order", paid.CustomerId, example.Subject, "booking-cancelled", DateTimeOffset.UtcNow,
            new() { Reference = "cancel-A", RelatedReference = "booking-A" }));
        Assert.Equal(1, (await GetAsync<CampaignPreview>(owner, tenant, path + "/preview")).Eligible);
        await PostAsync<CampaignView>(owner, tenant, path + "/approve", new CampaignCommand(1));
        Assert.Equal(1, (await PostAsync<CampaignReport>(owner, tenant, path + "/run", new CampaignCommand(1))).Delivered);
    }

    [Fact]
    public async Task All_twelve_recipes_preview_approve_and_deliver_exactly_once_through_the_local_api()
    {
        var (owner, tenant, _) = await fixture.CreateOwnerAsync();
        var catalog = await GetAsync<JourneyDefinition[]>(owner, tenant, "catalog");
        Assert.Equal(12, catalog.Length);
        foreach (var recipe in catalog)
        {
            var example = await PostAsync<StudioExample>(owner, tenant, $"examples/{recipe.Key}", new { reference = recipe.Key });
            var duplicate = await PostAsync<StudioExample>(owner, tenant, $"examples/{recipe.Key}", new { reference = recipe.Key });
            Assert.Equal(example, duplicate);
            var spec = Spec(example) with { RequestId = Guid.NewGuid() };
            var campaign = await PostAsync<CampaignView>(owner, tenant, "campaigns", spec);
            Assert.Equal(campaign.Id, (await PostAsync<CampaignView>(owner, tenant, "campaigns", spec)).Id);
            string basePath = $"campaigns/{campaign.Id}";
            var preview = await GetAsync<CampaignPreview>(owner, tenant, basePath + "/preview");
            Assert.True(preview.Eligible == 1, $"{recipe.Key}: {string.Join(',', preview.Rows.Select(r => r.Reason))}");
            await PostAsync<CampaignView>(owner, tenant, basePath + "/approve", new CampaignCommand(1));
            var runs = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
                PostAsync<CampaignReport>(owner, tenant, basePath + "/run", new CampaignCommand(1))));
            Assert.All(runs, report => { Assert.Equal(1, report.Delivered); Assert.Equal(1, Assert.Single(report.Rows).Attempts); });
        }
        await using var db = fixture.CreateDbContext();
        Assert.Equal(12, await db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM marketing_simulated_provider_receipts WHERE tenant_id={tenant}
            """).SingleAsync());
    }

    [Fact]
    public async Task Uncertain_receipt_reserves_budget_replays_without_sending_and_reconciles_once()
    {
        var (owner, tenant, _) = await fixture.CreateOwnerAsync();
        var example = await PostAsync<StudioExample>(owner, tenant, "examples/welcome-offer", new { reference = "budget" });
        var c = await PostAsync<CampaignView>(owner, tenant, "campaigns", Spec(example) with { UnitCostMinor = 7 });
        var path = $"campaigns/{c.Id}";
        await PostAsync<CampaignView>(owner, tenant, path + "/approve", new CampaignCommand(1));
        var unclear = await PostAsync<CampaignReport>(owner, tenant, path + "/run", new CampaignCommand(1, "unknown"));
        Assert.Equal(1, unclear.Unknown);
        Assert.Equal(7, unclear.EstimatedMinor);
        Assert.Equal(0, unclear.SpentMinor);
        var replay = await PostAsync<CampaignReport>(owner, tenant, path + "/run", new CampaignCommand(1));
        Assert.Equal(1, replay.Unknown);
        var settings = await PostAsync<StudioSettings>(owner, tenant, "settings", new StudioSettings(true, DailyBudgetMinor: 7));
        Assert.True(settings.Stopped);
        using var stopped = await owner.PostAsJsonAsync(Route(tenant, path + "/run"), new CampaignCommand(1));
        Assert.Equal(HttpStatusCode.Conflict, stopped.StatusCode);
        var repaired = await PostAsync<CampaignReport>(owner, tenant, path + "/reconcile", new CampaignCommand(1));
        Assert.Equal((1, 0, 7L), (repaired.Delivered, repaired.Unknown, repaired.SpentMinor));
        Assert.Equal(1, Assert.Single(repaired.Rows).Attempts);
        var settingsAgain = await PostAsync<StudioSettings>(owner, tenant, "settings", new StudioSettings(false));
        Assert.Equal(7, settingsAgain.DailyBudgetMinor);
        var other = await PostAsync<StudioExample>(owner, tenant, "examples/welcome-offer", new { reference = "blocked" });
        var next = await PostAsync<CampaignView>(owner, tenant, "campaigns", Spec(other));
        var preview = await GetAsync<CampaignPreview>(owner, tenant, $"campaigns/{next.Id}/preview");
        Assert.Equal("workspace_budget_limit", Assert.Single(preview.Rows).Reason);
    }

    [Fact]
    public async Task Approvals_freeze_audience_enforce_roles_and_recheck_withdrawal_when_running()
    {
        var (owner, tenant, _) = await fixture.CreateOwnerAsync();
        var author = await fixture.CreateRestrictedMemberAsync(tenant, "marketing.view", "customers.view", "marketing.manage");
        var (stranger, foreignTenant, _) = await fixture.CreateOwnerAsync();
        var example = await PostAsync<StudioExample>(author, tenant, "examples/seasonal-launch", new { reference = "freeze" });
        var c = await PostAsync<CampaignView>(author, tenant, "campaigns", Spec(example));
        var path = $"campaigns/{c.Id}";
        using var denied = await author.PostAsJsonAsync(Route(tenant, path + "/approve"), new CampaignCommand(1));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var hidden = await stranger.GetAsync(Route(foreignTenant, path));
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        await PostAsync<CampaignView>(owner, tenant, path + "/approve", new CampaignCommand(1));
        var late = await PostAsync<StudioContact>(owner, tenant, "contacts", new { displayName = "Late example" });
        foreach (var e in JourneyExamples.For(example.Journey, late.CustomerId, example.Subject, DateTimeOffset.UtcNow))
        {
            await PostAsync<JsonElement>(owner, tenant, "events", e);
        }
        Assert.Equal(1, (await GetAsync<CampaignPreview>(owner, tenant, path + "/preview")).Total);
        var withdrawal = new JourneyEvent("withdraw", example.CustomerId, "*", "consent-withdrawn", DateTimeOffset.UtcNow,
            new() { Channel = "*", Purpose = "*", Source = "customer" });
        Assert.False((await PostAsync<JsonElement>(owner, tenant, "events", withdrawal)).GetProperty("replayed").GetBoolean());
        Assert.True((await PostAsync<JsonElement>(owner, tenant, "events", withdrawal)).GetProperty("replayed").GetBoolean());
        using var conflict = await owner.PostAsJsonAsync(Route(tenant, "events"), withdrawal with { Subject = example.Subject });
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        var run = await PostAsync<CampaignReport>(owner, tenant, path + "/run", new CampaignCommand(1));
        Assert.Equal("withdrawn", Assert.Single(run.Rows).Reason);
        Assert.Equal((0, 1, 0L), (run.Delivered, run.Skipped, run.SpentMinor));
        using var changed = await owner.PutAsJsonAsync(Route(tenant, path), new CampaignEdit(1, Spec(example) with { Message = "Revised" }));
        changed.EnsureSuccessStatusCode();
        using var stale = await owner.PostAsJsonAsync(Route(tenant, path + "/run"), new CampaignCommand(1));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using var unapproved = await owner.PostAsJsonAsync(Route(tenant, path + "/run"), new CampaignCommand(2));
        Assert.Equal(HttpStatusCode.Conflict, unapproved.StatusCode);
    }
}
