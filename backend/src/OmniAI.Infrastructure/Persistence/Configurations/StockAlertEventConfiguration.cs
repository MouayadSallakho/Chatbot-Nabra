using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using OmniAI.Domain.Customers;
using OmniAI.Domain.Tenants;

namespace OmniAI.Infrastructure.Persistence.Configurations;

internal sealed class StockAlertEvent
{
    public required TenantId TenantId { get; init; }
    public required CustomerId CustomerId { get; init; }
    public required string Variant { get; init; }
    public required short Sequence { get; init; }
    public required string Action { get; init; }
    public required DateTimeOffset At { get; init; }
    public required Guid ActorId { get; init; }
    public string? CaptureMethod { get; init; }
    public string? EvidenceVersion { get; init; }
    public string? EvidenceTextEn { get; init; }
    public string? EvidenceTextAr { get; init; }
}

internal sealed class StockAlertEventConfiguration : IEntityTypeConfiguration<StockAlertEvent>
{
    public void Configure(EntityTypeBuilder<StockAlertEvent> row)
    {
        row.ToTable("marketing_stock_alert_events", table =>
        {
            table.HasCheckConstraint("ck_stock_alert_action",
                "action IN ('granted', 'withdrawn', 'queued', 'simulated', 'cancelled_merged')");
            table.HasCheckConstraint("ck_stock_alert_grant_evidence",
                "action <> 'granted' OR (capture_method IS NOT NULL AND evidence_version IS NOT NULL AND evidence_text_en IS NOT NULL AND evidence_text_ar IS NOT NULL)");
        });
        row.HasKey(e => new { e.TenantId, e.CustomerId, e.Variant, e.Sequence });
        row.HasIndex(e => new { e.TenantId, e.CustomerId, e.Variant, e.Action }).IsUnique();
        row.Property(e => e.TenantId).HasColumnName("tenant_id").HasConversion(PersistenceConverters.TenantId);
        row.Property(e => e.CustomerId).HasColumnName("customer_id").HasConversion(PersistenceConverters.CustomerId);
        row.Property(e => e.Variant).HasColumnName("variant_key").HasMaxLength(64);
        row.Property(e => e.Sequence).HasColumnName("sequence");
        row.Property(e => e.Action).HasColumnName("action").HasMaxLength(24);
        row.Property(e => e.ActorId).HasColumnName("actor_id");
        row.Property(e => e.At).HasColumnName("occurred_at");
        row.Property(e => e.CaptureMethod).HasColumnName("capture_method").HasMaxLength(48);
        row.Property(e => e.EvidenceVersion).HasColumnName("evidence_version").HasMaxLength(64);
        row.Property(e => e.EvidenceTextEn).HasColumnName("evidence_text_en").HasMaxLength(256);
        row.Property(e => e.EvidenceTextAr).HasColumnName("evidence_text_ar").HasMaxLength(256);
        row.HasOne<Customer>().WithMany()
            .HasForeignKey(e => new { e.TenantId, e.CustomerId })
            .HasPrincipalKey(c => new { c.TenantId, c.Id })
            .OnDelete(DeleteBehavior.Cascade);
    }
}
