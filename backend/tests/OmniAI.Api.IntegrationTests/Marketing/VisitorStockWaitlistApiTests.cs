using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OmniAI.Api.IntegrationTests.WebChat;
using OmniAI.Application.Marketing;
using OmniAI.Application.WebChat.Protection;
using OmniAI.Domain.Conversations;

namespace OmniAI.Api.IntegrationTests.Marketing;

public sealed class VisitorStockWaitlistApiTests(WebChatApiFixture fixture) : IClassFixture<WebChatApiFixture>
{
    [Fact]
    public async Task One_confirmed_size_is_private_and_a_replayed_request_cannot_undo_withdrawal()
    {
        var (owner, tenant, _) = await fixture.CreateOwnerAsync();
        var (key, _) = await WebChatApiFixture.PublishChatAsync(owner, tenant);
        using var visitor = await fixture.CreateVisitorAsync();
        using var stranger = await fixture.CreateVisitorAsync();
        var id = await StartAsync(visitor, key);
        var other = await StartAsync(stranger, key);

        using var missingConsent = await WriteAsync(visitor, id, "request", "shoe-38");
        Assert.Equal(HttpStatusCode.BadRequest, missingConsent.StatusCode);
        using var invalidSize = await WriteAsync(visitor, id, "request", new string('x', 65), true);
        Assert.Equal(HttpStatusCode.BadRequest, invalidSize.StatusCode);
        var requested = await ChangeAsync(visitor, id, "request", "shoe-38");
        Assert.Equal("granted", requested.GetProperty("consent").GetString());
        Assert.Equal(["consent", "variant"], requested.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal("granted", (await ChangeAsync(visitor, id, "request", " SHOE-38 ")).GetProperty("consent").GetString());
        Assert.Equal("none", await StateAsync(visitor, id, "shoe-39"));
        Assert.Equal("none", await StateAsync(stranger, other, "shoe-38"));

        using var crossRead = await stranger.GetAsync(Preview(id, "shoe-38"));
        using var crossWrite = await WriteAsync(stranger, id, "withdraw", "shoe-38");
        Assert.Equal(HttpStatusCode.NotFound, crossRead.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, crossWrite.StatusCode);
        Assert.Equal("granted", await StateAsync(visitor, id, "shoe-38"));

        await ChangeAsync(visitor, id, "withdraw", "shoe-38");
        await ChangeAsync(visitor, id, "request", "shoe-38");
        Assert.Equal("withdrawn", await StateAsync(visitor, id, "shoe-38"));
        var publicMessages = await visitor.GetFromJsonAsync<JsonElement>(
            WebChatApiFixture.Relative($"/api/public/webchat/conversations/{id}/messages"));
        Assert.Empty(publicMessages.GetProperty("items").EnumerateArray());

        var customer = await CustomerIdAsync(id);
        var staff = await owner.GetFromJsonAsync<JsonElement>(WebChatApiFixture.Relative(
            $"/api/tenants/{tenant}/marketing/stock-alerts?customerId={customer}&variant=shoe-38"));
        var history = staff.GetProperty("history").EnumerateArray().ToArray();
        Assert.Equal(2, history.Length);
        Assert.Equal(JsonValueKind.Null, history[0].GetProperty("actorId").ValueKind);
        Assert.NotEmpty(history[0].GetProperty("evidenceVersion").GetString()!);
    }

    [Fact]
    public async Task An_inactive_endpoint_still_accepts_opt_out_and_requires_antiforgery()
    {
        var (owner, tenant, _) = await fixture.CreateOwnerAsync();
        var (key, endpoint) = await WebChatApiFixture.PublishChatAsync(owner, tenant);
        using var visitor = await fixture.CreateVisitorAsync();
        var id = await StartAsync(visitor, key);
        await ChangeAsync(visitor, id, "request", "boot-36");

        var endpointUri = $"/api/tenants/{tenant}/website-chat/{endpoint}";
        using var state = await owner.GetAsync(WebChatApiFixture.Relative(endpointUri));
        using var disable = new HttpRequestMessage(HttpMethod.Post, WebChatApiFixture.Relative(endpointUri + "/disable"));
        disable.Headers.IfMatch.Add(state.Headers.ETag!);
        using var disabled = await owner.SendAsync(disable);
        disabled.EnsureSuccessStatusCode();

        using var closed = await WriteAsync(visitor, id, "request", "boot-37", true);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, closed.StatusCode);
        Assert.Equal("granted", await StateAsync(visitor, id, "boot-36"));
        await ChangeAsync(visitor, id, "withdraw", "boot-36");
        Assert.Equal("withdrawn", await StateAsync(visitor, id, "boot-36"));
        visitor.DefaultRequestHeaders.Remove(ApiAuthentication.AntiforgeryHeader);
        using var missingToken = await WriteAsync(visitor, id, "withdraw", "boot-36");
        Assert.Equal(HttpStatusCode.BadRequest, missingToken.StatusCode);
    }

