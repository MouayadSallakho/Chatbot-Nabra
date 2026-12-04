using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OmniAI.Api.IntegrationTests.WebChat;
using OmniAI.Application.Marketing;

namespace OmniAI.Api.IntegrationTests.Marketing;

public sealed class StockAlertBatchApiTests(WebChatApiFixture fixture) : IClassFixture<WebChatApiFixture>
{
    private const string Variant = "RUN-38";

    [Fact]
    public async Task Withdrawn_customer_is_skipped_and_replaying_the_same_restock_on_a_fresh_host_returns_the_saved_result()
    {
        var (owner, tenant, _) = await fixture.CreateOwnerAsync();
        var (key, _) = await WebChatApiFixture.PublishChatAsync(owner, tenant);
        using var first = await JoinAsync(key);
        using var second = await JoinAsync(key);
        const string reference = "Delivery.381";
        var pair = await Task.WhenAll(PrepareAsync(owner, tenant, reference, 2), PrepareAsync(owner, tenant, reference, 2));
        var prepared = Assert.Single(pair, item => !item.Replayed);
        Assert.Single(pair, item => item.Replayed);
        Assert.Equal("prepared", prepared.Status);
        Assert.Equal(2, prepared.SelectedCount);
        Assert.All(prepared.Items, item => Assert.Equal("pending", item.Status));
        using var withdrawal = await second.PostAsJsonAsync(WebChatApiFixture.Relative($"/api/public/webchat/{key}/stock-waitlist/withdraw"),
            new { variant = Variant });
        withdrawal.EnsureSuccessStatusCode();
        // A later volunteer must not be added to the already confirmed audience.
        using var later = await JoinAsync(key);

        var completed = await RunAsync(owner, tenant, reference);
        Assert.Equal(("completed", 2, 1, 1, false),
            (completed.Status, completed.SelectedCount, completed.SimulatedCount, completed.SkippedCount, completed.Replayed));
        Assert.Equal("simulated", completed.Items[0].Status);
        Assert.Null(completed.Items[0].Reason);
        Assert.Equal(("skipped", "withdrawn"), (completed.Items[1].Status, completed.Items[1].Reason));

        string email = ApiAuthentication.UniqueEmail();
        var (manager, _) = await fixture.CreateMemberWithEmailAsync(tenant, email, "customers.view", "marketing.view", "marketing.manage");
        manager.Dispose();
        await using var restarted = fixture.CreateSecondInstance();
        using var client = restarted.CreateClient();
        using var signedIn = await ApiAuthentication.SignInAsync(client, email, ApiAuthentication.Password);
        signedIn.EnsureSuccessStatusCode();
        var replay = await PrepareAsync(client, tenant, reference, 2, "run-38");
        var rerun = await RunAsync(client, tenant, reference);
        var reread = await client.GetFromJsonAsync<StockAlertBatchView>(Url(tenant, "/" + reference));
        Assert.NotNull(reread);
        foreach (var result in new[] { replay, rerun, reread })
        {
            Assert.Equal(completed.PreparedAt, result.PreparedAt);
            Assert.Equal(completed.CompletedAt, result.CompletedAt);
            Assert.Equal(completed.Items.ToArray(), result.Items.ToArray());
            Assert.Equal((1, 1), (result.SimulatedCount, result.SkippedCount));
        }
        Assert.True(replay.Replayed);
        Assert.True(rerun.Replayed);
        Assert.False(reread.Replayed);
        var pastEnd = await client.GetFromJsonAsync<StockAlertBatchView>(Url(tenant, "/" + reference + "?page=2"));
        Assert.NotNull(pastEnd);
        Assert.Equal((2, 1, 1), (pastEnd.SelectedCount, pastEnd.SimulatedCount, pastEnd.SkippedCount));
        Assert.Empty(pastEnd.Items);
        await AssertLocalAlertsAsync(tenant, 1);
    }

