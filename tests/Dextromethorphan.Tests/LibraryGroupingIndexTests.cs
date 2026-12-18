using Dextromethorphan.App.UI;
using Dextromethorphan.App.ViewModels;
using Dextromethorphan.Core.Models;

namespace Dextromethorphan.Tests;

public sealed class LibraryGroupingIndexTests
{
    [Fact]
    public void WatcherUpdateRebuildsOnlyAffectedGroups()
    {
        var index = new LibraryGroupingIndex();
        var first = Track(
            1,
            @"C:\Music\Alpha\one.flac",
            "One",
            "Alpha",
            "First");
        var second = Track(
            2,
            @"C:\Music\Beta\two.flac",
            "Two",
            "Beta",
            "Second");
        var before = index.Reset([first, second]);
        var untouchedAlbum = Assert.Single(
            before.Albums,
            card => card.Title == "Second");
        var untouchedArtist = Assert.Single(
            before.Artists,
            card => card.Title == "Beta");

        var updated = first with
        {
            Title = "One (remastered)",
            Genre = "Ambient"
        };
        var result = index.Apply(
        [
            new LibraryTrackUpdate(
                new LibraryFileChange(
                    LibraryFileChangeKind.AddedOrUpdated,
                    first.Path),
                updated)
        ]);
        var after = index.Snapshot();

        Assert.False(result.FolderTreeChanged);
        Assert.Same(
            untouchedAlbum,
            Assert.Single(after.Albums, card => card.Title == "Second"));
        Assert.Same(
            untouchedArtist,
            Assert.Single(after.Artists, card => card.Title == "Beta"));
        Assert.Contains(
            result.Mutations,
            mutation => mutation.Kind == "Genre"
                        && mutation.Key == "Ambient");
        Assert.DoesNotContain(
            result.Mutations,
            mutation => mutation.Kind == "Album"
                        && mutation.Key.EndsWith(
                            "\0Second",
                            StringComparison.Ordinal));
    }

    [Fact]
    public void MissingAndRelinkedTrackKeepsItsStableSlot()
    {
        var index = new LibraryGroupingIndex();
        var original = Track(
            7,
            @"C:\Music\Old\song.flac",
            "Song",
            "Artist",
            "Album");
        index.Reset([original]);

        var missing = original with { IsMissing = true };
        var missingResult = index.Apply(
        [
            new LibraryTrackUpdate(
                new LibraryFileChange(
                    LibraryFileChangeKind.Missing,
                    original.Path),
                missing)
        ]);

        Assert.Empty(index.Snapshot().Albums);
        Assert.True(missingResult.Tracks[0].IsMissing);
        Assert.True(missingResult.FolderTreeChanged);

        var moved = original with
        {
            Path = @"D:\Recovered\song.flac",
            IsMissing = false
        };
        var relinked = index.Apply(
        [
            new LibraryTrackUpdate(
                new LibraryFileChange(
                    LibraryFileChangeKind.Relinked,
                    moved.Path,
                    original.Path),
                moved)
        ]);

        Assert.Equal(moved.Path, relinked.Tracks[0].Path);
        Assert.True(relinked.FolderTreeChanged);
        Assert.Single(index.Snapshot().Albums);
        Assert.Equal([0], index.Snapshot().Albums[0].TrackIndexes);
    }

    [Fact]
    public void ArtistProjectionKeepsSongsAfterIncrementalRefresh()
    {
        var index = new LibraryGroupingIndex();
        var first = Track(
            11,
            @"C:\Music\Artist\one.flac",
            "One",
            "Artist",
            "First");
        var second = Track(
            12,
            @"C:\Music\Artist\two.flac",
            "Two",
            "Artist",
            "Second");
        index.Reset([first]);

        var update = index.Apply(
        [
            new LibraryTrackUpdate(
                new LibraryFileChange(
                    LibraryFileChangeKind.AddedOrUpdated,
                    second.Path),
                second)
        ]);
        var artist = Assert.Single(index.Snapshot().Artists);
        var tracks = new IndexedReadOnlyList<Track>(
            update.Tracks,
            artist.TrackIndexes);

        Assert.Equal(2, tracks.Count);
        Assert.Equal(["One", "Two"], tracks.Select(track => track.Title));
    }

