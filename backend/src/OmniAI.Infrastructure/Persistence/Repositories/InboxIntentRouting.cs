using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using OmniAI.Domain.Authorization;
using OmniAI.Domain.Tenants;

namespace OmniAI.Infrastructure.Persistence.Repositories;

internal sealed class InboxIntentRoute
{
    public TenantId Tenant { get; init; }
    public required string Intent { get; init; }
    public TenantRoleId Role { get; init; }
}

internal sealed class InboxIntentRouteConfiguration : IEntityTypeConfiguration<InboxIntentRoute>
{
    public void Configure(EntityTypeBuilder<InboxIntentRoute> builder)
    {
        builder.ToTable("inbox_intent_routes");
        builder.HasKey(r => new { r.Tenant, r.Intent });
        builder.Property(r => r.Tenant).HasColumnName("tenant_id").HasConversion(PersistenceConverters.TenantId);
        builder.Property(r => r.Intent).HasColumnName("intent").HasMaxLength(16);
        builder.Property(r => r.Role).HasColumnName("role_id").HasConversion(PersistenceConverters.TenantRoleId);
        builder.HasOne<TenantRole>().WithMany().HasForeignKey(r => new { r.Role, r.Tenant })
            .HasPrincipalKey(r => new { r.Id, r.TenantId }).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed partial class InboxRoutingStore
{
    public async Task<bool> SetIntentAsync(TenantId tenant, string intent, Guid? role, CancellationToken token)
    {
        if (role is null)
        {
            await db.Set<InboxIntentRoute>().Where(r => r.Tenant == tenant && r.Intent == intent)
                .ExecuteDeleteAsync(token).ConfigureAwait(false);
            return true;
        }

        int changed = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO inbox_intent_routes (tenant_id, intent, role_id)
            SELECT tenant_id, {intent}, id FROM tenant_roles WHERE tenant_id = {tenant.Value} AND id = {role.Value}
            ON CONFLICT (tenant_id, intent) DO UPDATE SET role_id = excluded.role_id
            """, token).ConfigureAwait(false);
        return changed == 1;
    }
}
