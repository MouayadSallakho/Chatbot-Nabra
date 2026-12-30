using Microsoft.EntityFrameworkCore;
using OmniAI.Application.Conversations;
using OmniAI.Domain.Authorization;
using OmniAI.Domain.Conversations;
using OmniAI.Domain.Tenants;
using OmniAI.Infrastructure.IntegrationTests.Analytics;
using OmniAI.Infrastructure.IntegrationTests.Persistence;
using OmniAI.Infrastructure.Persistence.Repositories;
using OmniAI.Infrastructure.Persistence;
using OmniAI.Testing;

namespace OmniAI.Infrastructure.IntegrationTests.Conversations;

public sealed class InboxRoutingTests(PostgresTestDatabase database) : IClassFixture<PostgresTestDatabase>
{
    private async Task<(Guid Role, Guid User)> Team(OmniAiDbContext db, TenantId tenant, string name, DateTimeOffset now)
    {
        var role = TenantRole.CreateCustom(tenant, TenantRoleName.Create(name),
            [PlatformPermissions.ConversationsView, PlatformPermissions.ConversationsReply], now);
        await new TenantRoleRepository(db).AddAsync(role);
        var user = await TestIdentity.SeedUserAsync(database);
        db.TenantMemberships.Add(TenantMembership.Create(user, tenant, now));
        db.TenantRoleAssignments.Add(TenantRoleAssignment.ForRole(user, role, now));
        await db.SaveChangesAsync();
        return (role.Id.Value, user.Value);
    }

    [Theory]
    [InlineData("وَيْن صَار طَلَبي؟", "delivery")]
    [InlineData("عندي مشكلة بالفاتورة", "billing")]
    [InlineData("WHERE is my order?", "delivery")]
    [InlineData("Why was I charged twice?", "billing")]
    [InlineData("أحتاج إيصال", "billing")]
    [InlineData("شكراً", null)]
    [InlineData("Delivery invoice", null)]
    [InlineData("الفاتورة والتوصيل", null)]
    [InlineData("invoice123 rebilling", null)]
    [InlineData("📎", null)]
    public void Detects_only_clear_delivery_or_billing_vocabulary(string text, string? expected) =>
        Assert.Equal(expected, RoutingIntent.Detect(text));

    [Fact]
    public async Task Routing_preview_is_read_only_and_confirmation_rechecks_the_destination_and_ownership()
    {
        var world = await new AnalyticsWorld(database).StartAsync();
        var now = DateTimeOffset.UtcNow;
        var tenant = world.Tenant.Id;
        var agent = await world.AgentAsync("Support", now);
        var conversation = await world.WebChatAsync(agent, now);
        await using var db = database.CreateContext();
        var store = new InboxRoutingStore(db);
        var desk = await Team(db, tenant, "Desk", now);
        var delivery = await Team(db, tenant, "Delivery", now);
        await using (var runtime = database.CreateContext())
        {
            await new WebChatRuntimeStore(runtime).BeginTurnAsync(conversation.Id,
                ClientMessageId.Create("first-review"), "Where is my order?", now);
        }
        Assert.Null((await store.PreviewAsync(tenant, conversation.Id, now, default))!.Destination);
        Assert.Null(await store.PreviewAsync(TenantId.New(), conversation.Id, now, default));
        Assert.True(await store.SetIntentAsync(tenant, RoutingIntent.Delivery, delivery.Role, default));
        var preview = Assert.IsType<RoutingPreview>(await store.PreviewAsync(tenant, conversation.Id, now, default));
        Assert.Equal(delivery.User, preview.Destination!.UserId);
        Assert.Null(await db.Conversations.Where(c => c.Id == conversation.Id).Select(c => c.AssignedTo).SingleAsync());
        var expected = new RoutingConfirmation(preview.Version, delivery.Role, delivery.User);
        Assert.True(await store.SetIntentAsync(tenant, RoutingIntent.Delivery, desk.Role, default));
        Assert.Equal(RoutingConfirmationResult.Changed, await store.ConfirmAsync(tenant, conversation.Id, expected, now, default));
        var next = (await store.PreviewAsync(tenant, conversation.Id, now, default))!;
        var updated = new RoutingConfirmation(next.Version, desk.Role, desk.User);
        Assert.Equal(RoutingConfirmationResult.Changed, await store.ConfirmAsync(tenant, conversation.Id, updated with { UserId = delivery.User }, now, default));
        Assert.Equal(RoutingConfirmationResult.Changed, await store.ConfirmAsync(tenant, conversation.Id, updated with { Version = 0 }, now, default));
        Assert.Equal(RoutingConfirmationResult.Assigned, await store.ConfirmAsync(tenant, conversation.Id, updated, now, default));
        Assert.Equal(RoutingConfirmationResult.Changed, await store.ConfirmAsync(tenant, conversation.Id, updated, now, default));
        Assert.Null(await store.PreviewAsync(tenant, conversation.Id, now, default));
        Assert.Equal(desk.User, await db.Set<AutomaticAssignment>().Where(h => h.ConversationId == conversation.Id).Select(h => h.UserId).SingleAsync());
    }

