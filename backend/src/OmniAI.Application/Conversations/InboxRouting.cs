using OmniAI.Application.Authorization;
using OmniAI.Domain;
using OmniAI.Domain.Authorization;
using OmniAI.Domain.Conversations;
using OmniAI.Domain.Tenants;

namespace OmniAI.Application.Conversations;

public sealed record RoutingRule(string Channel, string Language, Guid RoleId);
public sealed record TagRoutingRule(string Tag, string Channel, int Priority, Guid RoleId);
public sealed record IntentRoutingRule(string Intent, Guid RoleId);
public sealed record RoutingTeam(Guid Id, string Name);
public sealed record RoutingSettings(IReadOnlyList<RoutingRule> Rules, IReadOnlyList<RoutingTeam> Teams, RoutingHours Hours, int FirstReplyTargetMinutes, int? EscalationDelayMinutes)
{
    public IReadOnlyList<IntentRoutingRule> IntentRules { get; init; } = [];
    public IReadOnlyList<TagRoutingRule> TagRules { get; init; } = [];
}

public sealed record RoutingCandidate(Guid RoleId, string Team, Guid UserId, string Member);
public sealed record RoutingPreview(uint Version, RoutingCandidate? Destination);
public sealed record RoutingConfirmation(uint Version, Guid RoleId, Guid UserId);
public enum RoutingConfirmationResult { Missing, Changed, Assigned }

public interface IInboxRoutingStore
{
    Task<RoutingPreview?> PreviewAsync(TenantId tenant, ConversationId id, DateTimeOffset now, CancellationToken token);
    Task<RoutingConfirmationResult> ConfirmAsync(TenantId tenant, ConversationId id, RoutingConfirmation expected, DateTimeOffset now, CancellationToken token);
    Task<RoutingSettings> ReadAsync(TenantId tenant, CancellationToken token);
    Task<bool> SetAsync(TenantId tenant, ChannelKind channel, string language, Guid? role, CancellationToken token);
    Task<bool> SetIntentAsync(TenantId tenant, string intent, Guid? role, CancellationToken token);
    Task<bool> SaveTagRuleAsync(TenantId tenant, TagRoutingRule rule, CancellationToken token);
    Task DeleteTagRuleAsync(TenantId tenant, string tag, string channel, CancellationToken token);
    Task SetEscalationAsync(TenantId tenant, int? delay, CancellationToken token);
    Task SetTargetAsync(TenantId tenant, int minutes, CancellationToken token);
    Task<bool> SetHoursAsync(TenantId tenant, RoutingHours hours, CancellationToken token);
}

