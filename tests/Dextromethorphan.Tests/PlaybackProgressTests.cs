using Dextromethorphan.Core.Models;
using Dextromethorphan.Core.Playback;
using Dextromethorphan.Infrastructure.Settings;
using Dextromethorphan.Infrastructure.Storage;

namespace Dextromethorphan.Tests;

public sealed class PlaybackProgressTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("dxm-cursor-");
    private AppPaths Paths => new(_root.FullName);
    private CancellationToken Token => TestContext.Current.CancellationToken;

    private PlaybackQueue Queue()
    {
        var queue = new PlaybackQueue { Shuffle = true };
        queue.Replace(Enumerable.Range(0, 300).Select(i => new Track
        {
            Path = Path.Combine(_root.FullName, $"{i % 4}.flac"),
            Title = $"Song {i}"
        }));
        queue.RestoreShuffleUpcomingIndices([10, 14, 6, 3]);
        return queue;
    }

    private static PlaybackProgress Progress(PlaybackQueue queue) => new(queue.SessionOrderId,
        queue.CurrentIndex, 123.5, true, queue.Shuffle, queue.UpcomingCount, queue.RepeatMode,
        [queue.Items[0].Track.Path], "Songs");

    private async Task<JsonSettingsService> SaveOrder(PlaybackQueue queue)
    {
        var settings = new JsonSettingsService(Paths);
        await settings.InitializeAsync(Token);
        await settings.UpdateAsync(app => app.PlaybackSession = new PlaybackSessionSettings
        {
            OrderId = queue.SessionOrderId,
            CurrentIndex = queue.CurrentIndex,
            QueuePaths = queue.Items.Select(e => e.Track.Path).ToList(),
            Shuffle = queue.Shuffle,
            ShuffleUpcomingIndices = queue.CaptureShuffleIndices(),
            ShuffleUpcomingPaths = queue.ShuffleUpcomingPaths.ToList()
        }, Token);
        return settings;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task ProgressRestoresDuplicateOccurrencesAndExhaustedDeckWithoutRewritingOrder(int advances)
    {
        var queue = Queue();
        var settings = await SaveOrder(queue);
        var before = await File.ReadAllBytesAsync(Paths.SettingsFile, Token);
        for (var i = 0; i < advances; i++)
        {
            queue.Advance();
            Assert.True(await settings.TrySavePlaybackProgressAsync(Progress(queue), Token));
        }

        Assert.Equal(before, await File.ReadAllBytesAsync(Paths.SettingsFile, Token));
        Assert.Equal(queue.ShuffleUpcomingIndices, settings.Current.PlaybackSession.ShuffleUpcomingIndices);
        var reloaded = new JsonSettingsService(Paths);
        await reloaded.InitializeAsync(Token);
        var session = reloaded.Current.PlaybackSession;
        Assert.Equal(queue.CurrentIndex, session.CurrentIndex);
        Assert.Equal(queue.ShuffleUpcomingIndices, session.ShuffleUpcomingIndices);
        Assert.Equal(queue.ShuffleUpcomingPaths, session.ShuffleUpcomingPaths);
        Assert.Equal(123.5, session.PositionSeconds);
        Assert.True(session.WasPlaying);
        Assert.Equal("Songs", session.LastView);
        Assert.Equal(queue.Items[0].Track.Path, Assert.Single(session.QueueHistoryPaths));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OldOrTruncatedProgressCannotReplaceNewSession(bool truncate)
    {
        var queue = Queue();
        var settings = await SaveOrder(queue);
        queue.Advance();
        Assert.True(await settings.TrySavePlaybackProgressAsync(Progress(queue), Token));
        var file = Paths.SettingsFile + ".playback";
        var old = await File.ReadAllBytesAsync(file, Token);
        queue.MoveInPlaybackOrder([queue.Items[3].Id], 1);
        Assert.False(await settings.TrySavePlaybackProgressAsync(Progress(queue), Token));
        queue.Advance();
        await SaveOrder(queue);
        await File.WriteAllBytesAsync(file, truncate ? old[..10] : old, Token);
        var reloaded = new JsonSettingsService(Paths);
        await reloaded.InitializeAsync(Token);
        Assert.Equal(queue.CurrentIndex, reloaded.Current.PlaybackSession.CurrentIndex);
        Assert.Equal(queue.ShuffleUpcomingIndices, reloaded.Current.PlaybackSession.ShuffleUpcomingIndices);
    }

    [Fact]
    public async Task UnshuffledSelectionAndPreviousSurviveAFullSettingsSave()
    {
        var queue = Queue();
        queue.Shuffle = false;
        var settings = await SaveOrder(queue);
        queue.Select(queue.Items[173].Id);
        Assert.True(await settings.TrySavePlaybackProgressAsync(Progress(queue), Token));
        await settings.SaveAsync(Token);
        Assert.False(File.Exists(Paths.SettingsFile + ".playback"));
        queue.Advance();
        queue.Previous();
        queue.RepeatMode = RepeatMode.One;
        Assert.True(await settings.TrySavePlaybackProgressAsync(Progress(queue), Token));

        var restored = new JsonSettingsService(Paths);
        await restored.InitializeAsync(Token);
        var session = restored.Current.PlaybackSession;
        Assert.Equal(173, session.CurrentIndex);
        Assert.False(session.Shuffle);
        Assert.Equal(RepeatMode.One, session.RepeatMode);
        Assert.Equal(123.5, session.PositionSeconds);
    }

    [Fact]
    public void NewShuffleCycleOrChangedPathRequiresNewOrder()
    {
        var queue = Queue();
        var first = queue.SessionOrderId;
        queue.RepeatMode = RepeatMode.All;
        queue.UpdateMatchingTracks(t => t with { Rating = 3 });
        for (var i = 0; i < 4; i++) queue.Advance();
        Assert.Equal(first, queue.SessionOrderId);
        queue.Advance();
        var wrapped = queue.SessionOrderId;
        Assert.NotEqual(first, wrapped);
        queue.UpdateMatchingTracks(t => t with { Path = t.Path + ".moved" });
        Assert.NotEqual(wrapped, queue.SessionOrderId);
    }

    public void Dispose() => _root.Delete(recursive: true);
}
