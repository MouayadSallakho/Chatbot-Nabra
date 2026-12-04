using OmniAI.Domain.WebChat;

namespace OmniAI.Application.Marketing;

public enum StockAlertAction { Grant, Withdraw, Queue, Run }

public sealed record StockAlertEventView(string Action, DateTimeOffset At, Guid? ActorId, string? EvidenceVersion);

public sealed record VisitorStockAlertView(string Variant, string Consent);
public sealed record StorefrontCampaignChoice(string Variant, Guid EventId, bool StockAlert, bool WelcomeOffers, string Language, string TimeZone);
public sealed record StorefrontCampaignConsent(bool StockAlert, bool WelcomeOffers);

/// <summary>Internal credential binding. Only the visitor's minimal alert view crosses the HTTP boundary.</summary>
public sealed record StockWaitlistSession(Guid Id, Guid TenantId, Guid EndpointId, Guid AiAgentId,
    Guid CustomerId, WebChatAccessTokenHash CredentialHash, DateTimeOffset ExpiresAt);

public sealed record StockWaitlistRow(Guid CustomerId, string? DisplayName, DateTimeOffset? RequestedAt, string? Reason);

public sealed record StockWaitlistView(string Variant, int Quantity, int Total, int EligibleCount, int ExcludedCount,
    int Page, int PageSize, IReadOnlyList<StockWaitlistRow> Items);

public sealed record StockAlertView(
    string Variant,
    string Consent,
    string Delivery,
    string? Reason,
    IReadOnlyList<StockAlertEventView> History);

/// <summary>One local stock alert per customer and variant, with distinct visitor and staff evidence.</summary>
public interface IStockAlertStore
{
    Task<StockAlertView?> GetAsync(Guid tenantId, Guid customerId, string variant, CancellationToken cancellationToken);

    Task<StockAlertView?> ApplyAsync(
        Guid tenantId, Guid customerId, string variant, StockAlertAction action,
        Guid actorId, DateTimeOffset now, CancellationToken cancellationToken);

    Task<VisitorStockAlertView?> GetVisitorAsync(Guid tenantId, Guid conversationId, string variant, CancellationToken cancellationToken);

    Task<VisitorStockAlertView?> ApplyVisitorAsync(Guid tenantId, Guid conversationId, string variant,
        StockAlertAction action, DateTimeOffset now, CancellationToken cancellationToken);

    Task<StockWaitlistView> PreviewWaitlistAsync(Guid tenantId, string variant, int quantity, int page, CancellationToken cancellationToken);

    Task<StockAlertBatchView> PrepareBatchAsync(Guid tenantId, string eventId, string variant, int quantity,
        Guid actorId, DateTimeOffset now, CancellationToken cancellationToken);

    Task<StockAlertBatchView?> RunBatchAsync(Guid tenantId, string eventId, Guid actorId, DateTimeOffset now, CancellationToken cancellationToken);

    Task<StockAlertBatchView?> GetBatchAsync(Guid tenantId, string eventId, int page, CancellationToken cancellationToken);

    Task<StockWaitlistSession?> FindWaitlistSessionAsync(Guid sessionId, CancellationToken cancellationToken);

    Task<VisitorStockAlertView?> GrantStandaloneAsync(Guid sessionId, Guid tenantId, Guid endpointId, Guid aiAgentId,
        WebChatAccessTokenHash credentialHash, string variant, DateTimeOffset now, DateTimeOffset expiresAt, CancellationToken cancellationToken);

    Task<VisitorStockAlertView?> GetStandaloneAsync(StockWaitlistSession session, string variant, CancellationToken cancellationToken);

    Task<VisitorStockAlertView?> ApplyStandaloneAsync(StockWaitlistSession session, string variant,
        StockAlertAction action, DateTimeOffset now, CancellationToken cancellationToken);

    Task<StorefrontCampaignConsent?> StorefrontConsentAsync(StockWaitlistSession session, string variant,
        StorefrontCampaignChoice? change, CancellationToken cancellationToken);
}
