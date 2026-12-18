using Dextromethorphan.Core.Abstractions;
using Dextromethorphan.Core.Models;

namespace Dextromethorphan.Core.Playback;

public sealed class SleepTimerService : ISleepTimerService
{
    private readonly Timer _timer;
    private readonly object _sync = new();
    private DateTimeOffset? _deadline;
    private bool _endOfTrack;
    private bool _disposed;
    public SleepTimerService() => _timer = new Timer(OnTick, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    public SleepTimerSnapshot Snapshot
    {
        get { lock (_sync) return SnapshotCore(); }
    }
    public event EventHandler<SleepTimerSnapshot>? Changed;
    public event EventHandler? Expired;

    public void Start(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(duration));
        SleepTimerSnapshot snapshot;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _deadline = DateTimeOffset.UtcNow + duration;
            _endOfTrack = false;
            _timer.Change(TimeSpan.Zero, TimeSpan.FromSeconds(1));
            snapshot = SnapshotCore();
        }
        Changed?.Invoke(this, snapshot);
    }

    public void StopAtEndOfTrack()
    {
        SleepTimerSnapshot snapshot;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _deadline = null;
            _endOfTrack = true;
            _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            snapshot = SnapshotCore();
        }
        Changed?.Invoke(this, snapshot);
    }

    public void NotifyTrackEnded()
    {
        SleepTimerSnapshot snapshot;
        lock (_sync)
        {
            if (_disposed || !_endOfTrack) return;
            CancelCore();
            snapshot = SnapshotCore();
        }
        Changed?.Invoke(this, snapshot);
        Expired?.Invoke(this, EventArgs.Empty);
    }

    public void Cancel()
    {
        SleepTimerSnapshot snapshot;
        lock (_sync)
        {
            if (_disposed) return;
            CancelCore();
            snapshot = SnapshotCore();
        }
        Changed?.Invoke(this, snapshot);
    }

    private void OnTick(object? state)
    {
        SleepTimerSnapshot snapshot;
        bool expired;
        lock (_sync)
        {
            if (_disposed || _deadline is null) return;
            expired = DateTimeOffset.UtcNow >= _deadline;
            if (expired) CancelCore();
            snapshot = SnapshotCore();
        }
        Changed?.Invoke(this, snapshot);
        if (expired) Expired?.Invoke(this, EventArgs.Empty);
    }

    private void CancelCore()
    {
        _deadline = null;
        _endOfTrack = false;
        _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    private SleepTimerSnapshot SnapshotCore() => new(
        _deadline is not null || _endOfTrack,
        _deadline is { } deadline ? Max(TimeSpan.Zero, deadline - DateTimeOffset.UtcNow) : null,
        _endOfTrack);
    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;
    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _deadline = null;
            _endOfTrack = false;
            _timer.Dispose();
        }
    }
}
