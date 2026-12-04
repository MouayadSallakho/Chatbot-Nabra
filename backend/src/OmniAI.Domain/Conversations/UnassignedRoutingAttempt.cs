namespace OmniAI.Domain.Conversations;

/// <summary>The most recent automatic route that left an open conversation without a teammate.</summary>
public sealed record UnassignedRoutingAttempt(string Reason, string Source, string? Match, bool AfterHours,
    string? Team, DateTimeOffset OccurredAt)
{
    public const string NoMatchingRule = "noMatchingRule";
    public const string NoOnCallTeam = "noOnCallTeam";
    public const string NoEligibleMember = "noEligibleMember";

    public static bool IsKnownReason(string reason) => reason is NoMatchingRule or NoOnCallTeam or NoEligibleMember;
}
