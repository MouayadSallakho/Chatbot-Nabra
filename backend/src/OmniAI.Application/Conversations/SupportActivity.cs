namespace OmniAI.Application.Conversations;

/// <summary>Signals foreground support on this process without making support wait for scheduled work.</summary>
public sealed class SupportActivity(TimeProvider clock)
{
    public readonly record struct Page(int Limit, long Generation, bool Guaranteed);
    private static readonly TimeSpan QuietPeriod = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan MaximumDefer = TimeSpan.FromSeconds(30);
    private long _generation;
    private long _completed;
    private int _active;

    public IDisposable Enter()
    {
        Interlocked.Increment(ref _active);
        Interlocked.Increment(ref _generation);
        return new Scope(this);
    }

    public Page ScheduledPage(DateTimeOffset due, int normalLimit)
    {
        long version = Volatile.Read(ref _generation);
        bool overdue = clock.GetUtcNow() - due >= MaximumDefer;
        // A chronically interrupted page gets a small guaranteed opportunity, even when arrival races its last check.
        if (overdue && version != 0 && !QuietFor(MaximumDefer)) { return new(Math.Min(5, normalLimit), version, true); }
        return new(QuietFor(QuietPeriod) ? normalLimit : 0, version, false);
    }

    public bool CanContinue(Page page) =>
        page.Guaranteed || (page.Limit > 0 && page.Generation == Volatile.Read(ref _generation) && QuietFor(QuietPeriod));

    private bool QuietFor(TimeSpan duration) =>
        Volatile.Read(ref _active) == 0 && (Volatile.Read(ref _generation) == 0 || clock.GetElapsedTime(Volatile.Read(ref _completed)) >= duration);

    private sealed class Scope(SupportActivity owner) : IDisposable
    {
        private SupportActivity? _owner = owner;
        public void Dispose()
        {
            var current = Interlocked.Exchange(ref _owner, null);
            if (current is null) { return; }
            current.Exit();
        }
    }

    private void Exit()
    {
        Interlocked.Exchange(ref _completed, clock.GetTimestamp());
        Interlocked.Decrement(ref _active);
    }
}