public sealed class InboxRoutingHandler(TenantAuthorizer authorizer, IInboxRoutingStore store,
    TimeProvider clock, IConversationRealtimeNotifier realtime)
{
    private async Task<bool> CanRouteAsync(TenantId tenant, CancellationToken token) =>
        await authorizer.RequireAsync(tenant, PlatformPermissions.ConversationsView, token).ConfigureAwait(false) &&
        await authorizer.RequireAsync(tenant, PlatformPermissions.ConversationsAssign, token).ConfigureAwait(false);

    public async Task<RoutingPreview?> PreviewAsync(Guid tenantId, Guid conversationId, CancellationToken token)
    {
        var tenant = TenantId.From(tenantId);
        return await CanRouteAsync(tenant, token).ConfigureAwait(false)
            ? await store.PreviewAsync(tenant, ConversationId.From(conversationId), clock.GetUtcNow(), token).ConfigureAwait(false) : null;
    }

    public async Task<RoutingConfirmationResult> ConfirmAsync(Guid tenantId, Guid conversationId, RoutingConfirmation expected, CancellationToken token)
    {
        var tenant = TenantId.From(tenantId);
        if (!await CanRouteAsync(tenant, token).ConfigureAwait(false)) { return RoutingConfirmationResult.Missing; }
        var id = ConversationId.From(conversationId);
        var result = await store.ConfirmAsync(tenant, id, expected, clock.GetUtcNow(), token).ConfigureAwait(false);
        if (result == RoutingConfirmationResult.Assigned) { await realtime.AnnounceQuietlyAsync(tenant, id, token).ConfigureAwait(false); }
        return result;
    }

    private async Task<bool> CanManageAsync(TenantId tenant, CancellationToken token) =>
        await authorizer.RequireAsync(tenant, PlatformPermissions.WorkspaceManage, token).ConfigureAwait(false) &&
        await authorizer.RequireAsync(tenant, PlatformPermissions.ConversationsAssign, token).ConfigureAwait(false);

    public async Task<RoutingSettings?> ReadAsync(Guid tenantId, CancellationToken token)
    {
        var tenant = TenantId.From(tenantId);
        return await CanManageAsync(tenant, token).ConfigureAwait(false)
            ? await store.ReadAsync(tenant, token).ConfigureAwait(false) : null;
    }

    public async Task<bool> SetIntentAsync(Guid tenantId, string intent, Guid? role, CancellationToken token)
    {
        var tenant = TenantId.From(tenantId);
        if (!await CanManageAsync(tenant, token).ConfigureAwait(false)) { return false; }
        if (intent is not (RoutingIntent.Delivery or RoutingIntent.Billing) || role == Guid.Empty)
        {
            throw new DomainValidationException("Choose delivery or billing and a workspace role.") { Code = "conversations.routing.invalid" };
        }
        return await store.SetIntentAsync(tenant, intent, role, token).ConfigureAwait(false);
    }

    public async Task<bool> SaveTagRuleAsync(Guid tenantId, TagRoutingRule rule, CancellationToken token)
    {
        var tenant = TenantId.From(tenantId);
        if (!await CanManageAsync(tenant, token).ConfigureAwait(false)) { return false; }
        if (rule.Priority is < 1 or > 100 || rule.RoleId == Guid.Empty || !ValidChannel(rule.Channel))
        {
            throw new DomainValidationException("Choose a supported channel, workspace role and priority from 1 to 100.")
            { Code = "conversations.routing.tag_invalid" };
        }
        return await store.SaveTagRuleAsync(tenant, rule with { Tag = InboxLabel.Clean(rule.Tag) }, token).ConfigureAwait(false);
    }

    private static bool ValidChannel(string channel) => channel == "*" ||
        (Enum.TryParse<ChannelKind>(channel, out var kind) && Enum.IsDefined(kind) && kind.ToString() == channel);

    public async Task<bool> DeleteTagRuleAsync(Guid tenantId, string tag, string channel, CancellationToken token)
    {
        var tenant = TenantId.From(tenantId);
        if (!await CanManageAsync(tenant, token).ConfigureAwait(false)) { return false; }
        await store.DeleteTagRuleAsync(tenant, InboxLabel.Clean(tag), channel, token).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> SetEscalationAsync(Guid tenantId, int? delay, CancellationToken token)
    {
        var tenant = TenantId.From(tenantId);
        if (!await CanManageAsync(tenant, token).ConfigureAwait(false))
        {
            return false;
        }
        if (delay is < 0 or > 1440)
        {
            throw new DomainValidationException("Choose an escalation delay from 0 to 1440 minutes.")
            { Code = "conversations.routing.escalation_invalid" };
        }
        await store.SetEscalationAsync(tenant, delay, token).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> SetTargetAsync(Guid tenantId, int minutes, CancellationToken token)
    {
        var tenant = TenantId.From(tenantId);
        if (!await CanManageAsync(tenant, token).ConfigureAwait(false))
        {
            return false;
        }
        if (minutes is < 1 or > 1440)
        {
            throw new DomainValidationException("Choose a first reply target between 1 and 1440 minutes.")
            { Code = "conversations.routing.target_invalid" };
        }
        await store.SetTargetAsync(tenant, minutes, token).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> SetHoursAsync(Guid tenantId, RoutingHours hours, CancellationToken token)
    {
        var tenant = TenantId.From(tenantId);
        if (!await CanManageAsync(tenant, token).ConfigureAwait(false))
        {
            return false;
        }
        ArgumentNullException.ThrowIfNull(hours);
        hours.Validate();
        return await store.SetHoursAsync(tenant, hours, token).ConfigureAwait(false);
    }

    public async Task<bool> SetAsync(Guid tenantId, string channel, string language, Guid? role, CancellationToken token)
    {
        var tenant = TenantId.From(tenantId);
        if (!await CanManageAsync(tenant, token).ConfigureAwait(false))
        {
            return false;
        }
        if (!Enum.TryParse<ChannelKind>(channel, out var kind) || !Enum.IsDefined(kind) || kind.ToString() != channel ||
            language is not ("ar" or "en") || role == Guid.Empty)
        {
            throw new DomainValidationException("Select a supported channel, language and workspace role.")
            { Code = "conversations.routing.invalid" };
        }
        return await store.SetAsync(tenant, kind, language, role, token).ConfigureAwait(false);
    }
}
