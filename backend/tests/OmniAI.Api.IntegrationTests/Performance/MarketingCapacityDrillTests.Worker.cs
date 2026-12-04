using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OmniAI.Application.Marketing;

namespace OmniAI.Api.IntegrationTests.Performance;

public sealed partial class MarketingCapacityDrillTests
{
    private static readonly TimeSpan WavePeriod = TimeSpan.FromSeconds(4);
    private sealed record WorkerTotals(long UniqueReceipts, long UniqueCustomers, DateTime? LastReceipt, double? OldestAge, int MaxBatch);

    private async Task VerifyScheduledCapacityAsync()
    {
        Assert.Contains(api.Services.GetServices<IHostedService>(), x => x.GetType().Name == "CampaignScheduleWorker");
        var support = await api.CreateWorkspaceAsync();
        await api.LimitProviderOperationsAsync(support.TenantId, 100000);
        api.ResetProvider().Latency = TimeSpan.FromMilliseconds(200);
        await ProbeNewConversationsAsync(support, () => false, 5);
        var overTarget = new List<int>();
        foreach (int size in new[] { 1000, 10000 })
        {
            var baseline = await ProbeNewConversationsAsync(support, () => false, 25);
            await LogAsync(new { stage = "worker-baseline", size, arrivalsPerWave = ParallelChats, wavePeriodSeconds = WavePeriod.TotalSeconds,
                providerMs = 200, baseline.Count, baseline.P95, baseline.LateWaves });
            var due = DateTimeOffset.UtcNow.AddMinutes(size < 10000 ? 1 : 2);
            var large = await ArrangeAsync(size, scheduledAt: due);
            var small = await ArrangeAsync(3, scheduledAt: due);
            Assert.Equal(HttpStatusCode.NotFound, (await small.Owner.GetAsync(Relative(large.Path + "/report"))).StatusCode);
            await Task.WhenAll(ApproveAsync(large), ApproveAsync(small));
            Assert.True(due > DateTimeOffset.UtcNow, "The fixture failed to prepare both campaigns before their scheduled start.");
            await Task.Delay(due - DateTimeOffset.UtcNow);
            // Only the hosted worker dispatches. Poll the indexed acceptance ledger, and request a
            // detailed report once per campaign, after its queue is empty.
            var larger = WaitForWorkerAsync(large, size, due);
            var smaller = WaitForWorkerAsync(small, 3, due);
            var dispatch = Task.WhenAll(larger, smaller);
            var probe = ProbeNewConversationsAsync(support, () => !larger.IsCompleted, 0);
            if (await Task.WhenAny(dispatch, probe) == probe) { await probe; }
            var rows = await dispatch;
            var mixed = await probe;
            var result = rows[0];
            var second = rows[1];
            double drain = (new DateTimeOffset(result.LastReceipt!.Value, TimeSpan.Zero) - due).TotalSeconds;
            double smallDrain = (new DateTimeOffset(second.LastReceipt!.Value, TimeSpan.Zero) - due).TotalSeconds;
            Assert.True(smallDrain < drain);
            Assert.InRange(result.MaxBatch, 1, 100);
            Assert.Equal(size, result.UniqueCustomers);
            Assert.Equal(size, result.UniqueReceipts);
            var report = await large.Owner.GetFromJsonAsync<CampaignReport>(Relative(large.Path + "/report"));
            Assert.Equal((size, 0), (report!.Delivered, report.Waiting));
            await LogAsync(new { stage = "worker-mixed", size, actualMaxBatch = result.MaxBatch, mixed.Count, mixed.P95, mixed.LateWaves, baselineP95 = baseline.P95,
                p95ChangePercent = Math.Round(100 * (mixed.P95 / baseline.P95 - 1), 1), smallWorkspaceSeconds = Math.Round(smallDrain, 2),
                drainSeconds = Math.Round(drain, 2), deliveredPerMinute = Math.Round(size * 60 / drain), oldestPendingAgeSeconds = result.OldestAge,
                receipts = result.UniqueReceipts, uniqueRecipients = result.UniqueCustomers, remaining = report.Waiting });
            if (mixed.P95 > 1.2 * baseline.P95) { overTarget.Add(size); }
        }
        Assert.True(overTarget.Count == 0, $"Scheduled support P95 exceeded +20% at audience sizes {string.Join(", ", overTarget)}.");
    }

