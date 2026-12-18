using Dextromethorphan.Core.Models;
using Dextromethorphan.Core.Playback;

namespace Dextromethorphan.Tests;

public sealed class QueueMutationAuditRegressionTests
{
    private static Track Track(string name) => new() { Path = $@"C:\fixture\{name}.flac", Title = name };

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void RemovingCurrentPromotesTheFirstSurvivingUpcomingOccurrence(bool shuffle, bool batch)
    {
        var q = new PlaybackQueue { Shuffle = shuffle };
        var duplicate = Track("B");
        q.Replace([Track("A"), duplicate, Track("C"), duplicate, Track("D")], 1);
        if (shuffle) q.RestoreShuffleUpcomingIndices([4, 3, 2]);
        var current = q.CurrentEntryId!.Value;
        var order = q.PlaybackOrder.ToArray();
        if (batch)
            Assert.Equal(2, q.RemoveMany([current, order[1].Id]));
        else
            Assert.True(q.Remove(current));
        Assert.Equal(order[batch ? 2 : 1].Id, q.CurrentEntryId);
        Assert.Equal(order.Skip(batch ? 3 : 2).Select(e => e.Id), q.PlaybackOrder.Skip(1).Select(e => e.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UndoOfQueueEditKeepsTheOccurrenceThatHasSinceStartedPlaying(bool shuffle)
    {
        var q = new PlaybackQueue { Shuffle = shuffle };
        var b = Track("B");
        q.Replace([Track("A"), b, b, Track("D")]);
        if (shuffle) q.RestoreShuffleUpcomingIndices([1, 2, 3]);
        q.Add([Track("E")]);
        q.Advance(); q.Advance();
        var now = q.CurrentEntryId;
        Assert.True(q.Undo());
        Assert.Equal(now, q.CurrentEntryId);
        Assert.Equal(new[] { "D" }, q.PlaybackOrder.Skip(1).Select(e => e.Track.Title));
        Assert.True(q.Redo());
        Assert.Equal(now, q.CurrentEntryId);
        Assert.Equal(new[] { "D", "E" }, q.PlaybackOrder.Skip(1).Select(e => e.Track.Title));
    }

    [Fact]
    public void UndoAfterEnablingShuffleKeepsTheCurrentModeAndSurvivingDeckOrder()
    {
        var q = new PlaybackQueue();
        q.Replace([Track("A"), Track("B"), Track("C")]);
        q.Add([Track("D")]);
        q.Shuffle = true;
        q.RestoreShuffleUpcomingIndices([2, 3, 1]);
        Assert.True(q.Undo());
        Assert.True(q.Shuffle);
        Assert.Equal(new[] { "C", "B" }, q.PlaybackOrder.Skip(1).Select(e => e.Track.Title));
        Assert.True(q.Redo());
        Assert.Equal(new[] { "C", "D", "B" }, q.PlaybackOrder.Skip(1).Select(e => e.Track.Title));
    }

    [Fact]
    public void EveryRepeatedShuffleCycleIncludesEveryOccurrenceExactlyOnceAndMatchesTheInspector()
    {
        var q = new PlaybackQueue { Shuffle = true, RepeatMode = RepeatMode.All };
        var b = Track("B");
        q.Replace([Track("A"), b, b, Track("D")]);
        var expectedIds = q.Items.Select(e => e.Id).Order().ToArray();
        for (var cycle = 0; cycle < 4; ++cycle)
        {
            var cycleIds = new List<Guid> { q.CurrentEntryId!.Value };
            for (var i = 1; i < q.Items.Count; i++)
            {
                q.Advance();
                cycleIds.Add(q.CurrentEntryId!.Value);
            }
            Assert.Equal(expectedIds, cycleIds.Order().ToArray());
            var last = q.CurrentEntryId;
            var staged = q.PeekSuccessor();
            Assert.Equal(staged, q.PeekSuccessor());
            q.Advance();
            Assert.NotEqual(last, q.CurrentEntryId);
            Assert.Equal(staged!.Id, q.CurrentEntryId);
            Assert.Equal(q.Items.Count - 1, q.UpcomingCount);
            Assert.Equal(q.PlaybackOrder.Select(e => e.Id), q.TimelineOrder.Select(e => e.Id));
        }
    }

    [Fact]
    public void RestoredConsumedRowsPrecedeCurrentAndNeverAppearUnderUpNext()
    {
        var q = new PlaybackQueue { Shuffle = true };
        q.Replace([Track("A"), Track("B"), Track("C"), Track("D")], 2);
        q.RestoreShuffleUpcomingIndices([3]);
        Assert.Equal(new[] { "A", "B", "C", "D" }, q.TimelineOrder.Select(e => e.Track.Title));
    }
}

public sealed partial class PlaybackLifecycleAndCoordinatorTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueueAuditHistoryReplaySelectsTheNewOccurrenceInsteadOfALaterDuplicate(bool shuffle)
    {
        await using var h = new MainViewModelHarness();
        var a = FixtureSong(1); var b = FixtureSong(2); var c = FixtureSong(3);
        h.Queue.Shuffle = shuffle;
        await PlayFixture(h, a, c, b);
        if (shuffle) h.Queue.RestoreShuffleUpcomingIndices([1, 2]);
        var oldB = h.Queue.Items[2].Id;
        await h.ViewModel.PlayHistoryTrackAsync(b);
        Assert.NotEqual(oldB, h.Queue.CurrentEntryId);
        Assert.Equal(h.Queue.Items[1].Id, h.Queue.CurrentEntryId);
        Assert.Equal(c.Path, h.Audio.LastQueuedNext?.Path);
    }

    [Fact]
    public async Task QueueAuditPressingPlayStartsAnUnloadedQueueInsteadOfLosingTheQueue()
    {
        await using var h = new MainViewModelHarness();
        var a = FixtureSong(1); var b = FixtureSong(2);
        h.Queue.Add([a, b]);
        h.ViewModel.TogglePlaybackCommand.Execute(null);
        await h.WaitUntilAsync(() => h.Audio.PlayedTracks.Count > 0);
        Assert.Equal(a.Path, h.Audio.PlayedTracks[0].Path);
        Assert.Equal(b.Path, h.Audio.LastQueuedNext?.Path);
    }

    [Fact]
    public async Task QueueAuditHistoryAndModesSurviveRestartEvenWhenTheQueueWasCleared()
    {
        await using var h = new MainViewModelHarness();
        var a = FixtureSong(1); var b = FixtureSong(2);
        h.Repository.AllTracks = [a, b];
        var session = h.Settings.Current.PlaybackSession;
        session.QueueHistoryPaths = [b.Path, a.Path];
        session.RepeatMode = RepeatMode.All;
        session.Shuffle = true;
        await h.ViewModel.InitializeLibraryAsync();
        Assert.Empty(h.Queue.Items);
        Assert.Equal(new[] { b.Path, a.Path }, h.ViewModel.QueueHistory.Select(row => row.Track.Path));
        Assert.True(h.Queue.Shuffle);
        Assert.Equal(RepeatMode.All, h.Queue.RepeatMode);
        Assert.Empty(h.Audio.PlayedTracks);
    }

    [Fact]
    public async Task QueueAuditPreviousToADifferentOccurrenceOfTheSameFileRebindsTheDecoderOwner()
    {
        await using var h = new MainViewModelHarness();
        var b = FixtureSong(2); var c = FixtureSong(3);
        await PlayFixture(h, b, c, b);
        // PlayFixture observes the decoder; the async row command may still be
        // publishing bookmarks/lyrics and will ignore a click while it is busy.
        await h.WaitUntilAsync(() => h.ViewModel.PlayQueueEntryCommand.CanExecute(null));
        h.ViewModel.PlayQueueEntryCommand.Execute(h.ViewModel.Queue.Last());
        await h.WaitUntilAsync(() => h.ViewModel.PlayQueueEntryCommand.CanExecute(null) && h.Audio.LoadedTracks.Count == 2);
        h.ViewModel.PreviousCommand.Execute(null);
        await h.WaitUntilAsync(() => h.ViewModel.PreviousCommand.CanExecute(null) && h.Audio.LoadedTracks.Count == 3);
        Assert.Equal(h.Queue.Items[0].Id, h.Queue.CurrentEntryId);
        Assert.Equal(c.Path, h.Audio.LastQueuedNext?.Path);
    }

    [Theory]
    [InlineData(PlaybackState.Stopped, true, false)]
    [InlineData(PlaybackState.Stopped, false, false)]
    [InlineData(PlaybackState.Paused, false, false)]
    [InlineData(PlaybackState.Paused, false, true)]
    [InlineData(PlaybackState.Playing, false, false)]
    public async Task QueueAuditRemovalPreservesTransportIntent(
        PlaybackState state, bool unstarted, bool batch)
    {
        await using var h = new MainViewModelHarness();
        var a = FixtureSong(1); var b = FixtureSong(2); var c = FixtureSong(3);
        var played = new List<long>();
        h.Repository.OnRecordPlay = (id, _) => { played.Add(id); return Task.CompletedTask; };
        if (unstarted) h.Queue.Add([a, b, c]);
        else
        {
            await PlayFixture(h, a, b, c);
            await h.WaitUntilAsync(() => h.ViewModel.PlayQueueEntryCommand.CanExecute(null));
            if (state == PlaybackState.Paused) await h.Audio.PauseAsync(TestContext.Current.CancellationToken);
            if (state == PlaybackState.Stopped) await h.Audio.StopAsync(TestContext.Current.CancellationToken);
        }
        var removed = h.ViewModel.Queue.First();
        var replacement = h.Queue.Items[1].Id;
        if (batch)
        {
            h.ViewModel.UpdateQueueSelection([removed]);
            h.ViewModel.RemoveSelectedQueueCommand.Execute(null);
            await h.WaitUntilAsync(() => h.Queue.CurrentEntryId == replacement);
            h.ViewModel.UpdateQueueSelection([h.ViewModel.Queue.Last()]);
            await h.WaitUntilAsync(() => h.ViewModel.RemoveSelectedQueueCommand.CanExecute(null));
        }
        else
        {
            h.ViewModel.RemoveQueueEntryCommand.Execute(removed);
            await h.WaitUntilAsync(() => h.ViewModel.RemoveQueueEntryCommand.CanExecute(null) && h.Queue.CurrentEntryId == replacement);
        }
        if (unstarted)
        {
            Assert.Null(h.Audio.Snapshot.Track);
            Assert.Empty(h.Audio.PlayedTracks);
            Assert.Empty(played);
            return;
        }
        await h.WaitUntilAsync(() => h.Audio.Snapshot.Track?.Path == b.Path);
        Assert.Equal(state, h.Audio.Snapshot.State);
        if (state == PlaybackState.Playing)
        {
            Assert.Contains(b.Id, played);
            return;
        }
        Assert.DoesNotContain(b.Id, played);
        Assert.DoesNotContain(h.Audio.PlayedTracks, t => t.Path == b.Path);
        Assert.Equal(c.Path, h.Audio.LastQueuedNext?.Path);
        h.ViewModel.TogglePlaybackCommand.Execute(null);
        await h.WaitUntilAsync(() => h.ViewModel.TogglePlaybackCommand.CanExecute(null));
        Assert.Equal(PlaybackState.Playing, h.Audio.Snapshot.State);
        Assert.Single(played, id => id == b.Id); // count only a real first play, never preparing or resuming twice
        h.ViewModel.TogglePlaybackCommand.Execute(null);
        await h.WaitUntilAsync(() => h.ViewModel.TogglePlaybackCommand.CanExecute(null));
        h.ViewModel.TogglePlaybackCommand.Execute(null);
        await h.WaitUntilAsync(() => h.ViewModel.TogglePlaybackCommand.CanExecute(null));
        Assert.Single(played, id => id == b.Id);
    }

    [Fact]
    public async Task QueueAuditSafeModeMustNotOverwriteThePreviousSessionOnShutdown()
    {
        await using var h = new MainViewModelHarness();
        var session = h.Settings.Current.PlaybackSession;
        session.QueuePaths = [FixtureSong(1).Path, FixtureSong(2).Path];
        session.CurrentIndex = 1;
        session.PositionSeconds = 17;
        session.Shuffle = true;
        h.ViewModel.EnableSafeMode();
        await h.ViewModel.ShutdownAsync();
        Assert.Equal(new[] { FixtureSong(1).Path, FixtureSong(2).Path }, h.Settings.Current.PlaybackSession.QueuePaths);
        Assert.Equal(17, h.Settings.Current.PlaybackSession.PositionSeconds);
        Assert.True(h.Settings.Current.QueuePanelVisible);
    }
}
