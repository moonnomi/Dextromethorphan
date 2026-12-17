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
        await h.WaitUntilAsync(() => h.Audio.PlayedTracks.Count > 0);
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
