using System.Text;
using Dextromethorphan.Core.Models;
using Dextromethorphan.Infrastructure.Library;
using Dextromethorphan.Infrastructure.Storage;
using Microsoft.Data.Sqlite;

namespace Dextromethorphan.Tests;

public sealed class CanonicalPathTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "Dextromethorphan.Tests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public void CanonicalPathNormalizesUnicodeSeparatorsAndCase()
    {
        var decomposed = "Cafe\u0301";
        var composed = decomposed.Normalize(NormalizationForm.FormC);
        var left = Path.Combine(_root, decomposed, ".", "song.flac");
        var right = Path.Combine(
            _root.ToUpperInvariant(),
            composed,
            "song.flac");

        Assert.True(CanonicalPath.Equals(left, right));
        Assert.True(
            CanonicalPath.Normalize(left).IsNormalized(
                NormalizationForm.FormC));
    }

    [Fact]
    public async Task ScannerPreservesRealUnicodeSpellingsAndDoesNotMergeTwoPhysicalSongs()
    {
        var ct = TestContext.Current.CancellationToken;
        var music = Directory.CreateDirectory(Path.Combine(_root, "Music")).FullName;
        var physical = Path.Combine(music, "Cafe\u0301.wav");
        var composed = physical.Normalize(NormalizationForm.FormC);
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "AudioFormats", "reference.wav");
        File.Copy(fixture, physical);
        Assert.False(File.Exists(composed)); // These are distinct names on the target Windows filesystem.
        var paths = new AppPaths(Path.Combine(_root, "State"));
        var settings = new Dextromethorphan.Infrastructure.Settings.JsonSettingsService(paths);
        await settings.InitializeAsync(ct);
        var repo = new SqliteLibraryRepository(paths);
        await repo.InitializeAsync(ct);
        await using var scanner = new LibraryScanner(repo, new TagLibMetadataReader(), new ArtworkCache(paths, settings), paths);
        await scanner.ScanAsync([music], cancellationToken: ct);
        var original = Assert.Single(await repo.GetAllAsync(ct));
        Assert.Equal(physical, original.Path);
        Assert.True(File.Exists(original.EffectiveMediaPath));
        await repo.SetRatingAsync(original.Id, 4, true, ct);

        File.Copy(fixture, composed);
        await scanner.ScanAsync([music], cancellationToken: ct);
        var byPath = await repo.GetByPathsAsync([physical, composed], ct);
        Assert.Equal(2, byPath.Count);
        Assert.NotEqual(byPath[physical].Id, byPath[composed].Id);
        Assert.Equal(original.Id, byPath[physical].Id);
        Assert.Equal(4, byPath[physical].Rating);
        Assert.NotEqual(4, byPath[composed].Rating);

        File.Delete(physical);
        await repo.MarkMissingAsync([physical], ct);
        // Exact persisted rows take priority over a legacy alias, including offline rows.
        Assert.True((await repo.GetByPathAsync(physical, ct))!.IsMissing);
        Assert.False((await repo.GetByPathAsync(composed, ct))!.IsMissing);
    }

    [Fact]
    public async Task RepositoryCollapsesCaseInsensitivePathDuplicates()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var repository = new SqliteLibraryRepository(
            new AppPaths(_root));
        await repository.InitializeAsync(cancellationToken);
        var path = Path.Combine(_root, "Music", "Song.flac");

        await repository.UpsertAsync(
            Track(path, "First"),
            cancellationToken);
        await repository.UpsertAsync(
            Track(path.ToUpperInvariant(), "Updated"),
            cancellationToken);

        var persisted = Assert.Single(
            await repository.GetAllAsync(cancellationToken));
        Assert.Equal("Updated", persisted.Title);
    }

    [Fact]
    public void CanonicalPathAcceptsLongWindowsPaths()
    {
        var path = Enumerable.Range(0, 32)
            .Aggregate(
                _root,
                (current, index) => Path.Combine(
                    current,
                    $"directory-{index:D2}"));
        path = Path.Combine(path, "song.flac");

        var normalized = CanonicalPath.Normalize(path);

        Assert.True(normalized.Length > 260);
        Assert.EndsWith(
            "song.flac",
            normalized,
            StringComparison.OrdinalIgnoreCase);
    }

    private static Track Track(string path, string title) => new()
    {
        Path = path,
        Title = title,
        FileModifiedAt = DateTimeOffset.UtcNow,
        FileSize = 1
    };

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
