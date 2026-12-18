using Dextromethorphan.Core.Models;
using Dextromethorphan.Core.Abstractions;

namespace Dextromethorphan.Tests;

public sealed partial class PlaybackLifecycleAndCoordinatorTests
{
    private static Track FixtureSong(int id) =>
        CreateTrack(id, $@"C:\fake-queue\{id}.flac", $"Song {id}", "A", "A", 120);

    private static async Task PlayFixture(MainViewModelHarness h, params Track[] tracks)
    {
        h.Queue.Replace(tracks);
        h.ViewModel.PlayQueueEntryCommand.Execute(h.ViewModel.Queue.First());
        // A fake decoder records PlayAsync just before it publishes StateChanged.
        // Wait for the view-model, not just the decoder's history, before invoking UI commands.
        await h.WaitUntilAsync(() =>
            h.Audio.Snapshot.State == PlaybackState.Playing &&
            h.ViewModel.CurrentTrack?.Path == tracks[0].Path);
    }

    private static void Promote(MainViewModelHarness h, Track file)
    {
        var previous = h.Audio.Snapshot.Track!;
        h.Audio.RaiseStateChanged(h.Audio.Snapshot with { Track = file, Position = TimeSpan.Zero, State = PlaybackState.Playing });
        h.Audio.RaiseTrackTransitioned(new TrackTransitionedEventArgs(previous, file, false));
    }

    [Fact]
    public async Task AutomaticRepeatOneRestagesTheActualCurrentButManualNextSkips()
    {
        await using var h = new MainViewModelHarness();
        var a = FixtureSong(1); var b = FixtureSong(2);
        await PlayFixture(h, a, b);
        Assert.Equal(b.Path, h.Audio.LastQueuedNext?.Path);
        var aId = h.Queue.CurrentEntryId;
        h.Queue.RepeatMode = RepeatMode.One;
        await h.WaitUntilAsync(() => h.Audio.LastQueuedNext?.Path == a.Path);
        var sameFile = h.Audio.LastQueuedNext!;
        Promote(h, sameFile);
        await h.WaitUntilAsync(() => h.Audio.LastQueuedNext is { } next && !ReferenceEquals(sameFile, next) && next.Path == a.Path);
        Assert.Equal(aId, h.Queue.CurrentEntryId);
        Assert.Single(h.Audio.LoadedTracks); // automatic repeat used the handoff, not a manual reload
        h.ViewModel.NextCommand.Execute(null);
        await h.WaitUntilAsync(() => h.Audio.PlayedTracks.LastOrDefault()?.Path == b.Path);
        Assert.Equal(h.Queue.Items[1].Id, h.Queue.CurrentEntryId);
        Assert.Equal(b.Path, h.Audio.LastQueuedNext?.Path); // manual skip did not turn off repeat
    }

    [Fact]
    public async Task ReorderAndPlayNextReplaceStagedAudioWithoutRestartingCurrentOrOpeningUnrelatedTail()
    {
        await using var h = new MainViewModelHarness();
        var a = FixtureSong(10); var b = FixtureSong(20); var c = FixtureSong(30);
        await PlayFixture(h, a, b, c);
        var original = h.Audio.LastQueuedNext!;
        h.Queue.Add([FixtureSong(40)]);
        Assert.Same(original, h.Audio.LastQueuedNext);
        var cId = h.Queue.Items[2].Id;
        h.Queue.MoveInPlaybackOrder([cId], 1);
        await h.WaitUntilAsync(() => h.Audio.LastQueuedNext?.Path == c.Path);
        h.Queue.PlayNext([b]);
        await h.WaitUntilAsync(() => h.Audio.LastQueuedNext?.Path == b.Path);
        var newB = h.Queue.Items[1].Id;
        Assert.NotEqual(newB, h.Queue.Items[3].Id);
        Promote(h, h.Audio.LastQueuedNext!);
        await h.WaitUntilAsync(() => h.Queue.CurrentEntryId == newB && h.Audio.LastQueuedNext?.Path == c.Path);
        Assert.Single(h.Audio.LoadedTracks);
    }

