using OmniAI.Application.Marketing.Journeys;

namespace OmniAI.Application.Marketing;

public sealed record CampaignSpec(string Name, string Journey, string Subject, string Channel, string Message,
    DateTimeOffset? ScheduledAt = null, int? DelayMinutes = null, int BudgetMinor = 1000, int UnitCostMinor = 1,
    int FrequencyCap = 3, int ChannelCap = 2, int QuietStart = 0, int QuietEnd = 0, int HoldoutPercent = 0,
    bool TemplateApproved = false, string TemplateVersion = "local-template-v1", string Language = "ar", string Currency = "USD", Guid? RequestId = null,
    string? VariantBMessage = null);
public sealed record CampaignView(Guid Id, int Version, string Status, CampaignSpec Spec,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset? ApprovedAt);
public sealed record StudioContact(Guid CustomerId, string? DisplayName);
public sealed record StudioExample(Guid CustomerId, string DisplayName, string Subject, string Channel, string Journey);
public sealed record StudioSettings(bool Stopped, int? FrequencyCap = null, int? ChannelCap = null, int? DailyBudgetMinor = null, string? Currency = null, bool ClearBudget = false);
public sealed record CampaignAudienceRow(Guid CustomerId, string? DisplayName, string Status, string Reason,
    DateTimeOffset? DueAt, string? TriggerEventId);
public sealed record CampaignPreview(int Total, int Eligible, int Waiting, int Excluded, int Control,
    IReadOnlyList<CampaignAudienceRow> Rows);
public sealed record CampaignDeliveryView(Guid DeliveryId, Guid CustomerId, string? DisplayName, string Status,
    string Reason, int Attempts, DateTimeOffset At);
public sealed record CampaignAuditView(string Action, DateTimeOffset At, int Version, Guid? ActorId);
public sealed record CampaignExperimentResult(int Version, string Arm, int Assigned, int Delivered, int Converted);
public sealed record CampaignHoldoutResult(int Version, int TreatmentAssigned, int TreatmentConverted, int ControlAssigned, int ControlConverted);
public sealed record CampaignServiceMetrics(int AttemptedPeople, int DeliveredPeople, int RepliedPeople,
    int WithdrawnPeople, int ComplaintPeople, int StaffReplySamples, double? AverageFirstStaffReplySeconds);
public sealed record CampaignReport(int Selected, int Delivered, int Control, int Waiting, int Unknown,
    int Rejected, int Skipped, long EstimatedMinor, long SpentMinor, int Conversions, decimal Revenue, decimal Refunds,
    IReadOnlyList<CampaignDeliveryView> Rows, IReadOnlyList<CampaignAuditView> Audit,
    int ControlConversions, int Replies, int Handoffs, IReadOnlyDictionary<string, decimal> NetRevenue,
    IReadOnlyList<CampaignExperimentResult>? Experiment = null, CampaignServiceMetrics? Service = null,
    IReadOnlyList<CampaignHoldoutResult>? Holdout = null);
public sealed record CampaignCommand(int Version, string Outcome = "delivered", int Limit = 100);
public sealed record CampaignEdit(int Version, CampaignSpec Spec);
public interface ICampaignStudio
{
    Task<StudioContact> CreateContactAsync(Guid tenant, string displayName, CancellationToken token);
    Task<IReadOnlyList<StudioContact>> ContactsAsync(Guid tenant, string? search, CancellationToken token);
    Task<StudioExample> ExampleAsync(Guid tenant, string journey, string reference, Guid actor, CancellationToken token);
    Task<bool> RecordEventAsync(Guid tenant, JourneyEvent input, Guid actor, CancellationToken token);
    Task<bool> RecordMerchantEventAsync(Guid tenant, JourneyEvent input, CancellationToken token);
    Task<IReadOnlyList<JourneyEvent>> EventsAsync(Guid tenant, Guid? customerId, string? subject, CancellationToken token);
    Task<CampaignView> SaveAsync(Guid tenant, Guid? campaign, int? version, CampaignSpec spec, Guid actor, CancellationToken token);
    Task<IReadOnlyList<CampaignView>> ListAsync(Guid tenant, CancellationToken token);
    Task<CampaignView?> GetAsync(Guid tenant, Guid campaign, CancellationToken token);
    Task<CampaignView> TransitionAsync(Guid tenant, Guid campaign, int version, string action, Guid actor, CancellationToken token);
    Task<CampaignPreview> PreviewAsync(Guid tenant, Guid campaign, int offset, CancellationToken token);
    Task<CampaignReport> RunAsync(Guid tenant, Guid campaign, CampaignCommand command, Guid? actor, bool reconcile, CancellationToken token);
    Task<CampaignReport> ReportAsync(Guid tenant, Guid campaign, int offset, CancellationToken token);
    Task<StudioSettings> SettingsAsync(Guid tenant, CancellationToken token);
    Task<StudioSettings> StopAsync(Guid tenant, StudioSettings settings, Guid actor, CancellationToken token);
    Task TickAsync(CancellationToken token);
}
