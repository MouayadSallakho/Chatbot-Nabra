using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OmniAI.Api.IntegrationTests.WebChat;
using OmniAI.Application.Marketing;
using OmniAI.Application.Marketing.Journeys;

namespace OmniAI.Api.IntegrationTests.Marketing;

public sealed class MarketingExperimentTests(WebChatApiFixture fixture) : IClassFixture<WebChatApiFixture>
{
    [Fact]
    public async Task Holdout_comparison_includes_every_assigned_person_even_after_withdrawal_and_is_separate_from_copy_testing()
    {
        var (owner, tenant, _) = await fixture.CreateOwnerAsync();
        const string subject = "travel-show";
        const string journey = "seasonal-launch";
        Uri Path(string part) => WebChatApiFixture.Relative($"/api/tenants/{tenant}/marketing/studio/{part}");
        async Task<T> PostAsync<T>(string part, object payload)
        {
            using var response = await owner.PostAsJsonAsync(Path(part), payload);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<T>())!;
        }
        var members = new Dictionary<bool, Guid>();
        for (int i = 0; i < 80 && members.Count < 2; i++)
        {
            var contact = await PostAsync<StudioContact>("contacts", new { displayName = $"Shopper {i}" });
            var input = Encoding.UTF8.GetBytes($"{tenant:D}/{journey}/{subject}/{contact.CustomerId:D}");
            bool control = BinaryPrimitives.ReadUInt32BigEndian(SHA256.HashData(input)) % 100 < 50;
            if (!members.TryAdd(control, contact.CustomerId)) { continue; }
            foreach (var e in JourneyExamples.For(journey, contact.CustomerId, subject, DateTimeOffset.UtcNow))
            {
                await PostAsync<JsonElement>("events", e);
            }
        }
        Assert.Equal(2, members.Count);
        var campaign = await PostAsync<CampaignView>("campaigns", new CampaignSpec("Comparison", journey, subject,
            "whatsapp", "Welcome", TemplateApproved: true, HoldoutPercent: 50, VariantBMessage: "Hello"));
        string prefix = $"campaigns/{campaign.Id}";
        await PostAsync<CampaignView>(prefix + "/approve", new CampaignCommand(1));
        await PostAsync<JsonElement>("events", new JourneyEvent("late-opt-out", members[false], "*", "consent-withdrawn", DateTimeOffset.UtcNow,
            new() { Channel = "*", Purpose = "*", Source = "staff-request" }));
        var report = await PostAsync<CampaignReport>(prefix + "/run", new CampaignCommand(1));
        Assert.Equal((0, 1, 1), (report.Delivered, report.Control, report.Skipped));
        foreach (var member in members)
        {
            var order = member.Key ? "control-order" : "treatment-order";
            await PostAsync<JsonElement>("events", new JourneyEvent(order, member.Value, subject, "purchase-confirmed", DateTimeOffset.UtcNow,
                new() { Reference = order, Amount = 40, Currency = "USD" }));
        }
        var measured = await owner.GetFromJsonAsync<CampaignReport>(Path(prefix + "/report"));
        Assert.Equal(new CampaignHoldoutResult(1, 1, 1, 1, 1), Assert.Single(measured!.Holdout!));
        var copy = Assert.Single(measured.Experiment!);
        Assert.Equal((1, 0, 1), (copy.Assigned, copy.Delivered, copy.Converted));
        await PostAsync<JsonElement>("events", new JourneyEvent("refund-control", members[true], subject, "refund-confirmed", DateTimeOffset.UtcNow,
            new() { Reference = "REV-1", RelatedReference = "control-order", Amount = 40, Currency = "USD" }));
        var adjusted = await owner.GetFromJsonAsync<CampaignReport>(Path(prefix + "/report"));
        Assert.Equal(new CampaignHoldoutResult(1, 1, 1, 1, 0), Assert.Single(adjusted!.Holdout!));
    }

    [Fact]
    public async Task Approved_copies_keep_their_assignment_and_count_unique_converting_people_and_reversals()
    {
        var (owner, tenant, _) = await fixture.CreateOwnerAsync();
        const string subject = "fall";
        const string journey = "seasonal-launch";
        var members = new Dictionary<string, Guid>(StringComparer.Ordinal);
        var now = DateTimeOffset.UtcNow;
        Uri Path(string part) => WebChatApiFixture.Relative($"/api/tenants/{tenant}/marketing/studio/{part}");
        async Task<T> PostAsync<T>(string part, object payload)
        {
            using var res = await owner.PostAsJsonAsync(Path(part), payload);
            res.EnsureSuccessStatusCode();
            return (await res.Content.ReadFromJsonAsync<T>())!;
        }
        async Task RecordAsync(JourneyEvent entry)
        {
            using var response = await owner.PostAsJsonAsync(Path("events"), entry);
            response.EnsureSuccessStatusCode();
        }
        // Select a real API-created recipient for each deterministic copy, independently of ID generation.
        for (int i = 0; i < 80 && members.Count < 2; i++)
        {
            var contact = await PostAsync<StudioContact>("contacts", new { displayName = $"Shopper {i}" });
            var seed = Encoding.UTF8.GetBytes($"copy/{tenant:D}/{journey}/{subject}/{contact.CustomerId:D}");
            var arm = (SHA256.HashData(seed)[0] & 1) == 0 ? "A" : "B";
            if (!members.TryAdd(arm, contact.CustomerId)) { continue; }
            foreach (var e in JourneyExamples.For(journey, contact.CustomerId, subject, now)) { await RecordAsync(e); }
        }
        Assert.Equal(2, members.Count);
        var spec = new CampaignSpec("Copy test", journey, subject, "whatsapp", "First {{subject}}", TemplateApproved: true, VariantBMessage: "Second {{subject}}");
        using var malformed = await owner.PostAsJsonAsync(Path("campaigns"), spec with { VariantBMessage = "Hi {{unknown}}" });
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        var campaign = await PostAsync<CampaignView>("campaigns", spec);
        var prefix = $"campaigns/{campaign.Id}";
        await PostAsync<CampaignView>(prefix + "/approve", new CampaignCommand(1));
        var report = await PostAsync<CampaignReport>(prefix + "/run", new CampaignCommand(1));
        Assert.Equal(2, report.Delivered);
        Assert.All(report.Experiment!, g => Assert.Equal((1, 1, 0), (g.Assigned, g.Delivered, g.Converted)));
        await using var db = fixture.CreateDbContext();
        foreach (var group in members)
        {
            var copy = await db.Database.SqlQuery<string>($"""
                SELECT message AS "Value" FROM marketing_campaign_deliveries WHERE tenant_id={tenant} AND campaign_id={campaign.Id} AND customer_id={group.Value}
                """).SingleAsync();
            Assert.Equal(group.Key == "A" ? "First fall" : "Second fall", copy);
        }
        var order = new JourneyEvent("order", members["B"], subject, "purchase-confirmed", DateTimeOffset.UtcNow,
            new() { Reference = "ORD-1", Amount = 24, Currency = "USD" });
        await RecordAsync(order);
        await RecordAsync(order);
        var converted = await owner.GetFromJsonAsync<CampaignReport>(Path(prefix + "/report"));
        Assert.Equal(1, converted!.Experiment!.Single(g => g.Arm == "B").Converted);
        await RecordAsync(new JourneyEvent("refund", members["B"], subject, "refund-confirmed", DateTimeOffset.UtcNow,
            new() { Reference = "REV-1", RelatedReference = "ORD-1", Amount = 24, Currency = "USD" }));
        var refunded = await owner.GetFromJsonAsync<CampaignReport>(Path(prefix + "/report"));
        Assert.All(refunded!.Experiment!, g => Assert.Equal(0, g.Converted));
        Assert.Equal(2, refunded.Experiment!.Sum(g => g.Assigned));
    }
}
