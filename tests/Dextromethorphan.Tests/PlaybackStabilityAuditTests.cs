using System.IO;
using Dextromethorphan.Core.Models;
using Dextromethorphan.Core.Playback;

namespace Dextromethorphan.Tests;

public sealed partial class PlaybackLifecycleAndCoordinatorTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task DuplicateUnreadablePathsAreSkippedOnceAndCannotLoop(bool shuffle, bool allFailed)
    {
        await using var h = new MainViewModelHarness();
        var bad = FixtureSong(1); var good = FixtureSong(2);
        h.Queue.Shuffle = shuffle;
        h.Queue.RepeatMode = allFailed ? RepeatMode.All : RepeatMode.Off;
        h.Queue.Replace(allFailed ? [bad, bad, bad] : [bad, bad, good]);
        if (shuffle) h.Queue.RestoreShuffleUpcomingIndices([1, 2]);
        var badReads = 0;
        h.Audio.OnLoad = (track, _) =>
        {
            if (track.Path != bad.Path) return Task.CompletedTask;
            badReads++;
            throw new IOException("Synthetic decoder error");
        };

        h.ViewModel.PlayQueueEntryCommand.Execute(h.ViewModel.Queue.First());
        await h.WaitUntilAsync(() => h.ViewModel.PlayQueueEntryCommand.CanExecute(null));
        Assert.Equal(1, badReads);
        if (allFailed) Assert.Equal(PlaybackState.Stopped, h.Audio.Snapshot.State);
        else
        {
            Assert.Equal(good.Path, h.Audio.Snapshot.Track?.Path);
            Assert.Equal(PlaybackState.Playing, h.Audio.Snapshot.State);
            Assert.Equal(good.Path, h.Queue.Current?.Path);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PauseWhileSelectingDelayedTrackRespectsLatestTransportIntent(bool resumeBeforeReady)
    {
        await using var h = new MainViewModelHarness();
        var a = FixtureSong(1); var b = FixtureSong(2);
        await PlayFixture(h, a, b);
        await h.WaitUntilAsync(() => h.ViewModel.PlayQueueEntryCommand.CanExecute(null));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Audio.OnLoad = (_, ct) => { started.TrySetResult(); return gate.Task.WaitAsync(ct); };
        try
        {
            h.ViewModel.PlayQueueEntryCommand.Execute(h.ViewModel.Queue.Last());
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            h.ViewModel.TogglePlaybackCommand.Execute(null);
            await h.WaitUntilAsync(() => h.Audio.Snapshot.State == PlaybackState.Paused && h.ViewModel.TogglePlaybackCommand.CanExecute(null));
            if (resumeBeforeReady) h.ViewModel.TogglePlaybackCommand.Execute(null);
            gate.TrySetResult();
            await h.WaitUntilAsync(() => h.ViewModel.PlayQueueEntryCommand.CanExecute(null));
            Assert.Equal(resumeBeforeReady ? PlaybackState.Playing : PlaybackState.Paused, h.Audio.Snapshot.State);
            Assert.Equal(b.Path, h.Audio.Snapshot.Track?.Path);
            Assert.Equal(resumeBeforeReady ? 1 : 0, h.Audio.PlayedTracks.Count(t => t.Path == b.Path));
            if (!resumeBeforeReady)
            {
                h.ViewModel.TogglePlaybackCommand.Execute(null);
                await h.WaitUntilAsync(() => h.ViewModel.TogglePlaybackCommand.CanExecute(null));
                Assert.Equal(PlaybackState.Playing, h.Audio.Snapshot.State);
                Assert.Single(h.Audio.PlayedTracks, t => t.Path == b.Path);
            }
            Assert.Single(h.Audio.LoadedTracks, t => t.Path == b.Path);
        }
        finally { gate.TrySetResult(); }
    }

    [Fact]
    public void QueueUndoRedoKeepsRelinksRatingsAndTagsEvenForRemovedOccurrences()
    {
        var a = FixtureSong(1); var b = FixtureSong(2); var c = FixtureSong(3);
        var q = new PlaybackQueue();
        q.Replace([a, b]); q.Add([c]);
        var moved = a with { Path = a.Path + ".moved", IsLoved = true, Rating = 5 };
        q.ReplaceTrack(a.Path, moved);
        Assert.True(q.Undo()); Assert.Equal(moved, q.Current);
        var rated = moved with { Rating = 3 };
        q.UpdateMatchingTracks(t => t.Id == moved.Id ? rated : null);
        Assert.True(q.Redo()); Assert.Equal(rated, q.Current);
        Assert.True(q.Remove(q.Items.Single(e => e.Track.Path == b.Path).Id));
        var retagged = b with { Title = "Corrected title" };
        q.UpdateMatchingTracks(t => t.Id == b.Id ? retagged : null);
        Assert.True(q.Undo()); Assert.Equal(retagged, q.Items.Single(e => e.Track.Id == b.Id).Track);
    }
}
