using Microsoft.EntityFrameworkCore;
using OmniAI.Application.Conversations;

namespace OmniAI.Infrastructure.Persistence.Repositories;

internal sealed class SupportQualityStore(OmniAiDbContext db) : ISupportQualityStore
{
    public async Task<bool> RateAsync(Guid conversation, Guid message, bool helpful, DateTimeOffset now, CancellationToken token)
    {
        // Only one vote per reply. A retried vote must not bump the review timestamp.
        return await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO reply_feedback (message_id, helpful, rated_at)
            SELECT id, {helpful}, {now} FROM messages
            WHERE conversation_id = {conversation} AND id = {message} AND sender IN ('AiAgent','HumanAgent')
            ON CONFLICT (message_id) DO UPDATE SET helpful = excluded.helpful,
              rated_at = CASE WHEN reply_feedback.helpful = excluded.helpful THEN reply_feedback.rated_at ELSE excluded.rated_at END
            """, token).ConfigureAwait(false) == 1;
    }

    public async Task<IReadOnlyList<QualityItem>> QueueAsync(Guid tenant, DateTimeOffset now, CancellationToken token)
    {
        // Each open conversation appears at most once. Internal activity never resolves a visitor's wait.
        return await db.Database.SqlQuery<QualityItem>($"""
            SELECT c.id AS "ConversationId",
              CASE WHEN m.sender = 'Customer' AND c.handling = 'Human' THEN 'Team'
                   WHEN m.sender = 'Customer' THEN 'Unanswered'
                   ELSE 'Unhelpful' END AS "Reason",
              coalesce(f.rated_at, m.sent_at) AS "OccurredAt"
            FROM conversations c
            JOIN LATERAL (
                SELECT id, sender, sent_at FROM messages
                WHERE conversation_id = c.id AND sender IN ('Customer','AiAgent','HumanAgent')
                ORDER BY ingestion_sequence DESC LIMIT 1
            ) m ON TRUE
            LEFT JOIN reply_feedback f ON f.message_id = m.id
            LEFT JOIN web_turn_samples pacing ON pacing.message_id = m.id
            WHERE c.tenant_id = {tenant} AND c.status = 'Open' AND
              (f.helpful IS FALSE OR (m.sender = 'Customer' AND (c.handling = 'Human' OR
                 (m.sent_at <= {now.AddMinutes(-2)} AND pacing.outcome IS DISTINCT FROM 'paused'))))
            ORDER BY "OccurredAt", c.id LIMIT 20
            """).ToListAsync(token).ConfigureAwait(false);
    }
}
