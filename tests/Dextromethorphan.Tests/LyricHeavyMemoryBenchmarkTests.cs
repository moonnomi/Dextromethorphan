using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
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
using Dextromethorphan.Infrastructure.Settings;
using Dextromethorphan.Infrastructure.Storage;

namespace Dextromethorphan.Tests;

[Collection(WpfTestCollection.Name)]
public sealed class LyricHeavyMemoryBenchmarkTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "dxm-lyric-heavy-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task MeasureLyricHeavyWorkloadAndFirstLyricDisplay()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_root);
        var paths = new AppPaths(Path.Combine(_root, "data"));
        var settings = new JsonSettingsService(paths);
        await settings.InitializeAsync(ct);

        var log = new BenchLog();
        var repo = new SqliteLibraryRepository(paths, log);
        await repo.InitializeAsync(ct);
        var playlists = new SqlitePlaylistRepository(repo);

        // Seed 10,000 tracks where EVERY track has ~1.5 KB of synced LRC lyrics (~15 MB total text).
        const int trackCount = 10_000;
        var tracks = new Track[trackCount];
        for (var i = 0; i < trackCount; i++)
        {
            var sb = new StringBuilder(1600);
            for (var line = 0; line < 30; line++)
                sb.Append($"[00:{line:D2}.00]Synthetic lyric line {line} for track {i} with realistic chorus text\n");
            tracks[i] = new Track
            {
                Path = $"C:\\synthetic\\artist{i % 100}\\album{i % 400}\\track-{i:D5}.flac",
                Title = $"Lyric Track {i:D5}",
                Artist = $"Artist {i % 100}",
                AlbumArtist = $"Artist {i % 100}",
                Album = $"Album {i % 400}",
                Genre = "Synthwave",
                TrackNumber = (i % 25) + 1,
                DiscNumber = 1,
                Year = 2026,
                Duration = TimeSpan.FromSeconds(210),
                SampleRate = 44_100,
                BitsPerSample = 16,
                Channels = 2,
                Codec = "FLAC",
                Lyrics = sb.ToString(),
                FileModifiedAt = DateTimeOffset.UtcNow,
                FileSize = 1_048_576
            };
        }
        await repo.UpsertBatchAsync(tracks, ct);
        var loadedForPlaylist = await repo.GetAllAsync(ct);
        var playlistId = await playlists.CreateManualAsync("Lyric Heavy Mix", ct);
        await playlists.AddTracksAsync(playlistId, loadedForPlaylist.Take(500).Select(t => t.Id).ToArray(), ct);
        tracks = null!;
        loadedForPlaylist = null!;

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var heapBefore = GC.GetTotalMemory(true);
        var wsBefore = Process.GetCurrentProcess().WorkingSet64;

        // Measure direct GetAllAsync browse projection allocations and retained heap.
        var browseAllocBefore = GC.GetAllocatedBytesForCurrentThread();
        var browseSwStart = Stopwatch.GetTimestamp();
        var browseLoaded = await repo.GetAllAsync(ct);
        var browseMs = Stopwatch.GetElapsedTime(browseSwStart).TotalMilliseconds;
        var browseAlloc = GC.GetAllocatedBytesForCurrentThread() - browseAllocBefore;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var browseRetained = GC.GetTotalMemory(true) - heapBefore;
        GC.KeepAlive(browseLoaded);
        browseLoaded = null!;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        await RunOnStaDispatcherAsync(async dispatcher =>
        {
            var allocBefore = GC.GetAllocatedBytesForCurrentThread();
            var startupStart = Stopwatch.GetTimestamp();

            var artwork = new ArtworkCache(paths, settings);
            var metadataReader = new TagLibMetadataReader();
            var scanner = new LibraryScanner(repo, metadataReader, artwork, paths);
            var audio = new BenchAudioEngine();
            var queue = new PlaybackQueue();
            var sleepTimer = new SleepTimerService();
            var shortcuts = new BenchShortcutService();
            var systemMedia = new BenchMediaService();
            var diagnostics = new DeveloperDiagnostics();
            var artworkUpdates = new ArtworkPropertyUpdateBatcher(a => dispatcher.BeginInvoke(a), diagnostics);
            var thumbnailStore = new PersistentArtworkThumbnailStore(paths, diagnostics);
            var artworkImages = new ArtworkImageService(diagnostics, artworkUpdates, thumbnailStore);
            var decoderCaps = new AudioDecoderCapabilityService();
            using var httpClient = new HttpClient();

            var vm = new MainViewModel(
                settings, repo, playlists, scanner, artwork, metadataReader, audio, queue,
                sleepTimer, shortcuts, systemMedia, log, diagnostics, artworkUpdates, artworkImages,
                new DiagnosticsBundleExporter(paths, settings, audio, repo, decoderCaps),
                new UserDataBackupService(paths, settings, repo),
                new DuplicateDetectionService(repo),
                decoderCaps,
                new ReplayGainAnalysisService(repo, audio),
                new LyricsDocumentService(settings),
                new LrclibLyricsProvider(httpClient, paths, settings),
                new TagLibMetadataEditService(metadataReader),
                new BenchMatchService(),
                new BenchPlaylistFiles(),
                new BenchPlaylistBackups(),
                new WpfUiDispatcher(dispatcher),
                null);

            try
            {
                await vm.InitializeShellAsync();
                await vm.InitializeLibraryAsync();
                var startupMs = Stopwatch.GetElapsedTime(startupStart).TotalMilliseconds;
                var allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;

                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                var heapAfter = GC.GetTotalMemory(true);
                var wsAfter = Process.GetCurrentProcess().WorkingSet64;

                // Measure first lyric display latency from real queue selection / playback flow.
                var target = vm.BrowseTracks.FirstOrDefault()
                    ?? (await repo.SearchAsync("Lyric Track 00001", 1, ct)).First();
                queue.Replace([target], 0);
                await dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
                var lyricStart = Stopwatch.GetTimestamp();
                vm.PlayQueueEntryCommand.Execute(vm.Queue[0]);
                var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
                while (vm.Lyrics.Count == 0 && DateTimeOffset.UtcNow < deadline)
                {
                    await Task.Delay(5, ct);
                    await dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
                }
                var firstLyricMs = Stopwatch.GetElapsedTime(lyricStart).TotalMilliseconds;

                Assert.True(vm.Lyrics.Count >= 30);

                // Verify search & playlist reads & write protection still work.
                var searchHits = await repo.SearchAsync("00042", 10, ct);
                Assert.NotEmpty(searchHits);
                var plTracks = await playlists.GetTracksAsync(playlistId, ct);
                Assert.Equal(500, plTracks.Count);

                output.WriteLine(
                    $"LYRIC-HEAVY 10k: getAll={browseMs:F1}ms getAllAlloc={browseAlloc / (1024.0 * 1024.0):F2} MiB getAllRetained={browseRetained / (1024.0 * 1024.0):F2} MiB | " +
                    $"startup={startupMs:F1}ms | heapDelta={(heapAfter - heapBefore) / (1024.0 * 1024.0):F2} MiB | wsDelta={(wsAfter - wsBefore) / (1024.0 * 1024.0):F2} MiB | " +
                    $"firstLyric={firstLyricMs:F2}ms");
            }
            finally
            {
                await vm.ShutdownAsync();
                sleepTimer.Dispose();
                artworkImages.Dispose();
                artworkUpdates.Dispose();
            }
        });
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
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
                try { await action(dispatcher); completion.TrySetResult(); }
                catch (Exception ex) { completion.TrySetException(ex); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(45));
        thread.Join(TimeSpan.FromSeconds(5));
    }

    private sealed class BenchLog : IApplicationLog
    {
        public void Write(ApplicationLogLevel level, string category, string operation, IReadOnlyDictionary<string, object?>? data = null, Exception? exception = null) { }
        public Task CompleteAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
    private sealed class BenchAudioEngine : IAudioEngine
    {
        private PlaybackSnapshot _snapshot = new(null, PlaybackState.Stopped, TimeSpan.Zero, TimeSpan.Zero, 0.8);
        public PlaybackSnapshot Snapshot => _snapshot;
        public AudioDiagnostics? Diagnostics => null;
        public event EventHandler<PlaybackSnapshot>? StateChanged;
        public event EventHandler<TrackTransitionedEventArgs>? TrackTransitioned { add { } remove { } }
        public event EventHandler? PlaybackEnded { add { } remove { } }
        public event EventHandler<AudioEndpointChangedEventArgs>? OutputDevicesChanged { add { } remove { } }
        public void RaiseStateChanged(PlaybackSnapshot snapshot) { _snapshot = snapshot; StateChanged?.Invoke(this, snapshot); }
        public Task<IReadOnlyList<AudioDeviceInfo>> GetOutputDevicesAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<AudioDeviceInfo>>([]);
        public Task<AudioDeviceCapabilities> GetDeviceCapabilitiesAsync(string deviceId, CancellationToken cancellationToken = default) => Task.FromResult(new AudioDeviceCapabilities(deviceId, "DAC", new AudioFormatInfo(44_100, 16, 2, "Pcm"), [], true));
        public Task LoadAsync(Track track, CancellationToken cancellationToken = default)
        {
            _snapshot = _snapshot with { Track = track, Duration = track.Duration, Position = TimeSpan.Zero };
            return Task.CompletedTask;
        }
        public Task QueueNextAsync(Track? track, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PlayAsync(CancellationToken cancellationToken = default)
        {
            _snapshot = _snapshot with { State = PlaybackState.Playing };
            StateChanged?.Invoke(this, _snapshot);
            return Task.CompletedTask;
        }
        public Task PauseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SeekAsync(TimeSpan position, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetVolumeAsync(double volume, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetPlaybackOptionsAsync(AudioPlaybackOptions options, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ConfigureOutputAsync(AudioOutputProfile profile, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
    private sealed class BenchMediaService : ISystemMediaTransportService
    {
        public event EventHandler<MediaTransportCommandEventArgs>? CommandReceived { add { } remove { } }
        public bool IsAvailable => false;
        public string? Error => null;
        public void Attach(nint windowHandle) { }
        public void Update(PlaybackSnapshot snapshot, bool hasPrevious, bool hasNext) { }
        public void Dispose() { }
    }
    private sealed class BenchShortcutService : IShortcutService
    {
        public event EventHandler<string>? ActionInvoked { add { } remove { } }
        public IReadOnlyList<ShortcutRegistrationResult> Registrations => [];
        public void Attach(nint windowHandle) { }
        public void Refresh(IEnumerable<ShortcutBinding> bindings) { }
        public bool TryGetInAppAction(ShortcutGesture gesture, out string action) { action = string.Empty; return false; }
        public void Dispose() { }
    }
    private sealed class BenchMatchService : IMetadataMatchService
    {
        public Task<IReadOnlyList<MetadataMatch>> SearchAsync(Track track, MetadataMatchProvider provider, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<MetadataMatch>>([]);
        public Task<ArtistProfile?> GetArtistProfileAsync(string artist, MetadataMatchProvider provider, CancellationToken cancellationToken = default) => Task.FromResult<ArtistProfile?>(null);
    }
    private sealed class BenchPlaylistFiles : IPlaylistFileService
    {
        public PlaylistImportReport? LastImportReport => null;
        public Task<long> ImportAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult(0L);
        public Task ExportAsync(long playlistId, string path, PlaylistFormat format, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
    private sealed class BenchPlaylistBackups : IPlaylistBackupService
    {
        public Task BackupAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
