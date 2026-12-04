using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using OmniAI.Api.IntegrationTests.WebChat;
using OmniAI.Application.Marketing;
using OmniAI.Domain.Conversations;

namespace OmniAI.Api.IntegrationTests.Marketing;

public sealed class StockWaitlistPreviewTests(WebChatApiFixture fixture) : IClassFixture<WebChatApiFixture>
{
    [Fact]
    public async Task Exact_variant_preview_orders_real_requests_by_time_and_rechecks_exclusions_before_the_quantity_cutoff()
    {
        var (owner, tenant, _) = await fixture.CreateOwnerAsync();
        var (key, _) = await WebChatApiFixture.PublishChatAsync(owner, tenant, "Waitlist test shop");
        var left = await StartAsync(key);
        var first = await StartAsync(key);
        var second = await StartAsync(key);
        var simulated = await StartAsync(key);
        var rehearsal = await StartAsync(key);
        const string variant = "shoe-38";
        await VisitorAsync(left, variant, "request");
        await VisitorAsync(first, variant, "request");
        await VisitorAsync(second, variant, "request");
        await VisitorAsync(left, variant, "withdraw");
        await VisitorAsync(first, variant.ToUpperInvariant(), "request");
        await VisitorAsync(simulated, variant, "request");
        await StaffAsync(owner, tenant, simulated.Customer, variant, "queue");
        await StaffAsync(owner, tenant, simulated.Customer, variant, "simulate");
        await StaffAsync(owner, tenant, rehearsal.Customer, variant, "consent");
        await VisitorAsync(left, "shoe-39", "request");

        var preview = await PreviewAsync(owner, tenant, variant.ToUpperInvariant(), 1);
        Assert.Equal(5, preview.Total);
        Assert.Equal(1, preview.EligibleCount);
        Assert.Equal(4, preview.ExcludedCount);
        Assert.Equal(first.Customer, preview.Items[0].CustomerId);
        Assert.Null(preview.Items[0].Reason);
        var reasons = preview.Items.ToDictionary(r => r.CustomerId, r => r.Reason);
        Assert.Equal("withdrawn", reasons[left.Customer]);
        Assert.Equal("insufficient_stock", reasons[second.Customer]);
        Assert.Equal("already_simulated", reasons[simulated.Customer]);
        Assert.Equal("staff_simulation", reasons[rehearsal.Customer]);
        Assert.Equal(0, (await PreviewAsync(owner, tenant, variant, 0)).EligibleCount);
        Assert.Equal(2, (await PreviewAsync(owner, tenant, variant, 2)).EligibleCount);
        var pastEnd = await PreviewAsync(owner, tenant, variant, 1, 2);
        Assert.Empty(pastEnd.Items);
        Assert.Equal(5, pastEnd.Total);

        var otherSize = await PreviewAsync(owner, tenant, "shoe-39", 2);
        Assert.Equal(left.Customer, Assert.Single(otherSize.Items).CustomerId);
        var (otherOwner, otherTenant, _) = await fixture.CreateOwnerAsync();
        Assert.Empty((await PreviewAsync(otherOwner, otherTenant, variant, 100)).Items);
    }

