using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using OmniAI.Domain.Customers;
using OmniAI.Domain.Tenants;

namespace OmniAI.Infrastructure.Persistence.Configurations;

internal sealed class StockAlertBatch
{
    public required TenantId TenantId { get; init; }
    public required string EventId { get; init; }
    public required string Variant { get; init; }
    public required int Quantity { get; init; }
    public required Guid PreparedBy { get; init; }
    public required DateTimeOffset PreparedAt { get; init; }
    public Guid? CompletedBy { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}

internal sealed class StockAlertBatchRecipient
{
    public required TenantId TenantId { get; init; }
    public required string EventId { get; init; }
    public required CustomerId CustomerId { get; init; }
    public required DateTimeOffset RequestedAt { get; init; }
    public required string Status { get; set; }
    public string? Reason { get; set; }
}

internal sealed class StockAlertBatchConfiguration : IEntityTypeConfiguration<StockAlertBatch>
{
    public void Configure(EntityTypeBuilder<StockAlertBatch> row)
    {
        row.ToTable("marketing_stock_alert_batches", table =>
        {
            table.HasCheckConstraint("ck_stock_batch_quantity", "quantity >= 0");
            table.HasCheckConstraint("ck_stock_batch_completion", "(completed_at IS NULL) = (completed_by IS NULL)");
        });
        row.HasKey(b => new { b.TenantId, b.EventId });
        row.Property(b => b.TenantId).HasColumnName("tenant_id").HasConversion(PersistenceConverters.TenantId);
        row.Property(b => b.EventId).HasColumnName("event_id").HasMaxLength(128);
        row.Property(b => b.Variant).HasColumnName("variant_key").HasMaxLength(64);
        row.Property(b => b.Quantity).HasColumnName("quantity");
        row.Property(b => b.PreparedBy).HasColumnName("prepared_by");
        row.Property(b => b.PreparedAt).HasColumnName("prepared_at");
        row.Property(b => b.CompletedBy).HasColumnName("completed_by");
        row.Property(b => b.CompletedAt).HasColumnName("completed_at");
        row.HasOne<Tenant>().WithMany().HasForeignKey(b => b.TenantId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class StockAlertBatchRecipientConfiguration : IEntityTypeConfiguration<StockAlertBatchRecipient>
{
    public void Configure(EntityTypeBuilder<StockAlertBatchRecipient> row)
    {
        row.ToTable("marketing_stock_alert_batch_recipients", table =>
            table.HasCheckConstraint("ck_stock_batch_recipient_outcome",
                "(status IN ('pending', 'simulated') AND reason IS NULL) OR "
                + "(status = 'skipped' AND reason IS NOT NULL AND reason IN ('withdrawn', 'customer_merged', 'already_simulated', 'consent_required', 'purchased', 'insufficient_stock', 'inventory_unavailable'))"));
        row.HasKey(r => new { r.TenantId, r.EventId, r.CustomerId });
        row.Property(r => r.TenantId).HasColumnName("tenant_id").HasConversion(PersistenceConverters.TenantId);
        row.Property(r => r.EventId).HasColumnName("event_id").HasMaxLength(128);
        row.Property(r => r.CustomerId).HasColumnName("customer_id").HasConversion(PersistenceConverters.CustomerId);
        row.Property(r => r.RequestedAt).HasColumnName("requested_at");
        row.Property(r => r.Status).HasColumnName("status").HasMaxLength(16);
        row.Property(r => r.Reason).HasColumnName("reason").HasMaxLength(24);
        row.HasIndex(r => new { r.TenantId, r.EventId, r.RequestedAt, r.CustomerId }).HasDatabaseName("ix_stock_batch_recipient_fifo");
        row.HasOne<StockAlertBatch>().WithMany().HasForeignKey(r => new { r.TenantId, r.EventId }).OnDelete(DeleteBehavior.Cascade);
        row.HasOne<Customer>().WithMany().HasForeignKey(r => new { r.TenantId, r.CustomerId })
            .HasPrincipalKey(c => new { c.TenantId, c.Id }).OnDelete(DeleteBehavior.Cascade);
    }
}