    [Fact]
    public async Task First_message_intent_precedes_language_and_yields_to_business_hours()
    {
        var world = await new AnalyticsWorld(database).StartAsync();
        var now = DateTimeOffset.UtcNow;
        var tenant = world.Tenant.Id;
        var agent = await world.AgentAsync("Support", now);
        await using var db = database.CreateContext();
        var settings = new InboxRoutingStore(db);
        var delivery = await Team(db, tenant, "Delivery", now);
        var desk = await Team(db, tenant, "Desk", now);
        Assert.True(await settings.SetIntentAsync(tenant, RoutingIntent.Delivery, delivery.Role, default));
        Assert.False(await settings.SetIntentAsync(TenantId.New(), RoutingIntent.Delivery, delivery.Role, default));

        async Task<Guid?> Send(Conversation conversation, string text)
        {
            await using var runtime = database.CreateContext();
            Assert.NotNull(await new WebChatRuntimeStore(runtime).BeginTurnAsync(conversation.Id,
                ClientMessageId.Create(Guid.NewGuid().ToString("N")), text, now));
            return (await runtime.Conversations.AsNoTracking().SingleAsync(c => c.Id == conversation.Id)).AssignedTo?.Value;
        }

        var greeting = await world.WebChatAsync(agent, now);
        Assert.Null(await Send(greeting, "مرحبا"));
        var initial = (await db.Conversations.AsNoTracking().SingleAsync(c => c.Id == greeting.Id)).UnassignedRouting;
        Assert.Equal("noMatchingRule", initial!.Reason);
        Assert.Null(await Send(greeting, "وين صار طلبي؟"));
        Assert.Equal(initial, (await db.Conversations.AsNoTracking().SingleAsync(c => c.Id == greeting.Id)).UnassignedRouting);
        Assert.True(await settings.SetAsync(tenant, ChannelKind.WebChat, "ar", desk.Role, default));
        var inbox = new InboxOrganizationStore(db, TimeProvider.System);
        async Task<AssignmentHistoryItem> Entry(Conversation c) =>
            Assert.Single((await inbox.HistoryAsync(tenant, c.Id.Value, null, default))!.Items);
        Assert.Empty((await inbox.HistoryAsync(tenant, greeting.Id.Value, null, default))!.Items);
        var intentCase = await world.WebChatAsync(agent, now);
        Assert.Equal(delivery.User, await Send(intentCase, "وين صار طلبي؟"));
        var entry = await Entry(intentCase);
        Assert.Equal(("intent", "delivery", false, "Delivery"), (entry.Source, entry.Match, entry.AfterHours, entry.Team));
        var languageCase = await world.WebChatAsync(agent, now);
        Assert.Equal(desk.User, await Send(languageCase, "الفاتورة والتوصيل"));
        var language = await Entry(languageCase);
        Assert.Equal(("language", "ar"), (language.Source, language.Match));
        Assert.True(await settings.SetHoursAsync(tenant, new RoutingHours(true, [], desk.Role), default));
        var nightCase = await world.WebChatAsync(agent, now);
        Assert.Equal(desk.User, await Send(nightCase, "وين صار طلبي؟"));
        var night = await Entry(nightCase);
        Assert.Equal(("firstMessage", true, "Desk"), (night.Source, night.AfterHours, night.Team));
        Assert.True(await settings.SetHoursAsync(tenant, new RoutingHours(true, [], null), default));
        Assert.Null(await Send(await world.WebChatAsync(agent, now), "وين صار طلبي؟"));
    }

