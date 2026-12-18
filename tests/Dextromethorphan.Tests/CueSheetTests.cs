using System.Security.Cryptography;
using Dextromethorphan.Core.Models;
using Dextromethorphan.Infrastructure.Audio;
using Dextromethorphan.Infrastructure.Library;
using Dextromethorphan.Infrastructure.Settings;
using Dextromethorphan.Infrastructure.Storage;

namespace Dextromethorphan.Tests;

public sealed class CueSheetTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "Dextromethorphan.Tests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task SingleImageCueScansAsBoundedTracksWithoutChangingMedia()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var media = Path.Combine(_root, "music");
        Directory.CreateDirectory(media);
        var image = Path.Combine(media, "album image.wav");
        File.Copy(
            Path.Combine(
                AppContext.BaseDirectory,
                "Fixtures",
                "AudioFormats",
                "reference.wav"),
            image);
        var hashBefore = Hash(image);
        var cuePath = Path.Combine(media, "album.cue");
        await File.WriteAllTextAsync(
            cuePath,
            """
            REM GENRE "Electronic"
            REM DATE 2026
            PERFORMER "Fixture Artist"
            TITLE "Single Image Fixture"
            FILE "album image.wav" WAVE
              TRACK 01 AUDIO
                TITLE "Opening"
                INDEX 01 00:00:00
              TRACK 02 AUDIO
                TITLE "Finale"
                PERFORMER "Guest Artist"
                INDEX 00 00:00:48
                INDEX 01 00:00:50
            """,
            cancellationToken);

        var parsed = CueSheetParser.Parse(cuePath);
        Assert.Equal("Single Image Fixture", parsed.Title);
        Assert.Equal("Fixture Artist", parsed.Performer);
        Assert.Equal(2, parsed.Tracks.Count);
        Assert.Equal(TimeSpan.FromSeconds(50d / 75d), parsed.Tracks[1].Start);

        var paths = new AppPaths(Path.Combine(_root, "data"));
        var settings = new JsonSettingsService(paths);
        await settings.InitializeAsync(cancellationToken);
        var repository = new SqliteLibraryRepository(paths);
        await repository.InitializeAsync(cancellationToken);
        await using var scanner = new LibraryScanner(
            repository,
            new TagLibMetadataReader(),
            new ArtworkCache(paths, settings),
            paths);

        await scanner.ScanAsync(
            [media],
            cancellationToken: cancellationToken);

        var tracks = (await repository.GetAllAsync(cancellationToken))
            .Where(track => !track.IsMissing)
            .OrderBy(track => track.TrackNumber)
            .ToArray();
        Assert.Equal(2, tracks.Length);
        Assert.All(tracks, track =>
        {
            Assert.True(track.IsCueTrack);
            Assert.Equal(image, track.MediaPath);
            Assert.Equal(cuePath, track.CueSheetPath);
            Assert.NotEqual(image, track.Path);
            Assert.Equal("Single Image Fixture", track.Album);
        });
        Assert.Equal("Opening", tracks[0].Title);
        Assert.Equal("Fixture Artist", tracks[0].Artist);
        Assert.Equal("Finale", tracks[1].Title);
        Assert.Equal("Guest Artist", tracks[1].Artist);
        Assert.InRange(
            tracks[0].Duration,
            TimeSpan.FromSeconds(50d / 75d)
            - TimeSpan.FromMilliseconds(1),
            TimeSpan.FromSeconds(50d / 75d)
            + TimeSpan.FromMilliseconds(1));

        using var full = AudioDecoderFactory.Open(
            new Track
            {
                Path = image,
                Title = "Full image"
            });
        using var segment = AudioDecoderFactory.Open(tracks[1]);
        var expectedStart = (long)Math.Round(
            tracks[1].SegmentStart.TotalSeconds
            * full.Reader.WaveFormat.AverageBytesPerSecond);
        expectedStart -= expectedStart % full.Reader.WaveFormat.BlockAlign;
        full.Reader.Position = expectedStart;
        var expected = new byte[4096];
        var actual = new byte[4096];
        var expectedRead = full.Reader.Read(
            expected,
            0,
            expected.Length);
        var actualRead = segment.Reader.Read(
            actual,
            0,
            actual.Length);
        Assert.Equal(expectedRead, actualRead);
        Assert.Equal(
            expected.AsSpan(0, expectedRead).ToArray(),
            actual.AsSpan(0, actualRead).ToArray());
        Assert.InRange(
            segment.Reader.TotalTime,
            tracks[1].Duration - TimeSpan.FromMilliseconds(1),
            tracks[1].Duration + TimeSpan.FromMilliseconds(1));
        segment.Reader.CurrentTime = TimeSpan.FromMilliseconds(250);
        Assert.InRange(
            segment.Reader.CurrentTime,
            TimeSpan.FromMilliseconds(249),
            TimeSpan.FromMilliseconds(251));
        var drain = new byte[8192];
        while (segment.Reader.Read(drain, 0, drain.Length) > 0) { }
        Assert.Equal(0, segment.Reader.Read(drain, 0, drain.Length));

        Assert.Equal(hashBefore, Hash(image));
    }

    [Fact]
    public async Task AddingAndRemovingCueSheetSwitchesBrowseRowsWithoutDiscardingStandaloneIdentity()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = Path.Combine(_root, "music");
        Directory.CreateDirectory(folder);
        var image = Path.Combine(folder, "entire-record.wav");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "AudioFormats", "reference.wav"), image);
        var paths = new AppPaths(Path.Combine(_root, "data"));
        var settings = new JsonSettingsService(paths);
        await settings.InitializeAsync(ct);
        var repository = new SqliteLibraryRepository(paths);
        await repository.InitializeAsync(ct);
        await using var scanner = new LibraryScanner(repository, new TagLibMetadataReader(), new ArtworkCache(paths, settings), paths);
        await scanner.ScanAsync([folder], cancellationToken: ct);
        var standalone = Assert.Single(await repository.GetAllAsync(ct));
        await repository.SetRatingAsync(standalone.Id, 5, true, ct);
        await repository.CreateBookmarkAsync(standalone.Id, "Original", TimeSpan.Zero, ct);

        var cue = Path.Combine(folder, "record.cue");
        await File.WriteAllTextAsync(cue, """
            FILE "entire-record.wav" WAVE
              TRACK 01 AUDIO
                TITLE "Intro"
                INDEX 01 00:00:00
              TRACK 02 AUDIO
                TITLE "Outro"
                INDEX 01 00:00:50
            """, ct);
        await scanner.ScanAsync([folder], cancellationToken: ct);
        var split = await repository.GetAllAsync(ct);
        Assert.Equal(2, split.Count);
        Assert.All(split, track => Assert.True(track.IsCueTrack));
        Assert.Empty(await repository.SearchAsync("entire-record", cancellationToken: ct));
        Assert.Equal(2L, await repository.CountUnderRootAsync(folder, ct));
        // No fictitious missing-file entry for the playable image.
        Assert.Empty(await repository.GetMissingAsync(ct));

        File.Delete(cue);
        await scanner.ScanAsync([folder], cancellationToken: ct);
        var restored = Assert.Single(await repository.GetAllAsync(ct), row => !row.IsMissing);
        Assert.Equal(standalone.Id, restored.Id);
        Assert.Equal((5, true), (restored.Rating, restored.IsLoved));
        Assert.Equal("Original", Assert.Single(await repository.GetBookmarksAsync(restored.Id, ct)).Name);
        Assert.Equal(2, (await repository.GetMissingAsync(ct)).Count);
    }

    [Fact]
    public async Task RemovingWatchedCueSheetRestoresImageAndPublishesWholeLibraryChange()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = Path.Combine(_root, "music");
        Directory.CreateDirectory(folder);
        var image = Path.Combine(folder, "whole.wav");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "AudioFormats", "reference.wav"), image);
        var cue = Path.Combine(folder, "album.cue");
        await File.WriteAllTextAsync(cue, """
            FILE "whole.wav" WAVE
              TRACK 01 AUDIO
                TITLE "Opening"
                INDEX 01 00:00:00
              TRACK 02 AUDIO
                TITLE "Finale"
                INDEX 01 00:00:50
            """, ct);
        var paths = new AppPaths(Path.Combine(_root, "state"));
        var settings = new JsonSettingsService(paths);
        await settings.InitializeAsync(ct);
        var repository = new SqliteLibraryRepository(paths);
        await repository.InitializeAsync(ct);
        await using var scanner = new LibraryScanner(repository, new TagLibMetadataReader(), new ArtworkCache(paths, settings), paths);
        await scanner.ScanAsync([folder], cancellationToken: ct);
        Assert.Equal(2, (await repository.GetAllAsync(ct)).Count);
        Assert.Null(await repository.GetByPathAsync(image, ct));

        var changed = new TaskCompletionSource<LibraryFilesChangedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        scanner.FilesChanged += (_, e) =>
        {
            if (e.Changes.Any(change => string.Equals(change.Path, cue, StringComparison.OrdinalIgnoreCase)))
                changed.TrySetResult(e);
        };
        scanner.StartWatching([folder]);
        File.Delete(cue);
        var notification = await changed.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
        Assert.Contains(notification.Changes, change => change.Kind == LibraryFileChangeKind.FullRefresh);
        var restored = Assert.Single(await repository.GetAllAsync(ct), track => !track.IsMissing);
        Assert.Equal(image, restored.Path);
        Assert.Equal(2, (await repository.GetMissingAsync(ct)).Count);
    }

    [Fact]
    public async Task ExcludedSourcesStayExcludedForWatcherBoundariesAndCueMedia()
    {
        var ct = TestContext.Current.CancellationToken;
        var music = Path.Combine(_root, "review-music");
        var excluded = Path.Combine(music, "skip");
        var neighbor = Path.Combine(music, "skip-deluxe");
        Directory.CreateDirectory(excluded);
        Directory.CreateDirectory(neighbor);
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "AudioFormats", "reference.wav");
        var hidden = Path.Combine(excluded, "hidden.wav");
        File.Copy(fixture, hidden);
        var cue = Path.Combine(music, "album.cue");
        await File.WriteAllTextAsync(cue, """
            FILE "skip/hidden.wav" WAVE
              TRACK 01 AUDIO
                TITLE "Hidden"
                INDEX 01 00:00:00
            """, ct);

        var paths = new AppPaths(Path.Combine(_root, "review-state"));
        var settings = new JsonSettingsService(paths);
        await settings.InitializeAsync(ct);
        var repository = new SqliteLibraryRepository(paths);
        await repository.InitializeAsync(ct);
        await using var scanner = new LibraryScanner(repository, new TagLibMetadataReader(), new ArtworkCache(paths, settings), paths);
        await scanner.ScanAsync([music], [excluded], ct);
        Assert.Empty(await repository.GetAllAsync(ct)); // No indirect discovery via an allowed CUE.

        var allowed = Path.Combine(neighbor, "allowed.wav");
        var ignore = Path.Combine(excluded, "ignored.wav");
        var indexed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var missing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ignoredArt = Path.Combine(excluded, "cover.png");
        var allowedArt = Path.Combine(neighbor, "cover.png");
        var observedArt = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var signaledArt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scanner.FilesChanged += (_, e) =>
        {
            foreach (var change in e.Changes.Where(item => item.Path == allowed))
                if (change.Kind == LibraryFileChangeKind.Missing) missing.TrySetResult();
                else indexed.TrySetResult();
        };
        scanner.ArtworkChanged += path =>
        {
            observedArt.Enqueue(path);
            if (path == allowedArt) signaledArt.TrySetResult();
        };
        scanner.StartWatching([music], [excluded]);
        File.Copy(fixture, ignore);
        File.WriteAllBytes(ignoredArt, [0]);
        File.WriteAllBytes(allowedArt, [0]);
        await signaledArt.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
        File.Move(hidden, allowed);
        await indexed.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
        Assert.False((await repository.GetByPathAsync(allowed, ct))!.IsMissing);
        File.Move(allowed, hidden);
        await missing.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
        Assert.True((await repository.GetByPathAsync(allowed, ct))!.IsMissing);
        Assert.Null(await repository.GetByPathAsync(hidden, ct));
        Assert.Null(await repository.GetByPathAsync(ignore, ct));
        Assert.DoesNotContain(ignoredArt, observedArt);
    }

    [Fact]
    public async Task MovingAnAlbumDirectoryInAndOutReconcilesTracksAndBurstWritesDoNotReportFailure()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Directory.CreateDirectory(Path.Combine(_root, "library")).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(_root, "album-staging")).FullName;
        var inside = Path.Combine(root, "Live.Vol.2");
        var track = Path.Combine(inside, "song.wav");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "AudioFormats", "reference.wav"), Path.Combine(outside, "song.wav"));
        var paths = new AppPaths(Path.Combine(_root, "state"));
        var settings = new JsonSettingsService(paths);
        await settings.InitializeAsync(ct);
        var repository = new SqliteLibraryRepository(paths);
        await repository.InitializeAsync(ct);
        await using var scanner = new LibraryScanner(repository, new TagLibMetadataReader(), new ArtworkCache(paths, settings), paths);
        var failures = new System.Collections.Concurrent.ConcurrentQueue<string>();
        scanner.FailureOccurred += (_, error) => failures.Enqueue(error.Message);
        scanner.StartWatching([root]);
        Directory.Move(outside, inside);
        await WaitForTrackAsync(false);
        var added = await repository.GetByPathAsync(track, ct);
        var fileUpdated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scanner.FilesChanged += (_, args) =>
        {
            if (args.Changes.Any(change => change.Path == track && change.Kind == LibraryFileChangeKind.AddedOrUpdated))
                fileUpdated.TrySetResult();
        };
        var timestamp = DateTime.UtcNow;
        for (var i = 0; i < 120; i++)
        {
            File.SetLastWriteTimeUtc(track, timestamp.AddSeconds(i));
            if (i % 3 == 0) await Task.Delay(1, ct);
        }
        await fileUpdated.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
        Directory.Move(inside, outside);
        await WaitForTrackAsync(true);
        Assert.Equal(added!.Id, (await repository.GetByPathAsync(track, ct))!.Id);
        Assert.Empty(failures);

        async Task WaitForTrackAsync(bool missing)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            while ((await repository.GetByPathAsync(track, deadline.Token))?.IsMissing != missing)
                await Task.Delay(40, deadline.Token);
        }
    }

    [Fact]
    public async Task CueReconciliationMarksRemovedVirtualTracksMissing()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var paths = new AppPaths(Path.Combine(_root, "data"));
        var repository = new SqliteLibraryRepository(paths);
        await repository.InitializeAsync(cancellationToken);
        var cue = Path.Combine(_root, "album.cue");
        var media = Path.Combine(_root, "album.wav");
        var now = DateTimeOffset.UtcNow;
        var first = CueTrack(
            cue + ".dextromethorphan-cue-0001",
            cue,
            media,
            1,
            now);
        var second = CueTrack(
            cue + ".dextromethorphan-cue-0002",
            cue,
            media,
            2,
            now);

        await repository.ReconcileCueSheetAsync(
            cue,
            [first, second],
            cancellationToken);
        await repository.ReconcileCueSheetAsync(
            cue,
            [first],
            cancellationToken);

        var tracks = await repository.GetAllAsync(cancellationToken);
        Assert.False(Assert.Single(tracks, track => track.TrackNumber == 1).IsMissing);
        Assert.True(Assert.Single(tracks, track => track.TrackNumber == 2).IsMissing);
    }

    private static Track CueTrack(
        string path,
        string cue,
        string media,
        int number,
        DateTimeOffset modified) =>
        new()
        {
            Path = path,
            MediaPath = media,
            CueSheetPath = cue,
            SegmentStart = TimeSpan.FromSeconds(number - 1),
            SegmentEnd = TimeSpan.FromSeconds(number),
            Title = $"Track {number}",
            TrackNumber = number,
            Duration = TimeSpan.FromSeconds(1),
            FileModifiedAt = modified,
            FileSize = 1
        };

    private static string Hash(string path)
    {
        using var input = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(input));
    }

    public void Dispose()
    {
        // FileSystemWatcher cancellation can briefly leave the fixture's SQLite
        // handle alive after assertions have completed. Retry cleanup only.
        for (var attempt = 0; ; attempt++)
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try
            {
                if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
                return;
            }
            catch (IOException) when (attempt < 8)
            {
                Thread.Sleep(50);
            }
        }
    }
}
