using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OmniAI.Application.Marketing;
using OmniAI.Application.Marketing.Journeys;
using OmniAI.Domain;
using OmniAI.Infrastructure.Persistence;
using OmniAI.Testing;

namespace OmniAI.Api.IntegrationTests.Performance;

public sealed partial class MarketingCapacityDrillTests
{
    [MarketingCapacityFact]
    public async Task Isolated_recovery_checks_post_snapshot_withdrawal_and_receipts_before_resuming()
    {
        string container = Environment.GetEnvironmentVariable("OMNIAI_MARKETING_PG_CONTAINER") ?? "";
        Assert.StartsWith("nabra-mkt-drill-", container, StringComparison.Ordinal);
        var source = new NpgsqlConnectionStringBuilder(api.Database.ConnectionString);
        Assert.StartsWith("omniai_test_", source.Database!, StringComparison.Ordinal);
        Assert.True(source.Host is "127.0.0.1" or "localhost");
        var clean = new PostgresTestDatabase();
        await clean.InitializeAsync();
        try
        {
            long cleanRows = (long)(await clean.ExecuteScalarAsync("""
                SELECT (SELECT count(*) FROM customers) + (SELECT count(*) FROM marketing_campaigns)
                  + (SELECT count(*) FROM marketing_journey_events) + (SELECT count(*) FROM marketing_campaign_deliveries)
                  + (SELECT count(*) FROM marketing_simulated_provider_receipts) + (SELECT count(*) FROM whatsapp_credentials)
                """))!;
            Assert.Equal(0, cleanRows);
            await LogAsync(new { stage = "clean-install", customerCampaignEventDeliveryReceiptCredentialRows = cleanRows });
        }
        finally { await clean.DisposeAsync(); }

        var workspace = await api.CreateWorkspaceAsync();
        var conversation = await api.StartConversationAsync(workspace);
        var turn = await LoadApiFixture.SendTurnAsync(conversation);
        Assert.True(turn.Replied, turn.Body);
        // Fixture media is stored in the same PostgreSQL text array as local channel thumbnails.
        // Keep a known, one-pixel image so loss or mutation after restore is independently visible.
        const string image = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=";
        Guid sampleMessage;
        await using (var connection = new NpgsqlConnection(source.ConnectionString))
        {
            await connection.OpenAsync();
            await using var attach = new NpgsqlCommand("""
                UPDATE messages SET attachments=ARRAY[@image] WHERE conversation_id=@conversation AND sender='Customer' RETURNING id
                """, connection);
            attach.Parameters.AddWithValue("image", image);
            attach.Parameters.AddWithValue("conversation", conversation.Id);
            sampleMessage = (Guid)(await attach.ExecuteScalarAsync())!;
        }
        var s = await ArrangeAsync(3, workspace);
        await ApproveAsync(s);
        var one = await PostAsync<CampaignReport>(s.Owner, s.Path + "/run", new CampaignCommand(s.Version, "unknown", 1));
        Assert.Equal(1, one.Unknown);
        var target = one.Rows.First(r => r.Status == "pending").CustomerId;
        var stamp = Guid.NewGuid().ToString("N");
        var early = $"/tmp/{stamp}-base.dump";
        var current = $"/tmp/{stamp}-current.dump";
        var watch = Stopwatch.StartNew();
        try
        {
            await DockerAsync(container, "pg_dump", "-U", source.Username!, "-Fc", "-f", early, source.Database!);
            var withdrawal = new JourneyEvent("drill-opt-out-" + stamp, target, "*", "consent-withdrawn", DateTimeOffset.UtcNow,
                new JourneyEventData { Purpose = "*", Channel = "*", Source = "local-preferences" });
            string studio = $"/api/tenants/{s.Tenant}/marketing/studio";
            await PostAsync<JsonElement>(s.Owner, studio + "/events", withdrawal);
            var before = await PostAsync<CampaignReport>(s.Owner, s.Path + "/run", new CampaignCommand(s.Version));
            Assert.Equal((1, 1, 1), (before.Delivered, before.Unknown, before.Skipped));
            await PostAsync<StudioSettings>(s.Owner, studio + "/settings", new StudioSettings(true));
            var checkpoint = await ReadCheckpointAsync(source.ConnectionString, s, sampleMessage);
            Assert.Equal(image, checkpoint.Image);
            Assert.Equal(2, checkpoint.Receipts.Length);
            Assert.Equal(withdrawal.EventId, Assert.Single(checkpoint.Withdrawals));
            await DockerAsync(container, "pg_dump", "-U", source.Username!, "-Fc", "-f", current, source.Database!);

            await WithRestoreAsync(early, async (restored, service) =>
            {
                var previous = await ReadCheckpointAsync(restored, s, sampleMessage);
                Assert.Single(previous.Receipts);
                Assert.Empty(previous.Withdrawals);
                Assert.False(checkpoint.Matches(previous));
                Assert.True(await service.RecordEventAsync(s.Tenant, withdrawal, s.Actor, default));
                var afterReplay = await ReadCheckpointAsync(restored, s, sampleMessage);
                Assert.Equal(checkpoint.Withdrawals, afterReplay.Withdrawals);
                Assert.False(checkpoint.Matches(afterReplay));
                // One later accepted delivery is still missing. A stale archive must stay frozen.
                await Assert.ThrowsAsync<DomainStateException>(() =>
                    service.RunAsync(s.Tenant, s.Campaign, new(s.Version), s.Actor, false, default));
            });
            var beforeCurrentRestore = watch.Elapsed;
            await WithRestoreAsync(current, async (restored, service) =>
            {
                var recovered = await ReadCheckpointAsync(restored, s, sampleMessage);
                Assert.True(checkpoint.Matches(recovered));
                var prior = await service.ReportAsync(s.Tenant, s.Campaign, 0, default);
                Assert.Equal((1, 1, 1), (prior.Delivered, prior.Unknown, prior.Skipped));
                await service.RunAsync(s.Tenant, s.Campaign, new(s.Version), s.Actor, true, default);
                await service.StopAsync(s.Tenant, new(false), s.Actor, default);
                var rechecked = await service.RunAsync(s.Tenant, s.Campaign, new(s.Version), s.Actor, false, default);
                Assert.Equal((2, 0, 1, 0), (rechecked.Delivered, rechecked.Unknown, rechecked.Skipped, rechecked.Waiting));
                Assert.True(checkpoint.Matches(await ReadCheckpointAsync(restored, s, sampleMessage)));
            });
            await LogAsync(new
            {
                stage = "recovery", baseAcceptedReceipts = 1, lostSinceBase = 1, replayedWithdrawals = 1,
                staleSnapshotDispatchBlocked = true, restoredUniqueReceipts = 2, restoredWithdrawals = 1,
                reconciledUnknown = 1, skipped = 1, duplicateAcceptances = 0, restoredExactAttachment = true,
                currentRestoreAndVerifySeconds = Math.Round((watch.Elapsed - beforeCurrentRestore).TotalSeconds, 2),
                completeExerciseSeconds = Math.Round(watch.Elapsed.TotalSeconds, 2)
            });
        }
        finally { await DockerAsync(container, "rm", "-f", early, current); }

        async Task WithRestoreAsync(string archive, Func<string, ICampaignStudio, Task> verify)
        {
            string name = "omniai_restore_" + Guid.NewGuid().ToString("N");
            string maintenance = new NpgsqlConnectionStringBuilder(source.ConnectionString) { Database = "postgres" }.ConnectionString;
            string restored = new NpgsqlConnectionStringBuilder(source.ConnectionString) { Database = name }.ConnectionString;
            await DockerAsync(container, "createdb", "-U", source.Username!, "-T", "template0", name);
            try
            {
                await DockerAsync(container, "pg_restore", "-U", source.Username!, "--exit-on-error", "-d", name, archive);
                // Freeze the restored copy offline before a fresh application instance can see it.
                await using (var connection = new NpgsqlConnection(restored))
                {
                    await connection.OpenAsync();
                    await using var freeze = new NpgsqlCommand("""
                        INSERT INTO marketing_studio_settings(tenant_id,stopped,frequency_cap,channel_cap,currency)
                        SELECT id,true,10,5,'USD' FROM tenants
                        ON CONFLICT(tenant_id) DO UPDATE SET stopped=true
                        """, connection);
                    await freeze.ExecuteNonQueryAsync();
                }
                await using var factory = api.CreateSecondInstance();
                await using var recovery = factory.WithWebHostBuilder(b => b.UseSetting("ConnectionStrings:OmniAiDatabase", restored));
                await using var scope = recovery.Services.CreateAsyncScope();
                var context = scope.ServiceProvider.GetRequiredService<OmniAiDbContext>();
                Assert.Equal(name, context.Database.GetDbConnection().Database);
                var service = scope.ServiceProvider.GetRequiredService<ICampaignStudio>();
                Assert.True((await service.SettingsAsync(s.Tenant, default)).Stopped);
                await verify(restored, service);
            }
            finally { await PostgresTestDatabase.DropDatabaseAsync(maintenance, name); }
        }
    }

