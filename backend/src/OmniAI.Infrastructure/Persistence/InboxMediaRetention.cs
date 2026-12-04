using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace OmniAI.Infrastructure.Persistence;

internal sealed partial class InboxMediaRetention(IServiceScopeFactory scopes, IConfiguration configuration, TimeProvider clock,
    ILogger<InboxMediaRetention> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            foreach (var policy in configuration.GetSection("InboxMediaRetention:Workspaces").GetChildren())
            {
                if (!Guid.TryParse(policy.Key, out var tenant) || tenant == Guid.Empty ||
                    !int.TryParse(policy.Value, out int days) || days < 1 || days > 3650) { continue; }
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var db = scope.ServiceProvider.GetRequiredService<OmniAiDbContext>();
                    await ExpireBatchAsync(db, tenant, clock.GetUtcNow().AddDays(-days), stoppingToken).ConfigureAwait(false);
                }
                catch (Exception failure) when (!stoppingToken.IsCancellationRequested)
                {
                    PassFailed(logger, failure);
                }
            }
        }
    }

    internal static Task<int> ExpireBatchAsync(OmniAiDbContext db, Guid tenant, DateTimeOffset cutoff, CancellationToken token) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH due AS (
                SELECT m.id FROM messages m JOIN conversations c ON m.conversation_id = c.id
                WHERE c.tenant_id = {tenant} AND m.sent_at < {cutoff}
                  AND EXISTS (SELECT 1 FROM unnest(m.attachments) item WHERE starts_with(item, 'data:image/jpeg;base64,'))
                ORDER BY m.sent_at, m.id LIMIT 100 FOR UPDATE OF m SKIP LOCKED
            )
            UPDATE messages m
            SET attachments = ARRAY(SELECT CASE WHEN starts_with(item, 'data:image/jpeg;base64,') THEN 'ExpiredImage' ELSE item END
                                    FROM unnest(m.attachments) WITH ORDINALITY AS a(item, pos) ORDER BY pos)
            FROM due WHERE m.id = due.id
            """, token);

    [LoggerMessage(Level = LogLevel.Error, Message = "An inbox attachment retention pass failed.")]
    private static partial void PassFailed(ILogger logger, Exception failure);
}
