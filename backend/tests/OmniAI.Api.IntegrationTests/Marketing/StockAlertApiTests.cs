using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OmniAI.Api.IntegrationTests.WebChat;
using OmniAI.Application.Marketing;
using OmniAI.Domain.Tenants;

namespace OmniAI.Api.IntegrationTests.Marketing;

public sealed class StockAlertApiTests(WebChatApiFixture fixture) : IClassFixture<WebChatApiFixture>
{
    [Fact]
    public async Task Withdrawing_while_pending_cancels_the_alert_and_preserves_support()
    {
        var (owner, tenantId, ownerId) = await fixture.CreateOwnerAsync();
        var (customerId, visitor, conversationId) = await CreateCustomerAsync(owner, tenantId);
        const string variant = "shoe-38";

        using var unconfirmed = await PostAsync(owner, tenantId, customerId, variant, "consent");
        Assert.Equal(HttpStatusCode.BadRequest, unconfirmed.StatusCode);
        var problem = await unconfirmed.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("marketing.consent.required", problem.GetProperty("code").GetString());
        var ineligible = await ActAsync(owner, tenantId, customerId, variant, "queue");
        Assert.Equal("consent_required", ineligible.Reason);
        Assert.Empty(ineligible.History);

        var granted = await ActAsync(owner, tenantId, customerId, variant, "consent", true);
        var evidence = Assert.Single(granted.History);
        Assert.Equal(ownerId, evidence.ActorId);
        Assert.False(string.IsNullOrWhiteSpace(evidence.EvidenceVersion));
        Assert.Equal("pending", (await ActAsync(owner, tenantId, customerId, variant, "queue")).Delivery);
        await ActAsync(owner, tenantId, customerId, variant, "withdraw");
        await ActAsync(owner, tenantId, customerId, variant, "consent", true);
        await ActAsync(owner, tenantId, customerId, variant, "simulate");

        var final = await ReadAsync(owner, tenantId, customerId, variant);
        Assert.Equal("withdrawn", final.Consent);
        Assert.Equal("cancelled", final.Delivery);
        Assert.Equal("withdrawn", final.Reason);
        Assert.Equal(["granted", "queued", "withdrawn"], final.History.Select(e => e.Action));

        using var support = await visitor.PostAsJsonAsync(
            WebChatApiFixture.Relative($"/api/public/webchat/conversations/{conversationId}/messages"),
            new { clientMessageId = "support-after-withdrawal", text = "Can you help me with my order?" });
        Assert.Equal(HttpStatusCode.OK, support.StatusCode);
    }

    [Fact]
    public async Task Concurrent_queue_and_run_retries_simulate_only_the_requested_variant_once()
    {
        var (owner, tenantId, _) = await fixture.CreateOwnerAsync();
        var (customerId, _, _) = await CreateCustomerAsync(owner, tenantId);
        await ActAsync(owner, tenantId, customerId, "Coat-42", "consent", true);
        var other = await ActAsync(owner, tenantId, customerId, "coat-40", "queue");
        Assert.Equal("none", other.Delivery);
        Assert.Empty(other.History);

        foreach (string action in new[] { "queue", "simulate" })
        {
            await Task.WhenAll(
                ActAsync(owner, tenantId, customerId, "coat-42", action),
                ActAsync(owner, tenantId, customerId, "COAT-42", action));
        }

        var state = await ReadAsync(owner, tenantId, customerId, "coat-42");
        Assert.Equal("simulated", state.Delivery);
        Assert.Equal(["granted", "queued", "simulated"], state.History.Select(e => e.Action));
        var replay = await ActAsync(owner, tenantId, customerId, "coat-42", "consent", true);
        Assert.Equal("simulated", replay.Delivery);
        Assert.Equal(3, replay.History.Count);

        await using var db = fixture.CreateDbContext();
        var tenant = TenantId.From(tenantId);
        Assert.False(await db.WhatsAppDeliveries.AnyAsync(delivery => delivery.TenantId == tenant));
    }

