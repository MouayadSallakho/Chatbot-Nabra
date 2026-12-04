namespace OmniAI.Application.Marketing;

public enum StockAlertAction { Grant, Withdraw, Queue, Run }

public sealed record StockAlertEventView(string Action, DateTimeOffset At, Guid ActorId, string? EvidenceVersion);

public sealed record StockAlertView(
    string Variant,
    string Consent,
    string Delivery,
    string? Reason,
    IReadOnlyList<StockAlertEventView> History);

/// <summary>One staff-attested, local-only alert per customer and product variant.</summary>
public interface IStockAlertStore
{
    Task<StockAlertView?> GetAsync(Guid tenantId, Guid customerId, string variant, CancellationToken cancellationToken);

    Task<StockAlertView?> ApplyAsync(
        Guid tenantId, Guid customerId, string variant, StockAlertAction action,
        Guid actorId, DateTimeOffset now, CancellationToken cancellationToken);
}
