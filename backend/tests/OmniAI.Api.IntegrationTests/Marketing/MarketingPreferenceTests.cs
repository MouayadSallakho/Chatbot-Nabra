using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OmniAI.Api.IntegrationTests.WebChat;
using OmniAI.Application.Marketing;

namespace OmniAI.Api.IntegrationTests.Marketing;

public sealed class MarketingPreferenceTests(WebChatApiFixture fixture) : IClassFixture<WebChatApiFixture>
{
    [Fact]
    public async Task Stop_all_from_a_delivered_message_preserves_the_proven_destination_and_replays_both_scopes_once()
    {
        var (owner, tenant, _) = await fixture.CreateOwnerAsync();
        async Task<T> PostAsync<T>(string part, object payload)
        {
            using var response = await owner.PostAsJsonAsync(WebChatApiFixture.Relative($"/api/tenants/{tenant}/marketing/{part}"), payload);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<T>())!;
        }
        var example = await PostAsync<StudioExample>("studio/examples/instagram-comment", new { reference = "prefs-origin" });
        var campaign = await PostAsync<CampaignView>("studio/campaigns",
            new CampaignSpec("Comment reply", example.Journey, example.Subject, example.Channel, "Local reply"));
        string path = $"studio/campaigns/{campaign.Id}";
        await PostAsync<CampaignView>(path + "/approve", new CampaignCommand(1));
        var delivered = Assert.Single((await PostAsync<CampaignReport>(path + "/run", new CampaignCommand(1))).Rows);
        Assert.Equal("delivered", delivered.Status);
        var link = await PostAsync<JsonElement>("preferences/link", new DeliveredRecipient("campaign", delivered.DeliveryId.ToString("D"), example.CustomerId));
        var token = link.GetProperty("token").GetString();
        using var visitor = await fixture.CreateVisitorAsync();
        var choice = new { token, scope = "all", requestId = Guid.NewGuid() };
        for (int i = 0; i < 2; i++)
        {
            using var saved = await visitor.PostAsJsonAsync(WebChatApiFixture.Relative("/api/public/marketing/preferences/withdraw"), choice);
            Assert.Equal(HttpStatusCode.NoContent, saved.StatusCode);
        }
        using var read = await visitor.PostAsJsonAsync(WebChatApiFixture.Relative("/api/public/marketing/preferences/read"), new { token });
        read.EnsureSuccessStatusCode();
        Assert.Equal("all", (await read.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("lastChoice").GetString());
        await using var db = fixture.CreateDbContext();
        var evidence = await db.Database.SqlQuery<string>($"""
            SELECT COALESCE(destination_key,'*') AS "Value" FROM marketing_journey_events
            WHERE tenant_id={tenant} AND customer_id={example.CustomerId} AND kind='consent-withdrawn'
            ORDER BY "Value"
            """).ToListAsync();
        Assert.Equal(2, evidence.Count);
        Assert.Contains("*", evidence);
        Assert.Contains(evidence, key => key.StartsWith("instagram:", StringComparison.Ordinal));
    }
}