    [Fact]
    public async Task Permissions_and_workspace_scope_apply_to_reads_and_writes()
    {
        var (owner, tenantId, _) = await fixture.CreateOwnerAsync();
        var (customerId, _, _) = await CreateCustomerAsync(owner, tenantId);
        var reader = await fixture.CreateRestrictedMemberAsync(tenantId, "marketing.view");
        var support = await fixture.CreateRestrictedMemberAsync(tenantId, "customers.view", "conversations.reply");
        var (otherOwner, otherTenant, _) = await fixture.CreateOwnerAsync();
        const string variant = "glove-9";

        var anonymous = await fixture.CreateVisitorAsync();
        using var mustSignIn = await anonymous.GetAsync(Preview(tenantId, customerId, variant));
        Assert.Equal(HttpStatusCode.Unauthorized, mustSignIn.StatusCode);
        Assert.Equal("none", (await ReadAsync(reader, tenantId, customerId, variant)).Consent);
        using var noWrite = await PostAsync(reader, tenantId, customerId, variant, "consent", true);
        Assert.Equal(HttpStatusCode.Forbidden, noWrite.StatusCode);
        using var noRead = await support.GetAsync(Preview(tenantId, customerId, variant));
        Assert.Equal(HttpStatusCode.Forbidden, noRead.StatusCode);
        using var foreignTenant = await otherOwner.GetAsync(Preview(tenantId, customerId, variant));
        Assert.Equal(HttpStatusCode.NotFound, foreignTenant.StatusCode);
        using var foreignCustomer = await PostAsync(otherOwner, otherTenant, customerId, variant, "consent", true);
        Assert.Equal(HttpStatusCode.NotFound, foreignCustomer.StatusCode);
        using var foreignRead = await otherOwner.GetAsync(Preview(otherTenant, customerId, variant));
        Assert.Equal(HttpStatusCode.NotFound, foreignRead.StatusCode);
        using var invalidVariant = await PostAsync(owner, tenantId, customerId, new string('a', 65), "consent", true);
        Assert.Equal(HttpStatusCode.BadRequest, invalidVariant.StatusCode);

        owner.DefaultRequestHeaders.Remove(ApiAuthentication.AntiforgeryHeader);
        using var missingCsrf = await PostAsync(owner, tenantId, customerId, variant, "consent", true);
        Assert.Equal(HttpStatusCode.BadRequest, missingCsrf.StatusCode);
        Assert.Empty((await ReadAsync(reader, tenantId, customerId, variant)).History);
    }

    private async Task<(Guid CustomerId, HttpClient Visitor, Guid ConversationId)> CreateCustomerAsync(
        HttpClient owner, Guid tenantId)
    {
        var (key, _) = await WebChatApiFixture.PublishChatAsync(owner, tenantId, "Sample shop");
        var visitor = await fixture.CreateVisitorAsync();
        using var started = await visitor.PostAsync(
            WebChatApiFixture.Relative($"/api/public/webchat/{key}/conversations"), content: null);
        started.EnsureSuccessStatusCode();
        var conversation = await started.Content.ReadFromJsonAsync<JsonElement>();
        var directory = await owner.GetFromJsonAsync<JsonElement>(
            WebChatApiFixture.Relative($"/api/tenants/{tenantId}/customers"));
        return (directory.GetProperty("items")[0].GetProperty("id").GetGuid(), visitor,
            conversation.GetProperty("conversationId").GetGuid());
    }

    private static Uri Preview(Guid tenantId, Guid customerId, string variant) =>
        WebChatApiFixture.Relative($"/api/tenants/{tenantId}/marketing/stock-alerts?customerId={customerId}&variant={variant}");

    private static async Task<StockAlertView> ReadAsync(HttpClient client, Guid tenantId, Guid customerId, string variant) =>
        await client.GetFromJsonAsync<StockAlertView>(Preview(tenantId, customerId, variant))
            ?? throw new InvalidOperationException("The preview was empty.");

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, Guid tenantId, Guid customerId,
        string variant, string action, bool affirmativeConsent = false) =>
        client.PostAsJsonAsync(WebChatApiFixture.Relative($"/api/tenants/{tenantId}/marketing/stock-alerts/{action}"),
            new { customerId, variant, affirmativeConsent });

    private static async Task<StockAlertView> ActAsync(HttpClient client, Guid tenantId, Guid customerId,
        string variant, string action, bool affirmativeConsent = false)
    {
        using var result = await PostAsync(client, tenantId, customerId, variant, action, affirmativeConsent);
        result.EnsureSuccessStatusCode();
        return await result.Content.ReadFromJsonAsync<StockAlertView>()
            ?? throw new InvalidOperationException("The action returned no state.");
    }
}