    [Fact]
    public async Task Storefront_proof_is_bound_to_the_original_customer_and_cannot_be_attributed_to_staff()
    {
        var (owner, tenant, _) = await fixture.CreateOwnerAsync();
        var (key, _) = await WebChatApiFixture.PublishChatAsync(owner, tenant, "Stock proof");
        using var visitor = await fixture.CreateVisitorAsync();
        var url = $"/api/public/webchat/{key}/stock-waitlist";
        const string variant = "SHOE-PROOF-38";
        using var state = await visitor.GetAsync(WebChatApiFixture.Relative($"{url}?variant={variant}"));
        state.EnsureSuccessStatusCode();
        using var grant = await visitor.PostAsJsonAsync(WebChatApiFixture.Relative($"{url}/request"),
            new { variant, affirmativeConsent = true });
        grant.EnsureSuccessStatusCode();
        var differentCustomer = await StartAsync(key);
        await using var db = fixture.CreateDbContext();

        var origin = await db.Database.SqlQuery<string>(
            $"SELECT capture_method AS \"Value\" FROM marketing_stock_alert_events WHERE tenant_id = {tenant} AND variant_key = {variant}")
            .SingleAsync();
        Assert.Equal("storefront_visitor", origin);
        var wrongOwner = await Assert.ThrowsAsync<PostgresException>(() =>
            db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE marketing_stock_alert_events SET customer_id = {differentCustomer.Customer} WHERE tenant_id = {tenant} AND variant_key = {variant}"));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, wrongOwner.SqlState);
        var falseStaffAttribution = await Assert.ThrowsAsync<PostgresException>(() =>
            db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE marketing_stock_alert_events SET actor_id = {Guid.NewGuid()} WHERE tenant_id = {tenant} AND variant_key = {variant}"));
        Assert.Equal(PostgresErrorCodes.CheckViolation, falseStaffAttribution.SqlState);
    }

    [Fact]
    public async Task Preview_requires_both_directory_and_marketing_read_grants_and_valid_stock()
    {
        var (owner, tenant, _) = await fixture.CreateOwnerAsync();
        var staff = await fixture.CreateRestrictedMemberAsync(tenant, "marketing.view");
        var directory = await fixture.CreateRestrictedMemberAsync(tenant, "customers.view");
        var viewer = await fixture.CreateRestrictedMemberAsync(tenant, "marketing.view", "customers.view");
        var uri = PreviewUri(tenant, "sample", 1, 1);
        using var missingDirectory = await staff.GetAsync(uri);
        using var missingMarketing = await directory.GetAsync(uri);
        using var read = await viewer.GetAsync(uri);
        using var negative = await owner.GetAsync(PreviewUri(tenant, "sample", -1, 1));
        using var large = await owner.GetAsync(PreviewUri(tenant, "sample", 10_001, 1));
        using var badPage = await owner.GetAsync(PreviewUri(tenant, "sample", 1, 0));
        Assert.Equal(HttpStatusCode.Forbidden, missingDirectory.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, missingMarketing.StatusCode);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, negative.StatusCode);
        Assert.Equal(HttpStatusCode.OK, large.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, badPage.StatusCode);
    }

    private async Task<(Guid Customer, HttpClient Client, Guid Conversation)> StartAsync(string key)
    {
        var visitor = await fixture.CreateVisitorAsync();
        using var result = await visitor.PostAsync(WebChatApiFixture.Relative($"/api/public/webchat/{key}/conversations"), null);
        result.EnsureSuccessStatusCode();
        var id = (await result.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("conversationId").GetGuid();
        await using var db = fixture.CreateDbContext();
        var conversation = ConversationId.From(id);
        var customer = await db.Conversations.Where(c => c.Id == conversation).Select(c => c.CustomerId).SingleAsync();
        return (customer.Value, visitor, id);
    }

    private static async Task VisitorAsync((Guid Customer, HttpClient Client, Guid Conversation) visitor, string variant, string action)
    {
        using var result = await visitor.Client.PostAsJsonAsync(
            WebChatApiFixture.Relative($"/api/public/webchat/conversations/{visitor.Conversation}/stock-waitlist/{action}"),
            new { variant, affirmativeConsent = true });
        result.EnsureSuccessStatusCode();
    }

    private static async Task StaffAsync(HttpClient client, Guid tenant, Guid customerId, string variant, string action)
    {
        using var result = await client.PostAsJsonAsync(
            WebChatApiFixture.Relative($"/api/tenants/{tenant}/marketing/stock-alerts/{action}"),
            new { customerId, variant, affirmativeConsent = true });
        result.EnsureSuccessStatusCode();
    }

    private static Uri PreviewUri(Guid tenant, string variant, int quantity, int page) =>
        WebChatApiFixture.Relative($"/api/tenants/{tenant}/marketing/stock-alerts/waitlist?variant={variant}&quantity={quantity}&page={page}");

    private static async Task<StockWaitlistView> PreviewAsync(HttpClient client, Guid tenant, string variant, int quantity, int page = 1) =>
        await client.GetFromJsonAsync<StockWaitlistView>(PreviewUri(tenant, variant, quantity, page))
            ?? throw new InvalidOperationException("The staff preview returned no body.");
}