    [Fact]
    public async Task Tag_routing_respects_priority_specificity_business_hours_and_existing_ownership()
    {
        var world = await new AnalyticsWorld(database).StartAsync();
        var now = DateTimeOffset.UtcNow;
        var tenant = world.Tenant.Id;
        var agent = await world.AgentAsync("Support", now);
        await using var db = database.CreateContext();
        var settings = new InboxRoutingStore(db);
        var tags = new InboxOrganizationStore(db, TimeProvider.System);


        async Task<Conversation> NewCase() => await world.WebChatAsync(agent, now);
        async Task<Guid?> Owner(Conversation c) =>
            (await db.Conversations.AsNoTracking().SingleAsync(row => row.Id == c.Id)).AssignedTo?.Value;
        Task<TagWriteResult> Tag(Conversation c, string name = "توصيل", bool remove = false) =>
            tags.ChangeTagAsync(tenant, c.Id.Value, name, remove, default);

        var delivery = await Team(db, tenant, "Delivery", now);
        var web = await Team(db, tenant, "Website", now);
        var all = new TagRoutingRule("توصيل", "*", 1, delivery.Role);
        var exact = new TagRoutingRule("توصيل", "WebChat", 20, web.Role);
        Assert.True(await settings.SaveTagRuleAsync(tenant, all, default));
        Assert.True(await settings.SaveTagRuleAsync(tenant, exact, default));
        Assert.False(await settings.SaveTagRuleAsync(TenantId.New(), exact, default));
        var first = await NewCase();
        Assert.Equal(TagWriteResult.Assigned, await Tag(first));
        Assert.Equal(delivery.User, await Owner(first));

        Assert.True(await settings.SaveTagRuleAsync(tenant, all with { Priority = 20 }, default));
        Assert.Equal(exact, (await settings.ReadAsync(tenant, default)).TagRules[0]);
        Assert.Equal(TagWriteResult.Stored, await Tag(first, "آخر"));
        Assert.Equal(delivery.User, await Owner(first));
        var second = await NewCase();
        Assert.Equal(TagWriteResult.Assigned, await Tag(second));
        Assert.Equal(web.User, await Owner(second));
        var tracked = await db.Conversations.SingleAsync(c => c.Id == second.Id);
        tracked.Unassign(DateTimeOffset.UtcNow);
        await db.SaveChangesAsync();
        Assert.Equal(TagWriteResult.Stored, await Tag(second));
        Assert.Null(await Owner(second));
        Assert.Equal(TagWriteResult.Stored, await Tag(second, remove: true));
        Assert.Null(await Owner(second));

        Assert.True(await settings.SetHoursAsync(tenant, new RoutingHours(true, [], delivery.Role), default));
        var night = await NewCase();
        Assert.Equal(TagWriteResult.Assigned, await Tag(night));
        Assert.Equal(delivery.User, await Owner(night));
        Assert.True(await settings.SetHoursAsync(tenant, new RoutingHours(true, [], null), default));
        var waiting = await NewCase();
        Assert.Equal(TagWriteResult.Unassigned, await Tag(waiting));
        Assert.Null(await Owner(waiting));
        var afterHours = (await db.Conversations.AsNoTracking().SingleAsync(c => c.Id == waiting.Id)).UnassignedRouting!;
        Assert.Equal(("noOnCallTeam", "tag", "توصيل", true), (afterHours.Reason, afterHours.Source, afterHours.Match, afterHours.AfterHours));
        Assert.Empty((await tags.HistoryAsync(tenant, waiting.Id.Value, null, default))!.Items);
        var nightEvent = Assert.Single((await tags.HistoryAsync(tenant, night.Id.Value, null, default))!.Items);
        Assert.Equal(("tag", "توصيل", true, "Delivery"), (nightEvent.Source, nightEvent.Match, nightEvent.AfterHours, nightEvent.Team));

        Assert.True(await settings.SetHoursAsync(tenant, RoutingHours.Default, default));
        await settings.DeleteTagRuleAsync(tenant, exact.Tag, exact.Channel, default);
        Assert.Single((await settings.ReadAsync(tenant, default)).TagRules);

        var empty = TenantRole.CreateCustom(tenant, TenantRoleName.Create("No members"), [PlatformPermissions.ConversationsReply], now);
        await new TenantRoleRepository(db).AddAsync(empty);
        await db.SaveChangesAsync();
        Assert.True(await settings.SaveTagRuleAsync(tenant, new TagRoutingRule("Urgent", "*", 1, empty.Id.Value), default));
        var multiple = await NewCase();
        Assert.Equal(TagWriteResult.Unassigned, await Tag(multiple, "urgent"));
        Assert.Equal(TagWriteResult.Unassigned, await Tag(multiple));
        var missed = (await db.Conversations.AsNoTracking().SingleAsync(c => c.Id == multiple.Id)).UnassignedRouting!;
        Assert.Equal(("noEligibleMember", "Urgent", "No members"), (missed.Reason, missed.Match, missed.Team));
        Assert.Equal(TagWriteResult.Stored, await Tag(multiple));
        Assert.Equal(missed, (await db.Conversations.AsNoTracking().SingleAsync(c => c.Id == multiple.Id)).UnassignedRouting);
        Assert.Null(await Owner(multiple));
        // Removing the winning tag never routes. A new tag evaluates the remaining delivery rule.
        Assert.Equal(TagWriteResult.Stored, await Tag(multiple, "URGENT", remove: true));
        Assert.Null(await Owner(multiple));
        Assert.Equal(TagWriteResult.Assigned, await Tag(multiple, "Tracking"));
        Assert.Equal(delivery.User, await Owner(multiple));
        Assert.Null((await db.Conversations.AsNoTracking().SingleAsync(c => c.Id == multiple.Id)).UnassignedRouting);
        foreach (bool close in new[] { true, false })
        {
            var preserved = await NewCase();
            var row = await db.Conversations.SingleAsync(c => c.Id == preserved.Id);
            if (close) { row.Close(now); } else { row.TakeOverByHuman(now); }
            await db.SaveChangesAsync();
            Assert.Equal(TagWriteResult.Stored, await Tag(preserved));
            Assert.Null(await Owner(preserved));
        }
    }

