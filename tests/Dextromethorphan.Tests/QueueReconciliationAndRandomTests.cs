using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Dextromethorphan.App.Diagnostics;
using Dextromethorphan.App.Lyrics;
using Dextromethorphan.App.UI;
using Dextromethorphan.App.ViewModels;
using Dextromethorphan.Core.Abstractions;
using Dextromethorphan.Core.Library;
using Dextromethorphan.Core.Models;
using Dextromethorphan.Core.Playback;
using Dextromethorphan.Infrastructure.Audio;
using Dextromethorphan.Infrastructure.Library;
using Dextromethorphan.Infrastructure.Storage;

namespace Dextromethorphan.Tests;

[Collection(WpfTestCollection.Name)]
public sealed class QueueReconciliationAndRandomTests
{
    [Theory]
    [InlineData(20261212)]
    [InlineData(424242)]
    public void SeededRandomizedQueueOperationsPreserveAllInvariants(int seed)
    {
        var rng = new Random(seed);
        var queue = new PlaybackQueue();
        var pool = Enumerable.Range(1, 20)
            .Select(i => MakeTrack(i, $"C:\\music\\artist{i % 4}\\album{i % 6}\\track-{(i % 7) + 1:D2}.flac"))
            .ToArray();

        queue.Replace([pool[0], pool[1], pool[2], pool[1], pool[3]], 0);

        for (var step = 0; step < 350; step++)
        {
            var op = rng.Next(13);
            switch (op)
            {
                case 0:
                    queue.Advance();
                    break;
                case 1:
                    queue.Previous();
                    break;
                case 2 when queue.Items.Count > 0:
                    queue.Select(queue.Items[rng.Next(queue.Items.Count)].Id);
                    break;
                case 3:
                    queue.Add([pool[rng.Next(pool.Length)]]);
                    break;
                case 4:
                    queue.PlayNext([pool[rng.Next(pool.Length)]]);
                    break;
                case 5:
                    queue.InsertAtPlaybackIndex([pool[rng.Next(pool.Length)]], rng.Next(0, queue.PlaybackCount + 2));
                    break;
                case 6 when queue.Items.Count > 1:
                    queue.Move(rng.Next(queue.Items.Count), rng.Next(queue.Items.Count));
                    break;
                case 7 when queue.PlaybackCount > 2:
                {
                    var order = queue.PlaybackOrder;
                    var pick = order[rng.Next(1, order.Count)].Id;
                    queue.MoveInPlaybackOrder([pick], rng.Next(1, order.Count + 1));
                    break;
                }
                case 8 when queue.Items.Count > 1:
                    queue.Remove(queue.Items[rng.Next(queue.Items.Count)].Id);
                    break;
                case 9:
                    queue.Shuffle = !queue.Shuffle;
                    break;
                case 10:
                    queue.RepeatMode = (RepeatMode)rng.Next(3);
                    break;
                case 11:
                    queue.Undo();
                    break;
                case 12:
                    queue.Redo();
                    break;
            }

            try
            {
                AssertQueueInvariants(queue);
            }
            catch (Exception ex)
            {
                throw new Exception($"Invariant failed at step={step}, op={op}, shuffle={queue.Shuffle}, repeat={queue.RepeatMode}, items={queue.Items.Count}, cur={queue.CurrentIndex}: {ex.Message}", ex);
            }
        }
    }

