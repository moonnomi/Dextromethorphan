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
    public async Task RemovingTheInitiallyLoadingOccurrenceFollowsTheNewQueueCursor()
    {
        await using var h = new MainViewModelHarness();
        var first = FixtureSong(1); var next = FixtureSong(2);
        h.Queue.Replace([first, next]);
        var loadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLoad = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Audio.OnLoad = (track, ct) =>
        {
            if (track.Id != first.Id) return Task.CompletedTask;
            loadStarted.TrySetResult();
            return releaseLoad.Task.WaitAsync(ct);
        };
        try
        {
            h.ViewModel.PlayQueueEntryCommand.Execute(h.ViewModel.Queue.First());
            await loadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Null(h.Audio.Snapshot.Track);
            h.ViewModel.RemoveQueueEntryCommand.Execute(h.ViewModel.Queue.First());
            await h.WaitUntilAsync(() => h.Audio.Snapshot.State == PlaybackState.Playing && h.Audio.Snapshot.Track?.Id == next.Id);
            Assert.Equal(next.Id, h.Queue.Current?.Id);
            Assert.Single(h.Audio.LoadedTracks, track => track.Id == next.Id);
            Assert.DoesNotContain(h.Audio.LoadedTracks, track => track.Id == first.Id);
        }
        finally { releaseLoad.TrySetResult(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UndoRedoOfDisjointQueueKeepsDockAndDecoderOnHighlightedOccurrence(bool paused)
    {
        await using var h = new MainViewModelHarness();
        var a = FixtureSong(1); var b = FixtureSong(2);
        await PlayFixture(h, a);
        await h.WaitUntilAsync(() => h.ViewModel.PlayQueueEntryCommand.CanExecute(null));
        await PlayFixture(h, b);
        await h.WaitUntilAsync(() => h.ViewModel.PlayQueueEntryCommand.CanExecute(null));
        if (paused) await h.Audio.PauseAsync(TestContext.Current.CancellationToken);
        var intent = paused ? PlaybackState.Paused : PlaybackState.Playing;
        h.ViewModel.UndoQueueCommand.Execute(null);
        await h.WaitUntilAsync(() => h.Audio.Snapshot.Track?.Id == a.Id && h.ViewModel.CurrentTrack?.Id == a.Id && h.Audio.Snapshot.State == intent);
        Assert.Equal(a.Id, h.Queue.Current?.Id);
        h.ViewModel.RedoQueueCommand.Execute(null);
        await h.WaitUntilAsync(() => h.Audio.Snapshot.Track?.Id == b.Id && h.ViewModel.CurrentTrack?.Id == b.Id && h.Audio.Snapshot.State == intent);
        Assert.Equal(b.Id, h.Queue.Current?.Id);
        if (paused) Assert.Equal(2, h.Audio.PlayedTracks.Count); // neither restore starts a parked source
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmptyQueueUnloadsTheDockAndDoesNotReplayItsRemovedTrack(bool clear)
    {
        await using var h = new MainViewModelHarness();
        var a = FixtureSong(1);
        await PlayFixture(h, a);
        await h.WaitUntilAsync(() => h.ViewModel.PlayQueueEntryCommand.CanExecute(null));
        if (clear) h.ViewModel.ClearQueueCommand.Execute(null);
        else h.ViewModel.RemoveQueueEntryCommand.Execute(h.ViewModel.Queue.Single());
        await h.WaitUntilAsync(() => h.Audio.Snapshot.Track is null && h.ViewModel.CurrentTrack is null);
        h.ViewModel.TogglePlaybackCommand.Execute(null);
        await h.WaitUntilAsync(() => h.ViewModel.TogglePlaybackCommand.CanExecute(null));
        Assert.Empty(h.Queue.Items);
        Assert.Null(h.Audio.Snapshot.Track);
        Assert.Equal(PlaybackState.Stopped, h.Audio.Snapshot.State);
        Assert.Equal(TimeSpan.Zero, h.Audio.Snapshot.Duration);
        Assert.Equal(TimeSpan.Zero, h.Audio.Snapshot.Position);
        Assert.Equal("0:00", h.ViewModel.DurationText);
        Assert.Equal("0:00", h.ViewModel.PositionText);
        Assert.Equal(1d, h.ViewModel.DurationSeconds); // slider range floor, not the displayed duration
        Assert.Single(h.Audio.PlayedTracks);
        h.ViewModel.UndoQueueCommand.Execute(null); // restoring structure alone should not autoplay
        Assert.Equal(PlaybackState.Stopped, h.Audio.Snapshot.State);
        h.ViewModel.TogglePlaybackCommand.Execute(null);
        await h.WaitUntilAsync(() => h.Audio.Snapshot.State == PlaybackState.Playing);
        Assert.Equal(a.Id, h.ViewModel.CurrentTrack?.Id);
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
