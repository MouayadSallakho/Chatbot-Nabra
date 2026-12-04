using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OmniAI.Api.IntegrationTests.WebChat;
using OmniAI.Application.Marketing;
using OmniAI.Application.Marketing.Journeys;
using OmniAI.Domain.Tenants;

namespace OmniAI.Api.IntegrationTests.Marketing;

public sealed class StorefrontCampaignConsentTests(WebChatApiFixture fixture) : IClassFixture<WebChatApiFixture>
{
    [Fact]
    public async Task Private_choices_become_independent_campaigns_and_withdrawal_wins_before_stock_dispatch()
    {
        var (owner, tenant, _) = await fixture.CreateOwnerAsync();
        var (key, _) = await WebChatApiFixture.PublishChatAsync(owner, tenant);
        const string sku = "SHIRT-42";
        const string welcome = "store-welcome";
        string studio = $"/api/tenants/{tenant}/marketing/studio";
        var consentPath = Public(key, "/campaign-consent");
        var read = Public(key, "/campaign-consent?variant=shirt-42");
        using var visitor = await fixture.CreateVisitorAsync();
        using var second = await fixture.CreateVisitorAsync();
        var yesStock = new StorefrontCampaignChoice(sku, Guid.NewGuid(), true, false, "ar", "Asia/Damascus");
        Assert.Equal(HttpStatusCode.NotFound, (await visitor.GetAsync(read)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await visitor.PostAsJsonAsync(consentPath, yesStock)).StatusCode);
        foreach (var browser in new[] { visitor, second })
        {
            (await browser.GetAsync(Public(key, "?variant=shirt-42"))).EnsureSuccessStatusCode();
            (await browser.PostAsJsonAsync(Public(key, "/request"), new { variant = sku, affirmativeConsent = true })).EnsureSuccessStatusCode();
            Assert.Equal(new(false, false), await browser.GetFromJsonAsync<StorefrontCampaignConsent>(read));
        }
        var posts = await Task.WhenAll(visitor.PostAsJsonAsync(consentPath, yesStock), visitor.PostAsJsonAsync(consentPath, yesStock));
        foreach (var response in posts) { Assert.Equal(new(true, false), await Receipt(response)); }
        Assert.Equal(HttpStatusCode.Conflict, (await visitor.PostAsJsonAsync(consentPath, yesStock with { WelcomeOffers = true })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await visitor.PostAsJsonAsync(consentPath, yesStock with { Variant = "SHIRT-43" })).StatusCode);
        var yesWelcome = yesStock with { EventId = Guid.NewGuid(), StockAlert = false, WelcomeOffers = true };
        Assert.Equal(new(true, true), await Receipt(await visitor.PostAsJsonAsync(consentPath, yesWelcome)));
        Assert.Equal(new(true, true), await visitor.GetFromJsonAsync<StorefrontCampaignConsent>(read));
        Assert.Equal(new(true, false), await Receipt(await second.PostAsJsonAsync(consentPath, yesStock with { EventId = Guid.NewGuid() })));
        Assert.Equal(new(true, false), await second.GetFromJsonAsync<StorefrontCampaignConsent>(read));

        var now = DateTimeOffset.UtcNow;
        var facts = (await owner.GetFromJsonAsync<List<JourneyEvent>>(Relative(studio + "/events")))!;
        Assert.Equal(2, facts.Count(e => e.Kind == "stock-requested" && e.Subject == sku));
        var subscribed = Assert.Single(facts, e => e.Kind == "subscribed");
        Assert.Equal(welcome, subscribed.Subject);
        var grants = facts.Where(e => e.Kind == "consent-granted").ToArray();
        Assert.Equal(3, grants.Length);
        Assert.All(grants, g =>
        {
            Assert.Equal("whatsapp", g.Data.Channel);
            Assert.Equal("ar", g.Data.Language);
            Assert.Equal("Asia/Damascus", g.Data.TimeZone);
            Assert.StartsWith("storefront-sim-", g.Data.Identity, StringComparison.Ordinal);
            Assert.NotNull(g.Data.Evidence);
        });
        var grant = grants[0];
        using var forged = await owner.PostAsJsonAsync(Relative(studio + "/events"), grant with
        { EventId = "staff-forgery", Data = grant.Data with { Source = "staff" } });
        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        using var substituted = await owner.PostAsJsonAsync(Relative(studio + "/events"), grant with
        { EventId = "substitute-forgery", Data = grant.Data with { Source = "staff", Identity = "alternate-address" } });
        Assert.Equal(HttpStatusCode.BadRequest, substituted.StatusCode);

        foreach (string subject in new[] { sku, welcome })
        {
            await FactAsync(subject, "template-approved", new() { Channel = "whatsapp", Purpose = "marketing", Reference = "local-template-v1", Language = "ar" });
        }
        await FactAsync(sku, "inventory-updated", new() { Quantity = 2, ExpiresAt = now.AddDays(1) });
        await FactAsync(welcome, "offer-published", new() { Reference = "welcome-v1", ExpiresAt = now.AddDays(1) });
        var stockCampaign = await Prepare("back-in-stock", sku, 2);
        var welcomeCampaign = await Prepare("welcome-offer", welcome, 1);
        (await visitor.PostAsJsonAsync(Public(key, "/withdraw"), new { variant = sku })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NotFound, (await visitor.PostAsJsonAsync(consentPath, yesStock)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await visitor.GetAsync(read)).StatusCode);
        var after = await owner.GetFromJsonAsync<CampaignPreview>(Relative(studio + $"/campaigns/{stockCampaign.Id}/preview"));
        Assert.Equal(1, after!.Eligible);
        Assert.Equal("withdrawn", Assert.Single(after.Rows, r => r.CustomerId == subscribed.CustomerId).Reason);
        var stockRun = await Run(stockCampaign);
        Assert.Equal((1, 1), (stockRun.Delivered, stockRun.Skipped));
        var welcomeRun = await Run(welcomeCampaign);
        Assert.Equal(1, welcomeRun.Delivered);
        Assert.Equal(subscribed.CustomerId, Assert.Single(welcomeRun.Rows).CustomerId);
        Assert.Equal(new(false, false), await second.GetFromJsonAsync<StorefrontCampaignConsent>(read));
        Assert.Equal(new(false, false), await Receipt(await second.PostAsJsonAsync(consentPath, yesStock with { EventId = Guid.NewGuid() })));
        var latest = (await owner.GetFromJsonAsync<List<JourneyEvent>>(Relative(studio + "/events")))!;
        Assert.Equal(2, latest.Count(e => e.Subject == sku && e.Kind == "stock-requested"));
        Assert.Equal("stock-alert", Assert.Single(latest, e => e.Kind == "consent-withdrawn").Data.Purpose);

        async Task FactAsync(string subject, string kind, JourneyEventData data)
        {
            using var response = await owner.PostAsJsonAsync(Relative(studio + "/events"), new JourneyEvent(Guid.NewGuid().ToString("N"), null, subject, kind, now, data));
            response.EnsureSuccessStatusCode();
        }
        async Task<CampaignView> Prepare(string journey, string subject, int expected)
        {
            var created = await owner.PostAsJsonAsync(Relative(studio + "/campaigns"), new CampaignSpec(subject, journey, subject, "whatsapp",
                "رسالة تجريبية", TemplateApproved: true));
            created.EnsureSuccessStatusCode();
            var campaign = (await created.Content.ReadFromJsonAsync<CampaignView>())!;
            var preview = await owner.GetFromJsonAsync<CampaignPreview>(Relative(studio + $"/campaigns/{campaign.Id}/preview"));
            Assert.Equal(expected, preview!.Eligible);
            (await owner.PostAsJsonAsync(Relative(studio + $"/campaigns/{campaign.Id}/approve"), new CampaignCommand(campaign.Version))).EnsureSuccessStatusCode();
            return campaign;
        }
        async Task<CampaignReport> Run(CampaignView campaign)
        {
            using var response = await owner.PostAsJsonAsync(Relative(studio + $"/campaigns/{campaign.Id}/run"), new CampaignCommand(campaign.Version));
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<CampaignReport>())!;
        }
    }

    [Fact]
    public async Task Replaying_an_earlier_choice_after_welcome_opt_out_returns_current_preferences()
    {
        var (owner, tenant, _) = await fixture.CreateOwnerAsync();
        var (key, _) = await WebChatApiFixture.PublishChatAsync(owner, tenant);
        using var visitor = await fixture.CreateVisitorAsync();
        (await visitor.GetAsync(Public(key, "?variant=BLUE"))).EnsureSuccessStatusCode();
        (await visitor.PostAsJsonAsync(Public(key, "/request"), new { variant = "BLUE", affirmativeConsent = true })).EnsureSuccessStatusCode();
        var both = new StorefrontCampaignChoice("BLUE", Guid.NewGuid(), true, true, "en", "UTC");
        Assert.Equal(new(true, true), await Receipt(await visitor.PostAsJsonAsync(Public(key, "/campaign-consent"), both)));
        await using var db = fixture.CreateDbContext();
        var customer = (await db.Customers.SingleAsync(c => c.TenantId == TenantId.From(tenant))).Id;
        var path = Relative($"/api/tenants/{tenant}/marketing/studio/events");
        var withdraw = new JourneyEvent("separate-withdrawal", customer.Value, "store-welcome", "consent-withdrawn",
            DateTimeOffset.UtcNow, new() { Channel = "*", Purpose = "welcome-offer", Source = "customer-preferences" });
        (await owner.PostAsJsonAsync(path, withdraw)).EnsureSuccessStatusCode();
        Assert.Equal(new(true, false), await Receipt(await visitor.PostAsJsonAsync(Public(key, "/campaign-consent"), both)));
        var events = (await owner.GetFromJsonAsync<List<JourneyEvent>>(path))!;
        Assert.Single(events, e => e.Kind == "consent-granted" && e.Subject == "store-welcome");
        Assert.Equal(new(true, true), await Receipt(await visitor.PostAsJsonAsync(Public(key, "/campaign-consent"),
            both with { EventId = Guid.NewGuid(), StockAlert = false })));
    }

    [Fact]
    public async Task Other_store_or_staff_only_request_cannot_supply_visitor_proof_and_csrf_is_required()
    {
        var (owner, tenant, _) = await fixture.CreateOwnerAsync();
        var (key, _) = await WebChatApiFixture.PublishChatAsync(owner, tenant);
        var (rival, other, _) = await fixture.CreateOwnerAsync();
        var (otherKey, _) = await WebChatApiFixture.PublishChatAsync(rival, other);
        using var visitor = await fixture.CreateVisitorAsync();
        (await visitor.GetAsync(Public(key, "?variant=FIRST"))).EnsureSuccessStatusCode();
        (await visitor.PostAsJsonAsync(Public(key, "/request"), new { variant = "FIRST", affirmativeConsent = true })).EnsureSuccessStatusCode();
        var action = new StorefrontCampaignChoice("STAFF", Guid.NewGuid(), true, false, "en", "UTC");
        await using var db = fixture.CreateDbContext();
        var id = (await db.Customers.SingleAsync(c => c.TenantId == TenantId.From(tenant))).Id.Value;
        (await owner.PostAsJsonAsync(Relative($"/api/tenants/{tenant}/marketing/stock-alerts/consent"),
            new { customerId = id, variant = "STAFF", affirmativeConsent = true })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NotFound, (await visitor.PostAsJsonAsync(Public(key, "/campaign-consent"), action)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await visitor.PostAsJsonAsync(Public(otherKey, "/campaign-consent"), action with { Variant = "FIRST" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await visitor.PostAsJsonAsync(Public(key, "/campaign-consent"),
            action with { Variant = "FIRST", StockAlert = false })).StatusCode);
        visitor.DefaultRequestHeaders.Remove(ApiAuthentication.AntiforgeryHeader);
        Assert.Equal(HttpStatusCode.BadRequest, (await visitor.PostAsJsonAsync(Public(key, "/campaign-consent"), action with { Variant = "FIRST" })).StatusCode);
    }

    private static async Task<StorefrontCampaignConsent> Receipt(HttpResponseMessage response)
    {
        using (response)
        {
            response.EnsureSuccessStatusCode();
            Assert.True(response.Headers.CacheControl?.NoStore);
            var json = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(["stockAlert", "welcomeOffers"], json.EnumerateObject().Select(e => e.Name).Order(StringComparer.Ordinal));
            return new(json.GetProperty("stockAlert").GetBoolean(), json.GetProperty("welcomeOffers").GetBoolean());
        }
    }
    private static Uri Public(string key, string suffix) => Relative($"/api/public/webchat/{key}/stock-waitlist{suffix}");
    private static Uri Relative(string path) => new(path, UriKind.Relative);
}