    private sealed record Checkpoint(Guid[] Receipts, string[] Withdrawals, string Image)
    {
        public bool Matches(Checkpoint other) =>
            Receipts.SequenceEqual(other.Receipts) && Withdrawals.SequenceEqual(other.Withdrawals, StringComparer.Ordinal)
            && Image == other.Image;
    }

    private static async Task<Checkpoint> ReadCheckpointAsync(string connectionString, Scenario s, Guid sampleMessage)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var cmd = new NpgsqlCommand("""
            SELECT ARRAY(SELECT delivery_id FROM marketing_simulated_provider_receipts WHERE tenant_id=@tenant ORDER BY delivery_id),
                   ARRAY(SELECT event_id FROM marketing_journey_events WHERE tenant_id=@tenant AND kind='consent-withdrawn' ORDER BY event_id),
                   (SELECT attachments[1] FROM messages WHERE id=@sample)
            """, connection);
        cmd.Parameters.AddWithValue("tenant", s.Tenant);
        cmd.Parameters.AddWithValue("sample", sampleMessage);
        await using var reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return new(reader.GetFieldValue<Guid[]>(0), reader.GetFieldValue<string[]>(1), reader.GetString(2));
    }

    private static async Task DockerAsync(string container, params string[] args)
    {
        var config = new ProcessStartInfo("docker")
        {
            UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true,
        };
        config.ArgumentList.Add("exec");
        config.ArgumentList.Add(container);
        foreach (var arg in args) { config.ArgumentList.Add(arg); }
        using var process = Process.Start(config)!;
        var error = process.StandardError.ReadToEndAsync();
        var stdout = process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        string diagnostic = await error + await stdout;
        Assert.True(process.ExitCode == 0, diagnostic);
    }
}
