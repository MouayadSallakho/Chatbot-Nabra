using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using OmniAI.Domain.AiAgents;
using OmniAI.Domain.Conversations;

namespace OmniAI.Infrastructure.Persistence.Configurations;

// No row means the original immediate response mode. Settings have their own
// revision, independent of concurrent changes to the agent's instructions.
internal sealed class WebExperienceRow
{
    public AiAgentId AgentId { get; init; }
    public Guid Revision { get; init; }
    public required string Settings { get; init; }
}

internal sealed class WebExperienceConfiguration : IEntityTypeConfiguration<WebExperienceRow>
{
    public void Configure(EntityTypeBuilder<WebExperienceRow> builder)
    {
        builder.ToTable("web_experiences");
        builder.HasKey(p => p.AgentId);
        builder.Property(p => p.AgentId).HasColumnName("agent_id")
            .HasConversion(PersistenceConverters.AiAgentId).ValueGeneratedNever();
        builder.Property(p => p.Revision).HasColumnName("revision").IsConcurrencyToken();
        builder.Property(p => p.Settings).HasColumnName("settings").HasColumnType("jsonb");
        builder.HasOne<AiAgent>().WithOne().HasForeignKey<WebExperienceRow>(p => p.AgentId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

// One observation per stored input. No content, credentials, client message
// keys, customer identifiers, or extra copies of feedback.
internal sealed class WebTurnSample
{
    public MessageId MessageId { get; init; }
    public AiAgentId AgentId { get; init; }
    public required string Mode { get; init; }
    public required string Outcome { get; init; }
    public DateTimeOffset SentAt { get; init; }
    public int ElapsedMs { get; init; }
}

internal sealed class WebTurnSampleConfiguration : IEntityTypeConfiguration<WebTurnSample>
{
    public void Configure(EntityTypeBuilder<WebTurnSample> builder)
    {
        builder.ToTable("web_turn_samples");
        builder.HasKey(s => s.MessageId);
        builder.Property(s => s.MessageId).HasColumnName("message_id")
            .HasConversion(PersistenceConverters.MessageId).ValueGeneratedNever();
        builder.Property(s => s.AgentId).HasColumnName("agent_id")
            .HasConversion(PersistenceConverters.AiAgentId);
        builder.Property(s => s.Mode).HasColumnName("mode").HasMaxLength(16);
        builder.Property(s => s.Outcome).HasColumnName("outcome").HasMaxLength(16);
        builder.Property(s => s.SentAt).HasColumnName("sent_at");
        builder.Property(s => s.ElapsedMs).HasColumnName("elapsed_ms");
        builder.HasOne<Message>().WithOne().HasForeignKey<WebTurnSample>(s => s.MessageId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<AiAgent>().WithMany().HasForeignKey(s => s.AgentId).OnDelete(DeleteBehavior.Cascade);
        builder.HasIndex(s => new { s.AgentId, s.SentAt });
    }
}
