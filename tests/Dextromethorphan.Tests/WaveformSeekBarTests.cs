using System.Collections.Concurrent;
using System.Net.Http;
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
public sealed class WaveformSeekBarTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "DextromethorphanWaveformTests",
        Guid.NewGuid().ToString("N"));

    public WaveformSeekBarTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch { }
    }

    [Fact]
    public void PlayedBarsChangeOnlyAtTheOriginalMidpoints()
    {
        foreach (var count in new[] { 8, 71, 160, 319 })
        for (var i = 0; i < count; i++)
        {
            var midpoint = (i + .5) / count;
            Assert.Equal(i, WaveformSeekBar.PlayedCount(count, Math.BitDecrement(midpoint), 1));
            Assert.Equal(i + 1, WaveformSeekBar.PlayedCount(count, midpoint, 1));
        }
        Assert.Equal(0, WaveformSeekBar.PlayedCount(100, 2, 0));
        Assert.Equal(100, WaveformSeekBar.PlayedCount(100, 3, 2));
    }

    [Theory]
    [InlineData(3, 160, 2)]
    [InlineData(4139, 17, 1)]
    [InlineData(9703, 160, 6)]
    public void PeakBucketsMatchOriginalPerFrameCalculation(int frames, int bars, int channels)
    {
        var random = new Random(975);
        var data = Enumerable.Range(0, frames * channels).Select(_ => random.NextSingle() * 2 - 1).ToArray();
        data[0] = float.NegativeInfinity;
        data[1] = float.NaN;
        data[^1] = 1.5f;
        var expected = new float[bars];
        for (int i = 0; i < data.Length; i++)
        {
            var index = i / channels * bars / frames;
            if (float.IsFinite(data[i])) expected[index] = Math.Max(expected[index], Math.Min(1, Math.Abs(data[i])));
        }
        Assert.Equal(expected, WaveformPeakService.ComputePeaksFromSamples(data, channels, bars));
    }

    [Fact]
    public void ComputePeaksHandlesSilenceImpulseAndFullScaleExtremes()
    {
        var silence = new float[800];
        var silencePeaks = WaveformPeakService.ComputePeaksFromSamples(silence, channels: 2, barCount: 20);
        Assert.Equal(20, silencePeaks.Length);
        Assert.All(silencePeaks, p => Assert.Equal(0f, p));

        var impulse = new float[400 * 2];
        impulse[300 * 2 + 1] = -0.8f;
        var impulsePeaks = WaveformPeakService.ComputePeaksFromSamples(impulse, channels: 2, barCount: 4);
        Assert.Equal(0f, impulsePeaks[0]);
        Assert.Equal(0f, impulsePeaks[1]);
        Assert.Equal(0f, impulsePeaks[2]);
        Assert.Equal(0.8f, impulsePeaks[3], 3);

        float[] extremes = [0f, 0f, -2.5f, float.NaN, 1.0f, float.PositiveInfinity, 0.25f, -0.5f];
        var extremePeaks = WaveformPeakService.ComputePeaksFromSamples(extremes, channels: 2, barCount: 4);
        Assert.Equal(0f, extremePeaks[0]);
        Assert.Equal(1f, extremePeaks[1]);
        Assert.Equal(1f, extremePeaks[2]);
        Assert.Equal(0.5f, extremePeaks[3], 3);
    }

    [Fact]
    public async Task DecodesWavCacheHitsInvalidatesAndRecoversFromCorruption()
    {
        var ct = TestContext.Current.CancellationToken;
        var wavPath = Path.Combine(_root, "tone.wav");
        WriteTestWav(wavPath, sampleRate: 8000, seconds: 2, amplitudeForFrame: frame => frame < 8000 ? 0f : 0.5f);

        var track = MakeTrack(wavPath);
        var cacheDir = Path.Combine(_root, "waveform-cache");
        var store = new WaveformCacheStore(cacheDir);
        using var service = new WaveformPeakService(store);

        var first = await service.GetWaveformAsync(track, barCount: 32, ct);
        Assert.NotNull(first);
        Assert.Equal(32, first.Peaks.Length);
        Assert.Equal(1, service.DecodeCountForDiagnostics);
        Assert.All(first.Peaks.Take(16), p => Assert.Equal(0f, p));
        Assert.All(first.Peaks.Skip(16), p => Assert.InRange(p, 0.45f, 0.55f));
        Assert.True(File.Exists(store.GetCacheFilePath(first.CacheKey)));

        var second = await service.GetWaveformAsync(track, barCount: 32, ct);
        Assert.NotNull(second);
        Assert.Equal(1, service.DecodeCountForDiagnostics);

        using var coldService = new WaveformPeakService(new WaveformCacheStore(cacheDir));
        var diskHit = await coldService.GetWaveformAsync(track, barCount: 32, ct);
        Assert.NotNull(diskHit);
        Assert.Equal(0, coldService.DecodeCountForDiagnostics);
        Assert.Equal(first.Peaks, diskHit.Peaks);

        // Corrupt cache file -> fresh service detects corruption on disk, deletes it, & recomputes cleanly.
        var cacheFile = store.GetCacheFilePath(first.CacheKey);
        await File.WriteAllBytesAsync(cacheFile, [1, 2, 3, 4, 5], ct);
        using var recoveryService = new WaveformPeakService(new WaveformCacheStore(cacheDir));
        var recovered = await recoveryService.GetWaveformAsync(track, barCount: 32, ct);
        Assert.NotNull(recovered);
        Assert.Equal(1, recoveryService.DecodeCountForDiagnostics);
        Assert.Equal(first.Peaks, recovered.Peaks);

        // File content/size/timestamp change invalidates key & recomputes.
        WriteTestWav(wavPath, sampleRate: 8000, seconds: 2, amplitudeForFrame: frame => frame < 8000 ? 0.9f : 0f);
        File.SetLastWriteTimeUtc(wavPath, DateTime.UtcNow.AddSeconds(5));
        var invalidated = await recoveryService.GetWaveformAsync(track, barCount: 32, ct);
        Assert.NotNull(invalidated);
        Assert.NotEqual(first.CacheKey, invalidated.CacheKey);
        Assert.Equal(2, recoveryService.DecodeCountForDiagnostics);
        Assert.All(invalidated.Peaks.Take(16), p => Assert.InRange(p, 0.85f, 0.95f));
        Assert.All(invalidated.Peaks.Skip(16), p => Assert.Equal(0f, p));
    }

    [Fact]
    public async Task HonorsCueSegmentBoundsAndExcludesDsdTracks()
    {
        var ct = TestContext.Current.CancellationToken;
        var wavPath = Path.Combine(_root, "cue-image.wav");
        WriteTestWav(wavPath, sampleRate: 8000, seconds: 2, amplitudeForFrame: frame => frame < 8000 ? 0.1f : 0.8f);

        var cueOne = MakeTrack(wavPath) with
        {
            Path = wavPath + "#track01",
            MediaPath = wavPath,
            CueSheetPath = Path.Combine(_root, "disc.cue"),
            SegmentStart = TimeSpan.Zero,
            SegmentEnd = TimeSpan.FromSeconds(1)
        };
        var cueTwo = MakeTrack(wavPath) with
        {
            Path = wavPath + "#track02",
            MediaPath = wavPath,
            CueSheetPath = Path.Combine(_root, "disc.cue"),
            SegmentStart = TimeSpan.FromSeconds(1),
            SegmentEnd = TimeSpan.FromSeconds(2)
        };

        var paths = new AppPaths(_root);
        paths.EnsureCreated();
        using var service = new WaveformPeakService(new WaveformCacheStore(paths));

        var p1 = await service.GetWaveformAsync(cueOne, barCount: 16, ct);
        var p2 = await service.GetWaveformAsync(cueTwo, barCount: 16, ct);
        Assert.NotNull(p1);
        Assert.NotNull(p2);
        Assert.NotEqual(p1.CacheKey, p2.CacheKey);
        Assert.All(p1.Peaks, p => Assert.InRange(p, 0.05f, 0.16f));
        Assert.All(p2.Peaks, p => Assert.InRange(p, 0.72f, 0.86f));

        var dsdFile = MakeTrack(Path.Combine(_root, "track.dsf")) with { Codec = "DSD64 (DoP 1.1)" };
        var dffFile = MakeTrack(Path.Combine(_root, "track.dff"));
        Assert.Null(await service.GetWaveformAsync(dsdFile, 32, ct));
        Assert.Null(await service.GetWaveformAsync(dffFile, 32, ct));
        Assert.Equal(2, service.DecodeCountForDiagnostics);

        var portable = AppPaths.ResolveRoot(null, _root, [], markerExists: true, "ignored");
        Assert.True(portable.Portable);
        Assert.Equal(Path.Combine(portable.Root, "waveform-cache"), new AppPaths(portable.Root).WaveformCache);
    }

    [Fact]
    public void DiskCacheStorePrunesOldEntriesBeyondFileLimit()
    {
        var store = new WaveformCacheStore(Path.Combine(_root, "bounded-cache"), memoryCapacity: 2, maxDiskBytes: 1024 * 1024, maxDiskFiles: 3);
        var baseTime = DateTime.UtcNow.AddMinutes(-20);
        for (var i = 0; i < 9; i++)
        {
            var key = $"key-{i:D2}";
            store.Save(key, [0.1f, 0.2f, 0.3f, 0.4f]);
            var path = store.GetCacheFilePath(key);
            if (File.Exists(path))
                File.SetLastWriteTimeUtc(path, baseTime.AddMinutes(i));
        }

        var remaining = Directory.GetFiles(store.CacheDirectory, "*.dxwf");
        Assert.True(remaining.Length <= 3);
        Assert.True(File.Exists(store.GetCacheFilePath("key-08")));
        Assert.True(store.CachedMemoryEntryCount <= 2);
    }

    [Fact]
    public async Task CancellationAbortsDecodeAndMainViewModelHasZeroOverheadWhenDisabled()
    {
        var ct = TestContext.Current.CancellationToken;
        await RunOnStaDispatcherAsync(async dispatcher =>
        {
            var paths = new AppPaths(Path.Combine(_root, "app"));
            paths.EnsureCreated();
            var log = new NullLog();
            var settings = new InMemorySettingsService();
            var audio = new StubAudioEngine();
            var waveform = new ControllableWaveformService();
            using var http = new HttpClient();
            var diagnostics = new DeveloperDiagnostics();
            using var artworkUpdates = new ArtworkPropertyUpdateBatcher(action => dispatcher.BeginInvoke(action), diagnostics);
            var thumbnailStore = new PersistentArtworkThumbnailStore(paths, diagnostics);
            using var artworkImages = new ArtworkImageService(diagnostics, artworkUpdates, thumbnailStore);
            var sqliteLib = new SqliteLibraryRepository(paths, log);
            var decoderCaps = new AudioDecoderCapabilityService();

            var vm = new MainViewModel(
                settings,
                sqliteLib,
                new SqlitePlaylistRepository(sqliteLib),
                new StubScanner(),
                new StubArtworkCache(),
                new TagLibMetadataReader(),
                audio,
                new PlaybackQueue(),
                new SleepTimerService(),
                new StubShortcutService(),
                new StubSystemMedia(),
                log,
                diagnostics,
                artworkUpdates,
                artworkImages,
                new DiagnosticsBundleExporter(paths, settings, audio, sqliteLib, decoderCaps),
                new UserDataBackupService(paths, settings, sqliteLib),
                new DuplicateDetectionService(sqliteLib),
                decoderCaps,
                new ReplayGainAnalysisService(sqliteLib, audio),
                new LyricsDocumentService(settings),
                new LrclibLyricsProvider(http, paths, settings),
                new StubMetadataEditService(),
                new MetadataMatchService(http, paths, settings),
                new StubPlaylistFiles(),
                new StubPlaylistBackup(),
                new WpfUiDispatcher(dispatcher),
                utcNow: null,
                waveformService: waveform);

            try
            {
                await vm.InitializeShellAsync();

                Assert.False(vm.WaveformSeekBarEnabled);
                Assert.False(vm.IsWaveformSeekBarVisible);

                var trackA = MakeTrack(Path.Combine(_root, "a.wav"));
                var trackB = MakeTrack(Path.Combine(_root, "b.wav"));
                audio.RaiseStateChanged(trackA);
                await PumpDispatcherAsync(dispatcher);
                Assert.Equal(0, waveform.CallCount);
                Assert.Null(vm.CurrentWaveformPeaks);

                waveform.BlockCalls = true;
                vm.WaveformSeekBarEnabled = true;
                await WaitUntilAsync(dispatcher, () => waveform.CallCount >= 1, ct);
                audio.RaiseStateChanged(trackA with { Rating = 4, IsLoved = true });
                await PumpDispatcherAsync(dispatcher);
                Assert.Equal(1, waveform.CallCount);
                Assert.False(waveform.FirstCallCanceled);

                audio.RaiseStateChanged(trackB);
                await WaitUntilAsync(dispatcher, () => waveform.CallCount >= 2 && waveform.FirstCallCanceled, ct);

                waveform.CompleteCall(trackA.Path, [0.99f, 0.99f]);
                waveform.CompleteCall(trackB.Path, [0.25f, 0.75f]);
                await WaitUntilAsync(dispatcher, () => vm.CurrentWaveformPeaks is not null, ct);

                Assert.NotNull(vm.CurrentWaveformPeaks);
                Assert.Equal([0.25f, 0.75f], vm.CurrentWaveformPeaks);
                Assert.True(vm.IsWaveformSeekBarVisible);

                vm.WaveformSeekBarEnabled = false;
                Assert.Null(vm.CurrentWaveformPeaks);
                Assert.False(vm.IsWaveformSeekBarVisible);
            }
            finally
            {
                await vm.ShutdownAsync();
            }
        });
    }

    private static void WriteTestWav(string path, int sampleRate, int seconds, Func<int, float> amplitudeForFrame)
    {
        var totalFrames = sampleRate * seconds;
        using var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 2));
        var sampleBuf = new float[totalFrames * 2];
        for (var f = 0; f < totalFrames; f++)
        {
            var v = amplitudeForFrame(f);
            sampleBuf[f * 2] = v;
            sampleBuf[f * 2 + 1] = -v;
        }
        writer.WriteSamples(sampleBuf, 0, sampleBuf.Length);
        writer.Flush();
    }

    private static Track MakeTrack(string path) => new()
    {
        Path = path,
        Title = Path.GetFileNameWithoutExtension(path),
        Duration = TimeSpan.FromSeconds(2),
        SampleRate = 8000,
        BitsPerSample = 32,
        Channels = 2,
        Codec = "WAV"
    };

    private static async Task WaitUntilAsync(Dispatcher dispatcher, Func<bool> condition, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (!condition() && DateTimeOffset.UtcNow < deadline)
        {
            await PumpDispatcherAsync(dispatcher);
            await Task.Delay(10, ct);
        }
        await PumpDispatcherAsync(dispatcher);
        Assert.True(condition());
    }

    private static async Task PumpDispatcherAsync(Dispatcher dispatcher)
    {
        await dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
        await dispatcher.InvokeAsync(() => { }, DispatcherPriority.Input);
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
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        thread.Join(TimeSpan.FromSeconds(5));
    }

    private sealed class ControllableWaveformService : IWaveformService
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource<WaveformPeaks?>> _pending = new(StringComparer.OrdinalIgnoreCase);
        private int _callCount;
        public int CallCount => Volatile.Read(ref _callCount);
        public bool BlockCalls { get; set; }
        public bool FirstCallCanceled { get; private set; }

        public async Task<WaveformPeaks?> GetWaveformAsync(Track track, int barCount, CancellationToken cancellationToken = default)
        {
            var callNumber = Interlocked.Increment(ref _callCount);
            if (!BlockCalls)
                return new WaveformPeaks([0.5f, 0.5f], barCount, "key");

            var tcs = _pending.GetOrAdd(track.Path, _ => new TaskCompletionSource<WaveformPeaks?>(TaskCreationOptions.RunContinuationsAsynchronously));
            using var reg = cancellationToken.Register(() =>
            {
                if (callNumber == 1) FirstCallCanceled = true;
                tcs.TrySetCanceled(cancellationToken);
            });
            return await tcs.Task.ConfigureAwait(false);
        }

        public void CompleteCall(string path, float[] peaks)
        {
            if (_pending.TryGetValue(path, out var tcs))
                tcs.TrySetResult(new WaveformPeaks(peaks, peaks.Length, path));
        }

        public void InvalidateCache() { }
        public void Dispose() { }
    }

    private sealed class NullLog : IApplicationLog
    {
        public void Write(ApplicationLogLevel level, string category, string operation, IReadOnlyDictionary<string, object?>? data = null, Exception? exception = null) { }
        public Task CompleteAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class InMemorySettingsService : ISettingsService
    {
        public AppSettings Current { get; } = new();
        public event EventHandler<AppSettings>? Changed { add { } remove { } }
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SaveAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task UpdateAsync(Action<AppSettings> update, CancellationToken cancellationToken = default)
        {
            update(Current);
            return Task.CompletedTask;
        }
        public Task ResetAsync(SettingsResetScope scope, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ExportAsync(string destinationPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ImportAsync(string sourcePath, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class StubAudioEngine : IAudioEngine
    {
        public PlaybackSnapshot Snapshot { get; private set; } = new(null, PlaybackState.Stopped, TimeSpan.Zero, TimeSpan.Zero, 0.82);
        public AudioDiagnostics? Diagnostics => null;
        public event EventHandler<PlaybackSnapshot>? StateChanged;
        public event EventHandler<TrackTransitionedEventArgs>? TrackTransitioned { add { } remove { } }
        public event EventHandler? PlaybackEnded { add { } remove { } }
        public event EventHandler<AudioEndpointChangedEventArgs>? OutputDevicesChanged { add { } remove { } }
        public void RaiseStateChanged(Track track)
        {
            Snapshot = new PlaybackSnapshot(track, PlaybackState.Playing, TimeSpan.Zero, track.Duration, 0.82);
            StateChanged?.Invoke(this, Snapshot);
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

    private sealed class StubScanner : ILibraryScanner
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

    private sealed class StubArtworkCache : IArtworkCache
    {
        public bool IsManagedPath(string? path) => false;
        public Task<string?> StoreAsync(string mediaPath, DateTimeOffset modifiedAt, ReadOnlyMemory<byte> artwork, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<string?> GetOrCreateAsync(string mediaPath, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<ArtworkCacheStats> GetStatsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new ArtworkCacheStats(0, 0, 0, 0));
        public Task ClearAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PruneAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class StubShortcutService : IShortcutService
    {
        public event EventHandler<string>? ActionInvoked { add { } remove { } }
        public IReadOnlyList<ShortcutRegistrationResult> Registrations => [];
        public void Attach(nint windowHandle) { }
        public void Refresh(IEnumerable<ShortcutBinding> bindings) { }
        public bool TryGetInAppAction(ShortcutGesture gesture, out string action) { action = ""; return false; }
        public void Dispose() { }
    }

    private sealed class StubSystemMedia : ISystemMediaTransportService
    {
        public event EventHandler<MediaTransportCommandEventArgs>? CommandReceived { add { } remove { } }
        public bool IsAvailable => false;
        public string? Error => null;
        public void Attach(nint windowHandle) { }
        public void Update(PlaybackSnapshot snapshot, bool hasPrevious, bool hasNext) { }
        public void Dispose() { }
    }

    private sealed class StubMetadataEditService : IMetadataEditService
    {
        public Task<MetadataEditResult> ApplyAsync(Track track, MetadataEditPatch patch, MetadataWriteMode mode, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RestoreAsync(MetadataEditResult result, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class StubPlaylistFiles : IPlaylistFileService
    {
        public PlaylistImportReport? LastImportReport => null;
        public Task<long> ImportAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ExportAsync(long playlistId, string path, PlaylistFormat format, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class StubPlaylistBackup : IPlaylistBackupService
    {
        public Task BackupAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
