using OmniAI.Application.Conversations;
using OmniAI.Application.WebChat;
using OmniAI.Application.WebChat.Protection;
using OmniAI.Domain.Conversations;

namespace OmniAI.Application.Tests.WebChat;

public sealed class PacedWebTurnTests
{
    private static readonly WebPacing Listen = new(500, 3000, 500);
    private static readonly WebPacing Immediate = new(0, 0, 0);

    private static async Task<ConversationId> VisitAsync(Harness harness) =>
        ConversationId.From((await harness.StartAsync()).Conversation.ConversationId);

    private static CustomerTurn Turn(Harness h, ConversationId id, string key, string text, WebPacing? timing = null) =>
        new(h.Workspace, id, h.Agent, ClientMessageId.Create(key), text, h.Clock.GetUtcNow(),
            IsWebsite: true, Pacing: timing ?? Listen);

    [Fact]
    public async Task Three_submissions_persist_immediately_and_only_the_latest_can_spend_and_reply()
    {
        var clock = new ManualClock();
        var h = Harness.Build(runnerClock: clock);
        var id = await VisitAsync(h);
        int charges = 0;
        Task Charge(CancellationToken _) { Interlocked.Increment(ref charges); return Task.CompletedTask; }

        var first = Turn(h, id, "a", "Hi");
        var a = h.Runner.RunAsync(first, Charge);
        var b = h.Runner.RunAsync(Turn(h, id, "b", "what are your"), Charge);
        var third = Turn(h, id, "c", "hours?");
        var c = h.Runner.RunAsync(third, Charge);
        Assert.Equal(3, h.World.Transcript(id).Count);
        Assert.Equal(0, h.Generator.Calls);
        await Assert.ThrowsAsync<WebChatTurnInProgressException>(() => h.Runner.RunAsync(first, Charge));
        clock.Advance(500);
        var results = await Task.WhenAll(a, b, c).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(results[0].Grouped);
        Assert.True(results[1].Grouped);
        Assert.NotNull(results[2].Reply);
        Assert.Equal(4, h.World.Transcript(id).Count);
        var groupedReplay = await h.Runner.RunAsync(first, Charge);
        Assert.True(groupedReplay.WasReplay);
        Assert.Equal(ConversationHandling.Ai, groupedReplay.Handling);
        Assert.Null(groupedReplay.Reply);
        Assert.Equal(results[2].Reply, (await h.Runner.RunAsync(third, Charge)).Reply);
        Assert.Equal(1, charges);
        var request = Assert.Single(h.Generator.Requests);
        Assert.Equal(["Hi", "what are your", "hours?"], request.Turns.Select(item => item.Text));
    }

    [Theory]
    [InlineData("العمل؟", true)]
    [InlineData("العمل؟ أرسل تفاصيل الحالة ٨٢", false)]
    public async Task One_approved_exact_answer_or_staff_no_generation(string tail, bool approved)
    {
        var clock = new ManualClock();
        var h = Harness.Build(runnerClock: clock, websiteFaq: (tenant, agent) => new WebsiteFaqPolicy(
            new WebsiteFaqOptions
            {
                Profiles = [new WebsiteFaqProfile
                {
                    WorkspaceId = tenant.Value,
                    AgentId = agent.Value,
                    Answers = [new WebsiteFaqAnswer { Question = "ما هي ساعات العمل؟", Answer = "جواب معتمد" }],
                }],
            }, reviewedOnly: true));
        var id = await VisitAsync(h);
        var a = h.Runner.RunAsync(Turn(h, id, "a", "مرحبا"));
        var b = h.Runner.RunAsync(Turn(h, id, "b", "ما هي ساعات"));
        var c = h.Runner.RunAsync(Turn(h, id, "c", tail));
        clock.Advance(500);
        var results = await Task.WhenAll(a, b, c).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(approved ? "جواب معتمد" : null, results[2].Reply?.Text);
        Assert.Equal(approved ? ConversationHandling.Ai : ConversationHandling.Human, results[2].Handling);
        Assert.Equal(0, h.Generator.Calls);
        Assert.Equal(0, h.Embeddings.Calls);
    }

