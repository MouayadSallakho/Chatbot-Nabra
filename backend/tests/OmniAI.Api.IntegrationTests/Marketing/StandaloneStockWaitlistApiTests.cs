using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OmniAI.Api.IntegrationTests.WebChat;
using OmniAI.Application.Marketing;
using OmniAI.Domain.Tenants;

namespace OmniAI.Api.IntegrationTests.Marketing;

public sealed class StandaloneStockWaitlistApiTests(WebChatApiFixture fixture) : IClassFixture<WebChatApiFixture>
{
    private const string Cookie = "nabra.stock-waitlist";

    [Fact]
    public async Task Parallel_requests_create_one_waitlist_customer_without_opening_support_and_a_later_chat_reuses_them()
    {
        var (owner, tenant, _) = await fixture.CreateOwnerAsync();
        var (key, _) = await WebChatApiFixture.PublishChatAsync(owner, tenant);
        using var visitor = await fixture.CreateVisitorAsync();
        using var first = await visitor.GetAsync(Url(key, "?variant=shirt-40"));
        Assert.Equal("none", await ConsentAsync(first));
        var issued = WebChatApiFixture.ReadSetCookie(first, Cookie)!;
        Assert.Contains("httponly", issued, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", issued, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"/api/public/webchat/{key};", issued, StringComparison.Ordinal);
        Assert.Equal((0, 0), await RowCountsAsync(tenant));

        using var unconfirmed = await PostAsync(visitor, key, "request", "shirt-40", false);
        Assert.Equal(HttpStatusCode.BadRequest, unconfirmed.StatusCode);
        using var invalidSize = await PostAsync(visitor, key, "request", new string('x', 65));
        Assert.Equal(HttpStatusCode.BadRequest, invalidSize.StatusCode);
        Assert.Equal((0, 0), await RowCountsAsync(tenant));

        var concurrent = await Task.WhenAll(PostAsync(visitor, key, "request", "shirt-40"), PostAsync(visitor, key, "request", "shirt-40"));
        foreach (var response in concurrent)
        {
            using (response) { Assert.Equal("granted", await ConsentAsync(response)); }
        }
        Assert.Equal((1, 0), await RowCountsAsync(tenant));
        var preview = await owner.GetFromJsonAsync<StockWaitlistView>(WebChatApiFixture.Relative(
            $"/api/tenants/{tenant}/marketing/stock-alerts/waitlist?variant=shirt-40&quantity=1"));
        var eligible = Assert.Single(preview!.Items);
        Assert.Null(eligible.Reason);

        using var realChat = await visitor.PostAsync(WebChatApiFixture.Relative($"/api/public/webchat/{key}/conversations"), null);
        realChat.EnsureSuccessStatusCode();
        Assert.Equal((1, 1), await RowCountsAsync(tenant));
        await using var db = fixture.CreateDbContext();
        var conversation = await db.Conversations.SingleAsync(c => c.TenantId == TenantId.From(tenant));
        Assert.Equal(eligible.CustomerId, conversation.CustomerId.Value);
        var messages = await visitor.GetFromJsonAsync<JsonElement>(WebChatApiFixture.Relative(
            $"/api/public/webchat/conversations/{conversation.Id.Value}/messages"));
        Assert.Empty(messages.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task A_skipped_lookup_commits_nothing_and_a_separate_browser_or_different_business_cannot_withdraw()
    {
        var (owner, tenant, _) = await fixture.CreateOwnerAsync();
        var (key, _) = await WebChatApiFixture.PublishChatAsync(owner, tenant);
        var (otherOwner, otherTenant, _) = await fixture.CreateOwnerAsync();
        var (otherKey, _) = await WebChatApiFixture.PublishChatAsync(otherOwner, otherTenant);
        using var visitor = await fixture.CreateVisitorAsync();
        using var fresh = await PostAsync(visitor, key, "request", "shoe-42");
        Assert.Equal(HttpStatusCode.PreconditionRequired, fresh.StatusCode);
        Assert.Equal((0, 0), await RowCountsAsync(tenant));
        var protectedCookie = WebChatApiFixture.ReadCookie(fresh, Cookie);
        Assert.NotEmpty(protectedCookie!);
        using var joined = await PostAsync(visitor, key, "request", "shoe-42");
        Assert.Equal("granted", await ConsentAsync(joined));

        using var stranger = await fixture.CreateVisitorAsync();
        using var empty = await stranger.GetAsync(Url(key, "?variant=shoe-42"));
        Assert.Equal("none", await ConsentAsync(empty));
        using var attempted = await PostAsync(stranger, key, "withdraw", "shoe-42");
        Assert.Equal("none", await ConsentAsync(attempted));

        using var wrongLink = new HttpRequestMessage(HttpMethod.Get, Url(otherKey, "?variant=shoe-42"));
        wrongLink.Headers.Add("Cookie", $"{Cookie}={protectedCookie}");
        using var crossed = await visitor.SendAsync(wrongLink);
        Assert.Equal("none", await ConsentAsync(crossed));
        using var safe = await visitor.GetAsync(Url(key, "?variant=shoe-42"));
        Assert.Equal("granted", await ConsentAsync(safe));
        Assert.Equal((0, 0), await RowCountsAsync(otherTenant));
    }

    [Fact]
    public async Task Opt_out_remains_available_after_a_link_closes_and_delayed_replays_cannot_restore_consent()
    {
        var (owner, tenant, _) = await fixture.CreateOwnerAsync();
        var (key, endpoint) = await WebChatApiFixture.PublishChatAsync(owner, tenant);
        using var visitor = await fixture.CreateVisitorAsync();
        using var initial = await visitor.GetAsync(Url(key, "?variant=dress-s"));
        initial.EnsureSuccessStatusCode();
        using var granted = await PostAsync(visitor, key, "request", "dress-s");
        Assert.Equal("granted", await ConsentAsync(granted));
        using var optOut = await PostAsync(visitor, key, "withdraw", "dress-s");
        Assert.Equal("withdrawn", await ConsentAsync(optOut));
        using var delayed = await PostAsync(visitor, key, "request", "dress-s");
        Assert.Equal("withdrawn", await ConsentAsync(delayed));
        using var second = await PostAsync(visitor, key, "request", "dress-m");
        Assert.Equal("granted", await ConsentAsync(second));
        var endpointUri = $"/api/tenants/{tenant}/website-chat/{endpoint}";
        using var state = await owner.GetAsync(WebChatApiFixture.Relative(endpointUri));
        using var disable = new HttpRequestMessage(HttpMethod.Post, WebChatApiFixture.Relative(endpointUri + "/disable"));
        disable.Headers.IfMatch.Add(state.Headers.ETag!);
        using var disabled = await owner.SendAsync(disable);
        disabled.EnsureSuccessStatusCode();
        using var closed = await PostAsync(visitor, key, "request", "dress-l");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, closed.StatusCode);
        using var existing = await visitor.GetAsync(Url(key, "?variant=dress-m"));
        Assert.Equal("granted", await ConsentAsync(existing));
        using var withdrawn = await PostAsync(visitor, key, "withdraw", "dress-m");
        Assert.Equal("withdrawn", await ConsentAsync(withdrawn));
        visitor.DefaultRequestHeaders.Remove(ApiAuthentication.AntiforgeryHeader);
        using var noCsrf = await PostAsync(visitor, key, "withdraw", "dress-m");
        Assert.Equal(HttpStatusCode.BadRequest, noCsrf.StatusCode);
        Assert.Equal((1, 0), await RowCountsAsync(tenant));
    }

    [Fact]
    public async Task Starting_support_after_a_customer_merge_never_transfers_the_visitors_identity()
    {
        var (owner, tenant, _) = await fixture.CreateOwnerAsync();
        var (key, _) = await WebChatApiFixture.PublishChatAsync(owner, tenant);
        using var visitor = await fixture.CreateVisitorAsync();
        using var initial = await visitor.GetAsync(Url(key, "?variant=dress-s"));
        initial.EnsureSuccessStatusCode();
        using var granted = await PostAsync(visitor, key, "request", "dress-s");
        Assert.Equal("granted", await ConsentAsync(granted));
        using var other = await fixture.CreateVisitorAsync();
        using var existingChat = await other.PostAsync(WebChatApiFixture.Relative($"/api/public/webchat/{key}/conversations"), null);
        existingChat.EnsureSuccessStatusCode();
        await using var db = fixture.CreateDbContext();
        var tenantId = TenantId.From(tenant);
        var target = (await db.Conversations.SingleAsync(c => c.TenantId == tenantId)).CustomerId;
        var original = (await db.Customers.SingleAsync(c => c.TenantId == tenantId && c.Id != target)).Id;
        var sourceUri = $"/api/tenants/{tenant}/customers/{original.Value}";
        using var source = await owner.GetAsync(WebChatApiFixture.Relative(sourceUri));
        using var merge = new HttpRequestMessage(HttpMethod.Post, WebChatApiFixture.Relative(sourceUri + "/merge"))
        {
            Content = JsonContent.Create(new { targetCustomerId = target.Value }),
        };
        merge.Headers.IfMatch.Add(source.Headers.ETag!);
        using var merged = await owner.SendAsync(merge);
        merged.EnsureSuccessStatusCode();

        using var started = await visitor.PostAsync(WebChatApiFixture.Relative($"/api/public/webchat/{key}/conversations"), null);
        started.EnsureSuccessStatusCode();
        var conversationId = (await started.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("conversationId").GetGuid();
        var conversation = await db.Conversations.FindAsync(OmniAI.Domain.Conversations.ConversationId.From(conversationId));
        Assert.NotNull(conversation);
        Assert.NotEqual(target, conversation.CustomerId);
        Assert.NotEqual(original, conversation.CustomerId);
        using var optOut = await PostAsync(visitor, key, "withdraw", "dress-s");
        Assert.Equal("withdrawn", await ConsentAsync(optOut));
    }

    private async Task<(int Customers, int Conversations)> RowCountsAsync(Guid tenant)
    {
        var id = TenantId.From(tenant);
        await using var db = fixture.CreateDbContext();
        return (await db.Customers.CountAsync(c => c.TenantId == id), await db.Conversations.CountAsync(c => c.TenantId == id));
    }

    private static Uri Url(string key, string suffix) => WebChatApiFixture.Relative($"/api/public/webchat/{key}/stock-waitlist{suffix}");

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string key, string action, string variant, bool affirmativeConsent = true) =>
        client.PostAsJsonAsync(Url(key, "/" + action), new { variant, affirmativeConsent });

    private static async Task<string?> ConsentAsync(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.CacheControl?.NoStore);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(["consent", "variant"], body.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        return body.GetProperty("consent").GetString();
    }
}
