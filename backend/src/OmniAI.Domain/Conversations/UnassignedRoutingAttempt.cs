namespace OmniAI.Domain.Conversations;

/// <summary>The most recent automatic route that left an open conversation without a teammate.</summary>
public sealed record UnassignedRoutingAttempt(string Reason, string Source, string? Match, bool AfterHours,
    string? Team, DateTimeOffset OccurredAt);
