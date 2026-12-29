using Dextromethorphan.Core.Abstractions;
using Dextromethorphan.Core.Models;
using Dextromethorphan.Infrastructure.Library;
using Dextromethorphan.Infrastructure.Settings;
using Dextromethorphan.Infrastructure.Storage;

namespace Dextromethorphan.Tests;

public sealed class PersistenceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "Dextromethorphan.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task TuningSavesPreserveTheValidatedQueueAndRoundTripOverrides()
    {
        var token = TestContext.Current.CancellationToken;
        var paths = new AppPaths(_root);
        var service = new JsonSettingsService(paths);
        await service.InitializeAsync(token);
        const string song = @"C:\Music\track.flac";
        await service.UpdateAsync(x =>
        {
            x.PlaybackSession.QueuePaths = [song, song];
            x.PlaybackSession.ShuffleUpcomingPaths = [song];
            x.PlaybackSession.ShuffleUpcomingIndices = [1];
        }, token);
        var queue = service.Current.PlaybackSession.QueuePaths;
        var order = service.Current.PlaybackSession.ShuffleUpcomingPaths;
        var changes = 0;
        service.Changed += (_, _) => changes++;
        await service.UpdateTuningAsync(new(new(1.001, 12, false)), token);
        Assert.Equal((1d, 6d, false), (service.Current.PlaybackSpeed, service.Current.PitchSemitones, service.Current.PreservePitch));
        await service.UpdateTuningAsync(new(new(1.25, 0, true), song, new(9, -2.001, false)), token);
        Assert.Same(queue, service.Current.PlaybackSession.QueuePaths);
        Assert.Same(order, service.Current.PlaybackSession.ShuffleUpcomingPaths);
        Assert.Equal(2, changes);

        var restored = new JsonSettingsService(paths);
        await restored.InitializeAsync(token);
        Assert.Equal(queue, restored.Current.PlaybackSession.QueuePaths);
        Assert.Equal(order, restored.Current.PlaybackSession.ShuffleUpcomingPaths);
        Assert.Equal(1, Assert.Single(restored.Current.PlaybackSession.ShuffleUpcomingIndices!));
        var own = restored.Current.TrackPlaybackOverrides[song];
        Assert.Equal((4d, -2d, false), (own.Speed, own.PitchSemitones, own.PreservePitch));
        await restored.UpdateTuningAsync(new(null, song.ToUpperInvariant()), token);
        Assert.Empty(restored.Current.TrackPlaybackOverrides);
        Assert.Equal(1.25, restored.Current.PlaybackSpeed);
    }

    [Fact]
    public async Task SettingsRoundTripAndNormalizeValues()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var paths = new AppPaths(_root);
        var service = new JsonSettingsService(paths);
        await service.InitializeAsync(cancellationToken);
        await service.UpdateAsync(x =>
        {
            x.AccentColor = "#123456"; x.Volume = 4; x.AlbumTileSize = 10; x.ArtworkCacheMegabytes = 1;
            x.PlaybackSession.QueuePaths = [@"C:\music\one.flac", @"C:\music\one.flac", @"C:\music\two.flac"];
            x.PlaybackSession.CurrentIndex = 2;
            x.PlaybackSession.PositionSeconds = 42.5;
            x.PlaybackSession.Shuffle = true;
            x.PlaybackSession.RepeatMode = RepeatMode.All;
            x.PlaybackSession.LastView = "Songs";
            x.PlaybackSession.ShuffleUpcomingPaths = [@"C:\music\two.flac", @"C:\music\one.flac"];
            x.PlaybackSession.QueueHistoryPaths = [@"C:\music\one.flac"];
            x.StopAfterQueue = true;
            x.TrackPlaybackOverrides[@"C:\music\two.flac"] = new TrackPlaybackOverrideSettings
            {
                Speed = 1.25,
                PitchSemitones = -2,
                PreservePitch = false
            };
        }, cancellationToken);

        var reloaded = new JsonSettingsService(paths);
        await reloaded.InitializeAsync(cancellationToken);
        Assert.Equal("#123456", reloaded.Current.AccentColor);
        Assert.Equal(1, reloaded.Current.Volume);
        Assert.Equal(80, reloaded.Current.AlbumTileSize);
        Assert.Equal(64, reloaded.Current.ArtworkCacheMegabytes);
        Assert.Equal(3, reloaded.Current.PlaybackSession.QueuePaths.Count);
        Assert.Equal(2, reloaded.Current.PlaybackSession.CurrentIndex);
        Assert.Equal(42.5, reloaded.Current.PlaybackSession.PositionSeconds);
        Assert.True(reloaded.Current.PlaybackSession.Shuffle);
        Assert.Equal(RepeatMode.All, reloaded.Current.PlaybackSession.RepeatMode);
        Assert.Equal("Songs", reloaded.Current.PlaybackSession.LastView);
        Assert.Equal(2, reloaded.Current.PlaybackSession.ShuffleUpcomingPaths!.Count);
        Assert.Single(reloaded.Current.PlaybackSession.QueueHistoryPaths);
        Assert.True(reloaded.Current.StopAfterQueue);
        var trackOverride = Assert.Single(reloaded.Current.TrackPlaybackOverrides).Value;
        Assert.Equal(1.25, trackOverride.Speed);
        Assert.Equal(-2, trackOverride.PitchSemitones);
        Assert.False(trackOverride.PreservePitch);
    }

    [Fact]
    public async Task SettingsRecoverInterruptedAtomicSaveAndLastGoodBackup()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var paths = new AppPaths(_root);
        paths.EnsureCreated();
        await File.WriteAllTextAsync(
            paths.SettingsFile + ".tmp",
            """{"SchemaVersion":3,"Volume":0.35,"Theme":"Dark"}""",
            cancellationToken);

        var interrupted = new JsonSettingsService(paths);
        await interrupted.InitializeAsync(cancellationToken);
        Assert.Equal(0.35, interrupted.Current.Volume);
        Assert.False(File.Exists(paths.SettingsFile + ".tmp"));

        await interrupted.UpdateAsync(
            settings => settings.Volume = 0.72,
            cancellationToken);
        Assert.True(File.Exists(paths.SettingsFile + ".bak"));
        await File.WriteAllTextAsync(
            paths.SettingsFile,
            "{ broken json",
            cancellationToken);

        var restored = new JsonSettingsService(paths);
        await restored.InitializeAsync(cancellationToken);

        Assert.Equal(0.35, restored.Current.Volume);
        Assert.NotEmpty(Directory.GetFiles(_root, "settings.json.invalid-*"));
    }

    [Fact]
    public void SettingsValidationRetainsOfflineSourcesAndNormalizesEveryRiskyField()
    {
        var offline = Path.Combine(_root, "offline-library");
        var settings = new AppSettings
        {
            Theme = "unsupported",
            AccentColor = "transparent",
            FontFamily = "\0",
            FontSize = double.NaN,
            Volume = double.PositiveInfinity,
            ReplayGainPreampDb = 999,
            PlaybackSpeed = double.NegativeInfinity,
            LibraryFolders = [offline, offline, "relative"],
            ExcludedFolders = [Path.Combine(offline, "excluded")],
            ActiveOutputDeviceId = "missing-device",
            OutputProfiles =
            [
                new()
                {
                    DeviceId = "endpoint",
                    Name = "",
                    Mode = (WasapiMode)99,
                    DsdMode = (DsdMode)99,
                    FallbackPolicy = (OutputFallbackPolicy)99,
                    BufferMilliseconds = -5,
                    PreferredSampleRate = 999_999,
                    PreferredBitDepth = 2,
                    CrossfadeSeconds = 99
                }
            ],
            PlaybackSession = new()
            {
                QueuePaths = [Path.Combine(offline, "missing.flac")],
                CurrentIndex = 900,
                PositionSeconds = double.NaN,
                LastView = "UnsupportedView"
            }
        };

        JsonSettingsService.Normalize(settings);

        Assert.Equal("Dark", settings.Theme);
        Assert.Equal("#8290FF", settings.AccentColor);
        Assert.Equal("Segoe UI Variable Text", settings.FontFamily);
        Assert.Equal(14, settings.FontSize);
        Assert.Equal(0.82, settings.Volume);
        Assert.Equal(20, settings.ReplayGainPreampDb);
        Assert.Equal(1, settings.PlaybackSpeed);
        Assert.Equal([Path.GetFullPath(offline)], settings.LibraryFolders);
        var source = Assert.Single(settings.LibrarySources);
        Assert.Equal(Path.GetFullPath(offline), source.Path);
        Assert.True(source.Enabled);
        Assert.True(source.WatchEnabled);
        Assert.Equal(
            [Path.GetFullPath(Path.Combine(offline, "excluded"))],
            settings.ExcludedFolders);
        var profile = Assert.Single(settings.OutputProfiles);
        Assert.Equal(WasapiMode.Shared, profile.Mode);
        Assert.Equal(DsdMode.Disabled, profile.DsdMode);
        Assert.Equal(OutputFallbackPolicy.SharedMode, profile.FallbackPolicy);
        Assert.Equal(2, profile.BufferMilliseconds);
        Assert.Equal(768_000, profile.PreferredSampleRate);
        Assert.Equal(8, profile.PreferredBitDepth);
        Assert.Equal(10, profile.CrossfadeSeconds);
        Assert.Equal("endpoint", settings.ActiveOutputDeviceId);
        Assert.Equal(0, settings.PlaybackSession.CurrentIndex);
        Assert.Equal(0, settings.PlaybackSession.PositionSeconds);
        Assert.Equal("Albums", settings.PlaybackSession.LastView);
    }

    [Fact]
    public void DisabledSourceSurvivesNormalizationWithoutReturningToLegacyFolderList()
    {
        var root = Path.Combine(_root, "disabled");
        var settings = new AppSettings
        {
            LibrarySources = [new() { Path = root, Enabled = false, WatchEnabled = false }]
        };

        JsonSettingsService.Normalize(settings);

        Assert.Empty(settings.LibraryFolders);
        var source = Assert.Single(settings.LibrarySources);
        Assert.False(source.Enabled);
        Assert.False(source.WatchEnabled);
    }

    [Fact]
    public void NestedSourcesWithIdenticalBehaviorAreCollapsed()
    {
        var root = Path.Combine(_root, "music");
        var nested = Path.Combine(root, "soundtracks");
        var settings = new AppSettings
        {
            LibrarySources =
            [
                new() { Path = nested, Enabled = true, WatchEnabled = true },
                new() { Path = root, Enabled = true, WatchEnabled = true }
            ]
        };

        JsonSettingsService.Normalize(settings);

        var source = Assert.Single(settings.LibrarySources);
        Assert.Equal(Path.GetFullPath(root), source.Path);
        Assert.Equal([Path.GetFullPath(root)], settings.LibraryFolders);
    }

    [Fact]
    public void NestedSourceWithDifferentWatcherBehaviorIsRetained()
    {
        var root = Path.Combine(_root, "music");
        var nested = Path.Combine(root, "soundtracks");
        var settings = new AppSettings
        {
            LibrarySources =
            [
                new() { Path = root, Enabled = true, WatchEnabled = false },
                new() { Path = nested, Enabled = true, WatchEnabled = true }
            ]
        };

        JsonSettingsService.Normalize(settings);

        Assert.Equal(2, settings.LibrarySources.Count);
    }

    [Theory]
    [InlineData("Albums", "Albums")]
    [InlineData("Artists", "Artists")]
    [InlineData("Genres", "Genres")]
    [InlineData("Songs", "Songs")]
    [InlineData("Folders", "Folders")]
    [InlineData("Playlists", "Playlists")]
    [InlineData("Favorites", "Favorites")]
    [InlineData("Missing", "Missing")]
    [InlineData("Recently Added", "Recently Added")]
    [InlineData("Recently Played", "Recently Played")]
    [InlineData("Most Played", "Most Played")]
    [InlineData("Never Played", "Never Played")]
    [InlineData("History", "History")]
    [InlineData("Now Playing", "Now Playing")]
    [InlineData("  recently added  ", "Recently Added")]
    [InlineData("UnsupportedView", "Albums")]
    [InlineData("", "Albums")]
    public void NormalizePreservesAllSupportedLastViews(string input, string expected)
    {
        var settings = new AppSettings
        {
            PlaybackSession = new() { LastView = input }
        };

        JsonSettingsService.Normalize(settings);

        Assert.Equal(expected, settings.PlaybackSession.LastView);
    }

    [Fact]
    public void LibrarySourcesAndFoldersCanonicalizeTrailingSlashesWithoutDuplication()
    {
        var folder = Path.GetFullPath(Path.Combine(_root, "music"));
        var second = Path.GetFullPath(Path.Combine(_root, "lossless"));
        var settings = new AppSettings
        {
            LibrarySources =
            [
                new() { Path = folder + Path.DirectorySeparatorChar, Enabled = true, WatchEnabled = false },
                new() { Path = second, Enabled = true, WatchEnabled = true },
                new() { Path = "relative-source", Enabled = true, WatchEnabled = true }
            ],
            LibraryFolders =
            [
                folder,
                folder + Path.AltDirectorySeparatorChar,
                second + Path.DirectorySeparatorChar
            ]
        };

        JsonSettingsService.Normalize(settings);

        Assert.Equal(2, settings.LibrarySources.Count);
        Assert.Equal(folder, settings.LibrarySources[0].Path);
        Assert.False(settings.LibrarySources[0].WatchEnabled);
        Assert.Equal(second, settings.LibrarySources[1].Path);
        Assert.Equal([folder, second], settings.LibraryFolders);
    }

    [Fact]
    public void LibrarySourcesCanonicalizationPreservesDriveAndUncRoots()
    {
        var settings = new AppSettings
        {
            LibrarySources =
            [
                new() { Path = @"C:/", Enabled = true, WatchEnabled = false },
                new() { Path = @"\\server\share\", Enabled = true, WatchEnabled = false },
                new() { Path = @"\\server\share\Music/", Enabled = true, WatchEnabled = true }
            ],
            LibraryFolders =
            [
                @"C:\",
                @"\\server\share",
                @"\\server\share\Music"
            ]
        };

        JsonSettingsService.Normalize(settings);

        Assert.Equal(3, settings.LibrarySources.Count);
        Assert.Equal(@"C:\", settings.LibrarySources[0].Path);
        Assert.Equal(@"\\server\share", settings.LibrarySources[1].Path);
        Assert.Equal(@"\\server\share\Music", settings.LibrarySources[2].Path);
        Assert.Equal([@"C:\", @"\\server\share", @"\\server\share\Music"], settings.LibraryFolders);
    }

    [Fact]
    public async Task LibraryUpsertPreservesUserStateAndSearchesMetadata()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var repository = new SqliteLibraryRepository(new AppPaths(_root));
        await repository.InitializeAsync(cancellationToken);
        var artworkPath = Path.Combine(_root, "artwork", "blue.art");
        var track = new Track { Path = Path.Combine(_root, "blue.flac"), Title = "Blue in Green", Artist = "Miles Davis", Album = "Kind of Blue", Duration = TimeSpan.FromMinutes(5), FileModifiedAt = DateTimeOffset.UtcNow, FileSize = 42, ArtworkPath = artworkPath };
        await repository.UpsertAsync(track, cancellationToken);
        var stored = Assert.Single(await repository.SearchAsync("Miles", cancellationToken: cancellationToken));
        await repository.SetRatingAsync(stored.Id, 5, true, cancellationToken);
        await repository.UpsertAsync(track with { Id = stored.Id, Comment = "modal jazz" }, cancellationToken);

        var updated = Assert.Single(await repository.SearchAsync("modal jazz", cancellationToken: cancellationToken));
        Assert.Equal(5, updated.Rating);
        Assert.True(updated.IsLoved);
        Assert.Equal(artworkPath, updated.ArtworkPath);
        Assert.Equal(1, (await repository.GetStatsAsync(cancellationToken)).TrackCount);
    }

    [Fact]
    public async Task ArtworkCacheUsesStableKeysAndFileVersions()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var paths = new AppPaths(_root);
        var settings = new JsonSettingsService(paths);
        await settings.InitializeAsync(cancellationToken);
        var cache = new ArtworkCache(paths, settings);
        var modifiedAt = new DateTimeOffset(2026, 7, 15, 10, 0, 0, TimeSpan.Zero);
        var bytes = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

        var first = await cache.StoreAsync(Path.Combine(_root, "song.flac"), modifiedAt, bytes, cancellationToken);
        var repeated = await cache.StoreAsync(Path.Combine(_root, "song.flac"), modifiedAt, bytes, cancellationToken);
        var changed = await cache.StoreAsync(Path.Combine(_root, "song.flac"), modifiedAt.AddSeconds(1), bytes, cancellationToken);

        Assert.NotNull(first);
        Assert.Equal(first, repeated);
        Assert.NotEqual(first, changed);
        Assert.Equal(".png", Path.GetExtension(first));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(first!, cancellationToken));
        Assert.Equal(2, Directory.EnumerateFiles(paths.ArtworkCache, "*.png").Count());
    }

    [Fact]
    public async Task ArtworkCacheRecognizesOnlyPathsItOwns()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var paths = new AppPaths(_root);
        var settings = new JsonSettingsService(paths);
        await settings.InitializeAsync(cancellationToken);
        var cache = new ArtworkCache(paths, settings);

        Assert.True(cache.IsManagedPath(Path.Combine(paths.ArtworkCache, "cover.jpg")));
        Assert.True(cache.IsManagedPath(Path.Combine(paths.ArtworkCache, "thumbnails", "cover.png")));
        Assert.False(cache.IsManagedPath(Path.Combine(_root, "music", "cover.jpg")));
        Assert.False(cache.IsManagedPath(paths.ArtworkCache + "-other" + Path.DirectorySeparatorChar + "cover.jpg"));
        Assert.False(cache.IsManagedPath(null));
    }

    [Fact]
    public async Task EmbeddedArtworkContentChangesInvalidatePreservedMediaVersion()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var paths = new AppPaths(_root);
        var settings = new JsonSettingsService(paths);
        await settings.InitializeAsync(cancellationToken);
        var cache = new ArtworkCache(paths, settings);
        var mediaVersion = new DateTimeOffset(2026, 7, 28, 9, 0, 0, TimeSpan.Zero);
        var firstBytes = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
        var changedBytes = firstBytes.ToArray();
        changedBytes[42] ^= 0x01;

        var first = await cache.StoreAsync("same-media.flac", mediaVersion, firstBytes, cancellationToken);
        var changed = await cache.StoreAsync("same-media.flac", mediaVersion, changedBytes, cancellationToken);

        Assert.NotNull(first);
        Assert.NotNull(changed);
        Assert.NotEqual(first, changed);
    }

    [Fact]
    public async Task ExternalArtworkUsesDeterministicNameAndExtensionPrecedence()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_root);
        var media = Path.Combine(_root, "song.flac");
        var folder = Path.Combine(_root, "folder.jpg");
        var coverPng = Path.Combine(_root, "cover.png");
        var coverJpeg = Path.Combine(_root, "cover.jpg");
        var image = ValidPng();
        await File.WriteAllBytesAsync(media, [0x00], cancellationToken);
        await File.WriteAllBytesAsync(folder, image, cancellationToken);
        await File.WriteAllBytesAsync(coverPng, image, cancellationToken);
        var paths = new AppPaths(Path.Combine(_root, "state"));
        var settings = new JsonSettingsService(paths);
        await settings.InitializeAsync(cancellationToken);
        var cache = new ArtworkCache(paths, settings);

        Assert.Equal(coverPng, await cache.GetOrCreateAsync(media, cancellationToken));

        await File.WriteAllBytesAsync(coverJpeg, image, cancellationToken);

        Assert.Equal(coverJpeg, await cache.GetOrCreateAsync(media, cancellationToken));
    }

    [Fact]
    public async Task ExternalArtworkSkipsCorruptPreferredCandidate()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_root);
        var media = Path.Combine(_root, "song.flac");
        var corruptCover = Path.Combine(_root, "cover.jpg");
        var validFolder = Path.Combine(_root, "folder.png");
        await File.WriteAllBytesAsync(media, [0x00], cancellationToken);
        await File.WriteAllBytesAsync(corruptCover, "not an image"u8.ToArray(), cancellationToken);
        await File.WriteAllBytesAsync(validFolder, ValidPng(), cancellationToken);
        var paths = new AppPaths(Path.Combine(_root, "state"));
        var settings = new JsonSettingsService(paths);
        await settings.InitializeAsync(cancellationToken);
        var cache = new ArtworkCache(paths, settings);

        var selected = await cache.GetOrCreateAsync(media, cancellationToken);

        Assert.Equal(validFolder, selected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScannerUpdatesExternalArtworkWithoutReparsingUnchangedMedia(bool coverBecameUnreadable)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var mediaRoot = Path.Combine(_root, "music");
        Directory.CreateDirectory(mediaRoot);
        var media = Path.Combine(mediaRoot, "song.flac");
        var coverPng = Path.Combine(mediaRoot, "cover.png");
        var coverJpeg = Path.Combine(mediaRoot, "cover.jpg");
        await File.WriteAllBytesAsync(media, [0x00], cancellationToken);
        await File.WriteAllBytesAsync(coverPng, ValidPng(), cancellationToken);
        var paths = new AppPaths(Path.Combine(_root, "state"));
        var settings = new JsonSettingsService(paths);
        await settings.InitializeAsync(cancellationToken);
        var repository = new SqliteLibraryRepository(paths);
        await repository.InitializeAsync(cancellationToken);
        var reader = new CountingMetadataReader();
        await using var scanner = new LibraryScanner(
            repository,
            reader,
            new ArtworkCache(paths, settings),
            paths);

        await scanner.ScanAsync([mediaRoot], cancellationToken: cancellationToken);
        var indexed = Assert.IsType<Track>(await repository.GetByPathAsync(media, cancellationToken));
        Assert.Equal(coverPng, indexed.ArtworkPath);
        Assert.Equal(1, reader.Reads);
        // A library-only metadata edit is not present in the audio file's tags.
        var edited = indexed with { Title = "My corrected title", Comment = "My listening note" };
        await repository.UpsertAsync(edited, cancellationToken);

        await File.WriteAllBytesAsync(coverJpeg, ValidPng(), cancellationToken);
        await scanner.ScanAsync([mediaRoot], cancellationToken: cancellationToken);

        Assert.Equal(coverJpeg, (await repository.GetByPathAsync(media, cancellationToken))?.ArtworkPath);
        Assert.Equal(1, reader.Reads);

        File.Delete(coverJpeg);
        await scanner.ScanAsync([mediaRoot], cancellationToken: cancellationToken);
        Assert.Equal(coverPng, (await repository.GetByPathAsync(media, cancellationToken))?.ArtworkPath);
        Assert.Equal(1, reader.Reads);

        if (coverBecameUnreadable)
            await File.WriteAllTextAsync(coverPng, "not an image anymore", cancellationToken);
        else
            File.Delete(coverPng);
        await scanner.ScanAsync([mediaRoot], cancellationToken: cancellationToken);
        var restored = Assert.IsType<Track>(await repository.GetByPathAsync(media, cancellationToken));
        Assert.Equal((edited.Id, edited.Title, edited.Comment), (restored.Id, restored.Title, restored.Comment));
        var embedded = restored.ArtworkPath;
        Assert.NotNull(embedded);
        Assert.NotEqual(coverPng, embedded);
        Assert.True(File.Exists(embedded));
        Assert.Equal(2, reader.Reads);
        // Once the embedded copy is restored, an unchanged scan should skip tag reads.
        await scanner.ScanAsync([mediaRoot], cancellationToken: cancellationToken);
        Assert.Equal(2, reader.Reads);
    }

    [Fact]
    public async Task ArtworkCacheReportsPrunesAndClearsAllLayers()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var paths = new AppPaths(_root);
        var settings = new JsonSettingsService(paths);
        await settings.InitializeAsync(cancellationToken);
        await settings.UpdateAsync(x => x.ArtworkCacheMegabytes = 64, cancellationToken);
        paths.EnsureCreated();
        var thumbnails = Path.Combine(paths.ArtworkCache, "thumbnails");
        Directory.CreateDirectory(thumbnails);
        var newer = Path.Combine(paths.ArtworkCache, "newer.jpg");
        var older = Path.Combine(paths.ArtworkCache, "older.jpg");
        var thumbnail = Path.Combine(thumbnails, "cover-256.png");
        var temporary = Path.Combine(thumbnails, "abandoned.tmp");
        SetSparseLength(newer, 40L * 1024 * 1024);
        SetSparseLength(older, 40L * 1024 * 1024);
        SetSparseLength(thumbnail, 1L * 1024 * 1024);
        await File.WriteAllBytesAsync(temporary, [1, 2, 3], cancellationToken);
        File.SetLastWriteTimeUtc(newer, DateTime.UtcNow);
        File.SetLastWriteTimeUtc(thumbnail, DateTime.UtcNow.AddMinutes(-1));
        File.SetLastWriteTimeUtc(older, DateTime.UtcNow.AddMinutes(-2));
        File.SetLastWriteTimeUtc(temporary, DateTime.UtcNow.AddHours(-2));
        var cache = new ArtworkCache(paths, settings);

        var before = await cache.GetStatsAsync(cancellationToken);
        Assert.Equal(2, before.OriginalFiles);
        Assert.Equal(1, before.ThumbnailFiles);
        Assert.Equal(1, before.TemporaryFiles);

        await cache.PruneAsync(cancellationToken);
        var pruned = await cache.GetStatsAsync(cancellationToken);
        Assert.True(File.Exists(newer));
        Assert.True(File.Exists(thumbnail));
        Assert.False(File.Exists(older));
        Assert.False(File.Exists(temporary));
        Assert.Equal(41L * 1024 * 1024, pruned.TotalBytes);

        await cache.ClearAsync(cancellationToken);
        var cleared = await cache.GetStatsAsync(cancellationToken);
        Assert.Equal(0, cleared.TotalFiles);
        Assert.Equal(0, cleared.TotalBytes);
        Assert.Equal(0, cleared.TemporaryFiles);
    }

    private static void SetSparseLength(string path, long length)
    {
        using var file = File.Create(path);
        file.SetLength(length);
    }

    private static byte[] ValidPng() => Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    private sealed class CountingMetadataReader : ITrackMetadataReader
    {
        public int Reads { get; private set; }

        public Task<Track> ReadAsync(
            string path,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Reads++;
            var file = new FileInfo(path);
            return Task.FromResult(new Track
            {
                Path = file.FullName,
                Title = Path.GetFileNameWithoutExtension(path),
                FileModifiedAt = file.LastWriteTimeUtc,
                FileSize = file.Length,
                Artwork = ValidPng()
            });
        }
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
