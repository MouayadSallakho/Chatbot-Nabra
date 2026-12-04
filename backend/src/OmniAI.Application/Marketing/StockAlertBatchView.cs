namespace OmniAI.Application.Marketing;

public sealed record StockAlertBatchRow(Guid CustomerId, string? DisplayName, DateTimeOffset RequestedAt, string Status, string? Reason);

public sealed record StockAlertBatchView(
    string EventId, string Variant, int Quantity, string Status, DateTimeOffset PreparedAt, DateTimeOffset? CompletedAt,
    int SelectedCount, int SimulatedCount, int SkippedCount, int Page, int PageSize, bool Replayed,
    IReadOnlyList<StockAlertBatchRow> Items);
