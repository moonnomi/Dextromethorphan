using Dextromethorphan.Core.Models;
using Dextromethorphan.Infrastructure.Storage;

namespace Dextromethorphan.Tests;

public sealed class LibraryPlaylistTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "Dextromethorphan.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task BatchUpsertMaintainsFtsIndexAndFileIndex()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var repository = new SqliteLibraryRepository(new AppPaths(_root));
        await repository.InitializeAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        await repository.UpsertBatchAsync([
            Track("halo.flac", "Halo", "Beyoncé", "Pop", now),
            Track("blue.flac", "Cerulean Dream", "Miles Davis", "Jazz", now),
            Track("take-five.flac", "Take Five", "Dave Brubeck", "Jazz", now)
        ], cancellationToken);

        Assert.Equal("Halo", Assert.Single(await repository.SearchAsync("beyon", cancellationToken: cancellationToken)).Title);
        var blue = Assert.Single(await repository.SearchAsync("ceru dre", cancellationToken: cancellationToken));
        await repository.UpsertAsync(Track("blue.flac", "Azure in Green", "Miles Davis", "Jazz", now) with { Comment = "modal masterpiece" }, cancellationToken);
        Assert.Empty(await repository.SearchAsync("cerulean dream", cancellationToken: cancellationToken));
        Assert.Equal("Azure in Green", Assert.Single(await repository.SearchAsync("modal mast", cancellationToken: cancellationToken)).Title);

        var index = await repository.GetFileIndexAsync(cancellationToken);
        Assert.Equal(3, index.Count);
        Assert.True(index.ContainsKey(Path.Combine(_root, "halo.flac")));
        Assert.True(blue.Id > 0);
    }

    [Fact]
    public async Task ExistingLibraryGetsOneTimeFtsRebuild()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var paths = new AppPaths(_root);
        var repository = new SqliteLibraryRepository(paths);
        await repository.InitializeAsync(cancellationToken);
        await repository.UpsertAsync(Track("legacy.flac", "Legacy Song", "Archive", "Jazz", DateTimeOffset.UtcNow), cancellationToken);
        var direct = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(repository.ConnectionString) { Pooling = false };
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(direct.ToString()))
        {
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = "DROP TRIGGER tracks_ai; DROP TRIGGER tracks_ad; DROP TRIGGER tracks_au; DROP TABLE tracks_fts;";
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await new SqliteLibraryRepository(paths).InitializeAsync(cancellationToken);
        Assert.Equal("Legacy Song", Assert.Single(await repository.SearchAsync("legacy", cancellationToken: cancellationToken)).Title);
    }

    [Fact]
    public async Task LibraryReadsShareRepeatedMetadataStrings()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var library = new SqliteLibraryRepository(new AppPaths(_root));
        await library.InitializeAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        await library.UpsertBatchAsync([
            Track("one.flac", "One", "Shared artist", "Shared genre", now) with { Album = "Shared album", ArtworkPath = "shared-cover.png" },
            Track("two.flac", "Two", "Shared artist", "Shared genre", now) with { Album = "Shared album", ArtworkPath = "shared-cover.png" }
        ], cancellationToken);

        var tracks = await library.GetAllAsync(cancellationToken);

        Assert.Equal(2, tracks.Count);
        Assert.Same(tracks[0].Artist, tracks[1].Artist);
        Assert.Same(tracks[0].Album, tracks[1].Album);
        Assert.Same(tracks[0].Genre, tracks[1].Genre);
        Assert.Same(tracks[0].Codec, tracks[1].Codec);
        Assert.Same(tracks[0].ArtworkPath, tracks[1].ArtworkPath);
    }

    [Fact]
    public async Task PooledMetadataMatchesIndividualReadsForUnicodeAndLongValues()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var library = new SqliteLibraryRepository(new AppPaths(_root));
        await library.InitializeAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var first = Track("one.flac", "One", "宇多田ヒカル 🎼", "", now) with
        {
            Album = new string('音', 600),
            Composer = "José\0Other"
        };
        var second = first with { Path = Path.Combine(_root, "two.flac"), Title = "Two" };
        await library.UpsertBatchAsync([first, second], cancellationToken);

        var tracks = await library.GetAllAsync(cancellationToken);
        Assert.Equal(2, tracks.Count);
        foreach (var track in tracks)
        {
            var direct = await library.GetByPathAsync(track.Path, cancellationToken);
            Assert.NotNull(direct);
            Assert.Equal(first.Artist, track.Artist);
            Assert.Equal(direct.Composer, track.Composer);
            Assert.Equal(first.Composer, track.Composer);
            Assert.Equal(first.Album, track.Album);
            Assert.Empty(track.Genre);
            Assert.Null(track.MediaPath);
        }
        Assert.Same(tracks[0].Artist, tracks[1].Artist);
        Assert.Same(tracks[0].Album, tracks[1].Album);
    }

    [Fact]
    public async Task BulkReadPreservesSqliteAlbumAndTrackOrder()
    {
        var token = TestContext.Current.CancellationToken;
        var library = new SqliteLibraryRepository(new AppPaths(_root));
        await library.InitializeAsync(token);
        var now = DateTimeOffset.UtcNow;
        await library.UpsertBatchAsync([
            Track("later.flac", "Later", "Band", "Rock", now) with { Album = "a", DiscNumber = 2, TrackNumber = 1 },
            Track("lower.flac", "lower", "Band", "Rock", now) with { Album = "A", DiscNumber = 1, TrackNumber = 2 },
            Track("upper.flac", "Upper", "Band", "Rock", now) with { Album = "a", DiscNumber = 1, TrackNumber = 2 },
            Track("first.flac", "First", "Band", "Rock", now) with { Album = "A", DiscNumber = 1, TrackNumber = 1 }
        ], token);

        var tracks = await library.GetAllAsync(token);
        Assert.Equal(["First", "lower", "Upper", "Later"], tracks.Select(track => track.Title));
        Assert.DoesNotContain(tracks, track => track.Id == 0);
    }

    [Fact]
    public async Task ManualAndSmartPlaylistsReturnExpectedTracks()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var library = new SqliteLibraryRepository(new AppPaths(_root));
        await library.InitializeAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        await library.UpsertBatchAsync([
            Track("a.flac", "Alpha", "Quartet", "Jazz", now),
            Track("b.mp3", "Beta", "Band", "Rock", now),
            Track("c.flac", "Charlie", "Trio", "Jazz", now)
        ], cancellationToken);
        var tracks = await library.SearchAsync("", cancellationToken: cancellationToken);
        var alpha = tracks.Single(x => x.Title == "Alpha");
        var beta = tracks.Single(x => x.Title == "Beta");
        var charlie = tracks.Single(x => x.Title == "Charlie");
        await library.SetRatingAsync(alpha.Id, 5, true, cancellationToken);
        await library.SetRatingAsync(charlie.Id, 4, false, cancellationToken);

        var playlists = new SqlitePlaylistRepository(library);
        var manualId = await playlists.CreateManualAsync("Morning", cancellationToken);
        await playlists.ReplaceTracksAsync(manualId, [charlie.Id, beta.Id, alpha.Id], cancellationToken);
        Assert.Equal(["Charlie", "Beta", "Alpha"], (await playlists.GetTracksAsync(manualId, cancellationToken)).Select(x => x.Title));

        var smartId = await playlists.CreateSmartAsync("Highly rated jazz", new SmartPlaylistDefinition
        {
            Root = new SmartRuleGroup
            {
                Match = SmartRuleMatch.All,
                Conditions = [
                    new SmartRuleCondition { Field = SmartField.Genre, Operator = SmartOperator.Equals, Value = "Jazz" },
                    new SmartRuleCondition { Field = SmartField.Rating, Operator = SmartOperator.GreaterOrEqual, Value = "4" }
                ]
            },
            SortBy = SmartField.Title,
            SortDescending = true
        }, cancellationToken);

        Assert.Equal(["Charlie", "Alpha"], (await playlists.GetTracksAsync(smartId, cancellationToken)).Select(x => x.Title));
        var summaries = await playlists.GetSummariesAsync(cancellationToken);
        var manualSummary = summaries.Single(x => x.Playlist.Id == manualId);
        var smartSummary = summaries.Single(x => x.Playlist.Id == smartId);
        Assert.Equal([charlie.Id, beta.Id, alpha.Id], await playlists.GetTrackIdsAsync(manualSummary.Playlist, cancellationToken));
        Assert.Equal([charlie.Id, alpha.Id], await playlists.GetTrackIdsAsync(smartSummary.Playlist, cancellationToken));
        Assert.Equal([(charlie.Id, charlie.Path), (beta.Id, beta.Path), (alpha.Id, alpha.Path)],
            await playlists.GetTrackReferencesAsync(manualSummary.Playlist, cancellationToken));
        Assert.Equal([(charlie.Id, charlie.Path), (alpha.Id, alpha.Path)],
            await playlists.GetTrackReferencesAsync(smartSummary.Playlist, cancellationToken));
        Assert.Equal(3, manualSummary.TrackCount);
        Assert.Equal("Charlie", manualSummary.RepresentativeTrack?.Title);
        Assert.Equal(2, smartSummary.TrackCount);
        Assert.Equal("Charlie", smartSummary.RepresentativeTrack?.Title);
        await Assert.ThrowsAsync<InvalidOperationException>(() => playlists.AddTracksAsync(smartId, [beta.Id], cancellationToken));
        await playlists.UpdateSmartRulesAsync(smartId, new SmartPlaylistDefinition
        {
            Root = new SmartRuleGroup
            {
                Conditions = [new SmartRuleCondition { Field = SmartField.Loved, Operator = SmartOperator.IsTrue }]
            }
        }, cancellationToken);
        Assert.Equal("Alpha", Assert.Single(await playlists.GetTracksAsync(smartId, cancellationToken)).Title);
    }

    [Fact]
    public async Task BatchedPathReadsHandleChunkBoundariesDuplicatesAndMissingFiles()
    {
        var token = TestContext.Current.CancellationToken;
        var repository = new SqliteLibraryRepository(new AppPaths(_root));
        await repository.InitializeAsync(token);
        var track = Track("Été's demo.flac", "Demo", "Band", "Jazz", DateTimeOffset.UtcNow);
        await repository.UpsertAsync(track, token);
        var alias = Path.Combine(_root, ".", "E\u0301te\u0301's demo.flac");
        var inputs = Enumerable.Range(0, 260).Select(i => Path.Combine(_root, $"missing-{i}.flac"))
            .Concat([track.Path, alias, track.Path]).ToArray();

        var result = await repository.GetByPathsAsync(inputs, token);

        Assert.Equal(2, result.Count);
        Assert.Equal("Demo", result[track.Path].Title);
        Assert.Same(result[track.Path], result[alias]);
    }

    [Fact]
    public async Task HighLevelImportCreatesOrderedLibraryPlaylist()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var library = new SqliteLibraryRepository(new AppPaths(_root));
        await library.InitializeAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        await library.UpsertBatchAsync([
            Track("first.flac", "First", "Artist", "Jazz", now),
            Track("second.flac", "Second", "Artist", "Jazz", now)
        ], cancellationToken);
        var tracks = await library.SearchAsync("", cancellationToken: cancellationToken);
        var repository = new SqlitePlaylistRepository(library);
        var sourceId = await repository.CreateManualAsync("Imported order", cancellationToken);
        await repository.ReplaceTracksAsync(sourceId, tracks.OrderByDescending(x => x.Title).Select(x => x.Id).ToArray(), cancellationToken);
        var interchange = new PlaylistInterchangeService();
        var files = new PlaylistFileService(repository, library, interchange);
        var path = Path.Combine(_root, "ordered.m3u8");
        await files.ExportAsync(sourceId, path, PlaylistFormat.M3U8, cancellationToken);

        var importedId = await files.ImportAsync(path, cancellationToken);
        Assert.Equal(["Second", "First"], (await repository.GetTracksAsync(importedId, cancellationToken)).Select(x => x.Title));
        Assert.Equal("ordered", (await repository.GetAsync(importedId, cancellationToken))!.Name);
    }

    [Fact]
    public async Task PlaylistDetailsDuplicateMoveAndBackupPreserveOrder()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var library = new SqliteLibraryRepository(new AppPaths(_root));
        await library.InitializeAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        await library.UpsertBatchAsync([Track("one.flac", "One", "Artist", "Jazz", now), Track("two.flac", "Two", "Artist", "Jazz", now), Track("three.flac", "Three", "Artist", "Jazz", now)], cancellationToken);
        var all = await library.GetAllAsync(cancellationToken);
        var repository = new SqlitePlaylistRepository(library);
        var id = await repository.CreateManualAsync("Ordered", cancellationToken);
        await repository.UpdateDetailsAsync(id, "Morning set", null, cancellationToken);
        await repository.ReplaceTracksAsync(id, all.Select(track => track.Id).ToArray(), cancellationToken);
        await repository.MoveTracksAsync(id, [all[2].Id], 0, cancellationToken);
        Assert.Equal([all[2].Title, all[0].Title, all[1].Title], (await repository.GetTracksAsync(id, cancellationToken)).Select(track => track.Title));
        var duplicate = await repository.DuplicateAsync(id, "Ordered copy", cancellationToken);
        var copy = await repository.GetAsync(duplicate, cancellationToken);
        Assert.Equal("Morning set", copy?.Description);
        Assert.Equal([all[2].Title, all[0].Title, all[1].Title], (await repository.GetTracksAsync(duplicate, cancellationToken)).Select(track => track.Title));
        var backup = new PlaylistBackupService(repository, new AppPaths(_root));
        await backup.BackupAsync(cancellationToken);
        Assert.True(File.Exists(Path.Combine(_root, "backups", "playlists.json")));
    }

    [Theory]
    [InlineData(PlaylistFormat.M3U8, "mix.m3u8")]
    [InlineData(PlaylistFormat.PLS, "mix.pls")]
    [InlineData(PlaylistFormat.XSPF, "mix.xspf")]
    public async Task PlaylistFormatsRoundTripLocations(PlaylistFormat format, string fileName)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var service = new PlaylistInterchangeService();
        var path = Path.Combine(_root, fileName);
        var now = DateTimeOffset.UtcNow;
        var tracks = new[]
        {
            Track("one.flac", "One", "Artist", "Jazz", now),
            Track("two.mp3", "Two", "Artist", "Jazz", now)
        };
        await service.ExportAsync(path, "Road Trip", tracks, format, cancellationToken);
        var imported = await service.ImportAsync(path, cancellationToken);

        Assert.Equal(tracks.Select(x => Path.GetFullPath(x.Path)), imported.Locations.Select(Path.GetFullPath));
        Assert.Equal(format == PlaylistFormat.XSPF ? "Road Trip" : "mix", imported.Name);
    }

    [Fact]
    public async Task NamedBookmarksSupportCreateRenameSeekOrderAndDelete()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var library = new SqliteLibraryRepository(new AppPaths(_root));
        await library.InitializeAsync(cancellationToken);
        await library.UpsertAsync(Track("book.flac", "Long Track", "Narrator", "Spoken", DateTimeOffset.UtcNow), cancellationToken);
        var track = Assert.Single(await library.GetAllAsync(cancellationToken));

        var later = await library.CreateBookmarkAsync(track.Id, "Later", TimeSpan.FromMinutes(8), cancellationToken);
        var earlier = await library.CreateBookmarkAsync(track.Id, "Intro", TimeSpan.FromSeconds(42), cancellationToken);
        Assert.Equal(new[] { "Intro", "Later" }, (await library.GetBookmarksAsync(track.Id, cancellationToken)).Select(item => item.Name));

        await library.RenameBookmarkAsync(earlier.Id, "Opening", cancellationToken);
        Assert.Equal("Opening", (await library.GetBookmarksAsync(track.Id, cancellationToken))[0].Name);

        await library.DeleteBookmarkAsync(later.Id, cancellationToken);
        var remaining = Assert.Single(await library.GetBookmarksAsync(track.Id, cancellationToken));
        Assert.Equal(TimeSpan.FromSeconds(42), remaining.Position);
    }

    private Track Track(string fileName, string title, string artist, string genre, DateTimeOffset modifiedAt) => new()
    {
        Path = Path.Combine(_root, fileName),
        Title = title,
        Artist = artist,
        Album = "Test Album",
        Genre = genre,
        Duration = TimeSpan.FromMinutes(3),
        FileModifiedAt = modifiedAt,
        FileSize = 1024,
        Codec = Path.GetExtension(fileName).TrimStart('.')
    };

    public void Dispose()
    {
        var repository = new SqliteLibraryRepository(new AppPaths(_root));
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection(repository.ConnectionString);
        Microsoft.Data.Sqlite.SqliteConnection.ClearPool(connection);
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
