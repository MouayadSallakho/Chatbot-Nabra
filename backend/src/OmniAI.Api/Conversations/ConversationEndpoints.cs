using System.Text.Json.Serialization;
using OmniAI.Api.Http;
using OmniAI.Api.Security;
using OmniAI.Application.Concurrency;
using OmniAI.Application.Conversations;
using OmniAI.Application.Conversations.Persistence;
using OmniAI.Domain.Conversations;

namespace OmniAI.Api.Conversations;

/// <summary>
/// A member of the workspace, as a conversation screen names one.
/// </summary>
/// <remarks>
/// Published on the admin API only. Every public transport builds its own view
/// type, and none of them has a field this could be assigned to — which is what
/// stops an employee's email reaching a customer by an oversight rather than by a
/// rule somebody has to remember.
/// <para>
/// <strong>Phase 39.1: the display name beside the email.</strong> Null when the
/// person has not given one; the email is still there, because older clients read
/// it and it is the label to show without a name. This one record is what
/// <c>assignedTo</c>, <c>takenOverBy</c>, a transcript message's <c>sentBy</c>, an
/// event's <c>actor</c> and the assignee list all publish.
/// </para>
/// </remarks>
public sealed record WorkspaceMemberResponse(Guid UserId, string Email, string? DisplayName);

/// <summary>What <c>POST …/conversations/read-all</c> did (Phase 39.1).</summary>
/// <param name="Marked">
/// How many conversations were unread for the caller and are now read; 0 when
/// there were none, so a repeated call answers 0.
/// </param>
public sealed record MarkAllConversationsReadResponse(int Marked);

/// <summary><c>GET …/conversations/unread-count</c> (Phase 39.1).</summary>
/// <param name="Count">Conversations unread for the caller, by the list's own rule.</param>
public sealed record ConversationUnreadCountResponse(int Count);

/// <summary>Who a conversation is with (Phase 37.4).</summary>
/// <param name="DisplayName">The name somebody in the workspace gave them, or null.</param>
/// <param name="LabelCode">
/// <c>Named</c>, <c>WhatsAppCustomer</c>, <c>AnonymousVisitor</c> or
/// <c>UnnamedCustomer</c>: the client words the label by this code, in the
/// reader's language, when there is no name.
/// </param>
/// <param name="Reference">
/// For a WhatsApp conversation, its number masked to the last four digits
/// (<c>••••1234</c>); null on every other channel. Never the raw number.
/// </param>
/// <param name="ShortCode">
/// Six Crockford base32 characters derived from the customer id, the same in every
/// list ("Visitor 7KQ2MX"). A label, never a key: two customers can share one.
/// </param>
public sealed record ConversationCustomerResponse(
    Guid Id,
    string? DisplayName,
    string LabelCode,
    string? Reference,
    string ShortCode);

/// <summary>One conversation, in a workspace's list.</summary>
/// <param name="Customer">Who it is with (Phase 37.4).</param>
/// <param name="Unread">
/// Whether its newest message is beyond the reader's own read marker, or the reader
/// never marked it read and it has a message (Phase 37.4).
/// </param>
/// <param name="TakenOverBy">
/// Who took it over (Phase 38.7a): present while a person handles it and a
/// takeover event records who, the newest one winning; null in AI mode and for a
/// takeover from before Phase 37.4. Named as the transcript names event actors.
/// </param>
/// <param name="NeedsPerson">
/// Whether it is in <c>filter=needs-person</c> (Phase 38.7a); always agrees with it.
/// </param>
/// <param name="NeedsPersonReason">
/// <c>PersonHandling</c>, <c>AiTurnFailed</c> or <c>ReturnedUnanswered</c>; null
/// exactly when <c>needsPerson</c> is false (Phase 38.7a).
/// </param>
public sealed record ConversationSummaryResponse(
    Guid Id,
    string Channel,
    string Status,
    string Handling,
    DateTimeOffset StartedAt,
    DateTimeOffset LastActivityAt,
    string? AgentName,
    int MessageCount,
    string? LastMessagePreview,
    string? LastMessageSender,
    WorkspaceMemberResponse? AssignedTo,
    ConversationCustomerResponse? Customer,
    bool Unread,
    WorkspaceMemberResponse? TakenOverBy,
    bool NeedsPerson,
    string? NeedsPersonReason, DateTimeOffset? WaitingSince = null, string? Etag = null);

/// <summary>A page of conversations.</summary>
public sealed record ConversationPageResponse(
    IReadOnlyList<ConversationSummaryResponse> Items,
    int Page,
    int PageSize,
    int Total, int? FirstReplyTargetMinutes = null);