    private static void AssertQueueInvariants(PlaybackQueue queue)
    {
        var items = queue.Items;
        var playbackOrder = queue.PlaybackOrder;
        var timelineOrder = queue.TimelineOrder;

        Assert.Equal(items.Count, timelineOrder.Count);
        Assert.Equal(items.Select(x => x.Id).OrderBy(x => x), timelineOrder.Select(x => x.Id).OrderBy(x => x));
        Assert.Equal(playbackOrder.Count, queue.PlaybackCount);
        Assert.Equal(playbackOrder.Count > 1 ? playbackOrder[1] : null, queue.PeekNextEntry());

        var expectedUpcoming = queue.CurrentEntryId is not null
            ? Math.Max(0, playbackOrder.Count - 1)
            : playbackOrder.Count;
        Assert.Equal(expectedUpcoming, queue.UpcomingCount);
        Assert.Equal(playbackOrder.Count > 1 || (queue.RepeatMode == RepeatMode.All && items.Count > 1), queue.HasNext);
        // A shuffled (or manually selected) track can have real history at raw slot zero.
        if (queue.CurrentIndex > 0 || (queue.RepeatMode == RepeatMode.All && items.Count > 1))
            Assert.True(queue.HasPrevious);

        if (items.Count == 0)
        {
            Assert.Null(queue.Current);
            Assert.Null(queue.CurrentEntryId);
            Assert.Empty(playbackOrder);
        }
        else
        {
            Assert.InRange(queue.CurrentIndex, 0, items.Count - 1);
            Assert.Equal(items[queue.CurrentIndex].Id, queue.CurrentEntryId);
            Assert.Equal(1, items.Count(x => x.IsPlaying));
            Assert.True(items[queue.CurrentIndex].IsPlaying);
            Assert.Equal(items[queue.CurrentIndex].Id, playbackOrder[0].Id);
            Assert.Equal(playbackOrder.Count, playbackOrder.Select(x => x.Id).Distinct().Count());
            for (var i = 0; i < items.Count; i++)
                Assert.Equal(i, queue.IndexOf(items[i].Id));
        }
    }

    [Fact]
    public async Task TenThousandQueueSequentialAdvancePreservesRowsSelectionFollowAndDistinctReleaseCovers()
    {
        await RunOnStaDispatcherAsync(async dispatcher =>
        {
            await using var harness = new QueueTestHarness(dispatcher);
            harness.ViewModel.QueueVisible = true;

            // Two releases with identical artist/album text but different media files and covers.
            var release1 = MakeTrack(1, "C:\\music\\edition-a\\01.flac", artist: "Shared Artist", album: "Shared Album");
            var release2 = MakeTrack(2, "C:\\music\\edition-b\\01.flac", artist: "Shared Artist", album: "Shared Album");
            harness.Artwork.SetArtwork(release1.EffectiveMediaPath, "C:\\art\\edition-a.png");
            harness.Artwork.SetArtwork(release2.EffectiveMediaPath, "C:\\art\\edition-b.png");

            var tracks = new List<Track>(10_000) { release1, release2 };
            for (var i = 2; i < 10_000; i++)
            {
                // Deliberately include repeated paths.
                tracks.Add(MakeTrack(i + 1, $"C:\\music\\pool\\track-{i % 500:D4}.flac"));
            }

            harness.Queue.Replace(tracks, 0);
            await DrainDispatcherAsync(dispatcher);
            await harness.WaitUntilAsync(() =>
                harness.ViewModel.Queue[0].ArtworkPath == "C:\\art\\edition-a.png"
                && harness.ViewModel.Queue[1].ArtworkPath == "C:\\art\\edition-b.png");

            Assert.Equal("C:\\art\\edition-a.png", harness.ViewModel.Queue[0].ArtworkPath);
            Assert.Equal("C:\\art\\edition-b.png", harness.ViewModel.Queue[1].ArtworkPath);

            // Bind a real virtualized WPF ListBox with selection and scroll state.
            var listBox = new ListBox
            {
                Width = 300,
                Height = 240,
                SelectionMode = SelectionMode.Extended,
                ItemsSource = harness.ViewModel.Queue
            };
            listBox.SetValue(VirtualizingPanel.IsVirtualizingProperty, true);
            listBox.SetValue(VirtualizingPanel.VirtualizationModeProperty, VirtualizationMode.Recycling);
            listBox.Measure(new Size(300, 240));
            listBox.Arrange(new Rect(0, 0, 300, 240));
            await DrainDispatcherAsync(dispatcher);

            var selectedRow = harness.ViewModel.Queue[4];
            listBox.SelectedItems.Add(selectedRow);
            var originalReferences = harness.ViewModel.Queue.ToArray();

            var resets = 0;
            var movedOrRemoved = 0;
            harness.ViewModel.Queue.CollectionChanged += (_, e) =>
            {
                if (e.Action == NotifyCollectionChangedAction.Reset) resets++;
                else movedOrRemoved++;
            };

            var followNotifications = new List<Guid?>();
            harness.ViewModel.CurrentQueueEntryChanged += (_, id) => followNotifications.Add(id);

            harness.Artwork.ResetCount();
            harness.Queue.Advance();
            await DrainDispatcherAsync(dispatcher);

            Assert.Equal(0, resets);
            Assert.Equal(0, movedOrRemoved);
            Assert.Single(followNotifications);
            Assert.Equal(harness.Queue.CurrentEntryId, followNotifications[0]);
            Assert.Same(selectedRow, Assert.Single(listBox.SelectedItems));
            Assert.True(harness.Artwork.RequestCount < 50);

            for (var i = 0; i < originalReferences.Length; i++)
                Assert.Same(originalReferences[i], harness.ViewModel.Queue[i]);

            Assert.True(harness.ViewModel.Queue[0].IsPast);
            Assert.False(harness.ViewModel.Queue[0].IsPlaying);
            Assert.True(harness.ViewModel.Queue[1].IsPlaying);
            Assert.True(harness.ViewModel.Queue[2].IsNext);
            Assert.Equal(0, harness.ViewModel.Queue[1].PlaybackIndex);
            Assert.Equal(1, harness.ViewModel.Queue[2].PlaybackIndex);
            Assert.Equal(9_998, harness.ViewModel.Queue[9_999].PlaybackIndex);
        });
    }