    [Fact]
    public async Task Concurrent_runs_of_overlapping_batches_consume_each_waitlist_request_only_once()
    {
        var (owner, tenant, _) = await fixture.CreateOwnerAsync();
        var (key, _) = await WebChatApiFixture.PublishChatAsync(owner, tenant);
        using var first = await JoinAsync(key);
        using var second = await JoinAsync(key);
        await PrepareAsync(owner, tenant, "shipment-a", 2);
        await PrepareAsync(owner, tenant, "shipment-b", 2);
        var races = await Task.WhenAll(RunAsync(owner, tenant, "shipment-a"), RunAsync(owner, tenant, "shipment-b"),
            RunAsync(owner, tenant, "shipment-a"), RunAsync(owner, tenant, "shipment-b"));
        var executed = races.Where(result => !result.Replayed).ToArray();
        Assert.Equal(2, executed.Length);
        Assert.Equal(2, executed.Sum(result => result.SimulatedCount));
        Assert.Equal(2, executed.Sum(result => result.SkippedCount));
        Assert.All(executed.SelectMany(run => run.Items).Where(row => row.Status == "skipped"),
            row => Assert.Equal("already_simulated", row.Reason));
        Assert.Equal(2, executed.SelectMany(run => run.Items).Where(row => row.Status == "simulated").Select(row => row.CustomerId).Distinct().Count());
        await AssertLocalAlertsAsync(tenant, 2);
    }

    [Fact]
    public async Task A_customer_merge_and_a_manual_simulation_after_preparation_are_rechecked_before_execution()
    {
        var (owner, tenant, _) = await fixture.CreateOwnerAsync();
        var (key, _) = await WebChatApiFixture.PublishChatAsync(owner, tenant);
        using var first = await JoinAsync(key);
        using var second = await JoinAsync(key);
        var batch = await PrepareAsync(owner, tenant, "adjusted-delivery", 2);
        var consumed = batch.Items[0].CustomerId;
        var merged = batch.Items[1].CustomerId;
        foreach (var action in new[] { "queue", "simulate" })
        {
            using var result = await owner.PostAsJsonAsync(WebChatApiFixture.Relative($"/api/tenants/{tenant}/marketing/stock-alerts/{action}"),
                new { customerId = consumed, variant = Variant });
            result.EnsureSuccessStatusCode();
        }
        var path = $"/api/tenants/{tenant}/customers/{merged}";
        using var source = await owner.GetAsync(WebChatApiFixture.Relative(path));
        using var merge = new HttpRequestMessage(HttpMethod.Post, WebChatApiFixture.Relative(path + "/merge"))
        {
            Content = JsonContent.Create(new { targetCustomerId = consumed }),
        };
        merge.Headers.IfMatch.Add(source.Headers.ETag!);
        using var response = await owner.SendAsync(merge);
        response.EnsureSuccessStatusCode();

        var final = await RunAsync(owner, tenant, batch.EventId);
        Assert.Equal((0, 2), (final.SimulatedCount, final.SkippedCount));
        Assert.All(final.Items, row => Assert.Equal("skipped", row.Status));
        Assert.Equal("already_simulated", final.Items.Single(row => row.CustomerId == consumed).Reason);
        Assert.Equal("customer_merged", final.Items.Single(row => row.CustomerId == merged).Reason);
        await AssertLocalAlertsAsync(tenant, 1);
    }

    [Fact]
    public async Task References_are_tenant_scoped_and_conflicting_updates_cannot_replace_the_original()
    {
        var (owner, tenant, _) = await fixture.CreateOwnerAsync();
        var (otherOwner, otherTenant, _) = await fixture.CreateOwnerAsync();
        const string reference = "Restock-ABC";
        await PrepareAsync(owner, tenant, reference, 0);
        foreach (var changed in new[] { new { variant = Variant, quantity = 1 }, new { variant = "RUN-39", quantity = 0 } })
        {
            using var conflict = await owner.PostAsJsonAsync(Url(tenant), new { eventId = reference, changed.variant, changed.quantity });
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            Assert.Equal("marketing.restock.conflict", (await conflict.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        }
        using var foreign = await otherOwner.GetAsync(Url(tenant, "/" + reference));
        using var invisible = await otherOwner.GetAsync(Url(otherTenant, "/" + reference));
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, invisible.StatusCode);
        var independent = await PrepareAsync(otherOwner, otherTenant, reference, 3, "RUN-40");
        Assert.Equal(("RUN-40", 3, false), (independent.Variant, independent.Quantity, independent.Replayed));
        var original = await RunAsync(owner, tenant, reference);
        Assert.Equal((Variant, 0, "completed"), (original.Variant, original.Quantity, original.Status));
        using var badReference = await owner.PostAsJsonAsync(Url(tenant), new { eventId = "..", variant = Variant, quantity = 1 });
        using var badQuantity = await owner.PostAsJsonAsync(Url(tenant), new { eventId = "bad", variant = Variant, quantity = -1 });
        using var missingQuantity = await owner.PostAsJsonAsync(Url(tenant), new { eventId = "missing", variant = Variant });
        using var invalidPage = await owner.GetAsync(Url(tenant, "/" + reference + "?page=0"));
        Assert.All(new[] { badReference, badQuantity, missingQuantity, invalidPage }, result => Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode));
    }