/// <summary>One conversation's detail.</summary>
/// <param name="Customer">Who it is with (Phase 37.4).</param>
/// <param name="Unread">As on the list, for the reader (Phase 37.4).</param>
/// <param name="LastReadSequence">
/// The reader's own read marker, or null when they never marked it read (Phase 37.4).
/// </param>
/// <param name="TakenOverBy">As on the list (Phase 38.7a).</param>
/// <param name="NeedsPerson">As on the list (Phase 38.7a).</param>
/// <param name="NeedsPersonReason">As on the list (Phase 38.7a).</param>
public sealed record ConversationDetailResponse(
    Guid Id,
    string Channel,
    string Status,
    string Handling,
    DateTimeOffset StartedAt,
    DateTimeOffset LastActivityAt,
    string? AgentName,
    int MessageCount,
    WorkspaceMemberResponse? AssignedTo,
    ConversationCustomerResponse? Customer,
    bool Unread,
    long? LastReadSequence,
    WorkspaceMemberResponse? TakenOverBy,
    bool NeedsPerson,
    string? NeedsPersonReason,
    OmniAI.Application.WhatsApp.ReplyWindow? ReplyWindow,
    UnassignedRoutingAttempt? UnassignedRouting,
    OmniAI.Application.Marketing.MarketingOrigin? MarketingOrigin = null);

/// <summary>A reply written by a person.</summary>
/// <param name="ClientMessageId">
/// Generated by the composer before the request leaves the browser. Sending the
/// same one twice stores one message.
/// </param>
public sealed record ReplyToConversationRequest(string? ClientMessageId, string? Text);

/// <summary>Who to route a conversation to, or nobody.</summary>
public sealed record AssignConversationRequest(Guid? Member);

public sealed record SaveQuickReplyRequest(string? Text);
public sealed record FirstReplyTargetRequest([property: JsonRequired] int Minutes);
public sealed record SaveRoutingRuleRequest(Guid RoleId);

/// <summary>Mark a conversation read up to a message (Phase 37.4).</summary>
/// <param name="Sequence">
/// The sequence of the newest message the reader has seen. A value above the
/// newest message is clamped to it; a value below the stored marker changes nothing.
/// </param>
public sealed record MarkConversationReadRequest(long? Sequence);

/// <summary>
/// Something that happened in a transcript that is not a message (Phase 37.4).
/// </summary>
/// <param name="Id">Stable; an event on a page boundary can come with both pages.</param>
/// <param name="Kind"><c>AiTurnFailed</c>, <c>TakenOver</c> or <c>ReturnedToAi</c>.</param>
/// <param name="At">When it happened.</param>
/// <param name="AfterSequence">The sequence of the message it follows; zero before the first.</param>
/// <param name="Actor">Who, for <c>TakenOver</c> and <c>ReturnedToAi</c>; null for a failed turn.</param>
/// <param name="Reason">
/// For <c>AiTurnFailed</c>, a stable code with no provider detail
/// (<c>generation_failed</c>); null otherwise.
/// </param>
public sealed record TranscriptEventResponse(
    Guid Id,
    string Kind,
    DateTimeOffset At,
    long AfterSequence,
    WorkspaceMemberResponse? Actor,
    string? Reason);

/// <summary>One message in a transcript.</summary>
/// <remarks>
/// Carries the ingestion sequence because it is the pagination cursor. It is not
/// a timestamp and must not be rendered as one; it is the platform's ordering,
/// which is what makes paging a transcript stable while it is still being added
/// to.
/// </remarks>
/// <param name="SentBy">
/// For a reply a person wrote, who wrote it. Null for every other sender.
/// </param>
public sealed record TranscriptMessageResponse(
    Guid Id,
    string Sender,
    string Text,
    DateTimeOffset SentAt,
    long Sequence,
    WorkspaceMemberResponse? SentBy,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? Attachments = null);

/// <summary>A page of a transcript.</summary>
/// <param name="PreviousCursor">
/// The sequence to pass as <c>before</c> for the page before this one, or null
/// when nothing is earlier (Phase 37.4).
/// </param>
/// <param name="Events">
/// Only with <c>include=events</c> (Phase 37.4); absent otherwise.
/// </param>
public sealed record TranscriptPageResponse(
    IReadOnlyList<TranscriptMessageResponse> Items,
    long? NextCursor,
    long? PreviousCursor = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<TranscriptEventResponse>? Events = null);