    [Fact]
    public async Task ShuffleToggleUsesSameUpcomingOccurrenceAsQueueAndRestoresSequentialNext()
    {
        await using var h = new MainViewModelHarness();
        var a = FixtureSong(1); var b = FixtureSong(2); var c = FixtureSong(3); var d = FixtureSong(4);
        await PlayFixture(h, a, b, c, d);
        h.Queue.Shuffle = true;
        var desired = h.Queue.Items[3].Id;
        h.Queue.MoveInPlaybackOrder([desired], 1);
        await h.WaitUntilAsync(() => h.Audio.LastQueuedNext?.Path == d.Path);
        Assert.Equal(desired, h.Queue.PeekSuccessor()!.Id);
        h.Queue.Shuffle = false;
        await h.WaitUntilAsync(() => h.Audio.LastQueuedNext?.Path == b.Path);
        Assert.Single(h.Audio.LoadedTracks);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LibraryPlayNextUpdatesShuffledRowsAndActualSuccessor(bool alreadyQueued, bool manual)
    {
        await using var h = new MainViewModelHarness();
        var a = FixtureSong(1); var previousNext = FixtureSong(2);
        var wanted = FixtureSong(3); var tail = FixtureSong(4);
        h.Queue.Shuffle = true;
        if (alreadyQueued) await PlayFixture(h, a, previousNext, wanted, tail);
        else await PlayFixture(h, a, previousNext, tail);
        h.Queue.RestoreShuffleUpcomingIndices(alreadyQueued ? [1, 2, 3] : [1, 2]);
        await h.WaitUntilAsync(() => h.Audio.LastQueuedNext?.Id == previousNext.Id);

        var existing = h.Queue.Items.SingleOrDefault(item => item.Track.Id == wanted.Id);
        var originalQueueCount = h.Queue.Items.Count;
        h.ViewModel.PlayNextCommand.Execute(wanted);

        var target = h.Queue.PeekNextEntry()!;
        Assert.Equal(wanted.Id, target.Track.Id);
        if (alreadyQueued) Assert.Equal(existing!.Id, target.Id);
        Assert.Equal(alreadyQueued ? originalQueueCount : originalQueueCount + 1, h.Queue.Items.Count);
        Assert.Equal(new[] { wanted.Id, previousNext.Id, tail.Id }, h.Queue.PlaybackOrder.Skip(1).Select(entry => entry.Track.Id));
        var visibleRows = h.ViewModel.Queue.ToArray();
        var currentRow = Array.FindIndex(visibleRows, row => row.Entry.Id == h.Queue.CurrentEntryId);
        Assert.Equal(target.Id, visibleRows[currentRow + 1].Entry.Id);
        Assert.True(visibleRows[currentRow + 1].IsNext);
        await h.WaitUntilAsync(() => h.Audio.LastQueuedNext?.Id == wanted.Id);
        if (manual)
            h.ViewModel.NextCommand.Execute(null);
        else
            Promote(h, h.Audio.LastQueuedNext!);
        await h.WaitUntilAsync(() => h.Queue.CurrentEntryId == target.Id && h.Audio.LastQueuedNext?.Id == previousNext.Id);
        Assert.Equal(wanted.Id, h.Audio.Snapshot.Track!.Id);
        Assert.Equal(manual ? 2 : 1, h.Audio.LoadedTracks.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SchedulingMixedPlayedUpcomingAndNewSongsIsOneReversibleEdit(bool shuffle)
    {
        var a = FixtureSong(1); var b = FixtureSong(2);
        var c = FixtureSong(3); var d = FixtureSong(4); var e = FixtureSong(5);
        var queue = new Dextromethorphan.Core.Playback.PlaybackQueue { Shuffle = shuffle };
        queue.Replace([a, b, c, d, d]);
        var original = queue.Items.ToArray();
        if (shuffle) queue.RestoreShuffleUpcomingIndices([1, 2, 3, 4]);
        Assert.Equal(b.Id, queue.Advance()!.Id);
        Assert.Equal(3, queue.ScheduleTracksNext([d, e, a, d, b]));
        Assert.Equal(original[1].Id, queue.CurrentEntryId);
        Assert.Equal(new[] { d.Id, e.Id, a.Id, c.Id, d.Id }, queue.PlaybackOrder.Skip(1).Select(item => item.Track.Id));
        Assert.Equal(original[3].Id, queue.PlaybackOrder[1].Id);
        Assert.Equal(original[0].Id, queue.PlaybackOrder[3].Id);
        Assert.Equal(original[4].Id, queue.PlaybackOrder[5].Id);
        Assert.True(queue.Undo());
        Assert.Equal(original.Select(item => item.Id), queue.Items.Select(item => item.Id));
        Assert.Equal(original[2].Id, queue.PeekNextEntry()!.Id);
        Assert.True(queue.Redo());
        Assert.Equal(original[3].Id, queue.PeekNextEntry()!.Id);
        queue.RepeatMode = RepeatMode.One;
        Assert.Equal(original[1].Id, queue.PeekSuccessor()!.Id);
        Assert.Equal(original[3].Id, queue.PeekSuccessor(manual: true)!.Id);
        Assert.Equal(d.Id, queue.Advance(manual: true)!.Id);
        Assert.Equal(b.Id, queue.Previous()!.Id);
    }

    [Fact]
    public async Task QueuePlayNextReusesAnExactAlreadyPlayedOccurrenceUnderShuffle()
    {
        await using var h = new MainViewModelHarness();
        var a = FixtureSong(1); var b = FixtureSong(2); var c = FixtureSong(3);
        h.Queue.Shuffle = true;
        await PlayFixture(h, a, b, c);
        h.Queue.RestoreShuffleUpcomingIndices([1, 2]);
        await h.WaitUntilAsync(() => h.Audio.LastQueuedNext?.Id == b.Id);
        Promote(h, h.Audio.LastQueuedNext!);
        await h.WaitUntilAsync(() => h.Audio.LastQueuedNext?.Id == c.Id);
        var past = h.ViewModel.Queue.Single(row => row.Track.Id == a.Id);
        Assert.True(past.IsPast);
        h.ViewModel.PlayQueueEntryNextCommand.Execute(past);
        await h.WaitUntilAsync(() => h.Audio.LastQueuedNext?.Id == a.Id);

        Assert.Equal(past.Entry.Id, h.Queue.PeekNextEntry()!.Id);
        Assert.Equal(3, h.Queue.Items.Count);
        Assert.Equal(new[] { b.Id, a.Id, c.Id }, h.ViewModel.Queue.Select(row => row.Track.Id));
        Promote(h, h.Audio.LastQueuedNext!);
        await h.WaitUntilAsync(() => h.Queue.CurrentEntryId == past.Entry.Id && h.Audio.LastQueuedNext?.Id == c.Id);
        Assert.Equal(a.Id, h.Audio.Snapshot.Track!.Id);
    }

    [Fact]
    public async Task LatePromotionOfRemovedDuplicateCannotHighlightAnotherCopyOfItsFile()
    {
        await using var h = new MainViewModelHarness();
        var a = FixtureSong(1); var b = FixtureSong(2); var c = FixtureSong(3);
        await PlayFixture(h, a, b, c, b);
        var doomed = h.Queue.Items[1].Id;
        var actual = h.Audio.LastQueuedNext!;
        h.Queue.Remove(doomed);
        await h.WaitUntilAsync(() => h.Audio.LastQueuedNext?.Path == c.Path);
        var wanted = h.Queue.PeekSuccessor()!.Id;
        // Old queued file crossed the hardware boundary just before the edit; notify the UI late.
        Promote(h, actual);
        await h.WaitUntilAsync(() => h.Audio.PlayedTracks.LastOrDefault()?.Path == c.Path);
        Assert.Equal(wanted, h.Queue.CurrentEntryId);
        Assert.Equal(c.Path, h.Audio.Snapshot.Track!.Path);
        Assert.DoesNotContain(h.Audio.PlayedTracks, item => item.Path == b.Path);
    }

    [Fact]
    public async Task TerminalLatePromotionCannotLeaveRemovedFileArmedForPlay()
    {
        await using var h = new MainViewModelHarness();
        var a = FixtureSong(1); var b = FixtureSong(2);
        await PlayFixture(h, a, b);
        var old = h.Audio.LastQueuedNext!;
        h.Queue.Remove(h.Queue.Items[1].Id);
        await h.WaitUntilAsync(() => h.Audio.LastQueuedNext is null);
        Promote(h, old);
        await h.WaitUntilAsync(() => h.Audio.Snapshot.Track?.Path == a.Path && h.Audio.Snapshot.State == PlaybackState.Stopped);
        Assert.Equal(a.Path, h.Queue.Current?.Path);
        Assert.Single(h.Audio.PlayedTracks); // fixing the stopped decoder must not start a track
        await h.Audio.PlayAsync(TestContext.Current.CancellationToken);
        Assert.Equal(a.Path, h.Audio.PlayedTracks.Last().Path);
    }

    [Fact]
    public async Task EditingWhileDecoderIsBusyLatestSuccessorWinsAndStopAfterClearsIt()
    {
        await using var h = new MainViewModelHarness();
        var a = FixtureSong(1); var b = FixtureSong(2); var c = FixtureSong(3); var d = FixtureSong(4);
        await PlayFixture(h, a, b, c);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            // Deliberately simulate a decoder whose file-open doesn't observe cancellation.
            h.Audio.OnQueueNext = (track, _) =>
            {
                if (track?.Path != c.Path) return Task.CompletedTask;
                started.TrySetResult();
                return release.Task;
            };
            h.Queue.MoveInPlaybackOrder([h.Queue.Items[2].Id], 1);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            Assert.Null(h.Audio.LastQueuedNext); // B was invalidated *before* the slow open
            h.Queue.PlayNext([d]);
            release.TrySetResult();
            await h.WaitUntilAsync(() => h.Audio.LastQueuedNext?.Path == d.Path);
            h.ViewModel.ToggleStopAfterCurrentCommand.Execute(null);
            await h.WaitUntilAsync(() => h.Audio.LastQueuedNext is null);
            Assert.Single(h.Audio.LoadedTracks);
            Assert.Equal(a.Path, h.Audio.Snapshot.Track?.Path);
        }
        finally { release.TrySetResult(); }
    }
}