    [Theory]
    [InlineData("بدي موظف")]
    [InlineData("Talk to an agent!")]
    [InlineData("بدي أحكي مع موظف")]
    public async Task A_request_for_staff_bypasses_the_window_and_cancels_the_waiting_answer(string text)
    {
        var clock = new ManualClock();
        var h = Harness.Build(runnerClock: clock);
        var id = await VisitAsync(h);
        var waiting = h.Runner.RunAsync(Turn(h, id, "a", "Hello"));
        var transfer = await h.Runner.RunAsync(Turn(h, id, "staff", text)).WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(500);
        Assert.Equal(ConversationHandling.Human, transfer.Handling);
        Assert.Equal(ConversationHandling.Human, (await waiting).Handling);
        Assert.Equal(0, h.Generator.Calls);
        Assert.Equal(2, h.World.Transcript(id).Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_takeover_even_if_returned_invalidates_an_inflight_answer(bool returned)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var h = Harness.Build(generator: RecordingGenerator.Gated(gate));
        var id = await VisitAsync(h);
        var pending = h.Runner.RunAsync(Turn(h, id, "a", "First", Immediate));
        Assert.Equal(1, h.Generator.Calls);
        await using (await h.Lock.AcquireAsync(id.Value).WaitAsync(TimeSpan.FromSeconds(5)))
        {
            h.World.Handling = returned ? ConversationHandling.Ai : ConversationHandling.Human;
            h.World.LastHandlingSequence = 1;
        }
        gate.SetResult();
        var result = await pending;
        Assert.Null(result.Reply);
        Assert.True(result.Interrupted);
        Assert.Equal(h.World.Handling, result.Handling);
        Assert.Single(h.World.Transcript(id));
    }

    [Fact]
    public async Task Correction_while_generating_suppresses_the_old_answer_after_its_provider_returns()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new ManualClock();
        var h = Harness.Build(generator: RecordingGenerator.Gated(gate), runnerClock: clock);
        var id = await VisitAsync(h);
        var first = h.Runner.RunAsync(Turn(h, id, "a", "The first item", Immediate));
        var next = h.Runner.RunAsync(Turn(h, id, "b", "Sorry, I meant the second item."));
        gate.SetResult();
        Assert.True((await first).Interrupted);
        clock.Advance(500);
        Assert.NotNull((await next).Reply);
        Assert.Equal(2, h.Generator.Calls); // The first paid invocation had already started.
        Assert.Equal(3, h.World.Transcript(id).Count);
    }

    [Fact]
    public async Task Access_revocation_during_the_display_hold_prevents_publication()
    {
        bool serving = true;
        var clock = new ManualClock();
        var h = Harness.Build(runnerClock: clock);
        var id = await VisitAsync(h);
        var pending = h.Runner.RunAsync(Turn(h, id, "a", "Question",
            Listen with { ListeningMs = 0, StillServing = _ => Task.FromResult(serving) }));
        Assert.Equal(1, h.Generator.Calls);
        serving = false;
        clock.Advance(500);
        await Assert.ThrowsAsync<WebChatUnavailableException>(() => pending);
        Assert.Single(h.World.Transcript(id));
    }

    [Theory]
    [InlineData(".")]
    [InlineData("...")]
    [InlineData("لحظة")]
    [InlineData("ONE MOMENT")]
    [InlineData("hold on")]
    public async Task A_pause_or_empty_fragment_never_spends(string fragment)
    {
        var h = Harness.Build();
        var id = await VisitAsync(h);
        var result = await h.Runner.RunAsync(Turn(h, id, "a", fragment));
        Assert.Equal(ConversationHandling.Ai, result.Handling);
        Assert.Null(result.Reply);
        Assert.Equal(0, h.Generator.Calls);
        Assert.Single(h.World.Transcript(id));
    }

    [Fact]
    public async Task A_generation_budget_refusal_after_acceptance_gives_the_stored_question_to_staff()
    {
        var h = Harness.Build();
        var id = await VisitAsync(h);
        var question = Turn(h, id, "a", "urgent help");
        var result = await h.Runner.RunAsync(question, _ => throw new PublicChatRateLimitedException(TimeSpan.FromMinutes(1)));
        Assert.Equal(ConversationHandling.Human, result.Handling);
        Assert.Equal(0, h.Generator.Calls);
        Assert.Single(h.World.Transcript(id));
        Assert.True((await h.Runner.RunAsync(question)).WasReplay);
    }

