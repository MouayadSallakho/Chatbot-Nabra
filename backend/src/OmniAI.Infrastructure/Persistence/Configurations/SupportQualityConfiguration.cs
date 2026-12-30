using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using OmniAI.Domain.Conversations;
using OmniAI.Domain.Customers;

namespace OmniAI.Infrastructure.Persistence.Configurations;

// A rating contains no visitor identity, message bodies or extra free text.
internal sealed class ReplyFeedback
{
    public MessageId MessageId { get; init; }
    public bool Helpful { get; init; }
    public DateTimeOffset RatedAt { get; init; }
}

internal sealed class ReplyFeedbackConfiguration : IEntityTypeConfiguration<ReplyFeedback>
{
    public void Configure(EntityTypeBuilder<ReplyFeedback> builder)
    {
        builder.ToTable("reply_feedback");
        builder.HasKey(r => r.MessageId);
        builder.Property(r => r.MessageId).HasColumnName("message_id")
            .HasConversion(PersistenceConverters.MessageId).ValueGeneratedNever();
        builder.Property(r => r.Helpful).HasColumnName("helpful");
        builder.Property(r => r.RatedAt).HasColumnName("rated_at");
        builder.HasOne<Message>().WithOne().HasForeignKey<ReplyFeedback>(r => r.MessageId).OnDelete(DeleteBehavior.Cascade);
        builder.HasIndex(r => new { r.Helpful, r.RatedAt });
    }
}

// Deliberately limited to reviewed service preferences. No model or marketing access.
internal sealed class ServicePreference
{
    public CustomerId CustomerId { get; init; }
    public Guid Revision { get; init; }
    public required string Language { get; init; }
    public required string Style { get; init; }
}

internal sealed class ServicePreferenceConfiguration : IEntityTypeConfiguration<ServicePreference>
{
    public void Configure(EntityTypeBuilder<ServicePreference> builder)
    {
        builder.ToTable("customer_service_preferences");
        builder.HasKey(p => p.CustomerId);
        builder.Property(p => p.CustomerId).HasColumnName("customer_id")
            .HasConversion(PersistenceConverters.CustomerId).ValueGeneratedNever();
        builder.Property(p => p.Revision).HasColumnName("revision").IsConcurrencyToken();
        builder.Property(p => p.Language).HasColumnName("language").HasMaxLength(2);
        builder.Property(p => p.Style).HasColumnName("style").HasMaxLength(16);
        builder.HasOne<Customer>().WithOne().HasForeignKey<ServicePreference>(p => p.CustomerId).OnDelete(DeleteBehavior.Cascade);
    }
}
