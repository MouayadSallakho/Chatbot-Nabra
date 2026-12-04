using OmniAI.Application.Conversations;

namespace OmniAI.Application.Tests.Conversations;

public sealed class SupportActivityTests
{
    private sealed class Clock : TimeProvider
    {
        public TimeSpan Elapsed { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Elapsed.Ticks;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch + Elapsed;
    }

    [Fact]
    public void Foreground_starts_invalidate_an_uncommitted_page_and_leave_a_quiet_tail_after_the_last_turn()
    {
        var clock = new Clock();
        var activity = new SupportActivity(clock);
        var due = clock.GetUtcNow();
        var page = activity.ScheduledPage(due, 100);
        Assert.Equal(100, page.Limit);
        var first = activity.Enter();
        var second = activity.Enter();
        Assert.False(activity.CanContinue(page));
        Assert.Equal(0, activity.ScheduledPage(due, 100).Limit);
        first.Dispose();
        first.Dispose();
        clock.Elapsed += TimeSpan.FromSeconds(1);
        Assert.Equal(0, activity.ScheduledPage(due, 100).Limit);
        second.Dispose();
        clock.Elapsed += TimeSpan.FromMilliseconds(499);
        Assert.Equal(0, activity.ScheduledPage(due, 100).Limit);
        clock.Elapsed += TimeSpan.FromMilliseconds(1);
        Assert.Equal(100, activity.ScheduledPage(due, 100).Limit);
        Assert.False(activity.CanContinue(page));
    }

    [Fact]
    public void Sustained_support_allows_only_a_small_guaranteed_page_after_the_deadline()
    {
        var clock = new Clock();
        var activity = new SupportActivity(clock);
        var due = clock.GetUtcNow();
        using var first = activity.Enter();
        clock.Elapsed += TimeSpan.FromMilliseconds(29999);
        Assert.Equal(0, activity.ScheduledPage(due, 100).Limit);
        clock.Elapsed += TimeSpan.FromMilliseconds(1);
        var fallback = activity.ScheduledPage(due, 100);
        Assert.Equal(5, fallback.Limit);
        using var later = activity.Enter();
        Assert.True(activity.CanContinue(fallback));
        Assert.Equal(0, activity.ScheduledPage(clock.GetUtcNow(), 100).Limit);
    }
}
