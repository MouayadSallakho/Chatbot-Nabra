using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using OmniAI.Domain.AiAgents;
using OmniAI.Domain.Customers;
using OmniAI.Domain.Tenants;
using OmniAI.Domain.WebChat;

namespace OmniAI.Infrastructure.Persistence.Configurations;

internal sealed class StockWaitlistSessionRow
{
    public required Guid Id { get; init; }
    public required TenantId TenantId { get; init; }
    public required CustomerId CustomerId { get; init; }
    public required WebChatEndpointId EndpointId { get; init; }
    public required AiAgentId AiAgentId { get; init; }
    public required WebChatAccessTokenHash CredentialHash { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
}

internal sealed class StockWaitlistSessionConfiguration : IEntityTypeConfiguration<StockWaitlistSessionRow>
{
    public void Configure(EntityTypeBuilder<StockWaitlistSessionRow> row)
    {
        row.ToTable("marketing_waitlist_sessions", t =>
            t.HasCheckConstraint("ck_waitlist_session_lifetime", "expires_at > created_at"));
        row.HasKey(s => s.Id);
        row.Property(s => s.Id).HasColumnName("id").ValueGeneratedNever();
        row.Property(s => s.TenantId).HasColumnName("tenant_id").HasConversion(PersistenceConverters.TenantId);
        row.Property(s => s.CustomerId).HasColumnName("customer_id").HasConversion(PersistenceConverters.CustomerId);
        row.Property(s => s.EndpointId).HasColumnName("endpoint_id").HasConversion(PersistenceConverters.WebChatEndpointId);
        row.Property(s => s.AiAgentId).HasColumnName("ai_agent_id").HasConversion(PersistenceConverters.AiAgentId);
        row.Property(s => s.CredentialHash).HasColumnName("credential_hash").HasConversion(PersistenceConverters.WebChatAccessTokenHash);
        row.Property(s => s.CreatedAt).HasColumnName("created_at");
        row.Property(s => s.ExpiresAt).HasColumnName("expires_at");
        row.HasIndex(s => s.CredentialHash).IsUnique();
        row.HasOne<Customer>().WithMany().HasForeignKey(s => new { s.TenantId, s.CustomerId })
            .HasPrincipalKey(c => new { c.TenantId, c.Id }).OnDelete(DeleteBehavior.Cascade);
        row.HasOne<WebChatEndpoint>().WithMany().HasForeignKey(s => new { s.EndpointId, s.TenantId })
            .HasPrincipalKey(e => new { e.Id, e.TenantId }).OnDelete(DeleteBehavior.Restrict);
        row.HasOne<AiAgent>().WithMany().HasForeignKey(s => new { s.AiAgentId, s.TenantId })
            .HasPrincipalKey(a => new { a.Id, a.TenantId }).OnDelete(DeleteBehavior.Restrict);
    }
}
