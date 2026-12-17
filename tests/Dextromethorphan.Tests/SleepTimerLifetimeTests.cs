using Dextromethorphan.Core.Playback;

namespace Dextromethorphan.Tests;

public sealed class SleepTimerLifetimeTests
{
    [Fact]
    public async Task ConcurrentSnapshotsCancellationAndDisposalAreSafe()
    {
        using var timer = new SleepTimerService();
        timer.Start(TimeSpan.FromMilliseconds(1));
        await Task.WhenAll(
            Task.Run(() => { for (var i = 0; i < 10_000; i++) _ = timer.Snapshot; }, TestContext.Current.CancellationToken),
            Task.Run(() => { for (var i = 0; i < 10_000; i++) timer.Cancel(); }, TestContext.Current.CancellationToken),
            Task.Run(() => { for (var i = 0; i < 10_000; i++) timer.NotifyTrackEnded(); }, TestContext.Current.CancellationToken),
            Task.Run(timer.Dispose, TestContext.Current.CancellationToken));
        Assert.False(timer.Snapshot.IsActive);
        Assert.Throws<ObjectDisposedException>(() => timer.Start(TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public async Task ConcurrentTrackEndNotificationsExpireOnlyOnce()
    {
        using var timer = new SleepTimerService();
        var expirations = 0;
        timer.Expired += (_, _) => Interlocked.Increment(ref expirations);
        timer.StopAtEndOfTrack();
        await Task.WhenAll(Enumerable.Range(0, 32).Select(_ =>
            Task.Run(timer.NotifyTrackEnded, TestContext.Current.CancellationToken)));
        Assert.Equal(1, expirations);
        Assert.False(timer.Snapshot.IsActive);
    }
}
