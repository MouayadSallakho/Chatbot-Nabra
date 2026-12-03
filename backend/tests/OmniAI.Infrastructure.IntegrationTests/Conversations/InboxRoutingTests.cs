using Microsoft.EntityFrameworkCore;
using OmniAI.Application.Conversations;
using OmniAI.Domain.Authorization;
using OmniAI.Domain.Conversations;
using OmniAI.Domain.Tenants;
using OmniAI.Infrastructure.IntegrationTests.Analytics;
using OmniAI.Infrastructure.IntegrationTests.Persistence;
using OmniAI.Infrastructure.Persistence.Repositories;
using OmniAI.Testing;

namespace OmniAI.Infrastructure.IntegrationTests.Conversations;

public sealed class InboxRoutingTests(PostgresTestDatabase database) : IClassFixture<PostgresTestDatabase>
{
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

        async Task<(Guid Role, Guid User)> Team(string name)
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

        async Task<Conversation> NewCase() => await world.WebChatAsync(agent, now);
        async Task<Guid?> Owner(Conversation c) =>
            (await db.Conversations.AsNoTracking().SingleAsync(row => row.Id == c.Id)).AssignedTo?.Value;
        Task<TagWriteResult> Tag(Conversation c, string name = "توصيل", bool remove = false) =>
            tags.ChangeTagAsync(tenant, c.Id.Value, name, remove, default);

        var delivery = await Team("Delivery");
        var web = await Team("Website");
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
        Assert.Equal(TagWriteResult.Stored, await Tag(waiting));
        Assert.Null(await Owner(waiting));

        Assert.True(await settings.SetHoursAsync(tenant, RoutingHours.Default, default));
        await settings.DeleteTagRuleAsync(tenant, exact.Tag, exact.Channel, default);
        Assert.Single((await settings.ReadAsync(tenant, default)).TagRules);

        var empty = TenantRole.CreateCustom(tenant, TenantRoleName.Create("No members"), [PlatformPermissions.ConversationsReply], now);
        await new TenantRoleRepository(db).AddAsync(empty);
        await db.SaveChangesAsync();
        Assert.True(await settings.SaveTagRuleAsync(tenant, new TagRoutingRule("Urgent", "*", 1, empty.Id.Value), default));
        var multiple = await NewCase();
        Assert.Equal(TagWriteResult.Stored, await Tag(multiple, "urgent"));
        Assert.Equal(TagWriteResult.Stored, await Tag(multiple));
        Assert.Null(await Owner(multiple));
        // Removing the winning tag never routes. A new tag evaluates the remaining delivery rule.
        Assert.Equal(TagWriteResult.Stored, await Tag(multiple, "URGENT", remove: true));
        Assert.Null(await Owner(multiple));
        Assert.Equal(TagWriteResult.Assigned, await Tag(multiple, "Tracking"));
        Assert.Equal(delivery.User, await Owner(multiple));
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
