using Microsoft.EntityFrameworkCore;
using OmniAI.Domain.Tenants;

namespace OmniAI.Infrastructure.Persistence.Repositories;

internal static class StockWaitlistLock
{
    // Single-customer changes still use their own CRM locks. They can proceed together, but a
    // batch must see a stable audience until its alerts commit, regardless of audience size.
    // The two-int advisory key space is separate from the bigint customer and visitor locks.
    private const int WaitlistNamespace = 0x4E425741;

    internal static Task BeforeCustomerChangeAsync(OmniAiDbContext db, TenantId tenant, CancellationToken token) =>
        db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock_shared({WaitlistNamespace}, hashtext({tenant.Value.ToString()}))", token);

    internal static Task<bool> TryBeforeBatchRunAsync(OmniAiDbContext db, TenantId tenant, CancellationToken token) =>
        db.Database.SqlQuery<bool>($"""
            SELECT pg_try_advisory_xact_lock({WaitlistNamespace}, hashtext({tenant.Value.ToString()})) AS "Value"
            """).SingleAsync(token);

    internal static Task BeforeBatchRunAsync(OmniAiDbContext db, TenantId tenant, CancellationToken token) =>
        db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock({WaitlistNamespace}, hashtext({tenant.Value.ToString()}))", token);
}