    [Fact]
    public void FolderMembershipSurvivesBatchUpdatesWithMixedSeparators()
    {
        var index = new LibraryGroupingIndex();
        var first = Track(1, "C:/Music/Album/one.flac", "One", "Artist", "Album");
        var second = Track(2, @"C:\Music\Album\two.flac", "Two", "Artist", "Album");
        var folder = Assert.Single(index.Reset([first, second]).Folders);
        Assert.Equal([0, 1], folder.TrackIndexes);

        var moved = first with { Path = @"C:\Music\Other\one.flac" };
        index.Apply(
        [
            new(new(LibraryFileChangeKind.Relinked, moved.Path, first.Path), moved),
            new(new(LibraryFileChangeKind.AddedOrUpdated, second.Path), second with { Title = "New title" })
        ]);

        var folders = index.Snapshot().Folders;
        Assert.Equal([1], Assert.Single(folders, card => card.Title == "Album").TrackIndexes);
        Assert.Equal([0], Assert.Single(folders, card => card.Title == "Other").TrackIndexes);
        Assert.Equal([0, 1], folder.TrackIndexes);
    }

    [Theory]
    [InlineData("Artists", true, false, true)]
    [InlineData("Albums", true, false, true)]
    [InlineData("Genres", true, false, true)]
    [InlineData("Artists", true, true, false)]
    [InlineData("Songs", true, false, false)]
    [InlineData("Artists", false, false, false)]
    public void CollectionDetailRefreshPolicyPreservesOnlyOpenCollectionViews(
        string view,
        bool isOpen,
        bool resetSelection,
        bool expected)
    {
        var card = new LibraryCardViewModel
        {
            Kind = "Artist",
            Key = "Artist",
            Title = "Artist",
            TrackCount = 1,
            TrackIndexes = [0]
        };

        Assert.Equal(
            expected,
            MainViewModel.ShouldPreserveCollectionDetail(
                view,
                isOpen,
                resetSelection,
                card));
        Assert.False(MainViewModel.ShouldPreserveCollectionDetail(
            view,
            isOpen,
            resetSelection,
            selectedCard: null));
    }

    [Fact]
    public void ResetAndWatcherKeepDistinctKindsStableTiesAndCaseInsensitiveMembership()
    {
        var index = new LibraryGroupingIndex();
        var last = Track(1, @"C:\Music\Shared\z.flac", "Last", "Shared;Guest", "Shared")
            with { AlbumArtist = "Shared", Genre = "SHARED;shared", DiscNumber = 2, TrackNumber = 1 };
        var tie1 = last with
        {
            Id = 2, Path = @"C:\Music\Shared\b.flac", Title = "Tie", Artist = "SHARED",
            Genre = "Shared", DiscNumber = 1, TrackNumber = 3
        };
        var tie2 = tie1 with { Id = 3, Path = @"C:\Music\Shared\a.flac", Album = "sHaReD" };
        var first = tie1 with { Id = 4, Path = @"C:\Music\Shared\c.flac", Title = "First", TrackNumber = 1 };
        var missing = first with { Id = 5, Path = @"C:\Music\Shared\missing.flac", IsMissing = true };
        var initial = index.Reset([last, tie1, tie2, first, missing]);

        var album = Assert.Single(initial.Albums);
        Assert.Equal([3, 1, 2, 0], album.TrackIndexes);
        Assert.Same(first, album.RepresentativeTrack);
        Assert.Equal([2, 1, 3, 0], Assert.Single(initial.Folders).TrackIndexes);
        Assert.Equal(4, Assert.Single(initial.Genres).TrackCount);
        Assert.Equal(4, Assert.Single(initial.Artists, c => c.Key.Equals("shared", StringComparison.OrdinalIgnoreCase)).TrackCount);
        Assert.Equal([0], Assert.Single(initial.Artists, c => c.Key == "Guest").TrackIndexes);

        var promoted = last with { DiscNumber = 1, TrackNumber = 0 };
        index.Apply([new(new(LibraryFileChangeKind.AddedOrUpdated, promoted.Path), promoted)]);
        var after = Assert.Single(index.Snapshot().Albums);
        Assert.Equal([0, 3, 1, 2], after.TrackIndexes);
        Assert.Same(promoted, after.RepresentativeTrack);
    }

    private static Track Track(
        long id,
        string path,
        string title,
        string artist,
        string album) => new()
        {
            Id = id,
            Path = path,
            Title = title,
            Artist = artist,
            AlbumArtist = artist,
            Album = album,
            Genre = "Rock",
            Year = 2026
        };
}
