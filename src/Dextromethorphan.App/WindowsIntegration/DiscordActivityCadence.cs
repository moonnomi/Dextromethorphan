namespace Dextromethorphan.App.WindowsIntegration;

/// <summary>Spends spare activity bandwidth on the latest lyric, without relying on
/// a client rendering one update every second. All non-clear writes share this budget.</summary>
internal sealed class DiscordActivityCadence
{
    private const int Limit = 5;
    internal static readonly TimeSpan Window = TimeSpan.FromMilliseconds(20_100);
    private static readonly TimeSpan Steady = TimeSpan.FromMilliseconds(4_100);
    private static readonly TimeSpan Quick = TimeSpan.FromSeconds(1);
    private readonly Queue<TimeSpan> _recent = new(Limit);
    private TimeSpan? _last;
    private TimeSpan? _lastQuick;

    internal TimeSpan Delay(TimeSpan now, bool changedLyric, TimeSpan? updateDelay = null, bool firstOnConnection = false)
    {
        while (_recent.TryPeek(out var first) && now - first >= Window) _recent.Dequeue();
        var earliest = now;
        if (!firstOnConnection && _last is { } last)
        {
            var minimum = updateDelay ?? Quick;
            earliest = last + (minimum > Steady ? minimum : Steady);
            // Spend at most one spare early slot per window. Repeated bursts
            // here would otherwise cause long freezes on fast verses.
            if (changedLyric && _recent.Count <= 2 && (_lastQuick is null || now - _lastQuick >= Window))
                earliest = last + minimum;
        }
        if (_recent.Count >= Limit && _recent.Peek() + Window > earliest) earliest = _recent.Peek() + Window;
        return earliest > now ? earliest - now : TimeSpan.Zero;
    }

    internal void Record(TimeSpan now)
    {
        while (_recent.TryPeek(out var first) && now - first >= Window) _recent.Dequeue();
        if (_last is { } last && now < last + Steady) _lastQuick = now;
        _last = now;
        // Tests may bypass pacing with legacy zero spacing; always keep memory bounded.
        if (_recent.Count == Limit) _recent.Dequeue();
        _recent.Enqueue(now);
    }
}