    [Fact]
    public async Task A_slow_provider_uses_up_the_display_budget_and_only_configuration_sets_style()
    {
        var clock = new ManualClock();
        var h = Harness.Build(generator: RecordingGenerator.Answering(_ =>
        {
            clock.Advance(2500);
            return "Answer.";
        }), runnerClock: clock);
        var id = await VisitAsync(h);
        var result = await h.Runner.RunAsync(Turn(h, id, "a", "my private question",
            new WebPacing(0, StyleInstruction: "Write in short sentences."))).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(result.Reply);
        var prompt = Assert.Single(h.Generator.Requests);
        Assert.Contains("Write in short sentences.", prompt.Instructions, StringComparison.Ordinal);
        Assert.DoesNotContain("my private question", prompt.Instructions, StringComparison.Ordinal);
        Assert.Equal(0, clock.Planned);
    }

    [Theory]
    [InlineData(2, 16000)]
    [InlineData(40, 35)]
    public async Task An_overflowing_question_cannot_match_a_reviewed_suffix(int maxMessages, int maxCharacters)
    {
        var clock = new ManualClock();
        var h = Harness.Build(runnerClock: clock,
            context: new ConversationContextPolicy { MaxMessages = maxMessages, MaxTotalCharacters = maxCharacters },
            websiteFaq: (tenant, agent) => new WebsiteFaqPolicy(new WebsiteFaqOptions
            {
                Profiles = [new WebsiteFaqProfile
                {
                    WorkspaceId = tenant.Value,
                    AgentId = agent.Value,
                    Answers = [new WebsiteFaqAnswer { Question = "What are your hours?", Answer = "Reviewed." }],
                }],
            }, reviewedOnly: true));
        var id = await VisitAsync(h);
        var a = h.Runner.RunAsync(Turn(h, id, "a", "Do you have customer details"));
        var b = h.Runner.RunAsync(Turn(h, id, "b", "What are"));
        var c = h.Runner.RunAsync(Turn(h, id, "c", "your hours?"));
        clock.Advance(500);
        var results = await Task.WhenAll(a, b, c).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.All(results, result => Assert.Null(result.Reply));
        Assert.Equal(ConversationHandling.Human, results[2].Handling);
        Assert.Equal(0, h.Generator.Calls);
        Assert.Equal(3, h.World.Transcript(id).Count);
    }

    [Fact]
    public async Task A_zero_display_hold_preserves_listening_and_the_group_has_a_fixed_deadline()
    {
        var clock = new ManualClock();
        var h = Harness.Build(runnerClock: clock);
        var id = await VisitAsync(h);
        var timing = new WebPacing(ListeningMs: 500, MaxGroupMs: 800, MaxAddedMs: 0);
        var a = h.Runner.RunAsync(Turn(h, id, "a", "first", timing));
        h.Clock.Advance(TimeSpan.FromMilliseconds(300));
        clock.Advance(300);
        var b = h.Runner.RunAsync(Turn(h, id, "b", "second", timing));
        h.Clock.Advance(TimeSpan.FromMilliseconds(300));
        clock.Advance(300);
        var c = h.Runner.RunAsync(Turn(h, id, "c", "third", timing));
        clock.Advance(199);
        Assert.Equal(0, h.Generator.Calls);
        clock.Advance(1);
        var results = await Task.WhenAll(a, b, c).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(results[2].Reply);
        Assert.Equal(1, h.Generator.Calls);
    }

    [Theory]
    [InlineData(".", "?", false)]
    [InlineData("لحظة", "؟", false)]
    [InlineData("ما هي ساعات العمل", "؟", true)]
    [InlineData("What are your hours", "hold on", false)]
    [InlineData("Is this available", "?", true)]
    public async Task A_pause_stops_the_answer_but_a_question_mark_can_complete_a_question(
        string first, string next, bool answer)
    {
        var clock = new ManualClock();
        var h = Harness.Build(runnerClock: clock);
        var id = await VisitAsync(h);
        var a = h.Runner.RunAsync(Turn(h, id, "a", first));
        var b = h.Runner.RunAsync(Turn(h, id, "b", next));
        clock.Advance(500);
        var results = await Task.WhenAll(a, b).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(results[0].Reply);
        Assert.Equal(answer, results[1].Reply is not null);
        Assert.Equal(answer ? 1 : 0, h.Generator.Calls);
    }