    [Fact]
    public async Task CollapsedQueueArtworkDemandOnlyResolvesActiveConsumersAndRejectsStaleResults()
    {
        await RunOnStaDispatcherAsync(async dispatcher =>
        {
            await using var harness = new QueueTestHarness(dispatcher);
            harness.ViewModel.QueueVisible = false;

            var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var slowRelease = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            harness.Artwork.OnGetOrCreate = async (mediaPath, ct) =>
            {
                if (mediaPath.EndsWith("slow.flac", StringComparison.OrdinalIgnoreCase))
                {
                    slowStarted.TrySetResult();
                    return await slowRelease.Task.WaitAsync(ct);
                }
                return "C:\\art\\fast.png";
            };

            var tracks = Enumerable.Range(0, 50)
                .Select(i => MakeTrack(i + 1, i == 0 ? "C:\\music\\slow.flac" : $"C:\\music\\t{i:D2}.flac"))
                .ToArray();

            harness.Queue.Replace(tracks, 0);
            await DrainDispatcherAsync(dispatcher);
            await slowStarted.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            await Task.Delay(30, TestContext.Current.CancellationToken);

            // Only current (slow.flac) and next (t01.flac) should be requested while collapsed.
            Assert.True(harness.Artwork.RequestCount <= 2);

            // Replace the queue before slow.flac completes; stale result must be rejected.
            var replacement = MakeTrack(99, "C:\\music\\replacement.flac");
            harness.Queue.Replace([replacement], 0);
            await DrainDispatcherAsync(dispatcher);
            slowRelease.SetResult("C:\\art\\stale-slow.png");
            await Task.Delay(30, TestContext.Current.CancellationToken);
            await DrainDispatcherAsync(dispatcher);

            Assert.NotEqual("C:\\art\\stale-slow.png", harness.ViewModel.Queue[0].ArtworkPath);
        });
    }

