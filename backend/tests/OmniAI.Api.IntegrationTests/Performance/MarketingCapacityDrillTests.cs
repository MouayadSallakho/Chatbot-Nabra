using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;
using OmniAI.Application.Marketing;
using Xunit.Abstractions;

namespace OmniAI.Api.IntegrationTests.Performance;

[Trait("Category", "Capacity")]
[Collection(LoadScenarios.Name)]
public sealed partial class MarketingCapacityDrillTests(CapacityApiFixture api, ITestOutputHelper output)
    : IClassFixture<CapacityApiFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const int ParallelChats = 4;

    [MarketingCapacityFact]
    public async Task General_campaign_drains_each_audience_while_another_workspace_and_support_are_served()
    {
        if (Environment.GetEnvironmentVariable("OMNIAI_MARKETING_MODE") != "manual")
        {
            await VerifyScheduledCapacityAsync();
            return;
        }
        int batch = int.Parse(Environment.GetEnvironmentVariable("OMNIAI_MARKETING_BATCH") ?? "100", CultureInfo.InvariantCulture);
        int pauseMs = int.Parse(Environment.GetEnvironmentVariable("OMNIAI_MARKETING_PACE_MS") ?? "250", CultureInfo.InvariantCulture);
        Assert.InRange(batch, 1, 1000);
        Assert.InRange(pauseMs, 0, 15000);
        var support = await api.CreateWorkspaceAsync();
        await api.LimitProviderOperationsAsync(support.TenantId, 100000);
        api.ResetProvider().Latency = TimeSpan.FromMilliseconds(200);
        var conversations = new List<LoadConversation>();
        for (int i = 0; i < 32; i++)
        {
            conversations.Add(await api.StartConversationAsync(support));
        }

        await ProbeSupportAsync(conversations, () => false, 4);
        var baseline = await ProbeSupportAsync(conversations, () => false, 32);
        await LogAsync(new { stage = "baseline", parallelChats = ParallelChats, providerMs = 200, baseline.Count, baseline.P95 });
        var overTarget = new List<int>();
        foreach (int size in new[] { 1000, 10000 })
        {
            var large = await ArrangeAsync(size);
            var small = await ArrangeAsync(3);
            Assert.Equal(HttpStatusCode.NotFound, (await small.Owner.GetAsync(Relative(large.Path + "/report"))).StatusCode);
            await ApproveAsync(large);
            await ApproveAsync(small);
            var wall = Stopwatch.StartNew();
            var drain = DrainAsync(large, size, batch, pauseMs);
            var secondTenant = DrainAsync(small, 3, 3, 0);
            var supportLoad = ProbeSupportAsync(conversations, () => !drain.IsCompleted, 0);
            await secondTenant;
            double smallSeconds = wall.Elapsed.TotalSeconds;
            var pacing = await drain;
            double drainSeconds = wall.Elapsed.TotalSeconds;
            var mixed = await supportLoad;
            var checks = (await api.QueryAsync(
                """
                SELECT count(*) AS accepted, count(DISTINCT r.delivery_id), count(DISTINCT d.customer_id),
                       max(extract(epoch from (r.accepted_at-d.created_at)))::double precision
                FROM marketing_simulated_provider_receipts r JOIN marketing_campaign_deliveries d
                ON (r.tenant_id,r.delivery_id)=(d.tenant_id,d.id)
                WHERE d.tenant_id=@tenant AND d.campaign_id=@campaign
                """, ("tenant", large.Tenant), ("campaign", large.Campaign)))[0];
            Assert.Equal((long)size, checks[0]);
            Assert.Equal(checks[0], checks[1]);
            Assert.Equal(checks[0], checks[2]);
            Assert.True(smallSeconds < drainSeconds, "The smaller workspace did not finish before the larger audience.");
            await LogAsync(new
            {
                stage = "mixed", size, batch, pauseMs, mixed.Count, mixed.P95, baselineP95 = baseline.P95,
                p95ChangePercent = Math.Round(100 * (mixed.P95 / baseline.P95 - 1), 1),
                smallWorkspaceSeconds = Math.Round(smallSeconds, 2), drainSeconds = Math.Round(drainSeconds, 2),
                deliveredPerMinute = Math.Round(size * 60 / drainSeconds), oldestPendingAgeSeconds = checks[3],
                receipts = checks[0], uniqueRecipients = checks[2], remaining = 0,
                pacing.Throttles, throttleWaitSeconds = Math.Round(pacing.WaitSeconds, 2)
            });
            if (mixed.P95 > 1.2 * baseline.P95) { overTarget.Add(size); }
        }
        Assert.True(overTarget.Count == 0, $"Support P95 exceeded +20% at audience sizes {string.Join(", ", overTarget)}.");
    }

    private static async Task<(int Count, double P95)> ProbeSupportAsync(List<LoadConversation> conversations, Func<bool> more, int minWaves)
    {
        var samples = new List<double>();
        int wave = 0;
        do
        {
            var turns = await Task.WhenAll(Enumerable.Range(0, ParallelChats).Select(i =>
                LoadApiFixture.SendTurnAsync(conversations[(wave * ParallelChats + i) % conversations.Count])));
            foreach (var turn in turns)
            {
                Assert.True(turn is { Status: HttpStatusCode.OK, Replied: true }, turn.Body);
                samples.Add(turn.Elapsed.TotalMilliseconds);
            }
            wave++;
        } while (wave < minWaves || more());
        samples.Sort();
        return (samples.Count, Math.Round(samples[(int)Math.Ceiling(samples.Count * .95) - 1], 2));
    }

    private sealed record Scenario(HttpClient Owner, Guid Tenant, Guid Actor, Guid Campaign, int Version,
        string Subject, string Path, Guid Example);

    private async Task<Scenario> ArrangeAsync(int size, LoadWorkspace? workspace = null, DateTimeOffset? scheduledAt = null)
    {
        var (owner, tenant, actor) = workspace is null ? await api.CreateOwnerAsync()
            : (workspace.Owner, workspace.TenantId, workspace.OwnerId);
        string path = $"/api/tenants/{tenant}/marketing/studio";
        var example = await PostAsync<StudioExample>(owner, path + "/examples/welcome-offer", new { reference = "capacity" });
        if (size > 1)
        {
            // Only fixtures use SQL for efficient synthetic input. The first timeline is produced
            // and validated by the application; every clone has its own identity and trigger.
            await using var connection = new NpgsqlConnection(api.Database.ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                """
                WITH people AS (
                    INSERT INTO customers (id,tenant_id,display_name,created_at,updated_at)
                    SELECT gen_random_uuid(),@tenant,'Fictional visitor ' || n,now(),now() FROM generate_series(1,@extra) n
                    RETURNING id
                )
                INSERT INTO marketing_journey_events (tenant_id,event_id,customer_id,subject,kind,occurred_at,recorded_at,actor_id,data)
                SELECT e.tenant_id,p.id::text || '-' || e.kind,p.id,e.subject,e.kind,e.occurred_at,e.recorded_at,e.actor_id,
                    e.data || jsonb_build_object('identity','fixture-' || p.id,'reference','origin-' || p.id)
                FROM people p CROSS JOIN marketing_journey_events e
                WHERE e.tenant_id=@tenant AND e.customer_id=@example
                """, connection);
            command.Parameters.AddWithValue("tenant", tenant);
            command.Parameters.AddWithValue("extra", size - 1);
            command.Parameters.AddWithValue("example", example.CustomerId);
            await command.ExecuteNonQueryAsync();
        }
        var spec = new CampaignSpec("Capacity rehearsal", "welcome-offer", example.Subject, "whatsapp",
            "مرحباً {{name}}", ScheduledAt: scheduledAt, BudgetMinor: size, TemplateApproved: true);
        CampaignView campaign = await PostAsync<CampaignView>(owner, path + "/campaigns", spec);
        var result = new Scenario(owner, tenant, actor, campaign.Id, campaign.Version, example.Subject,
            path + "/campaigns/" + campaign.Id, example.CustomerId);
        CampaignPreview? preview = await owner.GetFromJsonAsync<CampaignPreview>(Relative(result.Path + "/preview"));
        Assert.Equal(size, preview?.Eligible + preview?.Waiting);
        Assert.Equal(size, preview?.Total);
        return result;
    }

    private static Task<CampaignView> ApproveAsync(Scenario s) =>
        PostAsync<CampaignView>(s.Owner, s.Path + "/approve", new CampaignCommand(s.Version));

    private static async Task<(int Throttles, double WaitSeconds)> DrainAsync(Scenario s, int size, int limit, int pauseMs)
    {
        int delivered = 0;
        int throttles = 0;
        double waitSeconds = 0;
        var progress = Stopwatch.StartNew();
        do
        {
            using var response = await s.Owner.PostAsJsonAsync(Relative(s.Path + "/run"), new CampaignCommand(s.Version, Limit: limit));
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var header = response.Headers.RetryAfter;
                var wait = header?.Delta ?? (header?.Date - DateTimeOffset.UtcNow);
                Assert.NotNull(wait);
                var delay = TimeSpan.FromMilliseconds(Math.Max(wait.Value.TotalMilliseconds, 100));
                Assert.InRange(delay, TimeSpan.Zero, TimeSpan.FromMinutes(2));
                Assert.True(progress.Elapsed < TimeSpan.FromMinutes(3), "The paced campaign stopped making progress.");
                throttles++;
                waitSeconds += delay.TotalSeconds;
                await Task.Delay(delay);
                continue;
            }
            string json = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {json}");
            var report = JsonSerializer.Deserialize<CampaignReport>(json, Json)!;
            Assert.InRange(report.Delivered - delivered, 1, limit);
            delivered = report.Delivered;
            progress.Restart();
            Assert.Equal(size - delivered, report.Waiting);
            if (delivered < size && pauseMs > 0) { await Task.Delay(pauseMs); }
        } while (delivered < size);
        Assert.Equal(size, delivered);
        return (throttles, waitSeconds);
    }

    private static async Task<T> PostAsync<T>(HttpClient client, string path, object body)
    {
        using var response = await client.PostAsJsonAsync(Relative(path), body);
        string json = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {json}");
        return JsonSerializer.Deserialize<T>(json, Json)!;
    }

    private async Task LogAsync(object result)
    {
        string line = JsonSerializer.Serialize(result, Json);
        output.WriteLine(line);
        if (Environment.GetEnvironmentVariable("OMNIAI_MARKETING_RESULTS") is { Length: > 0 } file)
        {
            await File.AppendAllTextAsync(file, line + Environment.NewLine);
        }
    }

    private static Uri Relative(string path) => new(path, UriKind.Relative);
}

[AttributeUsage(AttributeTargets.Method)]
public sealed class MarketingCapacityFactAttribute : FactAttribute
{
    public MarketingCapacityFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("OMNIAI_MARKETING_DRILL") != "1")
        {
            Skip = "Opt in to the dedicated local marketing capacity and recovery drill.";
        }
    }
}