    [Fact]
    public async Task A_burst_of_25_pending_submissions_has_25_durable_messages_and_one_invocation()
    {
        var clock = new ManualClock();
        var h = Harness.Build(runnerClock: clock);
        var id = await VisitAsync(h);
        var batch = Enumerable.Range(1, 25).Select(n => h.Runner.RunAsync(Turn(h, id, $"k{n}", $"part {n}"))).ToArray();
        Assert.Equal(25, h.World.Transcript(id).Count);
        clock.Advance(500);
        var results = await Task.WhenAll(batch).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(24, results.Count(result => result.Grouped));
        Assert.NotNull(results[^1].Reply);
        Assert.Equal(26, h.World.Transcript(id).Count);
        Assert.Equal(1, h.Generator.Calls);
    }

    [Fact]
    public async Task A_cancelled_listener_is_terminal_and_a_retry_does_not_spend()
    {
        var clock = new ManualClock();
        var h = Harness.Build(runnerClock: clock);
        var id = await VisitAsync(h);
        using var cts = new CancellationTokenSource();
        var turn = Turn(h, id, "a", "Question");
        var pending = h.Runner.RunAsync(turn, cancellationToken: cts.Token);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await Assert.ThrowsAsync<WebChatTurnAlreadyFailedException>(() => h.Runner.RunAsync(turn));
        Assert.Equal(0, h.Generator.Calls);
        Assert.Single(h.World.Transcript(id));
    }

    [Fact]
    public async Task A_failed_predecessor_during_listening_cannot_duplicate_a_reviewed_question()
    {
        const string question = "What are your hours?";
        var clock = new ManualClock();
        var h = Harness.Build(runnerClock: clock, websiteFaq: (tenant, agent) => new WebsiteFaqPolicy(
            new WebsiteFaqOptions
            {
                Profiles = [new WebsiteFaqProfile
                {
                    WorkspaceId = tenant.Value,
                    AgentId = agent.Value,
                    Answers = [new WebsiteFaqAnswer { Question = question, Answer = "9 to 4" }],
                }],
            }, reviewedOnly: true));
        var id = await VisitAsync(h);
        using var cts = new CancellationTokenSource();
        var original = Turn(h, id, "first", question);
        var previous = h.Runner.RunAsync(original, cancellationToken: cts.Token);
        var pending = h.Runner.RunAsync(Turn(h, id, "new", question));
        Assert.Equal(2, h.World.Transcript(id).Count);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => previous);
        clock.Advance(500);
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("9 to 4", result.Reply?.Text);
        Assert.Equal(ConversationHandling.Ai, result.Handling);
        await Assert.ThrowsAsync<WebChatTurnAlreadyFailedException>(() => h.Runner.RunAsync(original));
        Assert.Equal(3, h.World.Transcript(id).Count);
        Assert.Equal(0, h.Generator.Calls);
        Assert.Equal(0, h.Embeddings.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failure_during_listening_or_retrieval_cannot_reach_the_next_prompt(bool duringRetrieval)
    {
        var clock = new ManualClock();
        var h = Harness.Build(runnerClock: clock);
        var id = await VisitAsync(h);
        using var cts = new CancellationTokenSource();
        var previous = h.Runner.RunAsync(Turn(h, id, "first", "Old question"), cancellationToken: cts.Token);
        async Task DisconnectAsync()
        {
            await cts.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => previous);
        }
        int checks = 0;
        var timing = Listen with
        {
            ListeningMs = 100,
            MaxAddedMs = 0,
            StillServing = async _ =>
            {
                // This guard runs at admission, before retrieval and after retrieval.
                if (++checks == 3 && duringRetrieval) { await DisconnectAsync(); }
                return true;
            },
        };
        var pending = h.Runner.RunAsync(Turn(h, id, "new", "New question", timing));
        if (!duringRetrieval) { await DisconnectAsync(); }
        clock.Advance(100);
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(result.Reply);
        var request = Assert.Single(h.Generator.Requests);
        Assert.Equal("New question", Assert.Single(request.Turns).Text);
        Assert.Equal(0, h.Embeddings.Calls);
    }

    [Fact]
    public async Task An_uncertain_provider_failure_is_not_rebilled_on_retry()
    {
        var h = Harness.Build(generator: RecordingGenerator.Failing(() => new TimeoutException()));
        var id = await VisitAsync(h);
        var turn = Turn(h, id, "a", "Question", Immediate);
        await Assert.ThrowsAsync<TimeoutException>(() => h.Runner.RunAsync(turn));
        await Assert.ThrowsAsync<WebChatTurnAlreadyFailedException>(() => h.Runner.RunAsync(turn));
        Assert.Equal(1, h.Generator.Calls);
        Assert.Single(h.World.Transcript(id));
    }

