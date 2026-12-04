using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using OmniAI.Domain.Conversations;
using OmniAI.Domain.Customers;
using OmniAI.Domain.Tenants;

namespace OmniAI.Infrastructure.Persistence.Configurations;

internal sealed class MarketingInboxReply
{
    public required TenantId TenantId { get; init; }
    public required string EventId { get; init; }
    public required string Source { get; init; }
    public required string Reference { get; init; }
    public required CustomerId CustomerId { get; init; }
    public required string Name { get; init; }
    public required string Subject { get; init; }
    public required ConversationId ConversationId { get; init; }
    public required MessageId MessageId { get; init; }
}

internal sealed class MarketingInboxReplyConfiguration : IEntityTypeConfiguration<MarketingInboxReply>
{
    public void Configure(EntityTypeBuilder<MarketingInboxReply> b)
    {
        b.ToTable("marketing_inbox_replies");
        b.HasKey(x => new { x.TenantId, x.EventId });
        b.Property(x => x.TenantId).HasColumnName("tenant_id").HasConversion(PersistenceConverters.TenantId);
        b.Property(x => x.EventId).HasColumnName("event_id").HasMaxLength(100);
        b.Property(x => x.Source).HasColumnName("source").HasMaxLength(16);
        b.Property(x => x.Reference).HasColumnName("reference").HasMaxLength(128);
        b.Property(x => x.CustomerId).HasColumnName("customer_id").HasConversion(PersistenceConverters.CustomerId);
        b.Property(x => x.Name).HasColumnName("name").HasMaxLength(200);
        b.Property(x => x.Subject).HasColumnName("subject").HasMaxLength(128);
        b.Property(x => x.ConversationId).HasColumnName("conversation_id").HasConversion(PersistenceConverters.ConversationId);
        b.Property(x => x.MessageId).HasColumnName("message_id").HasConversion(PersistenceConverters.MessageId);
        b.HasIndex(x => new { x.TenantId, x.Source, x.Reference, x.CustomerId });
        b.HasIndex(x => new { x.TenantId, x.ConversationId });
        b.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne<Customer>().WithMany().HasForeignKey(x => new { x.TenantId, x.CustomerId })
            .HasPrincipalKey(c => new { c.TenantId, c.Id }).OnDelete(DeleteBehavior.Cascade);
        b.HasOne<Conversation>().WithMany().HasForeignKey(x => x.ConversationId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne<Message>().WithMany().HasForeignKey(x => x.MessageId).OnDelete(DeleteBehavior.Cascade);
    }
}
