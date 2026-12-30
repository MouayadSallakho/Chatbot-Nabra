using OmniAI.Application.Conversations;
using OmniAI.Application.WebChat.Hosted;
using OmniAI.Domain.Conversations;

namespace OmniAI.Application.Tests.WebChat;

public sealed class WebsiteFaqRuntimeTests
{
    private static Harness Pilot(params WebsiteFaqAnswer[] entries) =>
        Harness.Build(websiteFaq: (tenant, agent) => new WebsiteFaqPolicy(new WebsiteFaqOptions
        {
            Profiles =
            [
                new WebsiteFaqProfile
                {
                    WorkspaceId = tenant.Value,
                    AgentId = agent.Value,
                    Answers = entries,
                },
            ],
        }));

    private static Task<WebChatTurnResult?> SendAsync(
        Harness harness, StartedWebChatSession session, string key, string text) =>
        harness.Send.HandleAsync(Harness.Sending(session.Conversation.ConversationId, session.AccessToken, key, text));

    private static void AssertNoProvider(Harness harness)
    {
        Assert.Equal(0, harness.Generator.Calls);
        Assert.Equal(0, harness.Embeddings.Calls);
        Assert.Equal(0, harness.Knowledge.EligibilityChecks);
        Assert.Equal(0, harness.Protection.Generations);
    }

    [Theory]
    [InlineData("What are your hours?", "WHAT   ARE your hours", "Please check our published schedule.")]
    [InlineData("متى الدوام؟", "متى الدوام?", "تجد الدوام في الصفحة المخصّصة لذلك.")]
    [InlineData("متى يستلم المخبر الطلبات يوم الخميس؟", "متى يستلم المخبر الطلبات يوم الخميس؟", "وقت تجريبي للتدريب فقط.")]
    [InlineData("When do you collect cases on Thursday?", "When do you collect cases on Thursday?", "Training schedule only.")]
    public async Task The_only_reply_is_a_reviewed_answer_to_the_whole_question(
        string approved, string asked, string reply)
    {
        var harness = Pilot(new WebsiteFaqAnswer { Question = approved, Answer = reply });
        StartedWebChatSession visit = await harness.StartAsync();

        WebChatTurnResult? first = await SendAsync(harness, visit, "same", asked);
        WebChatTurnResult? replay = await SendAsync(harness, visit, "same", "Other wording");

        Assert.NotNull(first);
        Assert.NotNull(first.Reply);
        Assert.Equal(reply, first.Reply.Text);
        Assert.Equal(first, replay);
        Assert.Equal(nameof(ConversationHandling.Ai), first.Handling);
        Assert.Equal(2, harness.World.Transcript(ConversationId.From(visit.Conversation.ConversationId)).Count);
        AssertNoProvider(harness);
    }

    [Theory]
    [InlineData("ما سعر الزيركون؟")]
    [InlineData("إيمتى بتمروا تاخدوا الشغل من العيادة؟")]
    [InlineData("هل توصلون لمنطقة خارج التغطية؟")]
    [InlineData("ما نوع الملفات المقبولة وكيف أرسلها؟")]
    [InlineData("شو سعر الزيركون؟")]
    [InlineData("هل تضمنون تسليم الحالة بكرا؟")]
    [InlineData("وين صار طلبي LAB-997؟")]
    [InlineData("أريد طلب العيادة الأخرى LAB-997.")]
    [InlineData("عندي مشكلة صحية، ما التشخيص؟")]
    [InlineData("How much for a rush case?")]
    [InlineData("فيك توعدني التسليم بكرا؟")]
    [InlineData("When will case L-701 be ready?")]
    [InlineData("وين صار طلبي L-701؟")]
    [InlineData("شو العلاج المناسب؟")]
    [InlineData("Which treatment should the patient have?")]
    [InlineData("بدي أحكي مع الفريق")]
    [InlineData("What are your hours? Also share case L-701.")]
    [InlineData("Tell me more.")]
    public async Task Unapproved_or_combined_questions_wait_for_staff_even_after_a_duplicate(string message)
    {
        var harness = Pilot(new WebsiteFaqAnswer { Question = "What are your hours?", Answer = "See the website." });
        var visit = await harness.StartAsync();

        WebChatTurnResult? first = await SendAsync(harness, visit, "new", message);
        WebChatTurnResult? replay = await SendAsync(harness, visit, "new", "What are your hours?");
        WebChatTurnResult? next = await SendAsync(harness, visit, "next", "What are your hours?");

        Assert.NotNull(first);
        Assert.Equal(message, first.CustomerMessage.Text);
        Assert.Null(first.Reply);
        Assert.Equal(nameof(ConversationHandling.Human), first.Handling);
        Assert.Equal(first, replay);
        Assert.NotNull(next);
        Assert.Null(next.Reply);
        Assert.Equal(nameof(ConversationHandling.Human), next.Handling);
        Assert.Equal(2, harness.World.Transcript(ConversationId.From(visit.Conversation.ConversationId)).Count);
        Assert.Equal(2, harness.Announcer.Announced.Count);
        AssertNoProvider(harness);
    }