    [Fact]
    public async Task Batch_writes_require_all_three_permissions_and_antiforgery()
    {
        var (owner, tenant, _) = await fixture.CreateOwnerAsync();
        await PrepareAsync(owner, tenant, "stock-77", 0);
        using var viewer = await fixture.CreateRestrictedMemberAsync(tenant, "customers.view", "marketing.view");
        using var noDirectory = await fixture.CreateRestrictedMemberAsync(tenant, "marketing.manage", "marketing.view");
        using var noMarketing = await fixture.CreateRestrictedMemberAsync(tenant, "marketing.manage", "customers.view");
        using var manager = await fixture.CreateRestrictedMemberAsync(tenant, "customers.view", "marketing.view", "marketing.manage");
        foreach (var member in new[] { noDirectory, noMarketing, viewer })
        {
            using var read = await member.GetAsync(Url(tenant, "/stock-77"));
            using var prepare = await member.PostAsJsonAsync(Url(tenant), new { eventId = "new", variant = Variant, quantity = 1 });
            using var run = await member.PostAsync(Url(tenant, "/stock-77/run"), null);
            Assert.Equal(member == viewer ? HttpStatusCode.OK : HttpStatusCode.Forbidden, read.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, prepare.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, run.StatusCode);
        }
        manager.DefaultRequestHeaders.Remove(ApiAuthentication.AntiforgeryHeader);
        using var noToken = await manager.PostAsync(Url(tenant, "/stock-77/run"), null);
        Assert.Equal(HttpStatusCode.BadRequest, noToken.StatusCode);
        var untouched = await owner.GetFromJsonAsync<StockAlertBatchView>(Url(tenant, "/stock-77"));
        Assert.Equal("prepared", untouched?.Status);
    }

    [Fact]
    public async Task Purchase_and_reduced_stock_change_the_selected_recipients_at_run_time()
    {
        var (owner, tenant, _) = await fixture.CreateOwnerAsync();
        var (key, _) = await WebChatApiFixture.PublishChatAsync(owner, tenant);
        using var first = await JoinAsync(key);
        using var second = await JoinAsync(key);
        using var third = await JoinAsync(key);
        var prepared = await PrepareAsync(owner, tenant, "inventory-change", 3);
        var buyer = prepared.Items[0].CustomerId;
        var now = DateTimeOffset.UtcNow;
        var ledger = WebChatApiFixture.Relative($"/api/tenants/{tenant}/marketing/studio/events");
        using var purchase = await owner.PostAsJsonAsync(ledger, new { eventId = "order-1", customerId = buyer, subject = Variant,
            kind = "purchase-confirmed", occurredAt = now, data = new { reference = "sale-1", amount = 30, currency = "USD" } });
        purchase.EnsureSuccessStatusCode();
        using var inventory = await owner.PostAsJsonAsync(ledger, new { eventId = "stock-1", subject = Variant,
            kind = "inventory-updated", occurredAt = now, data = new { quantity = 1, expiresAt = now.AddHours(1) } });
        inventory.EnsureSuccessStatusCode();
        var result = await RunAsync(owner, tenant, prepared.EventId);
        Assert.Equal((1, 2), (result.SimulatedCount, result.SkippedCount));
        Assert.Equal("purchased", result.Items[0].Reason);
        Assert.Equal("simulated", result.Items[1].Status);
        Assert.Equal("insufficient_stock", result.Items[2].Reason);
    }

