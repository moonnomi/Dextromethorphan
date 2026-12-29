using System.Reflection;
using Dextromethorphan.Core.Abstractions;
using Dextromethorphan.Core.Library;
using Dextromethorphan.Core.Models;
using Dextromethorphan.Infrastructure.Library;
using Dextromethorphan.Infrastructure.Settings;
using Dextromethorphan.Infrastructure.Storage;
using Microsoft.Data.Sqlite;

namespace Dextromethorphan.Tests;

public sealed class LibraryReadMemoryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("library-read-").FullName;
    private AppPaths Paths => new(Path.Combine(_root, "data"));

    [Fact]
    public async Task FileIndexSharesExactArtworkPathsAndPreservesMissingAndNullEntries()
    {
        var token = TestContext.Current.CancellationToken;
        var repository = new SqliteLibraryRepository(Paths);
        await repository.InitializeAsync(token);
        var cover = Path.Combine(_root, "Álbum", "表紙.png");
        var first = new Track { Path = Path.Combine(_root, "1.flac"), Title = "First", ArtworkPath = cover };
        var second = first with { Path = Path.Combine(_root, "2.flac") };
        var third = first with { Path = Path.Combine(_root, "3.flac"), ArtworkPath = null };
        await repository.UpsertBatchAsync([first, second, third], token);
        await repository.MarkMissingAsync([second.Path], token);

        var index = await repository.GetFileIndexAsync(token);
        Assert.Equal(3, index.Count);
        Assert.Equal(cover, index[first.Path].ArtworkPath);
        Assert.Same(index[first.Path].ArtworkPath, index[second.Path].ArtworkPath);
        Assert.True(index[second.Path].IsMissing);
        Assert.Null(index[third.Path].ArtworkPath);
    }

    [Fact]
    public async Task RejectedArtistRowsDoNotReadOtherColumns()
    {
        var token = TestContext.Current.CancellationToken;
        var repository = new SqliteLibraryRepository(Paths);
        await repository.InitializeAsync(token);
        await using var connection = await repository.OpenAsync(token);
        await using var command = connection.CreateCommand();
        // This projection cannot be hydrated as a Track. An excluded row needs neither
        // its path nor its other metadata, even when only the album artist matched.
        command.CommandText = "SELECT 'Soloist' AS artist, 'Beyoncé' AS album_artist";
        var filters = LibrarySearchQuery.Parse("-artist:beyonce").Clauses.ToArray();
        var result = await SqliteLibraryRepository.ReadManyAsync(command, token, includeLyrics: false, textFilters: filters);
        Assert.Empty(result);
    }

    [Fact]
    public async Task TextFiltersPreserveOrderingAndMetadataForBroadAndMixedSearches()
    {
        var token = TestContext.Current.CancellationToken;
        var repository = new SqliteLibraryRepository(Paths);
        await repository.InitializeAsync(token);
        var track = new Track
        {
            Path = Path.Combine(_root, "Résumé.flac"), Title = "Étude", Artist = "Guest", AlbumArtist = "Beyoncé",
            Genre = "Rock", Album = "Music", Comment = "録音", Codec = "FLAC", Rating = 4, TrackNumber = 2
        };
        await repository.UpsertBatchAsync([
            track,
            track with { Path = Path.Combine(_root, "1.flac"), Artist = "Beyonce", Title = "First", TrackNumber = 1, Comment = "Live" },
            track with { Path = Path.Combine(_root, "2.mp3"), Artist = "Trio", AlbumArtist = "Other", Codec = "MP3", Rating = 1 }
        ], token);
        var all = await repository.GetAllAsync(token);
        foreach (var input in new[]
        {
            "genre:rock", "artist:beyonce -comment:live rating:>=3", "artist:beyonce music -live",
            "album:music title:etude filename:resume comment:録音 codec:flac", "-artist:beyonce",
            $"source:\"{_root}\" -codec:mp3", "title:first -title:etude"
        })
        {
            var query = LibrarySearchQuery.Parse(input);
            var expected = all.Where(query.Matches).ToArray();
            Assert.NotEmpty(expected);
            var actual = await repository.SearchStructuredAsync(query, token);
            Assert.Equal(expected, actual);
        }
    }

    [Fact]
    public async Task WatchedCueDoesNotBuildTheFullScanIndex()
    {
        var token = TestContext.Current.CancellationToken;
        var folder = Directory.CreateDirectory(Path.Combine(_root, "music")).FullName;
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "AudioFormats", "reference.wav"),
            Path.Combine(folder, "whole.wav"));
        var settings = new JsonSettingsService(Paths);
        await settings.InitializeAsync(token);
        var library = new SqliteLibraryRepository(Paths);
        await library.InitializeAsync(token);
        var proxy = DispatchProxy.Create<ILibraryRepository, CountingRepository>();
        var counter = (CountingRepository)proxy;
        counter.Library = library;
        await using var scanner = new LibraryScanner(proxy, new TagLibMetadataReader(), new ArtworkCache(Paths, settings), Paths);
        await scanner.ScanAsync([folder], cancellationToken: token);
        Assert.Equal(1, counter.IndexReads);

        var refreshed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cue = Path.Combine(folder, "album.cue");
        scanner.FilesChanged += (_, e) =>
        {
            if (!e.Changes.Any(c => c.Path.Equals(cue, StringComparison.OrdinalIgnoreCase))) return;
            // Reconciliation still queries the database for the source count after
            // FilesChanged. Wait for that read before disposing the temporary library.
            scanner.SourceStatusesChanged += (_, _) => refreshed.TrySetResult();
        };
        scanner.StartWatching([folder]);
        await File.WriteAllTextAsync(cue, """
            FILE "whole.wav" WAVE
              TRACK 01 AUDIO
                TITLE "Opening"
                INDEX 01 00:00:00
            """, token);
        await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
        Assert.True(Assert.Single(await library.GetAllAsync(token)).IsCueTrack);
        Assert.Equal(1, counter.IndexReads);
    }

    public class CountingRepository : DispatchProxy
    {
        public ILibraryRepository Library { get; set; } = null!;
        public int IndexReads;
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(ILibraryRepository.GetFileIndexAsync)) Interlocked.Increment(ref IndexReads);
            return targetMethod.Invoke(Library, args);
        }
    }

    public void Dispose()
    {
        using var connection = new SqliteConnection(new SqliteLibraryRepository(Paths).ConnectionString);
        SqliteConnection.ClearPool(connection);
        Directory.Delete(_root, recursive: true);
    }
}