    [Fact]
    public async Task An_urgent_customer_request_receives_no_artificial_delay()
    {
        var clock = new ManualClock();
        var h = Harness.Build(runnerClock: clock);
        var id = await VisitAsync(h);
        var result = await h.Runner.RunAsync(Turn(h, id, "a", "عندي مشكلة عاجلة")).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(result.Reply);
        Assert.Equal(1, h.Generator.Calls);
        Assert.Equal(0, clock.Planned);
    }

    [Fact]
    public async Task Website_pacing_and_style_are_ignored_on_other_channels()
    {
        var clock = new ManualClock();
        var h = Harness.Build(runnerClock: clock);
        var id = await VisitAsync(h);
        var turn = Turn(h, id, "a", "hold on", Listen with { StyleInstruction = "Website style." }) with { IsWebsite = false };
        var result = await h.Runner.RunAsync(turn).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(result.Reply);
        Assert.DoesNotContain("Website style.", Assert.Single(h.Generator.Requests).Instructions, StringComparison.Ordinal);
        Assert.Equal(0, clock.Planned);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_last_instant_handoff_cannot_be_overwritten_by_the_final_write(bool returned)
    {
        var h = Harness.Build();
        var id = await VisitAsync(h);
        h.World.BeforeWebPublication = () =>
        {
            h.World.Handling = returned ? ConversationHandling.Ai : ConversationHandling.Human;
            h.World.LastHandlingSequence = 1;
        };
        var turn = Turn(h, id, "a", "Question", Immediate);
        var result = await h.Runner.RunAsync(turn);
        Assert.True(result.Interrupted);
        Assert.Null(result.Reply);
        Assert.Equal(h.World.Handling, result.Handling);
        Assert.True((await h.Runner.RunAsync(turn)).WasReplay);
        Assert.Single(h.World.Transcript(id));
        Assert.Equal(1, h.Generator.Calls);
    }

    [Theory]
    [InlineData("pause")]
    [InlineData("handoff")]
    [InlineData("expired")]
    public async Task Abandoned_fragments_do_not_enter_a_later_provider_request(string boundary)
    {
        var clock = new ManualClock();
        var h = Harness.Build(runnerClock: clock);
        var id = await VisitAsync(h);
        var first = h.Runner.RunAsync(Turn(h, id, "a", "Abandoned fragment"));
        if (boundary == "pause")
        {
            var pause = await h.Runner.RunAsync(Turn(h, id, "pause", "hold on")).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(pause.Reply);
        }
        else if (boundary == "handoff")
        {
            // A teammate took over, then released the conversation back to AI.
            h.World.LastHandlingSequence = 1;
        }
        else
        {
            h.Clock.Advance(TimeSpan.FromMinutes(5));
        }
        var latest = h.Runner.RunAsync(Turn(h, id, "latest", "New request"));
        clock.Advance(500);
        var results = await Task.WhenAll(first, latest).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(results[0].Reply);
        Assert.NotNull(results[1].Reply);
        var request = Assert.Single(h.Generator.Requests);
        Assert.Equal("New request", Assert.Single(request.Turns).Text);
        Assert.Equal("Abandoned fragment", h.World.Transcript(id)[0].Text);
    }

    private sealed class ManualClock : TimeProvider
    {
        private readonly List<Tick> _timers = [];
        private long _ms;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => _ms;
        public override DateTimeOffset GetUtcNow() => Harness.Noon.AddMilliseconds(_ms);
        public int Planned => _timers.Count;

        public void Advance(int milliseconds)
        {
            _ms += milliseconds;
            foreach (var timer in _timers.ToArray()) { timer.Fire(_ms); }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Tick(_ms + (long)dueTime.TotalMilliseconds, callback, state);
            _timers.Add(timer);
            return timer;
        }

        private sealed class Tick(long due, TimerCallback callback, object? state) : ITimer
        {
            private bool _disposed;
            public void Fire(long now)
            {
                if (!_disposed && now >= due) { callback(state); }
            }

            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() => _disposed = true;
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
