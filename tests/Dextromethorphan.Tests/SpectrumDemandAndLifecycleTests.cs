using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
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
using NAudio.Wave;
using PlaybackState = Dextromethorphan.Core.Models.PlaybackState;

namespace Dextromethorphan.Tests;

[Collection(WpfTestCollection.Name)]
public sealed class SpectrumDemandAndLifecycleTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(true, false, true, true, true, true, false, true, true, false, true)]
    [InlineData(false, false, true, true, true, true, false, true, true, false, false)]
    [InlineData(true, true, true, true, true, true, false, true, true, false, false)]
    [InlineData(true, false, false, true, true, true, false, true, true, false, false)]
    [InlineData(true, false, true, false, true, true, false, true, true, false, false)]
    [InlineData(true, false, true, true, false, true, false, true, true, false, false)]
    [InlineData(true, false, true, true, true, false, false, true, true, false, false)]
    [InlineData(true, false, true, true, true, true, true, true, true, false, false)]
    [InlineData(true, false, true, true, true, true, false, false, true, false, false)]
    [InlineData(true, false, true, true, true, true, false, true, false, false, false)]
    [InlineData(true, false, true, true, true, true, false, true, true, true, false)]
    public void SpectrumRenderingPolicyEvaluatesAllDemandGates(
        bool userEnabled,
        bool isSafeMode,
        bool motionAllowed,
        bool isLoaded,
        bool isVisible,
        bool hasDrawableSpace,
        bool isWindowMinimized,
        bool isPlaying,
        bool isAudioSupported,
        bool isShuttingDown,
        bool expected)
    {
        var actual = SpectrumRenderingPolicy.ShouldRender(new SpectrumDemandInputs(
            userEnabled,
            isSafeMode,
            motionAllowed,
            isLoaded,
            isVisible,
            hasDrawableSpace,
            isWindowMinimized,
            isPlaying,
            isAudioSupported,
            isShuttingDown));

        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SpectrumLifecycleStopsTimerAndSnapshotsAcrossHiddenStatesAndResumesCleanly(
        bool windowsAnimationsEnabled)
    {
        await RunOnStaDispatcherAsync(async dispatcher =>
        {
            // The lifecycle should be deterministic even on CI runners with Windows animations off.
            await using var harness = new SpectrumTestHarness(dispatcher, windowsAnimationsEnabled);
            var pcmTrack = new Track
            {
                Id = 1,
                Path = "C:\\music\\pcm.flac",
                Title = "PCM Track",
                Duration = TimeSpan.FromMinutes(3),
                SampleRate = 44_100,
                BitsPerSample = 16,
                Channels = 2,
                Codec = "FLAC"
            };
            var dsdTrack = pcmTrack with { Id = 2, Path = "C:\\music\\dsd.dsf", Codec = "DSD" };

            harness.ViewModel.AnimationsEnabled = true;
            // The full-screen view listens whatever the bar's own spectrum is set to, and lets go when it closes.
            harness.ViewModel.SetFocusViewListens(true);
            Assert.True(harness.Audio.LastVisualizationEnabled);
            Assert.False(harness.ViewModel.IsSpectrumRenderingActive);
            harness.ViewModel.SetFocusViewListens(false);
            Assert.False(harness.Audio.LastVisualizationEnabled);
            harness.ViewModel.VisualizerEnabled = true;
            Assert.True(harness.Settings.Current.VisualizerEnabled);

            var visualizer = new SpectrumVisualizer
            {
                Height = 30,
                DataContext = harness.ViewModel
            };
            visualizer.SetBinding(SpectrumVisualizer.IsActiveProperty, new Binding(nameof(MainViewModel.IsSpectrumRenderingActive)));
            visualizer.SetBinding(UIElement.VisibilityProperty, new Binding(nameof(MainViewModel.IsSpectrumSurfaceVisible))
            {
                Converter = new BooleanToVisibilityConverter()
            });

            var host = new Window
            {
                Width = 1220,
                Height = 200,
                ShowInTaskbar = false,
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Opacity = 0,
                Content = new Grid { Children = { visualizer } }
            };

            void ApplyWidth(double width)
            {
                var allowed = width >= 1220;
                harness.ViewModel.SetShellAllowsSpectrum(allowed);
                visualizer.Width = allowed ? 58 : 0;
            }

            try
            {
                ApplyWidth(1220);
                host.Show();
                await PumpDispatcherAsync(dispatcher);

                // Start playing PCM at 1220 DIPs. The Windows motion preference still wins.
                harness.Audio.RaiseStateChanged(new PlaybackSnapshot(pcmTrack, PlaybackState.Playing, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(3), 0.8, Speed: 1.25));
                await PumpDispatcherAsync(dispatcher);
                var clock = harness.ViewModel.PlaybackNow;
                Assert.True(clock.Playing);
                Assert.Equal(1, clock.Position);
                Assert.Equal(1.25, clock.Speed);
                Assert.Equal(clock, harness.ViewModel.PlaybackNow);
                Assert.True(visualizer.IsLoaded);
                Assert.True(visualizer.IsVisible);
                if (!windowsAnimationsEnabled)
                {
                    Assert.False(harness.ViewModel.IsSpectrumRenderingActive);
                    Assert.False(visualizer.IsTimerRunning);
                    Assert.False(harness.Audio.LastVisualizationEnabled);
                    harness.Audio.ResetSnapshotCount();
                    await WaitWithDispatcherAsync(dispatcher, 180);
                    Assert.Equal(0, harness.Audio.SnapshotCallCount);
                    Assert.True(harness.Settings.Current.VisualizerEnabled);
                    return;
                }

                Assert.True(harness.ViewModel.IsSpectrumRenderingActive);
                Assert.True(visualizer.IsTimerRunning);
                Assert.True(harness.Audio.LastVisualizationEnabled);

                harness.Audio.ResetSnapshotCount();
                await WaitWithDispatcherAsync(dispatcher, 180);
                var visibleSnapshots = harness.Audio.SnapshotCallCount;
                Assert.InRange(visibleSnapshots, 2, 12);

                // Shrink below breakpoint to 1219 DIPs -> zero snapshots, timer stopped, preference preserved.
                ApplyWidth(1219);
                await PumpDispatcherAsync(dispatcher);
                Assert.False(harness.ViewModel.IsSpectrumRenderingActive);
                Assert.False(visualizer.IsTimerRunning);
                Assert.False(harness.Audio.LastVisualizationEnabled);
                Assert.True(harness.Settings.Current.VisualizerEnabled);

                harness.Audio.ResetSnapshotCount();
                await WaitWithDispatcherAsync(dispatcher, 180);
                Assert.Equal(0, harness.Audio.SnapshotCallCount);

                // Restore to 1220 DIPs -> resumes cleanly with one capped timer.
                ApplyWidth(1220);
                await PumpDispatcherAsync(dispatcher);
                Assert.True(harness.ViewModel.IsSpectrumRenderingActive);
                Assert.True(visualizer.IsTimerRunning);
                Assert.True(harness.Audio.LastVisualizationEnabled);

                harness.Audio.ResetSnapshotCount();
                await WaitWithDispatcherAsync(dispatcher, 180);
                Assert.InRange(harness.Audio.SnapshotCallCount, 2, 12);

                // Minimized -> zero snapshots, timer stopped, preference preserved.
                harness.ViewModel.SetWindowMinimized(true);
                await PumpDispatcherAsync(dispatcher);
                Assert.False(harness.ViewModel.IsSpectrumRenderingActive);
                Assert.False(visualizer.IsTimerRunning);
                Assert.True(harness.Settings.Current.VisualizerEnabled);

                harness.Audio.ResetSnapshotCount();
                await WaitWithDispatcherAsync(dispatcher, 180);
                Assert.Equal(0, harness.Audio.SnapshotCallCount);

                // Restored -> resumes cleanly.
                harness.ViewModel.SetWindowMinimized(false);
                await PumpDispatcherAsync(dispatcher);
                Assert.True(harness.ViewModel.IsSpectrumRenderingActive);
                Assert.True(visualizer.IsTimerRunning);

                // Paused -> zero snapshots, timer stopped, preference preserved.
                harness.Audio.RaiseStateChanged(new PlaybackSnapshot(pcmTrack, PlaybackState.Paused, TimeSpan.FromSeconds(2), TimeSpan.FromMinutes(3), 0.8));
                await PumpDispatcherAsync(dispatcher);
                Assert.False(harness.ViewModel.PlaybackNow.Playing);
                Assert.Equal(2, harness.ViewModel.PlaybackNow.Position);
                Assert.True(harness.ViewModel.PlaybackNow.Timestamp > clock.Timestamp);
                Assert.False(harness.ViewModel.IsSpectrumRenderingActive);
                Assert.False(visualizer.IsTimerRunning);
                Assert.True(harness.Settings.Current.VisualizerEnabled);

                harness.Audio.ResetSnapshotCount();
                await WaitWithDispatcherAsync(dispatcher, 180);
                Assert.Equal(0, harness.Audio.SnapshotCallCount);

                // Resume playback, then disable visualizer -> zero snapshots.
                harness.Audio.RaiseStateChanged(new PlaybackSnapshot(pcmTrack, PlaybackState.Playing, TimeSpan.FromSeconds(3), TimeSpan.FromMinutes(3), 0.8));
                await PumpDispatcherAsync(dispatcher);
                Assert.True(harness.ViewModel.IsSpectrumRenderingActive);

                harness.ViewModel.VisualizerEnabled = false;
                await PumpDispatcherAsync(dispatcher);
                Assert.False(harness.ViewModel.IsSpectrumRenderingActive);
                Assert.False(visualizer.IsTimerRunning);

                harness.Audio.ResetSnapshotCount();
                await WaitWithDispatcherAsync(dispatcher, 180);
                Assert.Equal(0, harness.Audio.SnapshotCallCount);

                // Re-enable visualizer, switch to DoP/DSD track -> zero snapshots, preference stays true.
                harness.ViewModel.VisualizerEnabled = true;
                await PumpDispatcherAsync(dispatcher);
                Assert.True(harness.ViewModel.IsSpectrumRenderingActive);

                harness.Audio.RaiseStateChanged(new PlaybackSnapshot(dsdTrack, PlaybackState.Playing, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(3), 0.8));
                await PumpDispatcherAsync(dispatcher);
                Assert.False(harness.ViewModel.IsSpectrumRenderingActive);
                Assert.False(visualizer.IsTimerRunning);
                Assert.True(harness.Settings.Current.VisualizerEnabled);

                harness.Audio.ResetSnapshotCount();
                await WaitWithDispatcherAsync(dispatcher, 180);
                Assert.Equal(0, harness.Audio.SnapshotCallCount);
            }
            finally
            {
                host.Close();
            }
        });
    }

    [Fact]
    public void VisibleVersusHiddenAudioTapTimingShowsZeroHiddenFftAndZeroCallbackAllocations()
    {
        var source = new SineWaveProvider(44_100, 2, 1000.0);
        var tap = new AudioVisualizationTapWaveProvider(source, canAnalyze: true);
        var buffer = new byte[4096];

        // Warm-up
        tap.Enabled = true;
        for (var i = 0; i < 32; i++) tap.Read(buffer, 0, buffer.Length);
        _ = tap.Snapshot(28);

        // Visible (enabled): ~500 audio buffers + 30 FFT snapshots
        tap.Enabled = true;
        var visAllocBefore = GC.GetAllocatedBytesForCurrentThread();
        var visStart = Stopwatch.GetTimestamp();
        for (var i = 0; i < 500; i++)
        {
            tap.Read(buffer, 0, buffer.Length);
            if (i % 16 == 0) _ = tap.Snapshot(28);
        }
        var visElapsedMs = Stopwatch.GetElapsedTime(visStart).TotalMilliseconds;
        var visAlloc = GC.GetAllocatedBytesForCurrentThread() - visAllocBefore;

        // Hidden (disabled): ~500 audio buffers, 0 FFT work
        tap.Enabled = false;
        tap.Reset();
        var hidAllocBefore = GC.GetAllocatedBytesForCurrentThread();
        var hidStart = Stopwatch.GetTimestamp();
        for (var i = 0; i < 500; i++)
            tap.Read(buffer, 0, buffer.Length);
        var hidElapsedMs = Stopwatch.GetElapsedTime(hidStart).TotalMilliseconds;
        var hidAlloc = GC.GetAllocatedBytesForCurrentThread() - hidAllocBefore;

        Assert.Equal(0, hidAlloc);
        var disabledSnapshot = tap.Snapshot(28);
        Assert.Equal(0, disabledSnapshot.Peak);
        Assert.All(disabledSnapshot.Bands, band => Assert.Equal(0, band));
        output.WriteLine($"Audio tap 500 callbacks: visible(with FFT)={visElapsedMs:F3}ms alloc={visAlloc:N0}B | hidden={hidElapsedMs:F3}ms alloc={hidAlloc:N0}B");
    }

    private sealed class SineWaveProvider(int sampleRate, int channels, double frequency) : IWaveProvider
    {
        private long _sampleIndex;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);

        public int Read(byte[] buffer, int offset, int count)
        {
            var floatCount = count / 4;
            for (var i = 0; i < floatCount; i += WaveFormat.Channels)
            {
                var sample = (float)Math.Sin(2.0 * Math.PI * frequency * _sampleIndex / WaveFormat.SampleRate) * 0.5f;
                for (var c = 0; c < WaveFormat.Channels; c++)
                {
                    BitConverter.TryWriteBytes(buffer.AsSpan(offset + (i + c) * 4, 4), sample);
                }
                _sampleIndex++;
            }
            return floatCount * 4;
        }
    }

    private static Task PumpDispatcherAsync(Dispatcher dispatcher) =>
        dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background).Task;

    private static async Task WaitWithDispatcherAsync(Dispatcher dispatcher, int milliseconds)
    {
        await Task.Delay(milliseconds);
        await PumpDispatcherAsync(dispatcher);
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
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(30));
        thread.Join(TimeSpan.FromSeconds(5));
    }

    private sealed class SpectrumTestHarness : IAsyncDisposable
    {
        private readonly string _rootPath;
        private readonly HttpClient _httpClient = new();
        private readonly DeveloperDiagnostics _diagnostics = new();
        private readonly ArtworkPropertyUpdateBatcher _artworkUpdates;
        private readonly PersistentArtworkThumbnailStore _thumbnailStore;
        private readonly ArtworkImageService _artworkImages;

        public SpectrumTestHarness(Dispatcher dispatcher, bool windowsAnimationsEnabled)
        {
            _rootPath = Path.Combine(Path.GetTempPath(), "dxm-spec-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_rootPath);
            var paths = new AppPaths(_rootPath);

            Settings = new FakeSettingsService();
            Audio = new FakeAudioEngine();
            var sqliteLib = new SqliteLibraryRepository(paths, new FakeApplicationLog());
            var decoderCaps = new AudioDecoderCapabilityService();

            _artworkUpdates = new ArtworkPropertyUpdateBatcher(action => dispatcher.BeginInvoke(action), _diagnostics);
            _thumbnailStore = new PersistentArtworkThumbnailStore(paths, _diagnostics);
            _artworkImages = new ArtworkImageService(_diagnostics, _artworkUpdates, _thumbnailStore);

            ViewModel = new MainViewModel(
                Settings,
                new FakeLibraryRepository(),
                new FakePlaylistRepository(),
                new FakeLibraryScanner(),
                new FakeArtworkCache(),
                new FakeTrackMetadataReader(),
                Audio,
                new PlaybackQueue(),
                new SleepTimerService(),
                new FakeShortcutService(),
                new FakeSystemMediaTransportService(),
                new FakeApplicationLog(),
                _diagnostics,
                _artworkUpdates,
                _artworkImages,
                new DiagnosticsBundleExporter(paths, Settings, Audio, sqliteLib, decoderCaps),
                new UserDataBackupService(paths, Settings, sqliteLib),
                new DuplicateDetectionService(new FakeLibraryRepository()),
                decoderCaps,
                new ReplayGainAnalysisService(new FakeLibraryRepository(), Audio),
                new LyricsDocumentService(Settings),
                new LrclibLyricsProvider(_httpClient, paths, Settings),
                new FakeMetadataEditService(),
                new FakeMetadataMatchService(),
                new FakePlaylistFileService(),
                new FakePlaylistBackupService(),
                new WpfUiDispatcher(dispatcher),
                utcNow: null,
                spectrumWindowsAnimationsEnabled: () => windowsAnimationsEnabled);
        }

        public FakeSettingsService Settings { get; }
        public FakeAudioEngine Audio { get; }
        public MainViewModel ViewModel { get; }

        public async ValueTask DisposeAsync()
        {
            await ViewModel.ShutdownAsync();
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
        private PlaybackSnapshot _snapshot = new(null, PlaybackState.Stopped, TimeSpan.Zero, TimeSpan.Zero, 0.8);
        private int _snapshotCallCount;
        public bool LastVisualizationEnabled { get; private set; }
        public int SnapshotCallCount => Volatile.Read(ref _snapshotCallCount);
        public void ResetSnapshotCount() => Interlocked.Exchange(ref _snapshotCallCount, 0);

        public PlaybackSnapshot Snapshot => _snapshot;
        public AudioDiagnostics? Diagnostics => null;
        public event EventHandler<PlaybackSnapshot>? StateChanged;
        public event EventHandler<TrackTransitionedEventArgs>? TrackTransitioned { add { } remove { } }
        public event EventHandler? PlaybackEnded { add { } remove { } }
        public event EventHandler<AudioEndpointChangedEventArgs>? OutputDevicesChanged { add { } remove { } }

        public void RaiseStateChanged(PlaybackSnapshot snapshot)
        {
            _snapshot = snapshot;
            StateChanged?.Invoke(this, snapshot);
        }

        public void SetVisualizationEnabled(bool enabled) => LastVisualizationEnabled = enabled;
        public AudioVisualizationSnapshot GetVisualizationSnapshot(int bandCount = 40)
        {
            Interlocked.Increment(ref _snapshotCallCount);
            return AudioVisualizationSnapshot.Empty(bandCount);
        }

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
        public bool IsManagedPath(string? path) => false;
        public Task<string?> StoreAsync(string mediaPath, DateTimeOffset modifiedAt, ReadOnlyMemory<byte> artwork, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<string?> GetOrCreateAsync(string mediaPath, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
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