/// <summary>
/// Reading a workspace's conversations.
/// </summary>
/// <remarks>
/// <strong>Read-only, and every route needs <c>conversations.view</c>.</strong>
/// There is no reply, no assignment and no delete, because none of those exist
/// yet — and an endpoint that accepted a reply would need a human-agent identity
/// the platform has not designed.
/// <para>
/// <strong>An anonymous visitor's credential is worth nothing here.</strong>
/// These routes require an authenticated session and a membership decision; the
/// conversation cookie is not read, is not sent to this path, and could not
/// satisfy the authorizer if it were.
/// </para>
/// </remarks>
internal static class ConversationEndpoints
{
    public static IEndpointRouteBuilder MapConversationEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        RouteGroupBuilder workspace = endpoints
            .MapGroup("/api/tenants/{tenantId:guid}/conversations")
            .WithTags("Conversations")
            .RequireAuthorization()
            .AddEndpointFilter<AntiforgeryEndpointFilter>();

        workspace.MapOrganization();
        workspace.MapGet("/", ListAsync)
            .WithName("ListTenantConversations")
            .WithSummary("Lists conversations, most recently active first, with the customer, the reader's unread state, who took it over and why it needs a person. Optional filter=needs-person, which keeps exactly the rows whose needsPerson is true, or filter=mine (Phase 39.1), which keeps the rows assigned to the reader or taken over by the reader; filter=overdue lists open unassigned conversations past their first reply target, oldest wait first; 400 conversations.filter.invalid for any other value; total counts the filtered set.")
            .Produces<ConversationPageResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden);

        workspace.MapGet("/{conversationId:guid}", GetAsync)
            .WithName("GetTenantConversationById")
            .WithSummary("Reads one conversation with its ETag, the customer, the reader's unread state and read marker, who took it over and why it needs a person.")
            .Produces<ConversationDetailResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status403Forbidden);

        workspace.MapGet("/{conversationId:guid}/messages", ListMessagesAsync)
            .WithName("ListTenantConversationMessages")
            .WithSummary("Reads a transcript page, ascending inside the page. Forwards with after (unchanged), or backwards with tail=true or before={sequence}; after with tail or before is 400 transcript.cursor.conflict. include=events adds failed AI turns, takeovers and returns to the AI in the page's span (400 transcript.include.invalid for anything else).")
            .Produces<TranscriptPageResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden);

        workspace.MapPost("/{conversationId:guid}/read", MarkReadAsync)
            .WithName("MarkTenantConversationRead")
            .WithSummary("Moves the caller's own read marker forward to a message sequence (clamped to the newest message; never moves back). conversations.view; no If-Match.")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden);

        // Phase 39.1 (note 6). Static segments: they cannot collide with the
        // {conversationId:guid} routes.
        workspace.MapPost("/read-all", MarkAllReadAsync)
            .WithName("MarkAllTenantConversationsRead")
            .WithSummary("Moves the caller's own read marker to the newest message of every conversation of the workspace that is unread for them, in one statement; marked counts them, and a second call answers 0. conversations.view; no If-Match. When marked > 0 the caller's own member group hears conversationsRead (payload: the workspace id).")
            .Produces<MarkAllConversationsReadResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status403Forbidden);

        workspace.MapGet("/unread-count", CountUnreadAsync)
            .WithName("CountTenantConversationsUnread")
            .WithSummary("How many of the workspace's conversations are unread for the caller, by the list's own unread rule: what read-all would mark. conversations.view.")
            .Produces<ConversationUnreadCountResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status403Forbidden);

        // The operational routes. All four are unsafe writes on the same
        // authenticated, antiforgery-protected group as everything else here:
        // there is no public entry to any of them, and a visitor's conversation
        // credential opens none of them.
        workspace.MapPost("/{conversationId:guid}/take-over", TakeOverAsync)
            .WithName("TakeOverTenantConversation")
            .Produces<ConversationDetailResponse>(StatusCodes.Status200OK);

        workspace.MapPost("/{conversationId:guid}/return-to-ai", ReturnToAiAsync)
            .WithName("ReturnTenantConversationToAi")
            .Produces<ConversationDetailResponse>(StatusCodes.Status200OK);

        workspace.MapPut("/{conversationId:guid}/assignment", AssignAsync)
            .WithName("AssignTenantConversation")
            .Produces<ConversationDetailResponse>(StatusCodes.Status200OK);

        workspace.MapPost("/{conversationId:guid}/messages", ReplyAsync)
            .WithName("ReplyToTenantConversation")
            .Produces<TranscriptMessageResponse>(StatusCodes.Status200OK);

        workspace.MapGet("/quality", async (Guid tenantId, HttpContext http, SupportQualityHandler handler, CancellationToken token) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return await handler.QueueAsync(tenantId, token).ConfigureAwait(false) is { } rows
                ? Results.Ok(rows) : Results.NotFound();
        }).WithName("ReviewSupportQuality").Produces<IReadOnlyList<QualityItem>>();

        workspace.MapGet("/{conversationId:guid}/notes", async (Guid tenantId, Guid conversationId, long? before,
            ConversationNotesHandler handler, CancellationToken token) =>
            await handler.ListAsync(tenantId, conversationId, before, token).ConfigureAwait(false) is { } page
                ? Results.Ok(page) : Results.NotFound()).WithName("ListConversationNotes").Produces<ConversationNotePage>();
        workspace.MapPost("/{conversationId:guid}/notes", async (Guid tenantId, Guid conversationId, AddConversationNote request,
            ConversationNotesHandler handler, CancellationToken token) =>
            await handler.AddAsync(tenantId, conversationId, request, token).ConfigureAwait(false) is { } note
                ? Results.Ok(note) : Results.NotFound()).WithName("AddConversationNote").Produces<ConversationNote>();

        workspace.MapGet("/{conversationId:guid}/routing-preview", async (Guid tenantId, Guid conversationId, InboxRoutingHandler handler, CancellationToken token) =>
            await handler.PreviewAsync(tenantId, conversationId, token) is { } preview ? Results.Ok(preview) : Results.NotFound())
            .Produces<RoutingPreview>().Produces(StatusCodes.Status404NotFound);
        workspace.MapPost("/{conversationId:guid}/routing-confirmation", async (Guid tenantId, Guid conversationId, RoutingConfirmation expected, InboxRoutingHandler handler, CancellationToken token) =>
            await handler.ConfirmAsync(tenantId, conversationId, expected, token) switch
            {
                RoutingConfirmationResult.Assigned => Results.NoContent(),
                RoutingConfirmationResult.Changed => Results.Conflict(),
                _ => Results.NotFound(),
            }).Produces(StatusCodes.Status204NoContent).Produces(StatusCodes.Status409Conflict).Produces(StatusCodes.Status404NotFound);
        workspace.MapGet("/routing", async (Guid tenantId, InboxRoutingHandler handler, CancellationToken token) =>
            await handler.ReadAsync(tenantId, token).ConfigureAwait(false) is { } settings ? Results.Ok(settings) : Results.NotFound());
        workspace.MapPut("/routing/escalation", async (Guid tenantId, FirstReplyTargetRequest request, InboxRoutingHandler handler, CancellationToken token) =>
            await handler.SetEscalationAsync(tenantId, request.Minutes, token).ConfigureAwait(false) ? Results.NoContent() : Results.NotFound())
            .Produces(StatusCodes.Status204NoContent).Produces(StatusCodes.Status404NotFound);
        workspace.MapDelete("/routing/escalation", async (Guid tenantId, InboxRoutingHandler handler, CancellationToken token) =>
            await handler.SetEscalationAsync(tenantId, null, token).ConfigureAwait(false) ? Results.NoContent() : Results.NotFound())
            .Produces(StatusCodes.Status204NoContent).Produces(StatusCodes.Status404NotFound);
        workspace.MapPut("/routing/first-reply-target", async (Guid tenantId, FirstReplyTargetRequest request, InboxRoutingHandler handler, CancellationToken token) =>
            await handler.SetTargetAsync(tenantId, request.Minutes, token).ConfigureAwait(false) ? Results.NoContent() : Results.NotFound())
            .Produces(StatusCodes.Status204NoContent).Produces(StatusCodes.Status404NotFound);
        workspace.MapPut("/routing/hours", async (Guid tenantId, RoutingHours request, InboxRoutingHandler handler, CancellationToken token) =>
            await handler.SetHoursAsync(tenantId, request, token).ConfigureAwait(false) ? Results.NoContent() : Results.NotFound())
            .Produces(StatusCodes.Status204NoContent).Produces(StatusCodes.Status404NotFound);
        workspace.MapPut("/routing/intents/{intent}", async (Guid tenantId, string intent, SaveRoutingRuleRequest request, InboxRoutingHandler handler, CancellationToken token) =>
            await handler.SetIntentAsync(tenantId, intent, request.RoleId, token).ConfigureAwait(false) ? Results.NoContent() : Results.NotFound())
            .Produces(StatusCodes.Status204NoContent).Produces(StatusCodes.Status404NotFound);
        workspace.MapDelete("/routing/intents/{intent}", async (Guid tenantId, string intent, InboxRoutingHandler handler, CancellationToken token) =>
            await handler.SetIntentAsync(tenantId, intent, null, token).ConfigureAwait(false) ? Results.NoContent() : Results.NotFound())
            .Produces(StatusCodes.Status204NoContent).Produces(StatusCodes.Status404NotFound);
        workspace.MapPut("/routing/tag-rules", async (Guid tenantId, TagRoutingRule rule, InboxRoutingHandler handler, CancellationToken token) =>
            await handler.SaveTagRuleAsync(tenantId, rule, token).ConfigureAwait(false) ? Results.NoContent() : Results.NotFound())
            .Produces(StatusCodes.Status204NoContent).Produces(StatusCodes.Status404NotFound);
        workspace.MapDelete("/routing/tag-rules", async (Guid tenantId, string tag, string channel, InboxRoutingHandler handler, CancellationToken token) =>
            await handler.DeleteTagRuleAsync(tenantId, tag, channel, token).ConfigureAwait(false) ? Results.NoContent() : Results.NotFound())
            .Produces(StatusCodes.Status204NoContent).Produces(StatusCodes.Status404NotFound);
        workspace.MapPut("/routing/{channel}/{language}", async (Guid tenantId, string channel, string language,
            SaveRoutingRuleRequest request, InboxRoutingHandler handler, CancellationToken token) =>
            await handler.SetAsync(tenantId, channel, language, request.RoleId, token).ConfigureAwait(false) ? Results.NoContent() : Results.NotFound())
            .Produces(StatusCodes.Status204NoContent).Produces(StatusCodes.Status404NotFound);
        workspace.MapDelete("/routing/{channel}/{language}", async (Guid tenantId, string channel, string language,
            InboxRoutingHandler handler, CancellationToken token) =>
            await handler.SetAsync(tenantId, channel, language, null, token).ConfigureAwait(false) ? Results.NoContent() : Results.NotFound())
            .Produces(StatusCodes.Status204NoContent).Produces(StatusCodes.Status404NotFound);
        workspace.MapGet("/quick-replies/{language}", async (Guid tenantId, string language, QuickReplyHandler handler, CancellationToken token) =>
        {
            var replies = await handler.ListAsync(tenantId, language, token).ConfigureAwait(false);
            return replies is null ? Results.NotFound() : Results.Ok(replies);
        }).WithName("ListWorkspaceQuickReplies").Produces<IReadOnlyList<QuickReply>>();
        workspace.MapPost("/quick-replies/{language}", async (Guid tenantId, string language, SaveQuickReplyRequest request, QuickReplyHandler handler, CancellationToken token) =>
            await handler.AddAsync(tenantId, language, request.Text, token).ConfigureAwait(false) ? Results.NoContent() : Results.NotFound())
            .WithName("SaveWorkspaceQuickReply").Produces(StatusCodes.Status204NoContent).ProducesProblem(StatusCodes.Status400BadRequest);
        workspace.MapDelete("/quick-replies/{language}/{id:guid}", async (Guid tenantId, string language, Guid id, QuickReplyHandler handler, CancellationToken token) =>
            await handler.DeleteAsync(tenantId, language, id, token).ConfigureAwait(false) ? Results.NoContent() : Results.NotFound())
            .WithName("DeleteWorkspaceQuickReply").Produces(StatusCodes.Status204NoContent).ProducesProblem(StatusCodes.Status400BadRequest);

        workspace.MapGet("/assigned-members", async (Guid tenantId, ReadConversationsHandler handler, CancellationToken token) =>
        {
            var members = await handler.AssignedMembersAsync(tenantId, token).ConfigureAwait(false);
            return members is null ? Results.NotFound() : Results.Ok(members.Select(member =>
                new WorkspaceMemberResponse(member.UserId, member.Email, member.DisplayName)));
        }).WithName("ListInboxAssignedMembers");

        workspace.MapGet("/assignees", ListAssigneesAsync)
            .WithName("ListTenantConversationAssignees");

        return endpoints;
    }

    /// <summary><c>GET /api/tenants/{tenantId}/conversations</c>.</summary>
    private static async Task<IResult> ListAsync(
        Guid tenantId,
        int? page,
        int? pageSize,
        string? filter,
        string? search,
        ChannelKind? channel,
        ConversationStatus? status,
        Guid? assignedTo,
        bool? unassigned,
        DateTimeOffset? activeFrom,
        DateTimeOffset? activeBefore,
        string? tag,
        string? unassignedReason,
        ReadConversationsHandler handler,
        CancellationToken cancellationToken)
    {
        ConversationPage? result = await handler
            .ListAsync(new ListConversationsQuery(tenantId, page, pageSize, filter, search,
                new InboxFilters(channel, status, assignedTo, unassigned ?? false, activeFrom, activeBefore, tag, unassignedReason)), cancellationToken)
            .ConfigureAwait(false);

        if (result is null)
        {
            return Results.NotFound();
        }

        return Results.Ok(
            new ConversationPageResponse(
                [.. result.Items.Select(item => new ConversationSummaryResponse(
                    item.Id,
                    item.Channel.ToString(),
                    item.Status.ToString(),
                    item.Handling.ToString(),
                    item.StartedAt,
                    item.LastActivityAt,
                    item.AiAgentName,
                    item.MessageCount,
                    item.LastMessagePreview,
                    item.LastMessageSender?.ToString(),
                    ToMember(item.AssignedTo),
                    ToCustomer(item.Customer),
                    item.Unread,
                    ToMember(item.TakenOverBy),
                    item.NeedsPerson,
                    item.NeedsPersonReason?.ToString(), item.WaitingSince,
                    item.Version is { } version ? EntityTags.Format(version) : null))],
                result.Page,
                result.PageSize,
                result.Total, result.FirstReplyTargetMinutes));
    }

    /// <summary><c>GET /api/tenants/{tenantId}/conversations/{conversationId}</c>.</summary>
    private static async Task<IResult> GetAsync(
        Guid tenantId,
        Guid conversationId,
        HttpContext http,
        ReadConversationsHandler handler,
        CancellationToken cancellationToken)
    {
        Versioned<ConversationDetail>? detail = await handler
            .GetAsync(new GetConversationQuery(tenantId, conversationId), cancellationToken)
            .ConfigureAwait(false);

        if (detail is null)
        {
            return Results.NotFound();
        }

        // The version a takeover or an assignment must present back. Emitted on
        // the read so the client never has to ask for it separately, and never
        // has to guess it.
        http.Response.Headers.ETag = EntityTags.Format(detail.Version);

        return Results.Ok(Describe(detail.Value));
    }

    /// <summary><c>GET /api/tenants/{tenantId}/conversations/{conversationId}/messages</c>.</summary>
    /// <remarks>
    /// Paged by ingestion sequence, never by time. A cursor of "after sequence N"
    /// stays correct while the conversation is still being added to, which a page
    /// number would not: a customer replying between two page reads would shift
    /// every subsequent offset.
    /// </remarks>
    private static async Task<IResult> ListMessagesAsync(
        Guid tenantId,
        Guid conversationId,
        long? after,
        int? limit,
        long? before,
        bool? tail,
        string? include,
        ReadConversationsHandler handler,
        CancellationToken cancellationToken)
    {
        ConversationTranscriptPage? page = await handler
            .ListMessagesAsync(
                new ListConversationMessagesQuery(
                    tenantId,
                    conversationId,
                    after,
                    limit,
                    before,
                    tail ?? false,
                    include),
                cancellationToken)
            .ConfigureAwait(false);

        if (page is null)
        {
            return Results.NotFound();
        }

        return Results.Ok(
            new TranscriptPageResponse(
                [.. page.Items.Select(message => new TranscriptMessageResponse(
                    message.Id,
                    message.Sender.ToString(),
                    message.Text,
                    message.SentAt,
                    message.IngestionSequence,
                    ToMember(message.SentBy), message.Attachments))],
                page.NextCursor,
                page.PreviousCursor,
                page.Events is null
                    ? null
                    : [.. page.Events.Select(entry => new TranscriptEventResponse(
                        entry.Id,
                        entry.Kind.ToString(),
                        entry.At,
                        entry.AfterSequence,
                        ToMember(entry.Actor),
                        entry.Reason))]));
    }

    /// <summary><c>POST .../conversations/{id}/read</c>.</summary>
    /// <remarks>
    /// <strong>No <c>If-Match</c>, deliberately.</strong> The marker only moves
    /// forward and is clamped to the newest message, so any order of requests
    /// converges on the same marker; a version would only refuse correct ones.
    /// </remarks>
    private static async Task<IResult> MarkReadAsync(
        Guid tenantId,
        Guid conversationId,
        MarkConversationReadRequest? request,
        MarkConversationReadHandler handler,
        CancellationToken cancellationToken)
    {
        bool stored = await handler
            .HandleAsync(
                new MarkConversationReadCommand(tenantId, conversationId, request?.Sequence),
                cancellationToken)
            .ConfigureAwait(false);

        return stored ? Results.NoContent() : Results.NotFound();
    }

    /// <summary><c>POST .../conversations/read-all</c> (Phase 39.1).</summary>
    /// <remarks>
    /// The caller's own markers only; another workspace's conversations are never
    /// in the statement. A non-member is 404 and a member without
    /// <c>conversations.view</c> 403, as on the single marker.
    /// </remarks>
    private static async Task<IResult> MarkAllReadAsync(
        Guid tenantId,
        MarkAllConversationsReadHandler handler,
        CancellationToken cancellationToken)
    {
        int? marked = await handler
            .MarkAllAsync(new MarkAllConversationsReadCommand(tenantId), cancellationToken)
            .ConfigureAwait(false);

        return marked is int count
            ? Results.Ok(new MarkAllConversationsReadResponse(count))
            : Results.NotFound();
    }

    /// <summary><c>GET .../conversations/unread-count</c> (Phase 39.1).</summary>
    private static async Task<IResult> CountUnreadAsync(
        Guid tenantId,
        MarkAllConversationsReadHandler handler,
        CancellationToken cancellationToken)
    {
        int? count = await handler
            .CountUnreadAsync(new CountUnreadConversationsQuery(tenantId), cancellationToken)
            .ConfigureAwait(false);

        return count is int unread
            ? Results.Ok(new ConversationUnreadCountResponse(unread))
            : Results.NotFound();
    }

    /// <summary><c>POST .../conversations/{id}/take-over</c>.</summary>
    private static Task<IResult> TakeOverAsync(
        Guid tenantId,
        Guid conversationId,
        HttpContext http,
        ConversationHandoffHandler handler,
        ReadConversationsHandler reader,
        CancellationToken cancellationToken) =>
        SetHandlingAsync(
            tenantId,
            conversationId,
            toHuman: true,
            http,
            handler,
            reader,
            cancellationToken);

    /// <summary><c>POST .../conversations/{id}/return-to-ai</c>.</summary>
    private static Task<IResult> ReturnToAiAsync(
        Guid tenantId,
        Guid conversationId,
        HttpContext http,
        ConversationHandoffHandler handler,
        ReadConversationsHandler reader,
        CancellationToken cancellationToken) =>
        SetHandlingAsync(
            tenantId,
            conversationId,
            toHuman: false,
            http,
            handler,
            reader,
            cancellationToken);

    private static async Task<IResult> SetHandlingAsync(
        Guid tenantId,
        Guid conversationId,
        bool toHuman,
        HttpContext http,
        ConversationHandoffHandler handler,
        ReadConversationsHandler reader,
        CancellationToken cancellationToken)
    {
        // 428 without a precondition, 400 for a malformed one. Both before the
        // handler, so an unconditional write never reaches a use case that would
        // have performed it.
        if (EntityTags.ReadIfMatch(http.Request, out ConcurrencyToken expected) is IResult refusal)
        {
            return refusal;
        }

        Versioned<Conversation>? updated = await handler
            .HandleAsync(
                new SetConversationHandlingCommand(tenantId, conversationId, toHuman, expected),
                cancellationToken)
            .ConfigureAwait(false);

        return updated is null
            ? Results.NotFound()
            : await DescribeAsync(tenantId, conversationId, http, reader, cancellationToken)
                .ConfigureAwait(false);
    }

    /// <summary><c>PUT .../conversations/{id}/assignment</c>.</summary>
    /// <remarks>
    /// A <c>PUT</c> of the whole assignment rather than two verbs, because
    /// "assign to nobody" is a value of the same field and not a different
    /// operation. A null member unassigns.
    /// </remarks>
    private static async Task<IResult> AssignAsync(
        Guid tenantId,
        Guid conversationId,
        AssignConversationRequest? request,
        HttpContext http,
        ConversationAssignmentHandler handler,
        ReadConversationsHandler reader,
        CancellationToken cancellationToken)
    {
        if (EntityTags.ReadIfMatch(http.Request, out ConcurrencyToken expected) is IResult refusal)
        {
            return refusal;
        }

        Versioned<Conversation>? updated = await handler
            .AssignAsync(
                new AssignConversationCommand(tenantId, conversationId, request?.Member, expected),
                cancellationToken)
            .ConfigureAwait(false);

        return updated is null
            ? Results.NotFound()
            : await DescribeAsync(tenantId, conversationId, http, reader, cancellationToken)
                .ConfigureAwait(false);
    }

    /// <summary><c>POST .../conversations/{id}/messages</c>.</summary>
    /// <remarks>
    /// <strong>No <c>If-Match</c>, deliberately.</strong> A composer is a text box
    /// somebody has been typing in while the conversation moved underneath them —
    /// a customer wrote something, a colleague claimed it — and none of those
    /// changes makes the reply they typed wrong. Requiring a version here would
    /// reject correct replies for irrelevant reasons. What must not happen twice
    /// is the reply itself, and the idempotency key prevents exactly that.
    /// </remarks>
    private static async Task<IResult> ReplyAsync(
        Guid tenantId,
        Guid conversationId,
        ReplyToConversationRequest? request,
        ReplyToConversationHandler handler,
        CancellationToken cancellationToken)
    {
        ConversationMessageRecord? reply = await handler
            .HandleAsync(
                new ReplyToConversationCommand(
                    tenantId,
                    conversationId,
                    request?.ClientMessageId,
                    request?.Text),
                cancellationToken)
            .ConfigureAwait(false);

        return reply is null
            ? Results.NotFound()
            : Results.Ok(
                new TranscriptMessageResponse(
                    reply.Id,
                    reply.Sender.ToString(),
                    reply.Text,
                    reply.SentAt,
                    reply.IngestionSequence,
                    ToMember(reply.SentBy)));
    }

    /// <summary><c>GET .../conversations/assignees</c>.</summary>
    private static async Task<IResult> ListAssigneesAsync(
        Guid tenantId,
        ConversationAssignmentHandler handler,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<ConversationMessageAuthor>? members = await handler
            .ListAssigneesAsync(new ListAssigneesQuery(tenantId), cancellationToken)
            .ConfigureAwait(false);

        return members is null
            ? Results.NotFound()
            : Results.Ok(members.Select(member => new WorkspaceMemberResponse(
                member.UserId,
                member.Email,
                member.DisplayName)));
    }

    /// <summary>
    /// Answers a mutation by reading the conversation back, with its new version.
    /// </summary>
    /// <remarks>
    /// <strong>Re-read rather than described from the aggregate that was just
    /// saved.</strong> The write path deliberately loads neither the agent's name
    /// nor the assignee's email — they are a join and a user lookup it has no
    /// other use for — so describing the saved aggregate would mean answering
    /// with those fields blank or, worse, inventing placeholders for them. A
    /// response that says a conversation is assigned to somebody with no name is
    /// a response a screen will render.
    /// <para>
    /// The cost is one extra query on an action a person performs by hand, which
    /// is the right place to spend one. The version comes from the same read, so
    /// the ETag and the body are the same revision by construction rather than by
    /// two values agreeing.
    /// </para>
    /// </remarks>
    private static async Task<IResult> DescribeAsync(
        Guid tenantId,
        Guid conversationId,
        HttpContext http,
        ReadConversationsHandler reader,
        CancellationToken cancellationToken)
    {
        Versioned<ConversationDetail>? detail = await reader
            .GetAsync(new GetConversationQuery(tenantId, conversationId), cancellationToken)
            .ConfigureAwait(false);

        if (detail is null)
        {
            return Results.NotFound();
        }

        http.Response.Headers.ETag = EntityTags.Format(detail.Version);

        return Results.Ok(Describe(detail.Value));
    }

    private static ConversationDetailResponse Describe(ConversationDetail detail) =>
        new(
            detail.Id,
            detail.Channel.ToString(),
            detail.Status.ToString(),
            detail.Handling.ToString(),
            detail.StartedAt,
            detail.LastActivityAt,
            detail.AiAgentName,
            detail.MessageCount,
            ToMember(detail.AssignedTo),
            ToCustomer(detail.Customer),
            detail.Unread,
            detail.LastReadSequence,
            ToMember(detail.TakenOverBy),
            detail.NeedsPerson,
            detail.NeedsPersonReason?.ToString(),
            detail.ReplyWindow,
            detail.UnassignedRouting,
            detail.MarketingOrigin);

    private static WorkspaceMemberResponse? ToMember(ConversationMessageAuthor? author) =>
        author is null ? null : new WorkspaceMemberResponse(author.UserId, author.Email, author.DisplayName);

    private static ConversationCustomerResponse? ToCustomer(ConversationCustomer? customer) =>
        customer is null
            ? null
            : new ConversationCustomerResponse(
                customer.Id,
                customer.DisplayName,
                customer.LabelCode.ToString(),
                customer.Reference,
                customer.ShortCode);
}
