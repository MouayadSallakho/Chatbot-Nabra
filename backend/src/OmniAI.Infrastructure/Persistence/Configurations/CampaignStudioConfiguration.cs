using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using OmniAI.Domain.Customers;
using OmniAI.Domain.Tenants;

namespace OmniAI.Infrastructure.Persistence.Configurations;

internal sealed class StudioCampaignRow
{
    public TenantId TenantId { get; set; }
    public Guid Id { get; set; }
    public required string Name { get; set; }
    public required string Spec { get; set; }
    public int Version { get; set; }
    public required string Status { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? ApprovedAt { get; set; }
    public DateTimeOffset? NextRunAt { get; set; }
}
internal sealed class StudioEventRow
{
    public TenantId TenantId { get; set; }
    public required string EventId { get; set; }
    public CustomerId? CustomerId { get; set; }
    public required string Subject { get; set; }
    public required string Kind { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
    public DateTimeOffset RecordedAt { get; set; }
    public Guid ActorId { get; set; }
    public required string Data { get; set; }
    public string? DestinationKey { get; private set; }
}
internal sealed class StudioDeliveryRow
{
    public TenantId TenantId { get; set; }
    public Guid CampaignId { get; set; }
    public Guid Id { get; set; }
    public CustomerId CustomerId { get; set; }
    public required string Journey { get; set; }
    public required string Subject { get; set; }
    public required string Channel { get; set; }
    public required string TriggerEventId { get; set; }
    public int Version { get; set; }
    public required string Status { get; set; }
    public required string Reason { get; set; }
    public int Attempts { get; set; }
    public int CostMinor { get; set; }
    public required string Currency { get; set; }
    public string? Message { get; set; }
    public string? Identity { get; set; }
    public string? SourceReference { get; set; }
    public string? DestinationKey { get; private set; }
    public DateTimeOffset? HoldUntil { get; set; }
    public string? ResourceKey { get; set; }
    public DateTimeOffset RequestedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? AttemptedAt { get; set; }
    public DateTimeOffset? NextAttemptAt { get; set; }
}
internal sealed class StudioReceiptRow
{
    public TenantId TenantId { get; set; }
    public Guid DeliveryId { get; set; }
    public DateTimeOffset AcceptedAt { get; set; }
}
internal sealed class StudioAuditRow
{
    public TenantId TenantId { get; set; }
    public Guid Id { get; set; }
    public Guid? CampaignId { get; set; }
    public Guid? ActorId { get; set; }
    public required string Action { get; set; }
    public int Version { get; set; }
    public DateTimeOffset At { get; set; }
}
internal sealed class StudioSettingsRow
{
    public TenantId TenantId { get; set; }
    public bool Stopped { get; set; }
    public int FrequencyCap { get; set; } = 10;
    public int ChannelCap { get; set; } = 5;
    public int? DailyBudgetMinor { get; set; }
    public string Currency { get; set; } = "USD";
}
internal sealed class StudioExperimentMember
{
    public TenantId TenantId { get; set; }
    public Guid CampaignId { get; set; }
    public int Version { get; set; }
    public CustomerId CustomerId { get; set; }
    public required string Arm { get; set; }
    public DateTimeOffset AssignedAt { get; set; }
}
internal sealed class StudioExampleRow
{
    public TenantId TenantId { get; set; }
    public required string Reference { get; set; }
    public required string Journey { get; set; }
    public required string Subject { get; set; }
    public CustomerId CustomerId { get; set; }
}

internal sealed class CampaignStudioConfiguration :
    IEntityTypeConfiguration<StudioCampaignRow>, IEntityTypeConfiguration<StudioEventRow>, IEntityTypeConfiguration<StudioDeliveryRow>,
    IEntityTypeConfiguration<StudioAuditRow>, IEntityTypeConfiguration<StudioSettingsRow>, IEntityTypeConfiguration<StudioReceiptRow>,
    IEntityTypeConfiguration<StudioExampleRow>, IEntityTypeConfiguration<StudioExperimentMember>
{
    public void Configure(EntityTypeBuilder<StudioExperimentMember> b)
    {
        b.HasKey(x => new { x.TenantId, x.CampaignId, x.Version, x.CustomerId });
        b.Property(x => x.CustomerId).HasConversion(PersistenceConverters.CustomerId);
        b.Property(x => x.Arm).HasMaxLength(1);
        b.HasOne<StudioCampaignRow>().WithMany().HasForeignKey(x => new { x.TenantId, x.CampaignId }).OnDelete(DeleteBehavior.Cascade);
        b.HasOne<Customer>().WithMany().HasForeignKey(x => new { x.TenantId, x.CustomerId })
            .HasPrincipalKey(c => new { c.TenantId, c.Id }).OnDelete(DeleteBehavior.Cascade);
        Map(b, "marketing_experiment_members");
    }
    public void Configure(EntityTypeBuilder<StudioCampaignRow> b)
    {
        b.HasKey(x => new { x.TenantId, x.Id });
        b.Property(x => x.Spec).HasColumnType("jsonb");
        b.HasIndex(x => new { x.NextRunAt, x.TenantId }).HasFilter("status = 'approved' AND next_run_at IS NOT NULL");
        Map(b, "marketing_campaigns");
    }
    public void Configure(EntityTypeBuilder<StudioEventRow> b)
    {
        b.HasKey(x => new { x.TenantId, x.EventId });
        b.Property(x => x.EventId).HasMaxLength(128);
        b.Property(x => x.CustomerId).HasConversion(PersistenceConverters.NullableCustomerId);
        b.Property(x => x.Data).HasColumnType("jsonb");
        b.Property(x => x.DestinationKey).HasComputedColumnSql(DestinationExpression("(data->>'channel')", "(data->>'identity')"), stored: true);
        b.HasIndex(x => new { x.TenantId, x.DestinationKey, x.Kind, x.OccurredAt }).HasFilter("destination_key IS NOT NULL");
        b.HasIndex(x => new { x.TenantId, x.Subject, x.Kind, x.CustomerId });
        b.HasIndex(x => new { x.TenantId, x.CustomerId, x.Subject, x.OccurredAt });
        b.HasOne<Customer>().WithMany().HasForeignKey(x => new { x.TenantId, x.CustomerId })
            .HasPrincipalKey(c => new { c.TenantId, c.Id }).OnDelete(DeleteBehavior.Cascade);
        Map(b, "marketing_journey_events");
    }
    public void Configure(EntityTypeBuilder<StudioDeliveryRow> b)
    {
        b.HasKey(x => new { x.TenantId, x.Id });
        b.Property(x => x.CustomerId).HasConversion(PersistenceConverters.CustomerId);
        b.HasIndex(x => new { x.TenantId, x.CampaignId, x.CustomerId, x.TriggerEventId }).IsUnique();
        b.HasIndex(x => new { x.TenantId, x.Journey, x.Subject, x.CustomerId, x.TriggerEventId })
            .IsUnique().HasFilter("status IN ('delivered', 'unknown', 'control')");
        b.Property(x => x.DestinationKey).HasComputedColumnSql(DestinationExpression("channel", "identity"), stored: true);
        b.HasIndex(x => new { x.TenantId, x.DestinationKey, x.AttemptedAt }).HasFilter("destination_key IS NOT NULL");
        b.HasIndex(x => new { x.TenantId, x.DestinationKey, x.Subject, x.Journey }).HasFilter("destination_key IS NOT NULL");
        b.HasIndex(x => new { x.TenantId, x.Channel, x.SourceReference }).IsUnique()
            .HasFilter("source_reference IS NOT NULL AND status IN ('delivered', 'unknown', 'control')");
        b.HasIndex(x => new { x.TenantId, x.CustomerId, x.AttemptedAt });
        b.HasIndex(x => new { x.TenantId, x.ResourceKey, x.Status });
        b.HasOne<StudioCampaignRow>().WithMany().HasForeignKey(x => new { x.TenantId, x.CampaignId }).OnDelete(DeleteBehavior.Cascade);
        b.HasOne<Customer>().WithMany().HasForeignKey(x => new { x.TenantId, x.CustomerId })
            .HasPrincipalKey(c => new { c.TenantId, c.Id }).OnDelete(DeleteBehavior.Cascade);
        Map(b, "marketing_campaign_deliveries");
    }
    public void Configure(EntityTypeBuilder<StudioReceiptRow> b)
    {
        b.HasKey(x => new { x.TenantId, x.DeliveryId });
        b.HasOne<StudioDeliveryRow>().WithMany().HasForeignKey(x => new { x.TenantId, x.DeliveryId }).OnDelete(DeleteBehavior.Cascade);
        Map(b, "marketing_simulated_provider_receipts");
    }
    public void Configure(EntityTypeBuilder<StudioAuditRow> b)
    {
        b.HasKey(x => new { x.TenantId, x.Id });
        b.HasIndex(x => new { x.TenantId, x.CampaignId, x.At });
        Map(b, "marketing_campaign_audit");
    }
    public void Configure(EntityTypeBuilder<StudioSettingsRow> b)
    {
        b.HasKey(x => x.TenantId);
        Map(b, "marketing_studio_settings");
    }
    public void Configure(EntityTypeBuilder<StudioExampleRow> b)
    {
        b.HasKey(x => new { x.TenantId, x.Reference });
        b.Property(x => x.CustomerId).HasConversion(PersistenceConverters.CustomerId);
        b.HasOne<Customer>().WithMany().HasForeignKey(x => new { x.TenantId, x.CustomerId })
            .HasPrincipalKey(c => new { c.TenantId, c.Id }).OnDelete(DeleteBehavior.Cascade);
        Map(b, "marketing_studio_examples");
    }
    // A stored generated column also derives the key for all records written before destination deduplication.
    private static string DestinationExpression(string channel, string identity) => ($"""
        CASE WHEN {identity} IS NULL OR {channel} NOT IN ('whatsapp','instagram','messenger') THEN NULL
        WHEN {channel}='whatsapp' AND {identity} ~ '^[+() .0-9-]+$' AND length(regexp_replace({identity},'[^0-9]','','g')) BETWEEN 7 AND 15
          THEN {channel} || ':' || regexp_replace({identity},'[^0-9]','','g')
        ELSE {channel} || ':' || {identity} END
        """).ReplaceLineEndings("\r\n");

    private static void Map<T>(EntityTypeBuilder<T> b, string name) where T : class
    {
        b.ToTable(name);
        b.Property<TenantId>("TenantId").HasConversion(PersistenceConverters.TenantId);
        b.HasOne<Tenant>().WithMany().HasForeignKey("TenantId").OnDelete(DeleteBehavior.Cascade);
        foreach (var p in b.Metadata.GetProperties())
        {
            p.SetColumnName(JsonNamingPolicy.SnakeCaseLower.ConvertName(p.Name));
        }
    }
}