    private async Task<(int Count, double P95, int LateWaves)> ProbeNewConversationsAsync(LoadWorkspace workspace, Func<bool> more, int minWaves)
    {
        var waves = new List<Task<(double[] Times, bool Late)>>();
        var clock = Stopwatch.StartNew();
        do
        {
            // Start the next wave on the same arrival schedule, even if an earlier reply is late.
            Assert.True(waves.Count(w => !w.IsCompleted) < 10, "Support accumulated ten unfinished waves.");
            waves.Add(SendWaveAsync());
            var untilNextArrival = WavePeriod * waves.Count - clock.Elapsed;
            if (untilNextArrival > TimeSpan.Zero) { await Task.Delay(untilNextArrival); }
        } while (waves.Count < minWaves || more());
        var outcomes = await Task.WhenAll(waves);
        var samples = outcomes.SelectMany(x => x.Times).Order().ToArray();
        return (samples.Length, Math.Round(samples[(int)Math.Ceiling(samples.Length * .95) - 1], 2), outcomes.Count(x => x.Late));

        async Task<(double[] Times, bool Late)> SendWaveAsync()
        {
            var elapsed = Stopwatch.StartNew();
            var fresh = await Task.WhenAll(Enumerable.Range(0, ParallelChats).Select(_ => api.StartConversationAsync(workspace)));
            try
            {
                var turns = await Task.WhenAll(fresh.Select(c => LoadApiFixture.SendTurnAsync(c)));
                foreach (var turn in turns)
                {
                    Assert.True(turn is { Status: HttpStatusCode.OK, Replied: true }, turn.Body);
                }
                return (turns.Select(t => t.Elapsed.TotalMilliseconds).ToArray(), elapsed.Elapsed > WavePeriod);
            }
            finally { foreach (var conversation in fresh) { conversation.Visitor.Dispose(); } }
        }
    }

    private async Task<WorkerTotals> WaitForWorkerAsync(Scenario s, int size, DateTimeOffset due)
    {
        long previous = 0;
        var progress = due;
        while (DateTimeOffset.UtcNow - progress < TimeSpan.FromSeconds(90))
        {
            var count = (long)(await api.QueryAsync(
                "SELECT count(*) FROM marketing_simulated_provider_receipts WHERE tenant_id=@tenant",
                ("tenant", s.Tenant)))[0][0]!;
            if (count > previous)
            {
                progress = DateTimeOffset.UtcNow;
                if (size >= 10000 && count / 1000 > previous / 1000)
                {
                    await LogAsync(new { stage = "worker-progress", size, accepted = count,
                        elapsedSeconds = Math.Round((progress - due).TotalSeconds, 1) });
                }
                previous = count;
            }
            if (count == size)
            {
                var row = (await api.QueryAsync("""
                    SELECT count(DISTINCT r.delivery_id),count(DISTINCT d.customer_id),max(r.accepted_at),
                        max(extract(epoch from (r.accepted_at-d.created_at)))::double precision,
                        (SELECT count(*)::int FROM marketing_campaign_deliveries WHERE tenant_id=@tenant AND campaign_id=@campaign
                         GROUP BY attempted_at ORDER BY count(*) DESC LIMIT 1)
                    FROM marketing_simulated_provider_receipts r JOIN marketing_campaign_deliveries d
                    ON (r.tenant_id,r.delivery_id)=(d.tenant_id,d.id) WHERE r.tenant_id=@tenant AND d.campaign_id=@campaign
                    """, ("tenant", s.Tenant), ("campaign", s.Campaign)))[0];
                return new((long)row[0]!, (long)row[1]!, (DateTime?)row[2], (double?)row[3], (int)row[4]!);
            }
            await Task.Delay(3000);
        }
        throw new TimeoutException($"Scheduled campaign stopped progressing at {previous}/{size}.");
    }
}
