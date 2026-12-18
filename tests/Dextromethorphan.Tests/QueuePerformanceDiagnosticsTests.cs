using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text.Json;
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
public sealed class QueuePerformanceDiagnosticsTests(ITestOutputHelper output)
{
    private sealed record OperationStats(
        string Operation,
        int Size,
        bool PanelVisible,
        bool Shuffled,
        int WarmupCount,
        int SampleCount,
        double CoreP50Ms,
        double CoreP95Ms,
        long CoreAllocatedBytesAvg,
        double DispatcherP50Ms,
        double DispatcherP95Ms,
        long DispatcherAllocatedBytesAvg,
        long RowCreations,
        long CollectionResets,
        long ArtworkRequests,
        long RetainedManagedBytesDelta);

    [Fact]
    public async Task CaptureQueueDiagnosticsAcrossScales()
    {
        var results = new List<OperationStats>();
        foreach (var size in new[] { 100, 1000, 10000 })
        {
            foreach (var panelVisible in new[] { true, false })
            {
                results.Add(await MeasureOperationAsync(size, panelVisible, shuffled: false, "Advance"));
                results.Add(await MeasureOperationAsync(size, panelVisible, shuffled: true, "Advance"));
                results.Add(await MeasureOperationAsync(size, panelVisible, shuffled: true, "Enqueue"));
                results.Add(await MeasureOperationAsync(size, panelVisible, shuffled: true, "Move"));
                results.Add(await MeasureOperationAsync(size, panelVisible, shuffled: true, "Undo"));
                results.Add(await MeasureOperationAsync(size, panelVisible, shuffled: true, "Clear"));
            }
        }

        foreach (var stat in results)
        {
            output.WriteLine(
                $"{stat.Size,5} | vis={stat.PanelVisible,-5} | shuf={stat.Shuffled,-5} | {stat.Operation,-7} | " +
                $"core p50={stat.CoreP50Ms,6:F3}ms p95={stat.CoreP95Ms,6:F3}ms alloc={stat.CoreAllocatedBytesAvg,9:N0}B | " +
                $"wpf p50={stat.DispatcherP50Ms,7:F3}ms p95={stat.DispatcherP95Ms,7:F3}ms alloc={stat.DispatcherAllocatedBytesAvg,10:N0}B | " +
                $"rows+={stat.RowCreations,6:N0} resets={stat.CollectionResets,3} art={stat.ArtworkRequests,6:N0} memDelta={stat.RetainedManagedBytesDelta,10:N0}B");
        }

        var outDir = Path.Combine(Path.GetTempPath(), "dex-runs");
        Directory.CreateDirectory(outDir);
        var tag = Environment.GetEnvironmentVariable("DEXTROMETHORPHAN_QUEUE_DIAG_TAG") ?? "latest";
        var outPath = Path.Combine(outDir, $"queue-diagnostic-{tag}.json");
        await File.WriteAllTextAsync(
            outPath,
            JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }),
            TestContext.Current.CancellationToken);
        output.WriteLine($"Saved diagnostic JSON: {outPath}");
    }

    private static Track[] BuildTracks(int count)
    {
        var uniqueCount = Math.Max(1, count / 3);
        var tracks = new Track[count];
        for (var i = 0; i < count; i++)
        {
            var id = (i % uniqueCount) + 1;
            var hasCover = i % 4 == 0;
            tracks[i] = new Track
            {
                Id = id,
                Path = $"C:\\music\\artist{id % 50}\\album{id % 120}\\track-{id:D5}.flac",
                Title = $"Track {id}",
                Artist = $"Artist {id % 50}",
                AlbumArtist = $"Artist {id % 50}",
                Album = $"Album {id % 120}",
                Genre = "Ambient",
                TrackNumber = (i % 20) + 1,
                DiscNumber = 1,
                Year = 2026,
                Duration = TimeSpan.FromSeconds(180 + (i % 90)),
                SampleRate = 44_100,
                BitsPerSample = 16,
                Channels = 2,
                Codec = "FLAC",
                ArtworkPath = hasCover ? $"C:\\covers\\cover-{id % 120}.jpg" : null
            };
        }
        return tracks;
    }

    private static async Task<OperationStats> MeasureOperationAsync(
        int size,
        bool panelVisible,
        bool shuffled,
        string operation)
    {
        var warmupCount = size >= 10000 ? 2 : 3;
        var sampleCount = size >= 10000 ? 6 : 10;

        var coreSamples = new List<double>(sampleCount);
        var coreAllocs = new List<long>(sampleCount);
        var wpfSamples = new List<double>(sampleCount);
        var wpfAllocs = new List<long>(sampleCount);

        // 1. Measure Core PlaybackQueue isolated on current thread
        var coreQueue = new PlaybackQueue();
        var tracks = BuildTracks(size);
        var extraTrack = tracks[0] with { Path = "C:\\music\\extra\\new-enqueue.flac", Title = "Enqueued" };

        void ResetCore()
        {
            coreQueue.Shuffle = false;
            coreQueue.Replace(tracks, 0);
            coreQueue.Shuffle = shuffled;
        }

        ResetCore();
        for (var i = 0; i < warmupCount + sampleCount; i++)
        {
            if (operation == "Clear")
                ResetCore();
            else if (operation == "Undo")
            {
                coreQueue.Add([extraTrack]);
            }
            else if (operation == "Move" && coreQueue.Items.Count < 3)
            {
                ResetCore();
            }

            var beforeAlloc = GC.GetAllocatedBytesForCurrentThread();
            var sw = Stopwatch.StartNew();
            switch (operation)
            {
                case "Advance":
                    coreQueue.Advance();
                    break;
                case "Enqueue":
                    coreQueue.Add([extraTrack]);
                    break;
                case "Move":
                    if (coreQueue.PlaybackOrder.Count > 2)
                        coreQueue.MoveInPlaybackOrder([coreQueue.PlaybackOrder[^1].Id], 1);
                    break;
                case "Undo":
                    coreQueue.Undo();
                    break;
                case "Clear":
                    coreQueue.Replace([], 0);
                    break;
            }
            sw.Stop();
            var alloc = GC.GetAllocatedBytesForCurrentThread() - beforeAlloc;

            if (i >= warmupCount)
            {
                coreSamples.Add(sw.Elapsed.TotalMilliseconds);
                coreAllocs.Add(alloc);
            }
        }

        // 2. Measure WPF / MainViewModel Dispatcher path on real STA Dispatcher
        long totalRowCreations = 0;
        long totalResets = 0;
        long totalArtworkRequests = 0;
        long retainedDelta = 0;

        await RunOnStaDispatcherAsync(async dispatcher =>
        {
            await using var harness = new DiagnosticHarness(dispatcher);
            harness.ViewModel.QueueVisible = panelVisible;
            harness.Queue.Replace(tracks, 0);
            harness.Queue.Shuffle = shuffled;
            await DrainDispatcherAsync(dispatcher);

            var knownRows = new HashSet<int>();
            void SnapshotKnownRows()
            {
                foreach (var row in harness.ViewModel.Queue)
                    knownRows.Add(RuntimeHelpers.GetHashCode(row));
            }
            long CountNewRows()
            {
                long created = 0;
                foreach (var row in harness.ViewModel.Queue)
                {
                    if (knownRows.Add(RuntimeHelpers.GetHashCode(row)))
                        created++;
                }
                return created;
            }

            SnapshotKnownRows();
            long resets = 0;
            harness.ViewModel.Queue.CollectionChanged += (_, e) =>
            {
                if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
                    resets++;
            };

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            var baselineMemory = GC.GetTotalMemory(true);

            for (var i = 0; i < warmupCount + sampleCount; i++)
            {
                if (operation == "Clear")
                {
                    harness.Queue.Shuffle = false;
                    harness.Queue.Replace(tracks, 0);
                    harness.Queue.Shuffle = shuffled;
                    await DrainDispatcherAsync(dispatcher);
                    SnapshotKnownRows();
                }
                else if (operation == "Undo")
                {
                    harness.Queue.Add([extraTrack]);
                    await DrainDispatcherAsync(dispatcher);
                    SnapshotKnownRows();
                }

                if (i == warmupCount)
                {
                    resets = 0;
                    harness.Artwork.ResetCount();
                    SnapshotKnownRows();
                }

                var beforeAlloc = GC.GetAllocatedBytesForCurrentThread();
                var sw = Stopwatch.StartNew();
                switch (operation)
                {
                    case "Advance":
                        harness.Queue.Advance();
                        break;
                    case "Enqueue":
                        harness.Queue.Add([extraTrack]);
                        break;
                    case "Move":
                        if (harness.ViewModel.Queue.Count > 2)
                        {
                            var lastPlayable = harness.ViewModel.Queue.LastOrDefault(x => x.CanReorder);
                            if (lastPlayable is not null)
                                harness.Queue.MoveInPlaybackOrder([lastPlayable.Entry.Id], 1);
                        }
                        break;
                    case "Undo":
                        harness.Queue.Undo();
                        break;
                    case "Clear":
                        harness.Queue.Replace([], 0);
                        break;
                }
                await DrainDispatcherAsync(dispatcher);
                sw.Stop();
                var alloc = GC.GetAllocatedBytesForCurrentThread() - beforeAlloc;

                if (i >= warmupCount)
                {
                    wpfSamples.Add(sw.Elapsed.TotalMilliseconds);
                    wpfAllocs.Add(alloc);
                    totalRowCreations += CountNewRows();
                }
            }

            // Allow a brief window for queued artwork tasks to start
            await Task.Delay(30);
            await DrainDispatcherAsync(dispatcher);

            totalResets = resets;
            totalArtworkRequests = harness.Artwork.RequestCount;

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            retainedDelta = GC.GetTotalMemory(true) - baselineMemory;
        });

        return new OperationStats(
            operation,
            size,
            panelVisible,
            shuffled,
            warmupCount,
            sampleCount,
            Percentile(coreSamples, 0.50),
            Percentile(coreSamples, 0.95),
            (long)coreAllocs.Average(),
            Percentile(wpfSamples, 0.50),
            Percentile(wpfSamples, 0.95),
            (long)wpfAllocs.Average(),
            totalRowCreations,
            totalResets,
            totalArtworkRequests,
            retainedDelta);
    }

    private static double Percentile(List<double> values, double percentile)
    {
        if (values.Count == 0) return 0;
        var sorted = values.OrderBy(v => v).ToArray();
        var index = (int)Math.Ceiling(percentile * sorted.Length) - 1;
        return sorted[Math.Clamp(index, 0, sorted.Length - 1)];
    }

    private static async Task DrainDispatcherAsync(Dispatcher dispatcher)
    {
        await dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
    }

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
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(60));
        thread.Join(TimeSpan.FromSeconds(5));
    }

    private sealed class DiagnosticHarness : IAsyncDisposable
    {
        private readonly string _rootPath;
        private readonly HttpClient _httpClient = new();
        private readonly DeveloperDiagnostics _diagnostics = new();
        private readonly ArtworkPropertyUpdateBatcher _artworkUpdates;
        private readonly PersistentArtworkThumbnailStore _thumbnailStore;
        private readonly ArtworkImageService _artworkImages;

        public DiagnosticHarness(Dispatcher dispatcher)
        {
            _rootPath = Path.Combine(Path.GetTempPath(), "dxm-qdiag-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_rootPath);
            var paths = new AppPaths(_rootPath);

            Settings = new DiagSettingsService();
            Repository = new DiagLibraryRepository();
            Playlists = new DiagPlaylistRepository();
            Scanner = new DiagLibraryScanner();
            Artwork = new DiagArtworkCache();
            MetadataReader = new DiagTrackMetadataReader();
            Audio = new DiagAudioEngine();
            Queue = new PlaybackQueue();
            SleepTimer = new SleepTimerService();
            Shortcuts = new DiagShortcutService();
            SystemMedia = new DiagSystemMediaTransportService();
            Log = new DiagApplicationLog();

            _artworkUpdates = new ArtworkPropertyUpdateBatcher(action => dispatcher.BeginInvoke(action), _diagnostics);
            _thumbnailStore = new PersistentArtworkThumbnailStore(paths, _diagnostics);
            _artworkImages = new ArtworkImageService(_diagnostics, _artworkUpdates, _thumbnailStore);

            var sqliteLib = new SqliteLibraryRepository(paths, Log);
            var decoderCaps = new AudioDecoderCapabilityService();

            ViewModel = new MainViewModel(
                Settings,
                Repository,
                Playlists,
                Scanner,
                Artwork,
                MetadataReader,
                Audio,
                Queue,
                SleepTimer,
                Shortcuts,
                SystemMedia,
                Log,
                _diagnostics,
                _artworkUpdates,
                _artworkImages,
                new DiagnosticsBundleExporter(paths, Settings, Audio, sqliteLib, decoderCaps),
                new UserDataBackupService(paths, Settings, sqliteLib),
                new DuplicateDetectionService(Repository),
                decoderCaps,
                new ReplayGainAnalysisService(Repository, Audio),
                new LyricsDocumentService(Settings),
                new LrclibLyricsProvider(_httpClient, paths, Settings),
                new DiagMetadataEditService(),
                new DiagMetadataMatchService(),
                new DiagPlaylistFileService(),
                new DiagPlaylistBackupService(),
                new WpfUiDispatcher(dispatcher),
                null);
        }

        public DiagSettingsService Settings { get; }
        public DiagLibraryRepository Repository { get; }
        public DiagPlaylistRepository Playlists { get; }
        public DiagLibraryScanner Scanner { get; }
        public DiagArtworkCache Artwork { get; }
        public DiagTrackMetadataReader MetadataReader { get; }
        public DiagAudioEngine Audio { get; }
        public PlaybackQueue Queue { get; }
        public SleepTimerService SleepTimer { get; }
        public DiagShortcutService Shortcuts { get; }
        public DiagSystemMediaTransportService SystemMedia { get; }
        public DiagApplicationLog Log { get; }
        public MainViewModel ViewModel { get; }

        public async ValueTask DisposeAsync()
        {
            await ViewModel.ShutdownAsync();
            SleepTimer.Dispose();
            _artworkImages.Dispose();
            _artworkUpdates.Dispose();
            _httpClient.Dispose();
            try
            {
                if (Directory.Exists(_rootPath))
                    Directory.Delete(_rootPath, recursive: true);
            }
            catch { }
        }
    }

    private sealed class DiagApplicationLog : IApplicationLog
    {
        public void Write(ApplicationLogLevel level, string category, string operation, IReadOnlyDictionary<string, object?>? data = null, Exception? exception = null) { }
        public Task CompleteAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class DiagSettingsService : ISettingsService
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

    private sealed class DiagAudioEngine : IAudioEngine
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

    private sealed class DiagSystemMediaTransportService : ISystemMediaTransportService
    {
        public event EventHandler<MediaTransportCommandEventArgs>? CommandReceived { add { } remove { } }
        public bool IsAvailable => false;
        public string? Error => null;
        public void Attach(nint windowHandle) { }
        public void Update(PlaybackSnapshot snapshot, bool hasPrevious, bool hasNext) { }
        public void Dispose() { }
    }

    private sealed class DiagLibraryRepository : ILibraryRepository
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

    private sealed class DiagArtworkCache : IArtworkCache
    {
        private long _requestCount;
        public long RequestCount => Interlocked.Read(ref _requestCount);
        public void ResetCount() => Interlocked.Exchange(ref _requestCount, 0);
        public bool IsManagedPath(string? path) => false;
        public Task<string?> StoreAsync(string mediaPath, DateTimeOffset modifiedAt, ReadOnlyMemory<byte> artwork, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<string?> GetOrCreateAsync(string mediaPath, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _requestCount);
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<string?>(null);
        }
        public Task<ArtworkCacheStats> GetStatsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new ArtworkCacheStats(0, 0, 0, 0));
        public Task ClearAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PruneAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class DiagPlaylistRepository : IPlaylistRepository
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

    private sealed class DiagLibraryScanner : ILibraryScanner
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

    private sealed class DiagTrackMetadataReader : ITrackMetadataReader
    {
        public Task<Track> ReadAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult(new Track { Path = path, Title = Path.GetFileNameWithoutExtension(path) });
    }

    private sealed class DiagShortcutService : IShortcutService
    {
        public event EventHandler<string>? ActionInvoked { add { } remove { } }
        public IReadOnlyList<ShortcutRegistrationResult> Registrations => [];
        public void Attach(nint windowHandle) { }
        public void Refresh(IEnumerable<ShortcutBinding> bindings) { }
        public bool TryGetInAppAction(ShortcutGesture gesture, out string action) { action = string.Empty; return false; }
        public void Dispose() { }
    }

    private sealed class DiagMetadataEditService : IMetadataEditService
    {
        public Task<MetadataEditResult> ApplyAsync(Track track, MetadataEditPatch patch, MetadataWriteMode mode, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RestoreAsync(MetadataEditResult result, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class DiagMetadataMatchService : IMetadataMatchService
    {
        public Task<IReadOnlyList<MetadataMatch>> SearchAsync(Track track, MetadataMatchProvider provider, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<MetadataMatch>>([]);
        public Task<ArtistProfile?> GetArtistProfileAsync(string artist, MetadataMatchProvider provider, CancellationToken cancellationToken = default) => Task.FromResult<ArtistProfile?>(null);
    }

    private sealed class DiagPlaylistFileService : IPlaylistFileService
    {
        public PlaylistImportReport? LastImportReport => null;
        public Task<long> ImportAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult(0L);
        public Task ExportAsync(long playlistId, string path, PlaylistFormat format, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class DiagPlaylistBackupService : IPlaylistBackupService
    {
        public Task BackupAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