    [Fact]
    public async Task Merging_two_customers_never_transfers_control_of_their_requests()
    {
        var (owner, tenant, _) = await fixture.CreateOwnerAsync();
        var (key, _) = await WebChatApiFixture.PublishChatAsync(owner, tenant);
        using var first = await fixture.CreateVisitorAsync();
        using var second = await fixture.CreateVisitorAsync();
        var sourceConversation = await StartAsync(first, key);
        var targetConversation = await StartAsync(second, key);
        await ChangeAsync(first, sourceConversation, "request", "boot-36");
        await ChangeAsync(second, targetConversation, "request", "boot-36");
        var source = await CustomerIdAsync(sourceConversation);
        var target = await CustomerIdAsync(targetConversation);
        var sourceUri = $"/api/tenants/{tenant}/customers/{source}";
        using var state = await owner.GetAsync(WebChatApiFixture.Relative(sourceUri));
        using var merge = new HttpRequestMessage(HttpMethod.Post, WebChatApiFixture.Relative(sourceUri + "/merge"))
        {
            Content = JsonContent.Create(new { targetCustomerId = target }),
        };
        merge.Headers.IfMatch.Add(state.Headers.ETag!);
        using var merged = await owner.SendAsync(merge);
        merged.EnsureSuccessStatusCode();

        var preview = await owner.GetFromJsonAsync<StockWaitlistView>(WebChatApiFixture.Relative(
            $"/api/tenants/{tenant}/marketing/stock-alerts/waitlist?variant=boot-36&quantity=2"));
        Assert.NotNull(preview);
        Assert.Equal("customer_merged", Assert.Single(preview.Items, row => row.CustomerId == source).Reason);
        Assert.Null(Assert.Single(preview.Items, row => row.CustomerId == target).Reason);

        using var refuseGrant = await WriteAsync(first, sourceConversation, "request", "boot-40", true);
        Assert.Equal(HttpStatusCode.NotFound, refuseGrant.StatusCode);
        await ChangeAsync(first, sourceConversation, "withdraw", "boot-36");
        Assert.Equal("granted", await StateAsync(second, targetConversation, "boot-36"));
    }

    [Fact]
    public async Task Repeated_waitlist_writes_obey_the_public_request_budget()
    {
        var (owner, tenant, _) = await fixture.CreateOwnerAsync();
        var (key, _) = await WebChatApiFixture.PublishChatAsync(owner, tenant);
        using var visitor = await fixture.CreateVisitorAsync(IPAddress.Parse("192.0.2.153"));
        var id = await StartAsync(visitor, key);
        var limit = new PublicChatProtectionOptions().RequestsPerClient.Limit;
        for (var i = 0; i < limit; i++)
        {
            using var accepted = await WriteAsync(visitor, id, "request", "boot-39", true);
            accepted.EnsureSuccessStatusCode();
        }

        using var throttled = await WriteAsync(visitor, id, "request", "boot-39", true);
        Assert.Equal(HttpStatusCode.TooManyRequests, throttled.StatusCode);
        Assert.NotNull(throttled.Headers.RetryAfter);
        Assert.Equal("granted", await StateAsync(visitor, id, "boot-39"));
    }

    private async Task<Guid> CustomerIdAsync(Guid conversationId)
    {
        await using var db = fixture.CreateDbContext();
        return (await db.Conversations.SingleAsync(c => c.Id == ConversationId.From(conversationId))).CustomerId.Value;
    }

    private static async Task<Guid> StartAsync(HttpClient client, string key)
    {
        using var result = await client.PostAsync(WebChatApiFixture.Relative($"/api/public/webchat/{key}/conversations"), null);
        result.EnsureSuccessStatusCode();
        return (await result.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("conversationId").GetGuid();
    }

    private static Uri Preview(Guid conversation, string variant) =>
        WebChatApiFixture.Relative($"/api/public/webchat/conversations/{conversation}/stock-waitlist?variant={Uri.EscapeDataString(variant)}");

    private static async Task<string?> StateAsync(HttpClient client, Guid conversation, string variant)
    {
        using var result = await client.GetAsync(Preview(conversation, variant));
        result.EnsureSuccessStatusCode();
        Assert.True(result.Headers.CacheControl?.NoStore);
        return (await result.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("consent").GetString();
    }

    private static Task<HttpResponseMessage> WriteAsync(HttpClient client, Guid conversation, string action, string variant, bool affirmativeConsent = false)
        => client.PostAsJsonAsync(WebChatApiFixture.Relative($"/api/public/webchat/conversations/{conversation}/stock-waitlist/{action}"),
            new { variant, affirmativeConsent });

    private static async Task<JsonElement> ChangeAsync(HttpClient client, Guid conversation, string action, string variant)
    {
        using var result = await WriteAsync(client, conversation, action, variant, true);
        result.EnsureSuccessStatusCode();
        return await result.Content.ReadFromJsonAsync<JsonElement>();
    }
}
