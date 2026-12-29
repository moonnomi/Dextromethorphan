using Dextromethorphan.App.ViewModels;
using Dextromethorphan.Core.Models;

namespace Dextromethorphan.Tests;

public sealed class ArtworkResolutionPlannerTests
{
    [Fact]
    public void LargeGalleryResolvesVisibleRowsBeforeTheTwoRowBuffer()
    {
        var rows = Enumerable.Range(0, 1_000)
            .Select(i => new GalleryRowViewModel(i * 2, [Card($"{i}-a"), Card($"{i}-b")]))
            .ToArray();

        var planned = ArtworkResolutionPlanner.GalleryWindow(rows, firstRow: 500, visibleRows: 3);

        Assert.Equal(14, planned.Count);
        Assert.Equal(rows[500..503].SelectMany(row => row.Cards), planned.Take(6));
        Assert.Equal(rows[498..505].SelectMany(row => row.Cards).OrderBy(x => x.Key),
            planned.OrderBy(x => x.Key));
    }

    [Fact]
    public void GalleryWindowHandlesShrinkingResultsAndPartialRows()
    {
        GalleryRowViewModel[] rows =
        [
            new(0, [Card("a"), Card("b")]),
            new(2, [Card("c"), Card("d")]),
            new(4, [Card("e")])
        ];
        var planned = ArtworkResolutionPlanner.GalleryWindow(rows, firstRow: 999, visibleRows: 4);
        Assert.Equal(["e", "c", "d", "a", "b"], planned.Select(card => card.Key));
        Assert.Empty(ArtworkResolutionPlanner.GalleryWindow([], 999, 4));
    }

    [Fact]
    public void CollectionMissExpiresAndIsInvalidatedByAChangedMediaFileOrNewArtwork()
    {
        var state = new ArtworkResolutionState();
        var track = new Track { Path = "track-1.cue", MediaPath = "source.flac", Title = "Intro" };
        var misses = state.Misses;
        misses.Remember(track, 100);
        Assert.True(misses.Contains(track with { Path = "track-2.cue" }, 101));
        Assert.False(misses.Contains(track with { FileModifiedAt = DateTimeOffset.UnixEpoch }, 101));
        Assert.False(misses.Contains(track, 100 + ArtworkMissCache.LifetimeMilliseconds));

        state.InvalidateMisses();
        misses.Remember(track, 200); // A late result from the generation before the watcher notification.
        Assert.False(state.Misses.Contains(track, 201));
        state.Misses.Remember(track, 202);
        state.Clear();
        Assert.False(state.Misses.Contains(track, 203));
    }

    [Fact]
    public void CollectionMissesAreBoundedAndNeverBecomePlaybackPaths()
    {
        var state = new ArtworkResolutionState();
        var track = new Track { Path = "first.flac", Title = "First" };
        state.Misses.Remember(track, 0);
        for (var i = 0; i < ArtworkMissCache.Capacity; i++)
            state.Misses.Remember(track with { Path = $"{i}.flac" }, 0);

        Assert.False(state.Misses.Contains(track, 1));
        Assert.True(state.Misses.Contains(track with { Path = "0.flac" }, 1));
        Assert.False(state.TryGetKnownPath("0.flac", out _));
        Assert.Equal(0, state.Count);
    }