    [Fact]
    public async Task Marketing_replies_reach_one_team_thread_and_global_stop_blocks_another_pending_variant()
    {
        var (owner, tenant, _) = await fixture.CreateOwnerAsync();
        var (key, _) = await WebChatApiFixture.PublishChatAsync(owner, tenant);
        using var visitor = await JoinAsync(key);
        const string alternate = "RUN-39";
        using var extra = await visitor.PostAsJsonAsync(WebChatApiFixture.Relative($"/api/public/webchat/{key}/stock-waitlist/request"),
            new { variant = alternate, affirmativeConsent = true });
        extra.EnsureSuccessStatusCode();
        var first = await PrepareAsync(owner, tenant, "first", 1);
        var second = await PrepareAsync(owner, tenant, "second", 1, alternate);
        var customer = Assert.Single(first.Items).CustomerId;
        var replies = WebChatApiFixture.Relative($"/api/tenants/{tenant}/marketing/inbox/replies");
        var reply = new { source = "stock-batch", reference = first.EventId, customerId = customer, eventId = "reply-1", text = "When does the shop open?" };
        using var undelivered = await owner.PostAsJsonAsync(replies, reply);
        Assert.Equal(HttpStatusCode.NotFound, undelivered.StatusCode);
        await RunAsync(owner, tenant, first.EventId);
        using var received = await owner.PostAsJsonAsync(replies, reply);
        received.EnsureSuccessStatusCode();
        var saved = (await received.Content.ReadFromJsonAsync<MarketingReplyResult>())!;
        using var duplicate = await owner.PostAsJsonAsync(replies, reply);
        duplicate.EnsureSuccessStatusCode();
        Assert.Equal(saved with { Replayed = true }, await duplicate.Content.ReadFromJsonAsync<MarketingReplyResult>());
        using var stop = await owner.PostAsJsonAsync(replies, new { reply.source, reply.reference, reply.customerId, eventId = "reply-2", text = "STOP ALL" });
        stop.EnsureSuccessStatusCode();
        Assert.Equal(saved.ConversationId, (await stop.Content.ReadFromJsonAsync<MarketingReplyResult>())!.ConversationId);
        var conversation = WebChatApiFixture.Relative($"/api/tenants/{tenant}/conversations/{saved.ConversationId}");
        var details = await owner.GetFromJsonAsync<JsonElement>(conversation);
        Assert.Equal(first.EventId, details.GetProperty("marketingOrigin").GetProperty("name").GetString());
        var result = await RunAsync(owner, tenant, second.EventId);
        Assert.Equal("withdrawn", Assert.Single(result.Items).Reason);
        await AssertLocalAlertsAsync(tenant, 1);
    }

