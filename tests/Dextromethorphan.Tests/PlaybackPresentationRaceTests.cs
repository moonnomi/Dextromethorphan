using Dextromethorphan.App.ViewModels;
using Dextromethorphan.Core.Models;

namespace Dextromethorphan.Tests;

public sealed partial class PlaybackLifecycleAndCoordinatorTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueuePromotionBeforeStatePublishCannotPinOutgoingMetadata(bool crossfaded)
    {
        await using var h = new MainViewModelHarness();
        var a = CreateTrack(1, @"C:\fixture\a.flac", "Outgoing", "First artist", "Red album", 91)
            with { ArtworkPath = @"C:\fixture\red.png" };
        var b = CreateTrack(2, @"C:\fixture\b.flac", "Incoming", "Next artist", "Blue album", 282)
            with { ArtworkPath = @"C:\fixture\blue.png" };
        await PlayFixture(h, a, b);
        h.ViewModel.NavigateCommand.Execute("Now Playing");
        var outgoing = h.Audio.Snapshot.Track!;
        Assert.Equal(a.Title, h.ViewModel.CurrentTitle);
        var staged = Assert.IsType<Track>(h.Audio.LastQueuedNext);
        var expectedEntry = h.Queue.PeekSuccessor()!.Id;

        // Model the real engine: the promoted stream already owns Snapshot when
        // TrackTransitioned advances the queue; StateChanged can arrive afterward.
        // The fake's LoadAsync sets Snapshot silently, without touching the queue.
        await h.Audio.LoadAsync(staged, TestContext.Current.CancellationToken);
        h.Audio.RaiseTrackTransitioned(new(outgoing, staged, crossfaded));
        Assert.Equal(expectedEntry, h.ViewModel.CurrentQueueEntryId);
        Assert.Equal(b.Title, h.SystemMedia.LastSnapshot?.Track?.Title);

        var notifications = new List<string?>();
        h.ViewModel.PropertyChanged += (_, e) => notifications.Add(e.PropertyName);
        h.Audio.RaiseStateChanged(h.Audio.Snapshot with { Position = TimeSpan.FromSeconds(12) });
        Assert.Equal(12, h.ViewModel.PositionSeconds);
        Assert.Equal(282, h.ViewModel.DurationSeconds);
        Assert.Equal(b.Title, h.ViewModel.CurrentTitle);
        Assert.Equal($"{b.DisplayArtist} — {b.DisplayAlbum}", h.ViewModel.CurrentArtist);
        Assert.Equal(h.ViewModel.CurrentArtist, h.ViewModel.ViewSubtitle);
        Assert.Equal(b.ArtworkPath, h.ViewModel.CurrentArtworkPath);
        Assert.Equal(b.Path, h.SystemMedia.LastSnapshot?.Track?.Path);
        Assert.Contains(nameof(MainViewModel.CurrentTitle), notifications);
        Assert.Contains(nameof(MainViewModel.CurrentArtist), notifications);
        Assert.Contains(nameof(MainViewModel.CurrentArtworkPath), notifications);

        notifications.Clear();
        h.Audio.RaiseStateChanged(h.Audio.Snapshot with { Position = TimeSpan.FromSeconds(13) });
        Assert.DoesNotContain(nameof(MainViewModel.CurrentTrack), notifications);
        Assert.Equal(b.Title, h.ViewModel.CurrentTitle);
    }

    [Fact]
    public async Task DelayedCoverFromSupersededSelectionCannotOverwriteNewerManualNext()
    {
        await using var h = new MainViewModelHarness();
        var a = FixtureSong(1); var b = FixtureSong(2); var c = FixtureSong(3);
        const string artA = @"C:\fixture\red.png", artB = @"C:\fixture\blue.png", artC = @"C:\fixture\green.png";
        var lateB = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        // A decoder which already started reading B can finish even after cancellation.
        h.Artwork.OnGetOrCreate = (path, _) => path == b.Path ? lateB.Task
            : Task.FromResult<string?>(path == a.Path ? artA : artC);
        try
        {
            await PlayFixture(h, a, b, c);
            var select = h.ViewModel.PlayQueueEntryCommand;
            var rowB = h.ViewModel.Queue.Single(row => row.Track.Path == b.Path);
            await h.WaitUntilAsync(() => select.CanExecute(rowB));
            Assert.Equal(artA, h.ViewModel.CurrentArtworkPath);
            select.Execute(rowB);
            Assert.Equal(rowB.Entry.Id, h.Queue.CurrentEntryId);
            Assert.False(select.CanExecute(rowB)); // the explicit B load is waiting for its cover

            var next = h.ViewModel.NextCommand;
            next.Execute(null);
            await h.WaitUntilAsync(() => next.CanExecute(null) && h.ViewModel.CurrentTrack?.Path == c.Path);
            Assert.Equal(artC, h.ViewModel.CurrentArtworkPath);
            lateB.SetResult(artB);
            await h.WaitUntilAsync(() => select.CanExecute(rowB)); // stale completion has returned
            h.Audio.RaiseStateChanged(h.Audio.Snapshot with { Position = TimeSpan.FromSeconds(12) });
            Assert.Equal(c.Title, h.ViewModel.CurrentTitle);
            Assert.Equal(artC, h.ViewModel.CurrentArtworkPath);
            Assert.Equal(c.Path, h.ViewModel.FindCurrentQueueRow()?.Track.Path);
            Assert.DoesNotContain(h.Audio.LoadedTracks, track => track.Path == b.Path);
        }
        finally { lateB.TrySetResult(artB); }
    }

    [Fact]
    public async Task LoveBecomesAvailableWhenASongStarts()
    {
        await using var h = new MainViewModelHarness();
        Assert.False(h.ViewModel.LoveCommand.CanExecute(null));
        var announced = false;
        h.ViewModel.LoveCommand.CanExecuteChanged += (_, _) => announced |= h.ViewModel.LoveCommand.CanExecute(null);
        await PlayFixture(h, FixtureSong(1));
        Assert.True(announced); // a bound button stays greyed out without this
    }

    [Fact]
    public async Task PlayingRatingAndLoveSurvivePositionTicks()
    {
        await using var h = new MainViewModelHarness();
        var a = FixtureSong(1);
        await PlayFixture(h, a);
        h.ViewModel.SetCurrentRatingCommand.Execute("4");
        await h.WaitUntilAsync(() => h.ViewModel.CurrentRating == 4);
        h.ViewModel.LoveCommand.Execute(null);
        await h.WaitUntilAsync(() => h.ViewModel.CurrentTrack?.IsLoved is true);
        h.Audio.RaiseStateChanged(h.Audio.Snapshot with { Position = TimeSpan.FromSeconds(8) });
        Assert.Equal(4, h.ViewModel.CurrentRating);
        Assert.True(h.ViewModel.CurrentTrack?.IsLoved);
        Assert.Equal(4, h.Queue.Current?.Rating);
        Assert.True(h.Queue.Current?.IsLoved);
    }

    [Fact]
    public async Task RatingUpcomingRowDoesNotChangeDockAndSurvivesItsPreloadedHandoff()
    {
        await using var h = new MainViewModelHarness();
        var a = FixtureSong(1); var b = FixtureSong(2);
        await PlayFixture(h, a, b);
        var incoming = Assert.IsType<Track>(h.Audio.LastQueuedNext);
        Assert.Equal(0, incoming.Rating); // decoded before the edit
        await h.ViewModel.SetTrackRatingAsync(b, 3);
        Assert.Equal(a.Path, h.ViewModel.CurrentTrack?.Path);
        Assert.Equal(0, h.ViewModel.CurrentRating);
        var outgoing = h.Audio.Snapshot.Track!;
        await h.Audio.LoadAsync(incoming, TestContext.Current.CancellationToken);
        h.Audio.RaiseTrackTransitioned(new(outgoing, incoming, false));
        h.Audio.RaiseStateChanged(h.Audio.Snapshot);
        Assert.Equal(b.Path, h.ViewModel.CurrentTrack?.Path);
        Assert.Equal(3, h.ViewModel.CurrentRating);
    }

    [Fact]
    public async Task LoveSaveFinishingAfterNextChangesOnlyTheOriginalTrack()
    {
        await using var h = new MainViewModelHarness();
        var a = FixtureSong(1); var b = FixtureSong(2);
        await PlayFixture(h, a, b);
        var delay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource<(long, bool)>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Repository.OnSetRating = (id, _, loved, ct) =>
        {
            started.TrySetResult((id, loved));
            return delay.Task.WaitAsync(ct);
        };
        try
        {
            h.ViewModel.LoveCommand.Execute(null);
            Assert.Equal((a.Id, true), await started.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
            h.ViewModel.NextCommand.Execute(null);
            await h.WaitUntilAsync(() => h.ViewModel.CurrentTrack?.Path == b.Path);
            delay.SetResult();
            await h.WaitUntilAsync(() => h.ViewModel.LoveCommand.CanExecute(null));
            Assert.False(h.ViewModel.CurrentTrack?.IsLoved);
            Assert.False(h.Queue.Current?.IsLoved);
            Assert.True(h.Queue.Items.Single(entry => entry.Track.Path == a.Path).Track.IsLoved);
        }
        finally { delay.TrySetResult(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DatabaseTagEditAndUndoRemainVisibleAcrossTicksAndPreparedHandoffs(bool editUpcoming)
    {
        // The real editor's database-only path never opens the (synthetic) media path.
        await using var h = new MainViewModelHarness(metadataEditor:
            new Dextromethorphan.Infrastructure.Library.TagLibMetadataEditService(new FakeTrackMetadataReader()));
        var a = FixtureSong(1); var b = FixtureSong(2);
        await PlayFixture(h, a, b);
        h.ViewModel.NavigateCommand.Execute("Now Playing");
        var target = editUpcoming ? b : a;
        var incoming = Assert.IsType<Track>(h.Audio.LastQueuedNext);
        var patch = new MetadataEditPatch { Fields = MetadataEditFields.Title | MetadataEditFields.Artists | MetadataEditFields.Album,
            Title = "Edited title", Artists = ["Edited artist"], Album = "Edited album" };
        await h.ViewModel.ApplyMetadataAsync([target], patch, MetadataWriteMode.DatabaseOnly);
        Assert.Single(h.Audio.LoadedTracks); // editing tags must not reopen audio
        Assert.Same(incoming, h.Audio.LastQueuedNext);
        if (editUpcoming)
        {
            Assert.Equal(a.Title, h.ViewModel.CurrentTitle);
            var previous = h.Audio.Snapshot.Track!;
            await h.Audio.LoadAsync(incoming, TestContext.Current.CancellationToken);
            h.Audio.RaiseTrackTransitioned(new(previous, incoming, true));
        }
        h.Audio.RaiseStateChanged(h.Audio.Snapshot with { Position = TimeSpan.FromSeconds(9) });
        Assert.Equal(target.Path, h.ViewModel.CurrentTrack?.Path);
        Assert.Equal("Edited title", h.ViewModel.CurrentTitle);
        Assert.Equal("Edited title", h.ViewModel.FindCurrentQueueRow()?.Track.Title);
        Assert.Equal("Edited artist — Edited album", h.ViewModel.CurrentArtist);
        Assert.Equal(h.ViewModel.CurrentArtist, h.ViewModel.ViewSubtitle);
        Assert.Equal("Edited title", h.SystemMedia.LastSnapshot?.Track?.Title);

        h.ViewModel.UndoMetadataCommand.Execute(null);
        await h.WaitUntilAsync(() => h.ViewModel.StatusText == "Metadata edit undone");
        h.Audio.RaiseStateChanged(h.Audio.Snapshot with { Position = TimeSpan.FromSeconds(10) });
        Assert.Equal(target.Title, h.ViewModel.CurrentTitle);
        Assert.Equal(target.Title, h.ViewModel.FindCurrentQueueRow()?.Track.Title);
        Assert.Equal(target.Title, h.SystemMedia.LastSnapshot?.Track?.Title);
        Assert.Equal($"{target.DisplayArtist} — {target.DisplayAlbum}", h.ViewModel.ViewSubtitle);
    }
}
