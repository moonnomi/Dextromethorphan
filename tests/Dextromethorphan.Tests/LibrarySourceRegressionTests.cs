using Dextromethorphan.Core.Models;
using Dextromethorphan.Infrastructure.Storage;
using Microsoft.Data.Sqlite;

namespace Dextromethorphan.Tests;

public sealed partial class PlaybackLifecycleAndCoordinatorTests
{
    [Fact]
    public async Task DisablingLastSourceHidesTracksAndReenablingRestoresSameTrack()
    {
        await using var h = new MainViewModelHarness();
        var source = new LibrarySourceSettings { Path = @"C:\fixture", Enabled = true, WatchEnabled = false };
        h.Settings.Current.LibrarySources.Add(source);
        var row = CreateTrack(37, @"C:\fixture\album\only.flac", "Only", "Band", "Album", 65) with { Rating = 4 };
        h.Repository.AllTracks = [row];
        var vm = h.ViewModel;
        await vm.InitializeAsync();
        Assert.Equal(row.Id, Assert.Single(vm.AllTracks).Id);

        var card = Assert.Single(vm.LibrarySources);
        vm.ToggleLibrarySourceCommand.Execute(card);
        await h.WaitUntilAsync(() => !source.Enabled && vm.ToggleLibrarySourceCommand.CanExecute(card));
        Assert.Empty(vm.AllTracks);
        Assert.Empty(vm.Albums);
        Assert.False(vm.HasLibrary);
        Assert.Equal(row, Assert.Single(h.Repository.AllTracks));

        card = Assert.Single(vm.LibrarySources);
        vm.ToggleLibrarySourceCommand.Execute(card);
        await h.WaitUntilAsync(() => source.Enabled && vm.ToggleLibrarySourceCommand.CanExecute(card));
        Assert.Equal(row, Assert.Single(vm.AllTracks));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task RemovingOverlappingSourcePreservesOtherSourceTrackState(bool removeParent, bool retainedEnabled)
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("dxm-source-ownership-");
        var paths = new AppPaths(Path.Combine(directory.FullName, "state"));
        var repository = new SqliteLibraryRepository(paths);
        try
        {
            await repository.InitializeAsync(token);
            await using var h = new MainViewModelHarness(libraryOverride: repository);
            var parent = Path.Combine(directory.FullName, "music");
            var child = Path.Combine(parent, "live");
            var neighboring = Path.Combine(parent, "live-sessions");
            var exclusions = Path.Combine(child, "private");
            var settings = h.Settings.Current;
            settings.LibrarySources.Add(new LibrarySourceSettings { Path = parent, Enabled = removeParent || retainedEnabled, WatchEnabled = false });
            settings.LibrarySources.Add(new LibrarySourceSettings { Path = child, Enabled = !removeParent || retainedEnabled, WatchEnabled = true });
            settings.ExcludedFolders.Add(exclusions);
            var path = Path.Combine(child, "concert.wav");
            var otherPath = Path.Combine(neighboring, "unrelated.wav");
            await repository.UpsertBatchAsync([
                CreateTrack(0, path, "Concert", "Artist", "Live", 90),
                CreateTrack(0, otherPath, "Other", "Artist", "Other Album", 60)
            ], token);
            var row = Assert.IsType<Track>(await repository.GetByPathAsync(path, token));
            var playlists = new SqlitePlaylistRepository(repository);
            var playlist = await playlists.CreateManualAsync("Shows", token);
            await playlists.AddTracksAsync(playlist, [row.Id], token);
            await repository.SetRatingAsync(row.Id, 5, true, token);
            await repository.RecordPlayAsync(row.Id, token);
            await repository.CreateBookmarkAsync(row.Id, "Solo", TimeSpan.FromSeconds(35), token);

            await h.ViewModel.InitializeAsync();
            var removed = h.ViewModel.LibrarySources.Single(s => s.Root == (removeParent ? parent : child));
            await h.ViewModel.RemoveLibrarySourceAsync(removed);

            var retained = Assert.IsType<Track>(await repository.GetByPathAsync(path, token));
            Assert.Equal(row.Id, retained.Id);
            Assert.Equal((5, true, 1L), (retained.Rating, retained.IsLoved, retained.PlayCount));
            Assert.Equal("Solo", Assert.Single(await repository.GetBookmarksAsync(row.Id, token)).Name);
            Assert.Equal(row.Id, Assert.Single(await playlists.GetTracksAsync(playlist, token)).Id);
            Assert.Contains(exclusions, settings.ExcludedFolders);
            Assert.Equal(!removeParent, await repository.GetByPathAsync(otherPath, token) is not null);
        }
        finally
        {
            using var pool = new SqliteConnection(repository.ConnectionString);
            SqliteConnection.ClearPool(pool);
            directory.Delete(recursive: true);
        }
    }
}