    [Fact]
    public async Task Workspace_emergency_stop_blocks_a_prepared_stock_batch_until_resumed()
    {
        var (owner, tenant, _) = await fixture.CreateOwnerAsync();
        var batch = await PrepareAsync(owner, tenant, "emergency", 0);
        var settings = WebChatApiFixture.Relative($"/api/tenants/{tenant}/marketing/studio/settings");
        using var stop = await owner.PostAsJsonAsync(settings, new { stopped = true });
        stop.EnsureSuccessStatusCode();
        using var blocked = await owner.PostAsync(Url(tenant, "/emergency/run"), null);
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        Assert.Equal("marketing.emergency.paused", (await blocked.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        using var resume = await owner.PostAsJsonAsync(settings, new { stopped = false });
        resume.EnsureSuccessStatusCode();
        Assert.Equal("completed", (await RunAsync(owner, tenant, batch.EventId)).Status);
    }

    [Fact]
    public async Task A_private_customer_preference_link_exposes_no_other_recipients_and_stops_pending_work()
    {
        var (owner, tenant, _) = await fixture.CreateOwnerAsync();
        var (key, _) = await WebChatApiFixture.PublishChatAsync(owner, tenant);
        using var visitor = await JoinAsync(key);
        using var otherRequest = await visitor.PostAsJsonAsync(WebChatApiFixture.Relative($"/api/public/webchat/{key}/stock-waitlist/request"),
            new { variant = "second-size", affirmativeConsent = true });
        otherRequest.EnsureSuccessStatusCode();
        var first = await PrepareAsync(owner, tenant, "receipt-preferences", 1);
        var pending = await PrepareAsync(owner, tenant, "alternate-preferences", 1, "second-size");
        var link = WebChatApiFixture.Relative($"/api/tenants/{tenant}/marketing/preferences/link");
        var recipient = new DeliveredRecipient("stock-batch", first.EventId, first.Items[0].CustomerId);
        using var premature = await owner.PostAsJsonAsync(link, recipient);
        Assert.Equal(HttpStatusCode.NotFound, premature.StatusCode);
        await RunAsync(owner, tenant, first.EventId);
        using var issued = await owner.PostAsJsonAsync(link, recipient);
        issued.EnsureSuccessStatusCode();
        var proof = (await issued.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        var read = WebChatApiFixture.Relative("/api/public/marketing/preferences/read");
        var withdraw = WebChatApiFixture.Relative("/api/public/marketing/preferences/withdraw");
        using var recipientBrowser = await fixture.CreateVisitorAsync();
        using var invalid = await recipientBrowser.PostAsJsonAsync(read, new { token = "unknown" });
        Assert.Equal(HttpStatusCode.NotFound, invalid.StatusCode);
        using var valid = await recipientBrowser.PostAsJsonAsync(read, new { token = proof });
        valid.EnsureSuccessStatusCode();
        var details = await valid.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(Variant, details.GetProperty("subject").GetString());
        Assert.False(details.TryGetProperty("customerId", out _));
        var action = new { token = proof, scope = "all", requestId = Guid.NewGuid() };
        for (int repeat = 0; repeat < 2; repeat++)
        {
            using var saved = await recipientBrowser.PostAsJsonAsync(withdraw, action);
            Assert.Equal(HttpStatusCode.NoContent, saved.StatusCode);
        }
        Assert.Equal("withdrawn", Assert.Single((await RunAsync(owner, tenant, pending.EventId)).Items).Reason);
        using var refreshed = await recipientBrowser.PostAsJsonAsync(read, new { token = proof });
        refreshed.EnsureSuccessStatusCode();
        Assert.Equal("all", (await refreshed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("lastChoice").GetString());
        await using var db = fixture.CreateDbContext();
        Assert.Equal(1, await db.Database.SqlQuery<int>($"""
            SELECT COUNT(*)::int AS "Value" FROM marketing_journey_events WHERE tenant_id={tenant} AND data->>'source'='customer-preference'
            """).SingleAsync());
    }

    private async Task<HttpClient> JoinAsync(string key)
    {
        var visitor = await fixture.CreateVisitorAsync();
        var path = $"/api/public/webchat/{key}/stock-waitlist";
        using var check = await visitor.GetAsync(WebChatApiFixture.Relative($"{path}?variant={Variant}"));
        check.EnsureSuccessStatusCode();
        using var joined = await visitor.PostAsJsonAsync(WebChatApiFixture.Relative(path + "/request"), new { variant = Variant, affirmativeConsent = true });
        joined.EnsureSuccessStatusCode();
        return visitor;
    }

    private static Uri Url(Guid tenant, string suffix = "") =>
        WebChatApiFixture.Relative($"/api/tenants/{tenant}/marketing/stock-alerts/batches{suffix}");

    private static async Task<StockAlertBatchView> PrepareAsync(HttpClient client, Guid tenant, string reference, int quantity, string variant = Variant)
    {
        using var response = await client.PostAsJsonAsync(Url(tenant), new { eventId = reference, variant, quantity });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<StockAlertBatchView>())!;
    }

    private static async Task<StockAlertBatchView> RunAsync(HttpClient client, Guid tenant, string reference)
    {
        using var response = await client.PostAsync(Url(tenant, "/" + reference + "/run"), null);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<StockAlertBatchView>())!;
    }

    private async Task AssertLocalAlertsAsync(Guid tenant, int expected)
    {
        await using var db = fixture.CreateDbContext();
        var simulated = await db.Database.SqlQuery<int>($"""
            SELECT COUNT(*)::int AS "Value" FROM marketing_stock_alert_events WHERE tenant_id = {tenant} AND action = 'simulated'
            """).SingleAsync();
        Assert.Equal(expected, simulated);
        var deliveries = await db.Database.SqlQuery<int>($"""
            SELECT COUNT(*)::int AS "Value" FROM whatsapp_deliveries WHERE tenant_id = {tenant}
            """).SingleAsync();
        Assert.Equal(0, deliveries);
    }
}