    [Theory]
    [InlineData("مرحباً، أحتاج مساعدة", "ar")]
    [InlineData("Hello, can you help?", "en")]
    [InlineData("12345 📎", null)]
    [InlineData("Bonjour", null)]
    [InlineData("", null)]
    public void Recognises_supported_first_messages(string text, string? expected) =>
        Assert.Equal(expected, RoutingLanguage.Detect(text));

    [Fact]
    public async Task A_website_request_for_a_person_preserves_the_unstaffed_route_in_the_same_commit()
    {
        var world = await new AnalyticsWorld(database).StartAsync();
        var now = DateTimeOffset.UtcNow;
        var tenant = world.Tenant.Id;
        var agent = await world.AgentAsync("Lab support", now);
        var conversation = await world.WebChatAsync(agent, now);
        await using var db = database.CreateContext();
        var role = TenantRole.CreateCustom(tenant, TenantRoleName.Create("Lab desk"),
            [PlatformPermissions.ConversationsView, PlatformPermissions.ConversationsReply], now);
        await new TenantRoleRepository(db).AddAsync(role);
        await db.SaveChangesAsync();
        Assert.True(await new InboxRoutingStore(db).SetAsync(tenant, ChannelKind.WebChat, "ar", role.Id.Value, default));

        var turn = await new WebChatRuntimeStore(db).BeginHumanTurnAsync(conversation.Id,
            ClientMessageId.Create("ask-team"), "بدي موظف", now);
        Assert.NotNull(turn);
        db.ChangeTracker.Clear();
        var saved = await db.Conversations.AsNoTracking().SingleAsync(c => c.Id == conversation.Id);
        Assert.Equal(ConversationHandling.Human, saved.Handling);
        Assert.Null(saved.AssignedTo);
        var reason = Assert.IsType<UnassignedRoutingAttempt>(saved.UnassignedRouting);
        Assert.Equal((UnassignedRoutingAttempt.NoEligibleMember, "ar", "Lab desk"), (reason.Reason, reason.Match, reason.Team));
        var stored = await db.ConversationTurns.AsNoTracking().SingleAsync(t => t.ConversationId == conversation.Id);
        Assert.Equal(ConversationTurnStatus.Completed, stored.Status);
        Assert.Null(stored.ReplyMessageId);
        Assert.Equal(turn.CustomerMessageId, stored.CustomerMessageId);
    }

