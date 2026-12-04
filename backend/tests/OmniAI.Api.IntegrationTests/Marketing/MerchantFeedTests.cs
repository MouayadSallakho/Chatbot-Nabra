using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using OmniAI.Api.IntegrationTests.WebChat;

namespace OmniAI.Api.IntegrationTests.Marketing;

public sealed class MerchantFeedTests(WebChatApiFixture fixture) : IClassFixture<WebChatApiFixture>
{
    [Fact]
    public async Task Signed_source_is_tenant_bound_idempotent_and_rejects_stale_stock_and_consent()
    {
        var (_, tenant, _) = await fixture.CreateOwnerAsync();
        var (_, other, _) = await fixture.CreateOwnerAsync();
        var secret = RandomNumberGenerator.GetBytes(32);
        await using var parent = fixture.CreateSecondInstance();
        await using var host = parent.WithWebHostBuilder(builder => builder.UseSetting($"Marketing:EventSources:{tenant:D}:KeyBase64", Convert.ToBase64String(secret)));
        using var client = host.CreateClient();
        var now = DateTimeOffset.UtcNow;
        var at = now.ToUnixTimeSeconds();
        var inventory = new { eventId = "stock-7", subject = "SHOE-42", kind = "inventory-updated", occurredAt = now,
            data = new { quantity = 2, revision = 7, expiresAt = now.AddHours(1) } };
        async Task<HttpResponseMessage> PostAsync(Guid destination, object value, long timestamp, byte[] key)
        {
            var raw = JsonSerializer.Serialize(value, JsonSerializerOptions.Web);
            string signedAt = timestamp.ToString(CultureInfo.InvariantCulture);
            var mac = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"v1\n{destination:D}\n{signedAt}\n{raw}"));
            using var request = new HttpRequestMessage(HttpMethod.Post, WebChatApiFixture.Relative($"/api/sources/marketing/{destination}/events"))
            { Content = new StringContent(raw, Encoding.UTF8, "application/json") };
            request.Headers.Add("X-Nabra-Timestamp", signedAt);
            request.Headers.Add("X-Nabra-Signature", Convert.ToHexString(mac));
            return await client.SendAsync(request);
        }
        using var wrong = await PostAsync(tenant, inventory, at, RandomNumberGenerator.GetBytes(32));
        using var expired = await PostAsync(tenant, inventory, at - 600, secret);
        using var foreign = await PostAsync(other, inventory, at, secret);
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, expired.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        using var first = await PostAsync(tenant, inventory, at, secret);
        first.EnsureSuccessStatusCode();
        Assert.True((await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("recorded").GetBoolean());
        using var replay = await PostAsync(tenant, inventory, at, secret);
        replay.EnsureSuccessStatusCode();
        Assert.False((await replay.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("recorded").GetBoolean());
        using var stale = await PostAsync(tenant, new { eventId = "stock-6", inventory.subject, inventory.kind, inventory.occurredAt,
            data = new { quantity = 4, revision = 6, inventory.data.expiresAt } }, at, secret);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using var consent = await PostAsync(tenant, new { eventId = "grant", customerId = Guid.NewGuid(), subject = "*",
            kind = "consent-granted", occurredAt = now, data = new { channel = "whatsapp", purpose = "stock-alert",
                identity = "local-id", evidence = "test", source = "form" } }, at, secret);
        Assert.Equal(HttpStatusCode.BadRequest, consent.StatusCode);
    }
}