    [Fact]
    public void PresentationUsesKnownArtworkUntilResolutionValidatesIt()
    {
        var state = new ArtworkResolutionState();
        var missingCover = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"{Guid.NewGuid():N}.png");
        state.Remember("track.flac", missingCover);
        Assert.True(state.TryGetKnownPath("track.flac", out var known));
        Assert.Equal(missingCover, known);
        Assert.False(state.TryGet("track.flac", out _));
        Assert.False(state.TryGetKnownPath("track.flac", out _));
    }

    [Theory]
    [InlineData("Albums")]
    [InlineData("Artists")]
    [InlineData("Genres")]
    public void GalleryViewsResolveOnlyExposedGalleryCards(string view)
    {
        var gallery = new[] { Card("gallery-1"), Card("gallery-2") };
        var sidebar = new[] { Card("sidebar") };

        var planned = ArtworkResolutionPlanner.ForActiveView(view, false, null, gallery, sidebar);

        Assert.Same(gallery, planned);
        Assert.DoesNotContain(sidebar[0], planned);
    }

    [Theory]
    [InlineData("Folders")]
    [InlineData("Playlists")]
    public void SidebarViewsResolveOnlyTheActiveSidebar(string view)
    {
        var gallery = new[] { Card("gallery") };
        var sidebar = new[] { Card("sidebar-1"), Card("sidebar-2") };

        var planned = ArtworkResolutionPlanner.ForActiveView(view, false, null, gallery, sidebar);

        Assert.Same(sidebar, planned);
        Assert.DoesNotContain(gallery[0], planned);
    }

    [Fact]
    public void CollectionDetailResolvesOnlyTheSelectedCard()
    {
        var selected = Card("selected");
        var planned = ArtworkResolutionPlanner.ForActiveView(
            "Albums",
            true,
            selected,
            [Card("gallery")],
            [Card("sidebar")]);

        Assert.Single(planned);
        Assert.Same(selected, planned[0]);
    }

    [Theory]
    [InlineData("Songs")]
    [InlineData("Favorites")]
    [InlineData("Now Playing")]
    public void TrackAndPlaybackViewsDoNotStartCollectionArtworkResolution(string view)
    {
        var planned = ArtworkResolutionPlanner.ForActiveView(
            view,
            false,
            Card("selected"),
            [Card("gallery")],
            [Card("sidebar")]);

        Assert.Empty(planned);
    }

    [Fact]
    public void ArtworkReconciliationChecksEachCoverOnceAndSkipsHealthyMedia()
    {
        var healthy = new Track { Path = "healthy.wav", Title = "Healthy", ArtworkPath = "cover.png" };
        var another = healthy with { Path = "another.wav" };
        var stale = new Track { Path = "stale.cue-track", MediaPath = "source.wav", Title = "Stale", ArtworkPath = "gone.png" };
        var missing = stale with { Path = "absent.wav", MediaPath = null };
        var probes = new List<string>();
        var result = MainViewModel.FindMissingArtworkReferences(
            [healthy, another, stale, missing, healthy with { IsMissing = true }, healthy with { ArtworkPath = null }],
            path =>
            {
                probes.Add(path);
                return path is "cover.png" or "source.wav";
            },
            TestContext.Current.CancellationToken);

        Assert.Same(stale, Assert.Single(result));
        Assert.Equal(["cover.png", "gone.png", "source.wav", "absent.wav"], probes);
    }

    private static LibraryCardViewModel Card(string key) => new()
    {
        Kind = "Album",
        Key = key,
        Title = key,
        TrackCount = 1,
        RepresentativeTrack = new Track { Path = $"{key}.flac", Title = key }
    };
}

public sealed partial class PlaybackLifecycleAndCoordinatorTests
{
    [Fact]
    public async Task FastScrollingKeepsTheGalleryExtentAndSkipsSupersededArtworkRequests()
    {
        await using var harness = new MainViewModelHarness();
        var vm = harness.ViewModel;
        harness.Repository.AllTracks = Enumerable.Range(1, 200)
            .Select(i => CreateTrack(i, $@"C:\fixture\{i}.flac", $"Track {i}", "Artist", $"Album {i}", 120))
            .ToArray();
        vm.SetGalleryColumnCount(2);
        await vm.InitializeAsync();
        var token = TestContext.Current.CancellationToken;
        await vm.WaitForBackgroundWorkAsync(token);
        Assert.Equal(100, vm.GalleryRows.Count);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probes = new System.Collections.Concurrent.ConcurrentBag<string>();
        harness.Artwork.OnGetOrCreate = async (path, ct) =>
        {
            probes.Add(path);
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return null;
        };
        try
        {
            vm.SetGalleryArtworkViewport(20, 2);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            vm.SetGalleryArtworkViewport(40, 2);
            vm.SetGalleryArtworkViewport(60, 2);
        }
        finally { release.TrySetResult(); }
        await vm.WaitForBackgroundWorkAsync(token);

        Assert.All(vm.GalleryRows[60].Cards, card => Assert.Contains(card.RepresentativeTrack!.Path, probes));
        Assert.All(vm.GalleryRows[40].Cards, card => Assert.DoesNotContain(card.RepresentativeTrack!.Path, probes));
        Assert.Equal(200, vm.GalleryGroups.Count);
    }
}