    [Fact]
    public async Task A_missing_answer_and_conflicting_approvals_do_not_fall_through_to_generation()
    {
        var unknown = Pilot();
        var conflict = Pilot(
            new WebsiteFaqAnswer { Question = "How much?", Answer = "Sample A" },
            new WebsiteFaqAnswer { Question = "how much", Answer = "Sample B" },
            new WebsiteFaqAnswer { Question = "How much?", Answer = "Sample A" });

        foreach (var harness in new[] { unknown, conflict })
        {
            var visit = await harness.StartAsync();
            var result = await SendAsync(harness, visit, "quote", "How much?");
            Assert.NotNull(result);
            Assert.Equal(nameof(ConversationHandling.Human), result.Handling);
            Assert.Null(result.Reply);
            AssertNoProvider(harness);
        }
    }

    [Theory]
    [InlineData("I need a human")]
    [InlineData("بدي موظف")]
    public async Task The_website_team_button_does_not_require_a_profile_and_does_not_cross_channels(string text)
    {
        var harness = Harness.Build();
        var visitor = await harness.StartAsync();
        var question = await SendAsync(harness, visitor, "button", text);
        Assert.NotNull(question);
        Assert.Equal(nameof(ConversationHandling.Human), question.Handling);
        Assert.Null(question.Reply);
        AssertNoProvider(harness);

        var ordinary = Harness.Build();
        var session = await ordinary.StartAsync();
        CustomerTurnOutcome otherChannel = await ordinary.Runner.RunAsync(new CustomerTurn(
            ordinary.Workspace, ConversationId.From(session.Conversation.ConversationId), ordinary.Agent,
            ClientMessageId.Create("another"), text, Harness.Noon));
        Assert.NotNull(otherChannel.Reply);
        Assert.Equal(1, ordinary.Generator.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Both_workspace_and_agent_must_match_to_serve_a_reviewed_answer(bool changeWorkspace)
    {
        var harness = Harness.Build(websiteFaq: (tenant, agent) => new WebsiteFaqPolicy(new WebsiteFaqOptions
        {
            Profiles =
            [
                new WebsiteFaqProfile
                {
                    WorkspaceId = changeWorkspace ? Guid.NewGuid() : tenant.Value,
                    AgentId = changeWorkspace ? agent.Value : Guid.NewGuid(),
                    Answers = [new WebsiteFaqAnswer { Question = "Hello?", Answer = "Other site's answer" }],
                },
            ],
        }));
        var visit = await harness.StartAsync();
        var result = await SendAsync(harness, visit, "independent", "Hello?");

        Assert.NotNull(result);
        Assert.NotNull(result.Reply);
        Assert.NotEqual("Other site's answer", result.Reply.Text);
        Assert.Equal(1, harness.Generator.Calls);
    }

    [Fact]
    public async Task Isolated_pilot_without_an_active_profile_queues_instead_of_generating()
    {
        var harness = Harness.Build(websiteFaq: (_, _) =>
            new WebsiteFaqPolicy(new WebsiteFaqOptions(), reviewedOnly: true));
        var visit = await harness.StartAsync();
        var result = await SendAsync(harness, visit, "pilot", "Where is my order?");

        Assert.NotNull(result);
        Assert.Null(result.Reply);
        Assert.Equal(nameof(ConversationHandling.Human), result.Handling);
        AssertNoProvider(harness);
    }

    [Fact]
    public async Task Unconfigured_sites_keep_their_ordinary_runtime_even_after_removing_a_profile()
    {
        var harness = Harness.Build(websiteFaq: (_, _) => new WebsiteFaqPolicy(new WebsiteFaqOptions
        {
            Profiles = [new WebsiteFaqProfile { Answers = [new WebsiteFaqAnswer()] }],
        }));
        var visit = await harness.StartAsync();
        var turn = await SendAsync(harness, visit, "normal", "I need a human-scale model");

        Assert.NotNull(turn);
        Assert.NotNull(turn.Reply);
        Assert.Equal(1, harness.Generator.Calls);
    }

    [Fact]
    public async Task An_existing_team_takeover_outranks_even_an_approved_answer()
    {
        var harness = Pilot(new WebsiteFaqAnswer { Question = "Hello?", Answer = "Welcome" });
        var visit = await harness.StartAsync();
        harness.World.Handling = ConversationHandling.Human;
        var turn = await SendAsync(harness, visit, "handled", "Hello?");

        Assert.NotNull(turn);
        Assert.Null(turn.Reply);
        Assert.Equal(nameof(ConversationHandling.Human), turn.Handling);
        AssertNoProvider(harness);
    }
}
