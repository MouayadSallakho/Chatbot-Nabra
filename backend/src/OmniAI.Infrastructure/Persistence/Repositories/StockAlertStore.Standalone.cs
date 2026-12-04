using Microsoft.EntityFrameworkCore;
using OmniAI.Application.Marketing;
using OmniAI.Domain.AiAgents;
using OmniAI.Domain.Customers;
using OmniAI.Domain.Tenants;
using OmniAI.Domain.WebChat;
using OmniAI.Infrastructure.Persistence.Configurations;

namespace OmniAI.Infrastructure.Persistence.Repositories;

internal sealed partial class StockAlertStore
{
    public async Task<StockWaitlistSession?> FindWaitlistSessionAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        var row = await db.Set<StockWaitlistSessionRow>().AsNoTracking()
            .SingleOrDefaultAsync(s => s.Id == sessionId, cancellationToken).ConfigureAwait(false);
        return row is null ? null : new StockWaitlistSession(row.Id, row.TenantId.Value, row.EndpointId.Value,
            row.AiAgentId.Value, row.CustomerId.Value, row.CredentialHash, row.ExpiresAt);
    }

    public async Task<VisitorStockAlertView?> GrantStandaloneAsync(Guid sessionId, Guid tenantId, Guid endpointId, Guid aiAgentId,
        WebChatAccessTokenHash credentialHash, string variant, DateTimeOffset now, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        var key = StockAlertVariant.Normalize(variant);
        ArgumentNullException.ThrowIfNull(credentialHash);
        if (sessionId == Guid.Empty || expiresAt <= now) { return null; }
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        // The first request has no customer to lock yet. Serialize creation under the stable
        // cookie ID so a lost response or parallel form never creates a second customer.
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({sessionId.ToString()}::text, 174913))", cancellationToken).ConfigureAwait(false);
        var previous = await FindWaitlistSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
        Guid customerId;
        if (previous is null)
        {
            var tenant = TenantId.From(tenantId);
            var customer = Customer.Create(tenant, displayName: null, now.ToUniversalTime());
            customerId = customer.Id.Value;
            db.Customers.Add(customer);
            db.Set<StockWaitlistSessionRow>().Add(new StockWaitlistSessionRow
            {
                Id = sessionId,
                TenantId = tenant,
                CustomerId = customer.Id,
                EndpointId = WebChatEndpointId.From(endpointId),
                AiAgentId = AiAgentId.From(aiAgentId),
                CredentialHash = credentialHash,
                CreatedAt = now.ToUniversalTime(),
                ExpiresAt = expiresAt.ToUniversalTime(),
            });
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            if (previous.TenantId != tenantId || previous.EndpointId != endpointId || previous.AiAgentId != aiAgentId
                || !previous.CredentialHash.Equals(credentialHash) || previous.ExpiresAt <= now)
            {
                return null;
            }
            customerId = previous.CustomerId;
        }
        var result = await ApplyInTransactionAsync(tenantId, customerId, key, StockAlertAction.Grant, null, null,
            sessionId, now, cancellationToken).ConfigureAwait(false);
        if (result is null) { return null; }
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return VisitorView(result);
    }

    public async Task<VisitorStockAlertView?> GetStandaloneAsync(StockWaitlistSession session, string variant, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        return VisitorView(await GetAsync(session.TenantId, session.CustomerId, variant, cancellationToken).ConfigureAwait(false));
    }

    public async Task<VisitorStockAlertView?> ApplyStandaloneAsync(StockWaitlistSession session, string variant,
        StockAlertAction action, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (action is not (StockAlertAction.Grant or StockAlertAction.Withdraw)) { throw new ArgumentOutOfRangeException(nameof(action)); }
        if (session.ExpiresAt <= now) { return null; }
        var result = await ApplyCoreAsync(session.TenantId, session.CustomerId, variant, action, null, null,
            session.Id, now, cancellationToken).ConfigureAwait(false);
        return VisitorView(result);
    }
}
