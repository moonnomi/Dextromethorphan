using System.Security.Cryptography;
using Dextromethorphan.App.ViewModels;
using Dextromethorphan.Core.Library;
using Dextromethorphan.Core.Models;
using Dextromethorphan.Infrastructure.Library;
using Dextromethorphan.Infrastructure.Storage;

namespace Dextromethorphan.Tests;

public sealed class MetadataAndSearchTests
{
    [Fact]
    public void PreparedSearchRetainsAccentsExclusionsAndCopiedClauseValues()
    {
        var track = new Track { Path = "a.flac", Title = "Déjà Vu", AlbumArtist = "Beyoncé", Genre = "Pop" };
        var query = LibrarySearchQuery.Parse("deja artist:beyonce -live");
        var matches = query.CreateMatcher();
        Assert.Equal("deja", query.RepositoryText);
        Assert.True(matches(track));
        Assert.False(matches(track with { Comment = "LIVE" }));
        Assert.True(matches(track with { Title = "DEJA VU", AlbumArtist = "BEYONCE" }));
        var other = query.Clauses[0] with { Value = "Nina" };
        Assert.False(other.Matches(track));
        Assert.True(other.Matches(track with { Artist = "Niña" }));
    }

    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "AudioFormats", name);

    [Fact]
    public async Task MetadataReaderCoversSupportedCorpus()
    {
        var reader = new TagLibMetadataReader();
        var paths = Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory, "Fixtures", "AudioFormats"))
            .Where(path => new[] { ".flac", ".mp3", ".m4a", ".wav", ".aiff", ".ogg", ".opus", ".aac", ".wma", ".dsf", ".dff" }.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
            .Where(path => !Path.GetFileName(path).StartsWith("malformed", StringComparison.OrdinalIgnoreCase) && !Path.GetFileName(path).StartsWith("truncated", StringComparison.OrdinalIgnoreCase));
        var tracks = await Task.WhenAll(paths.Select(path => reader.ReadAsync(path)));
        Assert.NotEmpty(tracks);
        Assert.All(tracks, track => Assert.False(string.IsNullOrWhiteSpace(track.Title)));
        Assert.Contains(tracks, track => track.Path.Contains("unicode", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task DatabaseOnlyEditDoesNotTouchFileAndWriteBackCanUndoExactly()
    {
        var source = Fixture("metadata-heavy.flac");
        var temp = Path.Combine(Path.GetTempPath(), "dextromethorphan-meta-" + Guid.NewGuid().ToString("N") + ".flac");
        File.Copy(source, temp);
        try
        {
            var reader = new TagLibMetadataReader();
            var service = new TagLibMetadataEditService(reader);
            var track = await reader.ReadAsync(temp);
            var originalHash = Hash(temp);
            var patch = new MetadataEditPatch { Fields = MetadataEditFields.Title | MetadataEditFields.Artists, Title = "Edited title", Artists = ["Editor", "Guest"] };
            var databaseOnly = await service.ApplyAsync(track, patch, MetadataWriteMode.DatabaseOnly);
            Assert.Equal(originalHash, Hash(temp));
            Assert.Equal("Edited title", databaseOnly.After.Title);
            Assert.Contains("Guest", databaseOnly.After.Artist);

            var written = await service.ApplyAsync(track, patch, MetadataWriteMode.WriteToFile);
            Assert.NotEqual(originalHash, Hash(temp));
            var reread = await reader.ReadAsync(temp);
            Assert.Equal("Edited title", reread.Title);
            await service.RestoreAsync(written);
            Assert.Equal(originalHash, Hash(temp));
            Assert.Equal(track.Title, (await reader.ReadAsync(temp)).Title);
        }
        finally { try { File.Delete(temp); } catch { } }
    }

    [Fact]
    public void StructuredSearchSupportsFieldsPhrasesExclusionAndDiacritics()
    {
        var tracks = new[]
        {
            new Track { Path = @"C:\Music\Beyoncé\Halo.flac", Title = "Halo", Artist = "Beyoncé", Album = "Live", Year = 2020, Rating = 5, IsLoved = true, Codec = "FLAC" },
            new Track { Path = @"C:\Music\Adele\Hello.mp3", Title = "Hello", Artist = "Adele", Album = "25", Year = 2015, Rating = 4, Codec = "MP3" }
        };
        var query = LibrarySearchQuery.Parse("artist:beyonce year:>=2020 -title:hello");
        Assert.Single(tracks.Where(query.Matches));
        Assert.Equal("Beyoncé", tracks.Single(query.Matches).Artist);
        Assert.Contains("Halo", LibrarySearchQuery.Parse("\"Halo\"").FreeTerms);
    }

    [Fact]
    public void StructuredSearchRetainsCjkRtlPunctuationAndScalesToLargeResults()
    {
        var tracks = Enumerable.Range(0, 20_000).Select(index => new Track
        {
            Id = index + 1,
            Path = $@"C:\Music\{index}\音楽 — שלום!.flac",
            Title = index == 19_999 ? "音楽 — שלום!" : $"Track {index}",
            Artist = "アーティスト; فنان",
            Album = "Collection",
            Codec = "FLAC"
        }).ToArray();
        var query = LibrarySearchQuery.Parse("title:\"音楽 — שלום!\" artist:アーティスト codec:flac");
        var result = tracks.Where(query.Matches).ToArray();
        Assert.Single(result);
        Assert.Equal(20_000, tracks.Length);
    }

    [Theory]
    [InlineData("year:>=2020 -year:>2024 rating:<=5")]
    [InlineData("artist:beyonce year:2020 loved:yes codec:flac")]
    [InlineData("artist:beyonce -rating:>=2 -loved:true")]
    [InlineData("-year:<2020 rating:>0 title:夜")]
    [InlineData("-playlist:Radio artist:beyonce")]
    public async Task StructuredSqlPrefilterPreservesDocumentMatchingAndOrdering(string text)
    {
        var token = TestContext.Current.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), $"dextro-structured-search-{Guid.NewGuid():N}");
        var repository = new SqliteLibraryRepository(new AppPaths(root));
        try
        {
            await repository.InitializeAsync(token);
            await repository.UpsertBatchAsync([
                new Track { Path = Path.Combine(root, "b.flac"), Title = "Hello 夜", Artist = "Beyoncé", Year = 2020, Rating = 5, IsLoved = true, Codec = "FLAC" },
                new Track { Path = Path.Combine(root, "a.flac"), Title = "Bye 夜", Artist = "Beyoncé", Year = 2024, Rating = 1, Codec = "FLAC" },
                new Track { Path = Path.Combine(root, "c.mp3"), Title = "Night", Artist = "Nina", Year = 2025, Rating = 3, Codec = "MP3" },
                new Track { Path = Path.Combine(root, "d.mp3"), Title = "Early", Artist = "Beyoncé", Year = 2019, Rating = 2, Codec = "MP3" }
            ], token);
            var query = LibrarySearchQuery.Parse(text);
            var expected = (await repository.GetAllAsync(token)).Where(query.Matches).Select(track => track.Id).ToArray();
            Assert.NotEmpty(expected);
            Assert.Equal(expected, (await repository.SearchStructuredAsync(query, token)).Select(track => track.Id));
        }
        finally
        {
            using var connection = new Microsoft.Data.Sqlite.SqliteConnection(repository.ConnectionString);
            Microsoft.Data.Sqlite.SqliteConnection.ClearPool(connection);
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ExclusionsAndCompilationFiltersReturnTheExpectedRecordings()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("dextro-search-").FullName;
        var repository = new SqliteLibraryRepository(new AppPaths(root));
        try
        {
            await repository.InitializeAsync(token);
            // Neutral paths ensure -flac actually checks the codec, not a filename extension.
            Track[] tracks =
            [
                new() { Path = Path.Combine(root, "a.audio"), Title = "Studio cut", Artist = "Muse", Codec = "FLAC" },
                new() { Path = Path.Combine(root, "b.audio"), Title = "Live cut", Artist = "Muse", Codec = "MP3", IsCompilation = true },
                new() { Path = Path.Combine(root, "c.audio"), Title = "Anthology", AlbumArtist = "Various Artists", Codec = "AAC" },
                new() { Path = Path.Combine(root, "d.audio"), Title = "Live session", Codec = "MP3" }
            ];
            await repository.UpsertBatchAsync(tracks, token);

            (string Query, string[] Titles)[] cases =
            [
                ("-live", ["Anthology", "Studio cut"]),
                ("-\"live cut\"", ["Anthology", "Live session", "Studio cut"]),
                ("artist:muse -live", ["Studio cut"]),
                ("-flac", ["Anthology", "Live cut", "Live session"]),
                ("compilation:yes", ["Anthology", "Live cut"]),
                ("compilation:1", ["Anthology", "Live cut"]),
                ("compilation:false", ["Live session", "Studio cut"]),
                ("compilation:0", ["Live session", "Studio cut"]),
                ("compilation:no", ["Live session", "Studio cut"]),
                ("-compilation:false", ["Anthology", "Live cut"]),
                ("-compilation:true", ["Live session", "Studio cut"])
            ];
            foreach (var (text, expected) in cases)
            {
                var query = LibrarySearchQuery.Parse(text);
                Assert.Equal(expected, tracks.Where(query.Matches).Select(t => t.Title).Order(StringComparer.Ordinal));
                var actual = await repository.SearchStructuredAsync(query, token);
                Assert.Equal(expected, actual.Select(t => t.Title).Order(StringComparer.Ordinal));
            }
        }
        finally
        {
            using var pool = new Microsoft.Data.Sqlite.SqliteConnection(repository.ConnectionString);
            Microsoft.Data.Sqlite.SqliteConnection.ClearPool(pool);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void MultiValueSeparatorsAreConfigurableWithoutSplittingNames()
    {
        var index = new LibraryGroupingIndex();
        index.ConfigureSeparators("|");
        var track = new Track { Path = @"C:\Music\song.flac", Title = "Song", Artist = "AC/DC|The Beatles", AlbumArtist = "AC/DC", Album = "Album", Genre = "Rock|Pop" };
        var snapshot = index.Reset([track]);
        Assert.Contains(snapshot.Artists, card => card.Title == "AC/DC");
        Assert.Contains(snapshot.Artists, card => card.Title == "The Beatles");
        Assert.DoesNotContain(snapshot.Artists, card => card.Title == "AC");
    }

    [Fact]
    public void SmartPlaylistEvaluatorSupportsNestedGroupsAndRecentDates()
    {
        var now = DateTimeOffset.UtcNow;
        var track = new Track
        {
            Path = @"C:\Music\track.flac",
            Title = "Night Drive",
            Artist = "Various Artists",
            Album = "Roads",
            Genre = "Electronic",
            Year = 2024,
            Rating = 5,
            IsLoved = true,
            LastPlayedAt = now.AddDays(-2),
            AddedAt = now.AddDays(-10),
            Duration = TimeSpan.FromMinutes(4),
            Codec = "FLAC"
        };
        var definition = new SmartPlaylistDefinition
        {
            Root = new SmartRuleGroup
            {
                Match = SmartRuleMatch.All,
                Conditions = [new SmartRuleCondition { Field = SmartField.Loved, Operator = SmartOperator.IsTrue }],
                Groups = [new SmartRuleGroup
                {
                    Match = SmartRuleMatch.Any,
                    Conditions =
                    [
                        new SmartRuleCondition { Field = SmartField.Genre, Operator = SmartOperator.Equals, Value = "Jazz" },
                        new SmartRuleCondition { Field = SmartField.LastPlayed, Operator = SmartOperator.InLastDays, Value = "7" }
                    ]
                }]
            }
        };
        Assert.True(SmartPlaylistEvaluator.Matches(track, definition, now));
        Assert.False(SmartPlaylistEvaluator.Matches(track with { IsLoved = false }, definition, now));
    }

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
}
