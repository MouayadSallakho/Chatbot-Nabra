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
