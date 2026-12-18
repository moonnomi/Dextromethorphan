using Dextromethorphan.App.ViewModels;
using Dextromethorphan.Core.Models;

namespace Dextromethorphan.Tests;

public sealed class ArtworkResolutionPlannerTests
{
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