    private static Track MakeTrack(long id, string path, string artist = "Artist", string album = "Album") => new()
    {
        Id = id,
        Path = path,
        Title = $"Track {id}",
        Artist = artist,
        AlbumArtist = artist,
        Album = album,
        Genre = "Electronic",
        TrackNumber = (int)id,
        DiscNumber = 1,
        Year = 2026,
        Duration = TimeSpan.FromSeconds(180),
        SampleRate = 44_100,
        BitsPerSample = 16,
        Channels = 2,
        Codec = "FLAC"
    };

    private static Task DrainDispatcherAsync(Dispatcher dispatcher) =>
        dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background).Task;

    private static async Task RunOnStaDispatcherAsync(Func<Dispatcher, Task> action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    await action(dispatcher);
                    completion.TrySetResult();
                }
                catch (Exception ex)
                {
                    completion.TrySetException(ex);
                }
                finally
                {
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                }
            });
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(30));
        thread.Join(TimeSpan.FromSeconds(5));
    }

    private sealed class QueueTestHarness : IAsyncDisposable
    {
        private readonly string _rootPath;
        private readonly HttpClient _httpClient = new();
        private readonly DeveloperDiagnostics _diagnostics = new();
        private readonly ArtworkPropertyUpdateBatcher _artworkUpdates;
        private readonly PersistentArtworkThumbnailStore _thumbnailStore;
        private readonly ArtworkImageService _artworkImages;

        public QueueTestHarness(Dispatcher dispatcher)
        {
            _rootPath = Path.Combine(Path.GetTempPath(), "dxm-qtest-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_rootPath);
            var paths = new AppPaths(_rootPath);

            Settings = new FakeSettingsService();
            Repository = new FakeLibraryRepository();
            Playlists = new FakePlaylistRepository();
            Scanner = new FakeLibraryScanner();
            Artwork = new FakeArtworkCache();
            MetadataReader = new FakeTrackMetadataReader();
            Audio = new FakeAudioEngine();
            Queue = new PlaybackQueue();
            SleepTimer = new SleepTimerService();
            Shortcuts = new FakeShortcutService();
            SystemMedia = new FakeSystemMediaTransportService();
            Log = new FakeApplicationLog();

            _artworkUpdates = new ArtworkPropertyUpdateBatcher(action => dispatcher.BeginInvoke(action), _diagnostics);
            _thumbnailStore = new PersistentArtworkThumbnailStore(paths, _diagnostics);
            _artworkImages = new ArtworkImageService(_diagnostics, _artworkUpdates, _thumbnailStore);

            var sqliteLib = new SqliteLibraryRepository(paths, Log);
            var decoderCaps = new AudioDecoderCapabilityService();

            ViewModel = new MainViewModel(
                Settings, Repository, Playlists, Scanner, Artwork, MetadataReader, Audio, Queue,
                SleepTimer, Shortcuts, SystemMedia, Log, _diagnostics, _artworkUpdates, _artworkImages,
                new DiagnosticsBundleExporter(paths, Settings, Audio, sqliteLib, decoderCaps),
                new UserDataBackupService(paths, Settings, sqliteLib),
                new DuplicateDetectionService(Repository),
                decoderCaps,
                new ReplayGainAnalysisService(Repository, Audio),
                new LyricsDocumentService(Settings),
                new LrclibLyricsProvider(_httpClient, paths, Settings),
                new FakeMetadataEditService(),
                new FakeMetadataMatchService(),
                new FakePlaylistFileService(),
                new FakePlaylistBackupService(),
                new WpfUiDispatcher(dispatcher),
                null);
        }

        public FakeSettingsService Settings { get; }
        public FakeLibraryRepository Repository { get; }
        public FakePlaylistRepository Playlists { get; }
        public FakeLibraryScanner Scanner { get; }
        public FakeArtworkCache Artwork { get; }
        public FakeTrackMetadataReader MetadataReader { get; }
        public FakeAudioEngine Audio { get; }
        public PlaybackQueue Queue { get; }
        public SleepTimerService SleepTimer { get; }
        public FakeShortcutService Shortcuts { get; }
        public FakeSystemMediaTransportService SystemMedia { get; }
        public FakeApplicationLog Log { get; }
        public MainViewModel ViewModel { get; }

        public async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 4000)
        {
            var deadline = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);
            while (!condition())
            {
                if (DateTimeOffset.UtcNow >= deadline)
                    throw new TimeoutException("Timed out waiting for test condition.");
                await Task.Delay(10);
                await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await ViewModel.ShutdownAsync();
            SleepTimer.Dispose();
            _artworkImages.Dispose();
            _artworkUpdates.Dispose();
            _httpClient.Dispose();
            try { if (Directory.Exists(_rootPath)) Directory.Delete(_rootPath, recursive: true); } catch { }
        }
    }

    private sealed class FakeApplicationLog : IApplicationLog
    {
        public void Write(ApplicationLogLevel level, string category, string operation, IReadOnlyDictionary<string, object?>? data = null, Exception? exception = null) { }
        public Task CompleteAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
    private sealed class FakeSettingsService : ISettingsService
    {
        public AppSettings Current { get; } = new();
        public event EventHandler<AppSettings>? Changed { add { } remove { } }
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SaveAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task UpdateAsync(Action<AppSettings> update, CancellationToken cancellationToken = default) { update(Current); return Task.CompletedTask; }
        public Task ExportAsync(string path, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ImportAsync(string path, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ResetAsync(SettingsResetScope scope, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
    private sealed class FakeAudioEngine : IAudioEngine
    {
        private readonly PlaybackSnapshot _snapshot = new(null, PlaybackState.Stopped, TimeSpan.Zero, TimeSpan.Zero, 0.8);
        public PlaybackSnapshot Snapshot => _snapshot;
        public AudioDiagnostics? Diagnostics => null;
        public event EventHandler<PlaybackSnapshot>? StateChanged { add { } remove { } }
        public event EventHandler<TrackTransitionedEventArgs>? TrackTransitioned { add { } remove { } }
        public event EventHandler? PlaybackEnded { add { } remove { } }
        public event EventHandler<AudioEndpointChangedEventArgs>? OutputDevicesChanged { add { } remove { } }
        public Task<IReadOnlyList<AudioDeviceInfo>> GetOutputDevicesAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<AudioDeviceInfo>>([]);
        public Task<AudioDeviceCapabilities> GetDeviceCapabilitiesAsync(string deviceId, CancellationToken cancellationToken = default) => Task.FromResult(new AudioDeviceCapabilities(deviceId, "DAC", new AudioFormatInfo(44_100, 16, 2, "Pcm"), [], true));
        public Task LoadAsync(Track track, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task QueueNextAsync(Track? track, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PlayAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PauseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SeekAsync(TimeSpan position, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetVolumeAsync(double volume, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetPlaybackOptionsAsync(AudioPlaybackOptions options, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ConfigureOutputAsync(AudioOutputProfile profile, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
    private sealed class FakeSystemMediaTransportService : ISystemMediaTransportService
    {
        public event EventHandler<MediaTransportCommandEventArgs>? CommandReceived { add { } remove { } }
        public bool IsAvailable => false;
        public string? Error => null;
        public void Attach(nint windowHandle) { }
        public void Update(PlaybackSnapshot snapshot, bool hasPrevious, bool hasNext) { }
        public void Dispose() { }
    }
    private sealed class FakeLibraryRepository : ILibraryRepository
    {
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<Track?> GetByPathAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult<Track?>(null);
        public Task<IReadOnlyDictionary<string, Track>> GetByPathsAsync(IReadOnlyCollection<string> paths, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyDictionary<string, Track>>(new Dictionary<string, Track>());
        public Task<IReadOnlyDictionary<string, LibraryFileStamp>> GetFileIndexAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyDictionary<string, LibraryFileStamp>>(new Dictionary<string, LibraryFileStamp>());
        public Task UpsertAsync(Track track, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task UpsertBatchAsync(IReadOnlyCollection<Track> tracks, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ReconcileCueSheetAsync(string cueSheetPath, IReadOnlyCollection<Track> tracks, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RemoveMissingAsync(IReadOnlyCollection<string> roots, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task MarkMissingAsync(IReadOnlyCollection<string> paths, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RelinkAsync(string previousPath, Track replacement, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RelinkMissingAsync(long trackId, Track replacement, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RemoveTracksAsync(IReadOnlyCollection<long> trackIds, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<Track>> GetMissingAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<Track>>([]);
        public Task<long> CountUnderRootAsync(string root, CancellationToken cancellationToken = default) => Task.FromResult(0L);
        public Task<IReadOnlyList<Track>> GetAllAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<Track>>([]);
        public Task<IReadOnlyList<Track>> SearchAsync(string query, int limit = 250, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<Track>>([]);
        public Task<IReadOnlyList<Track>> SearchStructuredAsync(LibrarySearchQuery query, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<Track>>([]);
        public Task<IReadOnlyList<Track>> GetRecentlyAddedAsync(int limit = 100, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<Track>>([]);
        public Task<LibraryStats> GetStatsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new LibraryStats(0, 0, 0, TimeSpan.Zero));
        public Task SetRatingAsync(long trackId, int rating, bool loved, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RecordPlayAsync(long trackId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SaveBookmarkAsync(long trackId, TimeSpan position, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<TimeSpan?> GetBookmarkAsync(long trackId, CancellationToken cancellationToken = default) => Task.FromResult<TimeSpan?>(null);
        public Task<IReadOnlyList<PlaybackBookmark>> GetBookmarksAsync(long trackId, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<PlaybackBookmark>>([]);
        public Task<PlaybackBookmark> CreateBookmarkAsync(long trackId, string name, TimeSpan position, CancellationToken cancellationToken = default) => Task.FromResult(new PlaybackBookmark(1, trackId, name, position, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
        public Task RenameBookmarkAsync(long bookmarkId, string name, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteBookmarkAsync(long bookmarkId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
    private sealed class FakeArtworkCache : IArtworkCache
    {
        private readonly Dictionary<string, string?> _paths = new(StringComparer.OrdinalIgnoreCase);
        private long _requestCount;
        public Func<string, CancellationToken, Task<string?>>? OnGetOrCreate { get; set; }
        public long RequestCount => Interlocked.Read(ref _requestCount);
        public void ResetCount() => Interlocked.Exchange(ref _requestCount, 0);
        public void SetArtwork(string mediaPath, string? artworkPath) => _paths[mediaPath] = artworkPath;
        public bool IsManagedPath(string? path) => false;
        public Task<string?> StoreAsync(string mediaPath, DateTimeOffset modifiedAt, ReadOnlyMemory<byte> artwork, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<string?> GetOrCreateAsync(string mediaPath, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _requestCount);
            cancellationToken.ThrowIfCancellationRequested();
            if (OnGetOrCreate is not null) return OnGetOrCreate(mediaPath, cancellationToken);
            return Task.FromResult(_paths.GetValueOrDefault(mediaPath));
        }
        public Task<ArtworkCacheStats> GetStatsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new ArtworkCacheStats(0, 0, 0, 0));
        public Task ClearAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PruneAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
    private sealed class FakePlaylistRepository : IPlaylistRepository
    {
        public Task<IReadOnlyList<Playlist>> GetAllAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<Playlist>>([]);
        public Task<IReadOnlyList<PlaylistSummary>> GetSummariesAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<PlaylistSummary>>([]);
        public Task<Playlist?> GetAsync(long playlistId, CancellationToken cancellationToken = default) => Task.FromResult<Playlist?>(null);
        public Task<long> CreateManualAsync(string name, CancellationToken cancellationToken = default) => Task.FromResult(0L);
        public Task<long> CreateSmartAsync(string name, SmartPlaylistDefinition rules, CancellationToken cancellationToken = default) => Task.FromResult(0L);
        public Task<long> DuplicateAsync(long playlistId, string? name = null, CancellationToken cancellationToken = default) => Task.FromResult(0L);
        public Task UpdateSmartRulesAsync(long playlistId, SmartPlaylistDefinition rules, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RenameAsync(long playlistId, string name, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task UpdateDetailsAsync(long playlistId, string description, string? coverPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteAsync(long playlistId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ReplaceTracksAsync(long playlistId, IReadOnlyList<long> trackIds, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task AddTracksAsync(long playlistId, IReadOnlyList<long> trackIds, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task MoveTracksAsync(long playlistId, IReadOnlyList<long> trackIds, int destinationIndex, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<Track>> GetTracksAsync(long playlistId, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<Track>>([]);
        public Task<IReadOnlyList<long>> GetTrackIdsAsync(Playlist playlist, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<long>>([]);
    }
    private sealed class FakeLibraryScanner : ILibraryScanner
    {
        public bool IsScanning => false;
        public ScanLifecycleState State => ScanLifecycleState.Idle;
        public IReadOnlyList<LibrarySourceStatus> SourceStatuses => [];
        public event EventHandler<ScanProgress>? ProgressChanged { add { } remove { } }
        public event EventHandler<LibraryScanFailure>? FailureOccurred { add { } remove { } }
        public event EventHandler? SourceStatusesChanged { add { } remove { } }
        public event EventHandler<LibraryFilesChangedEventArgs>? FilesChanged { add { } remove { } }
        public event Action<string>? ArtworkChanged { add { } remove { } }
        public Task ScanAsync(IEnumerable<string> roots, IEnumerable<string>? excluded = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Pause() { }
        public void Resume() { }
        public void Cancel() { }
        public void StartWatching(IEnumerable<string> roots, IEnumerable<string>? excluded = null) { }
        public void StopWatching() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
    private sealed class FakeTrackMetadataReader : ITrackMetadataReader
    {
        public Task<Track> ReadAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult(new Track { Path = path, Title = Path.GetFileNameWithoutExtension(path) });
    }
    private sealed class FakeShortcutService : IShortcutService
    {
        public event EventHandler<string>? ActionInvoked { add { } remove { } }
        public IReadOnlyList<ShortcutRegistrationResult> Registrations => [];
        public void Attach(nint windowHandle) { }
        public void Refresh(IEnumerable<ShortcutBinding> bindings) { }
        public bool TryGetInAppAction(ShortcutGesture gesture, out string action) { action = string.Empty; return false; }
        public void Dispose() { }
    }
    private sealed class FakeMetadataEditService : IMetadataEditService
    {
        public Task<MetadataEditResult> ApplyAsync(Track track, MetadataEditPatch patch, MetadataWriteMode mode, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RestoreAsync(MetadataEditResult result, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
    private sealed class FakeMetadataMatchService : IMetadataMatchService
    {
        public Task<IReadOnlyList<MetadataMatch>> SearchAsync(Track track, MetadataMatchProvider provider, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<MetadataMatch>>([]);
        public Task<ArtistProfile?> GetArtistProfileAsync(string artist, MetadataMatchProvider provider, CancellationToken cancellationToken = default) => Task.FromResult<ArtistProfile?>(null);
    }
    private sealed class FakePlaylistFileService : IPlaylistFileService
    {
        public PlaylistImportReport? LastImportReport => null;
        public Task<long> ImportAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult(0L);
        public Task ExportAsync(long playlistId, string path, PlaylistFormat format, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
    private sealed class FakePlaylistBackupService : IPlaylistBackupService
    {
        public Task BackupAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
