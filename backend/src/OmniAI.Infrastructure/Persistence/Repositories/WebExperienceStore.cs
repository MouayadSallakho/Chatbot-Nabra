using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using OmniAI.Application.Conversations;
using OmniAI.Domain.AiAgents;
using OmniAI.Domain.Tenants;
using OmniAI.Domain.WebChat;
using OmniAI.Infrastructure.Persistence.Configurations;

namespace OmniAI.Infrastructure.Persistence.Repositories;

internal sealed partial class WebExperienceStore(OmniAiDbContext db, ILogger<WebExperienceStore> logger) : IWebExperienceStore
{
    public async Task<WebProfile?> ReadAsync(TenantId tenant, AiAgentId agent, CancellationToken token)
    {
        var row = await (
            from a in db.AiAgents
            where a.TenantId == tenant && a.Id == agent
            join profile in db.Set<WebExperienceRow>() on a.Id equals profile.AgentId into profiles
            from p in profiles.DefaultIfEmpty()
            select new { Revision = (Guid?)p.Revision, p.Settings })
            .SingleOrDefaultAsync(token).ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }
        if (row.Settings is null)
        {
            return new(WebExperienceSettings.Default, Guid.Empty);
        }
        WebExperienceSettings value = JsonSerializer.Deserialize<WebExperienceSettings>(row.Settings)
            ?? throw new InvalidOperationException("The saved conversation settings are unavailable.");
        value.Validate();
        return new(value, row.Revision!.Value);
    }

    // Never use an endpoint/agent tracked before the listening interval here.
    public async Task<bool> IsServingAsync(WebChatSession session, Guid revision, DateTimeOffset agentUpdatedAt, CancellationToken token)
    {
        WebChatEndpoint? endpoint = await db.WebChatEndpoints.AsNoTracking().SingleOrDefaultAsync(e =>
            e.Id == session.EndpointId && e.TenantId == session.TenantId && e.AiAgentId == session.AiAgentId
            && e.Status == WebChatEndpointStatus.Active
            && db.AiAgents.Any(a => a.Id == e.AiAgentId && a.TenantId == e.TenantId && a.Status == AiAgentStatus.Active
                && a.UpdatedAt == agentUpdatedAt)
            && db.Set<WebExperienceRow>().Any(p => p.AgentId == e.AiAgentId && p.Revision == revision),
            token).ConfigureAwait(false);
        return endpoint is not null && (!session.IsEmbedded || endpoint.Allows(session.EmbeddedOrigin));
    }

    public async Task<bool> SaveAsync(TenantId tenant, AiAgentId agent, WebExperienceSettings settings,
        Guid expected, Guid revision, CancellationToken token)
    {
        string json = JsonSerializer.Serialize(settings);
        int affected = expected == Guid.Empty
            ? await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO web_experiences(agent_id,revision,settings)
                SELECT id,{revision},CAST({json} AS jsonb) FROM ai_agents
                WHERE id={agent.Value} AND tenant_id={tenant.Value}
                ON CONFLICT DO NOTHING
                """, token).ConfigureAwait(false)
            : await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE web_experiences AS p SET settings=CAST({json} AS jsonb),revision={revision}
                FROM ai_agents AS a WHERE a.id=p.agent_id AND a.id={agent.Value}
                AND a.tenant_id={tenant.Value} AND p.revision={expected}
                """, token).ConfigureAwait(false);
        return affected == 1;
    }

    public async Task RecordAsync(TenantId tenant, AiAgentId agent, WebTurnObservation sample, CancellationToken token)
    {
        try
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO web_turn_samples (message_id,agent_id,mode,outcome,sent_at,elapsed_ms)
            SELECT m.id,a.id,{sample.Mode},{sample.Outcome},{sample.SentAt},{sample.ElapsedMs}
            FROM messages m JOIN conversations c ON c.id=m.conversation_id
            JOIN ai_agents a ON a.tenant_id=c.tenant_id
            WHERE m.id={sample.Message} AND c.tenant_id={tenant.Value} AND a.id={agent.Value} AND m.sender='Customer'
            ON CONFLICT DO NOTHING
            """, token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is System.Data.Common.DbException or TimeoutException)
        {
            // A measurement failure must not invalidate an already committed reply.
            LogSampleFailure(logger);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not record a website delivery measurement.")]
    private static partial void LogSampleFailure(ILogger logger);

    public async Task<IReadOnlyList<WebExperienceMetric>> MetricsAsync(TenantId tenant, AiAgentId agent,
        DateTimeOffset since, CancellationToken token) =>
        await db.Database.SqlQuery<WebExperienceMetric>($"""
            SELECT s.mode AS "Mode", count(*)::int AS "Messages",
                   (count(*) FILTER(WHERE s.outcome='reply'))::int AS "Replies",
                   (count(*) FILTER(WHERE s.outcome='grouped'))::int AS "Grouped",
                   (count(*) FILTER(WHERE s.outcome='interrupted'))::int AS "Interrupted",
                   (count(*) FILTER(WHERE s.outcome='human'))::int AS "Handoffs",
                   coalesce(round(avg(s.elapsed_ms) FILTER(WHERE s.outcome='reply')),0)::int AS "MeanReplyMs",
                   count(f.message_id)::int AS "Rated", (count(*) FILTER(WHERE f.helpful))::int AS "Helpful",
                   count(DISTINCT t.conversation_id)::int AS "Conversations"
            FROM web_turn_samples s
            JOIN ai_agents a ON a.id=s.agent_id
            JOIN conversation_turns t ON t.customer_message_id=s.message_id
            JOIN conversations c ON c.id=t.conversation_id AND c.tenant_id=a.tenant_id
            LEFT JOIN reply_feedback f ON f.message_id=t.reply_message_id
            WHERE a.tenant_id={tenant.Value} AND s.agent_id={agent.Value} AND s.sent_at>={since}
            GROUP BY s.mode ORDER BY s.mode
            """).ToListAsync(token).ConfigureAwait(false);
}
