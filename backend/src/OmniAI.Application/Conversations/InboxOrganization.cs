using OmniAI.Domain;
using OmniAI.Domain.Tenants;
using OmniAI.Domain.Users;

namespace OmniAI.Application.Conversations;

public sealed record TagInput(string Name);
public sealed record SavedInboxView(string Name, string View, string? Term, string? Tag, string? Channel,
    string? Status, string? Assignee, DateOnly? From, DateOnly? Through)
{
    public SavedInboxView Validated()
    {
        if (View is not ("all" or "mine" or "needs-person" or "overdue") ||
            Channel is not (null or "" or "WebChat" or "WhatsApp" or "Messenger" or "Instagram") ||
            Status is not (null or "" or "Open" or "Closed") ||
            (Assignee is not (null or "" or "unassigned") && !Guid.TryParse(Assignee, out _)) ||
            Term is { Length: > 120 } || Term?.Contains('\0') == true || From > Through)
        {
            throw new DomainValidationException("Invalid saved inbox filters.") { Code = "conversations.view.invalid" };
        }
        return this with { Name = InboxLabel.Clean(Name), Tag = string.IsNullOrWhiteSpace(Tag) ? null : InboxLabel.Clean(Tag) };
    }
}

public static class InboxLabel
{
    public static string Clean(string? name)
    {
        string value = (name ?? "").Trim().Normalize();
        if (value.Length is 0 or > 60 || value.Any(char.IsControl))
        {
            throw new DomainValidationException("Use a name of 1–60 characters.") { Code = "conversations.label.invalid" };
        }
        return value;
    }

    public static string Key(string name) => Clean(name).ToUpperInvariant();
}

public interface IInboxOrganizationStore
{
    Task<IReadOnlyList<string>?> TagsAsync(TenantId tenant, Guid? conversation, CancellationToken token);
    Task<bool> ChangeTagAsync(TenantId tenant, Guid conversation, string name, bool remove, CancellationToken token);
    Task<IReadOnlyList<SavedInboxView>> ViewsAsync(TenantId tenant, UserId member, CancellationToken token);
    Task SaveAsync(TenantId tenant, UserId member, SavedInboxView view, CancellationToken token);
    Task DeleteAsync(TenantId tenant, UserId member, string name, CancellationToken token);
}