    [Fact]
    public async Task A_member_with_view_only_is_skipped_and_the_first_turn_is_kept()
    {
        var world = await new AnalyticsWorld(database).StartAsync();
        var now = DateTimeOffset.UtcNow;
        var tenant = world.Tenant.Id;
        var role = TenantRole.CreateCustom(tenant, TenantRoleName.Create("Observers"), [PlatformPermissions.ConversationsView], now);
        await using var db = database.CreateContext();
        await new TenantRoleRepository(db).AddAsync(role);
        var user = await TestIdentity.SeedUserAsync(database);
        db.TenantMemberships.Add(TenantMembership.Create(user, tenant, now));
        db.TenantRoleAssignments.Add(TenantRoleAssignment.ForRole(user, role, now));
        await db.SaveChangesAsync();
        Assert.True(await new InboxRoutingStore(db).SetAsync(tenant, ChannelKind.WebChat, "ar", role.Id.Value, default));
        var agent = await world.AgentAsync("Support", now);
        var conversation = await world.WebChatAsync(agent, now);
        var turn = await new WebChatRuntimeStore(db).BeginTurnAsync(conversation.Id, ClientMessageId.Create("first-message"), "مرحبا", now);
        Assert.NotNull(turn);
        db.ChangeTracker.Clear();
        Assert.Null((await db.Conversations.SingleAsync(c => c.Id == conversation.Id)).AssignedTo);
        Assert.Equal("مرحبا", (await db.Set<Message>().SingleAsync(m => m.ConversationId == conversation.Id)).Text);
    }

    [Fact]
    public async Task Concurrent_first_turns_share_the_load_and_subsequent_messages_preserve_manual_unassignment()
    {
        var world = await new AnalyticsWorld(database).StartAsync();
        var now = DateTimeOffset.UtcNow;
        var tenant = world.Tenant.Id;
        var agent = await world.AgentAsync("Support", now);
        var role = TenantRole.CreateCustom(tenant, TenantRoleName.Create("English support"),
            [PlatformPermissions.ConversationsView, PlatformPermissions.ConversationsReply], now);
        await using var context = database.CreateContext();
        await new TenantRoleRepository(context).AddAsync(role);
        for (int i = 0; i < 2; i++)
        {
            var member = await TestIdentity.SeedUserAsync(database);
            context.TenantMemberships.Add(TenantMembership.Create(member, tenant, now));
            context.TenantRoleAssignments.Add(TenantRoleAssignment.ForRole(member, role, now));
        }
        await context.SaveChangesAsync();
        var settings = new InboxRoutingStore(context);
        Assert.True(await settings.SetAsync(tenant, ChannelKind.WebChat, "en", role.Id.Value, default));
        Assert.False(await settings.SetAsync(TenantId.New(), ChannelKind.WebChat, "en", role.Id.Value, default));
        var first = await world.WebChatAsync(agent, now);
        var second = await world.WebChatAsync(agent, now);
        async Task Send(ConversationId id)
        {
            await using var db = database.CreateContext();
            Assert.NotNull(await new WebChatRuntimeStore(db).BeginTurnAsync(id, ClientMessageId.Create(Guid.NewGuid().ToString("N")), "Please help", now));
        }
        await Task.WhenAll(Send(first.Id), Send(second.Id));
        var routed = await context.Conversations.Where(c => c.TenantId == tenant).ToListAsync();
        Assert.Equal(2, routed.Select(c => c.AssignedTo).Distinct().Count());
        Assert.All(routed, c => Assert.NotNull(c.AssignedTo));
        routed[0].Unassign(now);
        await context.SaveChangesAsync();
        await Send(routed[0].Id);
        await context.Entry(routed[0]).ReloadAsync();
        Assert.Null(routed[0].AssignedTo);
    }
}
