using System.Buffers.Binary;
using System.Text;
using Dextromethorphan.Core.Models;
using Dextromethorphan.Infrastructure.Audio;
using Dextromethorphan.Infrastructure.Audio.Dsp;
using Dextromethorphan.Infrastructure.Storage;
using Microsoft.Data.Sqlite;
using NAudio.Wave;

namespace Dextromethorphan.Tests;

public sealed class AudioEngineSafetyAndAllocationTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "dextromethorphan-audio-safety-" + Guid.NewGuid().ToString("N"));

    public AudioEngineSafetyAndAllocationTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (!Directory.Exists(_root)) return;
        for (var attempt = 0; attempt < 40; attempt++)
        {
            try
            {
                Directory.Delete(_root, recursive: true);
                return;
            }
            catch (Exception exception) when (attempt < 39 && exception is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(25);
            }
        }
    }

    [Theory]
    [InlineData(".dsf")]
    [InlineData(".dff")]
    public async Task QueueNextAsync_RejectsDsdWhenDopDisabled_AndReleasesFileHandle(string extension)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var currentPath = WritePcmWav("current-176k.wav", sampleRate: 176_400, bitsPerSample: 24, channels: 2, frames: 128);
        var nextPath = extension == ".dsf"
            ? WriteDsf("next-dsd64.dsf", dsdSampleRate: 2_822_400, channels: 2, blockSize: 16)
            : WriteDff("next-dsd64.dff", dsdSampleRate: 2_822_400, channels: 2, bytesPerChannel: 16);
        var currentTrack = MakeTrack(currentPath, "Current PCM 176k");
        var nextTrack = MakeTrack(nextPath, "Next DSD64");

        await using var engine = new WasapiAudioEngine(log: null, registerEndpointNotifications: false);
        var currentStream = new WaveFileReader(currentPath);
        var direct = new DirectGaplessWaveProvider(currentStream, currentStream, currentTrack, isDsd: false);
        engine.InstallDirectPipelineForTest(
            direct,
            currentTrack,
            new AudioOutputProfile { DsdMode = DsdMode.Disabled, PreferBitPerfect = true },
            new AudioPlaybackOptions { ReplayGainMode = ReplayGainMode.Off });

        await Assert.ThrowsAsync<NotSupportedException>(() => engine.QueueNextAsync(nextTrack, cancellationToken));

        Assert.Null(engine.ActiveNextTrackForTest);
        Assert.Null(direct.NextTrack);
        Assert.False(engine.HasIncompatibleNextForTest);

        File.Delete(nextPath);
        Assert.False(File.Exists(nextPath));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QueueNextAsync_RejectsDsdWhenDspActive_EvenWithDopEnabled(bool useCrossfade)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var currentPath = WritePcmWav("current.wav", sampleRate: 48_000, bitsPerSample: 16, channels: 2, frames: 256);
        var nextPath = WriteDsf("next-dsd.dsf", dsdSampleRate: 2_822_400, channels: 2, blockSize: 16);
        var currentTrack = MakeTrack(currentPath, "Current PCM");
        var nextTrack = MakeTrack(nextPath, "Next DSD");

        await using var engine = new WasapiAudioEngine(log: null, registerEndpointNotifications: false);
        var transition = new TransitionSampleProvider(
            new InfiniteSilenceSampleProvider(48_000, 2),
            48_000 * 2,
            initialTrack: currentTrack);
        var options = new AudioPlaybackOptions
        {
            ReplayGainMode = useCrossfade ? ReplayGainMode.Off : ReplayGainMode.Track,
            TransitionMode = useCrossfade ? TransitionMode.Crossfade : TransitionMode.Gapless,
            CrossfadeSeconds = useCrossfade ? 1 : 0
        };
        engine.InstallDspPipelineForTest(
            transition,
            currentTrack,
            new AudioOutputProfile { Mode = WasapiMode.Exclusive, DsdMode = DsdMode.Dop, PreferBitPerfect = true },
            options);

        await Assert.ThrowsAsync<NotSupportedException>(() => engine.QueueNextAsync(nextTrack, cancellationToken));

        Assert.Null(engine.ActiveNextTrackForTest);
        Assert.Null(transition.NextTrack);
        Assert.False(engine.HasIncompatibleNextForTest);

        File.Delete(nextPath);
        Assert.False(File.Exists(nextPath));
    }

    [Fact]
    public async Task QueueNextAsync_DoesNotSpliceDsdIntoSameCarrierPcmDirectPipeline_WhenDopEnabled()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var currentPath = WritePcmWav("pcm-176k-24b.wav", sampleRate: 176_400, bitsPerSample: 24, channels: 2, frames: 128);
        var nextPath = WriteDsf("dsd64.dsf", dsdSampleRate: 2_822_400, channels: 2, blockSize: 16);
        var currentTrack = MakeTrack(currentPath, "PCM 176.4/24");
        var nextTrack = MakeTrack(nextPath, "DSD64 DoP");

        await using var engine = new WasapiAudioEngine(log: null, registerEndpointNotifications: false);
        var currentStream = new WaveFileReader(currentPath);
        var direct = new DirectGaplessWaveProvider(currentStream, currentStream, currentTrack, isDsd: false);
        engine.InstallDirectPipelineForTest(
            direct,
            currentTrack,
            new AudioOutputProfile
            {
                Mode = WasapiMode.Exclusive,
                DsdMode = DsdMode.Dop,
                PreferBitPerfect = true,
                VolumeControl = VolumeControlMode.Fixed
            },
            new AudioPlaybackOptions { ReplayGainMode = ReplayGainMode.Off });

        await engine.QueueNextAsync(nextTrack, cancellationToken);

        Assert.Null(direct.NextTrack);
        Assert.True(engine.HasIncompatibleNextForTest);
        Assert.Same(nextTrack, engine.ActiveNextTrackForTest);

        await engine.DisposeAsync();
        File.Delete(nextPath);
        Assert.False(File.Exists(nextPath));
    }

    [Fact]
    public async Task QueueNextAsync_DoesNotNormalizeDsdIntoPcmDsp_WhenCurrentTrackRequiredDownmixOnly()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var currentTrack = MakeTrack(Path.Combine(_root, "multich.wav"), "Multichannel PCM");
        var dsdPath = WriteDsf("stereo-dsd64.dsf", dsdSampleRate: 2_822_400, channels: 2, blockSize: 16);
        var dsdTrack = MakeTrack(dsdPath, "Stereo DSD64");

        await using var engine = new WasapiAudioEngine(log: null, registerEndpointNotifications: false);
        var transition = new TransitionSampleProvider(
            new InfiniteSilenceSampleProvider(48_000, 2),
            48_000 * 2,
            initialTrack: currentTrack);
        engine.InstallDspPipelineForTest(
            transition,
            currentTrack,
            new AudioOutputProfile
            {
                Mode = WasapiMode.Exclusive,
                DsdMode = DsdMode.Dop,
                PreferBitPerfect = true,
                ChannelPolicy = ChannelPolicy.DownmixToStereo,
                VolumeControl = VolumeControlMode.Fixed
            },
            new AudioPlaybackOptions { ReplayGainMode = ReplayGainMode.Off });

        await engine.QueueNextAsync(dsdTrack, cancellationToken);

        Assert.Null(transition.NextTrack);
        Assert.True(engine.HasIncompatibleNextForTest);
        Assert.Same(dsdTrack, engine.ActiveNextTrackForTest);

        await engine.DisposeAsync();
        File.Delete(dsdPath);
    }

    [Fact]
    public async Task QueueNextAsync_RejectsNonStereoWhenProfileRejectsNonStereo()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var currentPath = WritePcmWav("stereo.wav", sampleRate: 48_000, bitsPerSample: 16, channels: 2, frames: 128);
        var monoPath = WritePcmWav("mono.wav", sampleRate: 48_000, bitsPerSample: 16, channels: 1, frames: 128);
        var currentTrack = MakeTrack(currentPath, "Stereo");
        var monoTrack = MakeTrack(monoPath, "Mono");

        await using var engine = new WasapiAudioEngine(log: null, registerEndpointNotifications: false);
        var currentStream = new WaveFileReader(currentPath);
        var direct = new DirectGaplessWaveProvider(currentStream, currentStream, currentTrack, isDsd: false);
        engine.InstallDirectPipelineForTest(
            direct,
            currentTrack,
            new AudioOutputProfile
            {
                ChannelPolicy = ChannelPolicy.RejectNonStereo,
                PreferBitPerfect = true,
                VolumeControl = VolumeControlMode.Fixed
            },
            new AudioPlaybackOptions { ReplayGainMode = ReplayGainMode.Off });

        await Assert.ThrowsAsync<NotSupportedException>(() => engine.QueueNextAsync(monoTrack, cancellationToken));

        Assert.Null(engine.ActiveNextTrackForTest);
        File.Delete(monoPath);
    }

    [Fact]
    public void AudioDecoderFactory_And_PcmWaveToSampleProvider_RejectDsdAndCueSegmentedDsd()
    {
        var dsfPath = WriteDsf("guard.dsf", dsdSampleRate: 2_822_400, channels: 2, blockSize: 16);
        var dffPath = WriteDff("guard.dff", dsdSampleRate: 2_822_400, channels: 2, bytesPerChannel: 16);

        using var dsfDecoded = AudioDecoderFactory.Open(MakeTrack(dsfPath, "DSF"));
        using var dffDecoded = AudioDecoderFactory.Open(MakeTrack(dffPath, "DFF"));
        var cueTrack = MakeTrack(dsfPath, "CUE DSF") with
        {
            CueSheetPath = Path.Combine(_root, "album.cue"),
            SegmentStart = TimeSpan.Zero,
            SegmentEnd = TimeSpan.FromMilliseconds(1)
        };
        using var cueDecoded = AudioDecoderFactory.Open(cueTrack);
        var target = WaveFormat.CreateIeeeFloatWaveFormat(48_000, 2);

        Assert.True(dsfDecoded.IsDsd);
        Assert.True(dffDecoded.IsDsd);
        Assert.True(cueDecoded.IsDsd);
        Assert.Throws<NotSupportedException>(() => AudioDecoderFactory.Normalize(dsfDecoded, target));
        Assert.Throws<NotSupportedException>(() => AudioDecoderFactory.Normalize(dffDecoded, target));
        Assert.Throws<NotSupportedException>(() => AudioDecoderFactory.Normalize(cueDecoded, target));
        Assert.Throws<NotSupportedException>(() => new PcmWaveToSampleProvider(dsfDecoded.Reader));
        Assert.Throws<NotSupportedException>(() => new PcmWaveToSampleProvider(dffDecoded.Reader));
        Assert.Throws<NotSupportedException>(() => new PcmWaveToSampleProvider(cueDecoded.Reader));
    }

    [Fact]
    public async Task ReplayGainAnalysisService_RejectsDsdAndDoesNotCommitPartialAlbumGain()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var wavPath = Path.Combine(_root, "pcm-track.wav");
        File.Copy(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "AudioFormats", "reference.wav"),
            wavPath);
        var dsfPath = WriteDsf("dsd-track.dsf", dsdSampleRate: 2_822_400, channels: 2, blockSize: 16);
        var dffPath = WriteDff("dsd-track.dff", dsdSampleRate: 2_822_400, channels: 2, bytesPerChannel: 16);

        var wavTrack = MakeTrack(wavPath, "PCM Track") with { Album = "Mixed Album", AlbumArtist = "Artist", TrackNumber = 1 };
        var dsfTrack = MakeTrack(dsfPath, "DSF Track") with { Album = "Mixed Album", AlbumArtist = "Artist", TrackNumber = 2 };
        var dffTrack = MakeTrack(dffPath, "DFF Track") with { Album = "Mixed Album", AlbumArtist = "Artist", TrackNumber = 3 };

        var repository = new SqliteLibraryRepository(new AppPaths(Path.Combine(_root, "rg-state")));
        await repository.InitializeAsync(cancellationToken);
        await repository.UpsertBatchAsync([wavTrack, dsfTrack, dffTrack], cancellationToken);

        await using var engine = new WasapiAudioEngine(log: null, registerEndpointNotifications: false);
        var service = new ReplayGainAnalysisService(repository, engine);

        var summary = await service.AnalyzeMissingAsync([wavTrack, dsfTrack, dffTrack], cancellationToken: cancellationToken);
        var stored = await repository.GetAllAsync(cancellationToken);

        Assert.Equal(1, summary.Analyzed);
        Assert.Equal(1, summary.Updated);
        Assert.Equal(2, summary.Failed);

        var storedWav = stored.Single(t => t.Title == "PCM Track");
        var storedDsf = stored.Single(t => t.Title == "DSF Track");
        var storedDff = stored.Single(t => t.Title == "DFF Track");
        Assert.NotNull(storedWav.ReplayGainTrackDb);
        Assert.Null(storedWav.ReplayGainAlbumDb);
        Assert.Null(storedDsf.ReplayGainTrackDb);
        Assert.Null(storedDsf.ReplayGainAlbumDb);
        Assert.Null(storedDsf.ReplayPeak);
        Assert.Null(storedDff.ReplayGainTrackDb);
        Assert.Null(storedDff.ReplayGainAlbumDb);
        Assert.Null(storedDff.ReplayPeak);
    }

    [Fact]
    public async Task RejectedDecoderConstructorsAndLoadPathsDoNotLeakFileHandles()
    {
        var cancellationToken = TestContext.Current.CancellationToken;

        // Invalid DSF header after FileStream opens.
        var badDsf = Path.Combine(_root, "bad.dsf");
        await File.WriteAllBytesAsync(badDsf, Encoding.ASCII.GetBytes("NOPE1234567890"), cancellationToken);
        Assert.Throws<InvalidDataException>(() => new DsfDopWaveStream(badDsf));
        File.Delete(badDsf);

        // Invalid Ogg Opus stream after OpusHead header check opens FileStream.
        var badOpus = Path.Combine(_root, "bad.opus");
        var badOpusBytes = Encoding.ASCII.GetBytes("OggS\0\x02\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\x01\x13OpusHead\x01\x02\x00\x00\x80\xbb\0\0\0\0\0");
        await File.WriteAllBytesAsync(badOpus, badOpusBytes, cancellationToken);
        Assert.ThrowsAny<Exception>(() => new OpusWaveStream(badOpus));
        File.Delete(badOpus);

        // Invalid CUE segment wrapping a valid WAV disposes the underlying WaveFileReader.
        var cueWav = WritePcmWav("cue-fail.wav", sampleRate: 48_000, bitsPerSample: 16, channels: 2, frames: 64);
        var badCueTrack = MakeTrack(cueWav, "Bad CUE") with
        {
            CueSheetPath = Path.Combine(_root, "bad.cue"),
            SegmentStart = TimeSpan.FromSeconds(-1)
        };
        Assert.Throws<ArgumentOutOfRangeException>(() => AudioDecoderFactory.Open(badCueTrack));
        File.Delete(cueWav);

        // LoadAsync policy rejection disposes decoded stream.
        var dsfPath = WriteDsf("rejected-load.dsf", dsdSampleRate: 2_822_400, channels: 2, blockSize: 16);
        await using var engine = new WasapiAudioEngine(log: null, registerEndpointNotifications: false);
        await Assert.ThrowsAsync<NotSupportedException>(() => engine.LoadAsync(MakeTrack(dsfPath, "Rejected DSF"), cancellationToken));
        File.Delete(dsfPath);
    }

    [Fact]
    public async Task OnPipelineSourceChanged_PreservesTransitionedMetadataUnderConcurrentQueueNextAndNullClear()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var pathA = WritePcmWav("trackA.wav", 48_000, 16, 2, 16);
        var pathB = WritePcmWav("trackB.wav", 48_000, 16, 2, 16);
        var pathC = WritePcmWav("trackC.wav", 48_000, 16, 2, 16);
        var trackA = MakeTrack(pathA, "Track A");
        var trackB = MakeTrack(pathB, "Track B");
        var trackC = MakeTrack(pathC, "Track C");

        await using var engine = new WasapiAudioEngine(log: null, registerEndpointNotifications: false);
        var streamA = new WaveFileReader(pathA);
        var direct = new DirectGaplessWaveProvider(streamA, streamA, trackA, isDsd: false);
        var transitions = new List<TrackTransitionedEventArgs>();
        engine.TrackTransitioned += (_, args) =>
        {
            // Callback must never block on _gate and Snapshot.Track must already match transitioned target.
            Assert.Same(args.Current, engine.Snapshot.Track);
            transitions.Add(args);
        };
        engine.InstallDirectPipelineForTest(
            direct,
            trackA,
            new AudioOutputProfile { PreferBitPerfect = true, VolumeControl = VolumeControlMode.Fixed },
            new AudioPlaybackOptions { ReplayGainMode = ReplayGainMode.Off });

        await engine.QueueNextAsync(trackB, cancellationToken);

        // Drain Track A across the boundary into Track B, then clear queue, then queue C and drain B -> C.
        var buffer = new byte[128];
        while (transitions.Count == 0)
        {
            var read = direct.Read(buffer, 0, buffer.Length);
            if (read == 0) break;
        }

        Assert.Single(transitions);
        Assert.Same(trackA, transitions[0].Previous);
        Assert.Same(trackB, transitions[0].Current);
        Assert.Same(trackB, engine.Snapshot.Track);
        Assert.Null(engine.ActiveNextTrackForTest);

        await engine.QueueNextAsync(trackC, cancellationToken);
        Assert.Same(trackC, engine.ActiveNextTrackForTest);

        while (transitions.Count == 1)
        {
            var read = direct.Read(buffer, 0, buffer.Length);
            if (read == 0) break;
        }

        Assert.Equal(2, transitions.Count);
        Assert.Same(trackB, transitions[1].Previous);
        Assert.Same(trackC, transitions[1].Current);
        Assert.Same(trackC, engine.Snapshot.Track);
    }

    [Fact]
    public async Task QueueNextAsync_NullClear_AfterSwitchOrBeforeSwitch_NeverDropsTrackTransitioned()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var pathA = WritePcmWav("clearA.wav", 48_000, 16, 2, 16);
        var pathB = WritePcmWav("clearB.wav", 48_000, 16, 2, 16);
        var trackA = MakeTrack(pathA, "Clear A");
        var trackB = MakeTrack(pathB, "Clear B");

        await using var engine = new WasapiAudioEngine(log: null, registerEndpointNotifications: false);
        var streamA = new WaveFileReader(pathA);
        var direct = new DirectGaplessWaveProvider(streamA, streamA, trackA, isDsd: false);
        var transitions = new List<TrackTransitionedEventArgs>();
        engine.TrackTransitioned += (_, args) => transitions.Add(args);
        engine.InstallDirectPipelineForTest(
            direct,
            trackA,
            new AudioOutputProfile { PreferBitPerfect = true, VolumeControl = VolumeControlMode.Fixed },
            new AudioPlaybackOptions { ReplayGainMode = ReplayGainMode.Off });

        await engine.QueueNextAsync(trackB, cancellationToken);

        // Drain A -> B, then clear next.
        var buffer = new byte[128];
        Assert.Equal(buffer.Length, direct.Read(buffer, 0, buffer.Length));
        await engine.QueueNextAsync(null, cancellationToken);

        var transition = Assert.Single(transitions);
        Assert.Same(trackA, transition.Previous);
        Assert.Same(trackB, transition.Current);
        Assert.Same(trackB, engine.Snapshot.Track);
        Assert.Null(engine.ActiveNextTrackForTest);
    }

    [Fact]
    public async Task TransitionSampleProvider_ConcurrentQueueNextAndRead_KeepsContiguousMetadataAndNeverDeadlocks()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var track0 = MakeTrack(Path.Combine(_root, "t0.wav"), "Track 0");
        using var transition = new TransitionSampleProvider(
            new FixedBlockSampleProvider(0.1f, 48_000, 2, 960),
            960,
            crossfadeSeconds: 0,
            initialTrack: track0);

        await using var engine = new WasapiAudioEngine(log: null, registerEndpointNotifications: false);
        var observed = new List<TrackTransitionedEventArgs>();
        var gateLock = new object();
        engine.TrackTransitioned += (_, args) =>
        {
            lock (gateLock) observed.Add(args);
            Assert.Same(args.Current, engine.Snapshot.Track);
        };
        engine.InstallDspPipelineForTest(
            transition,
            track0,
            new AudioOutputProfile { PreferBitPerfect = false },
            new AudioPlaybackOptions { ReplayGainMode = ReplayGainMode.Off });

        var tracks = Enumerable.Range(1, 30)
            .Select(i => MakeTrack(WritePcmWav($"seq-{i}.wav", 48_000, 16, 2, 160), $"Track {i}"))
            .ToArray();

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var readerTask = Task.Run(() =>
        {
            var buf = new float[256];
            while (!stop.IsCancellationRequested)
            {
                transition.Read(buf, 0, buf.Length);
                Thread.Yield();
            }
        }, cancellationToken);

        for (var i = 0; i < tracks.Length; i++)
        {
            await engine.QueueNextAsync(tracks[i], cancellationToken);
            if ((i & 1) == 0)
                await engine.SetPlaybackOptionsAsync(new AudioPlaybackOptions { ReplayGainMode = ReplayGainMode.Track }, cancellationToken);
            else
                await engine.QueueNextAsync(null, cancellationToken);
        }

        await engine.QueueNextAsync(tracks[^1], cancellationToken);
        await Task.Delay(50, cancellationToken);
        stop.Cancel();
        await readerTask;

        lock (gateLock)
        {
            for (var i = 1; i < observed.Count; i++)
                Assert.Same(observed[i - 1].Current, observed[i].Previous);
        }
    }

    [Fact]
    public void AudioVisualizationTapWaveProvider_Read_DoesNotAllocateAfterWarmup()
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(48_000, 2);
        var source = new RepeatingFloatWaveProvider(format, 0.25f);
        var tap = new AudioVisualizationTapWaveProvider(source) { Enabled = true };
        var buffer = new byte[1024 * format.BlockAlign];

        // Warmup
        for (var i = 0; i < 4; i++)
            tap.Read(buffer, 0, buffer.Length);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 500; i++)
            tap.Read(buffer, 0, buffer.Length);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
        var measurement = tap.Measurement;
        Assert.True(measurement.Available);
        Assert.Equal(504 * 1024, measurement.Frames);
        Assert.Equal(0.25, measurement.Rms, 6);
        Assert.Equal(0.25, measurement.Peak, 6);
    }

    [Fact]
    public void TransitionSampleProvider_Read_And_IsOverlapping_DoNotAllocateAfterWarmup()
    {
        using var transition = new TransitionSampleProvider(
            new InfiniteAmplitudeSampleProvider(48_000, 2, 0.4f),
            48_000 * 2 * 2,
            crossfadeSeconds: 1);
        transition.QueueNext(new InfiniteAmplitudeSampleProvider(48_000, 2, 0.2f), 48_000 * 2 * 2);
        var buffer = new float[1024];

        // Warmup steady state and buffers
        for (var i = 0; i < 4; i++)
            transition.Read(buffer, 0, buffer.Length);

        var beforeSteady = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 50; i++)
        {
            transition.Read(buffer, 0, buffer.Length);
            _ = transition.IsOverlapping;
        }
        var steadyAllocated = GC.GetAllocatedBytesForCurrentThread() - beforeSteady;
        Assert.Equal(0, steadyAllocated);
        Assert.False(transition.Measurement.Overlapping);

        // Advance into the 1-second overlap window and warm up a full-size crossfade read.
        while (!transition.IsOverlapping)
            transition.Read(buffer, 0, buffer.Length);
        transition.Read(buffer, 0, buffer.Length);

        var beforeOverlap = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 20; i++)
        {
            transition.Read(buffer, 0, buffer.Length);
            _ = transition.IsOverlapping;
        }
        var overlapAllocated = GC.GetAllocatedBytesForCurrentThread() - beforeOverlap;
        Assert.Equal(0, overlapAllocated);
        var measurement = transition.Measurement;
        Assert.True(measurement.Overlapping);
        Assert.True(measurement.OutgoingRms > 0);
        Assert.True(measurement.IncomingRms > 0);
    }

    [Fact]
    public async Task MeasurementReaders_ObserveCoherentFieldsUnderConcurrentCallbackWrites()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var format = WaveFormat.CreateIeeeFloatWaveFormat(48_000, 2);
        var source = new AlternatingBlockFloatWaveProvider(format, 0.2f, 0.8f);
        var tap = new AudioVisualizationTapWaveProvider(source);

        using var transition = new TransitionSampleProvider(
            new InfiniteAmplitudeSampleProvider(48_000, 2, 0.5f),
            48_000 * 2 * 1000,
            crossfadeSeconds: 1);

        var buffer = new byte[512 * format.BlockAlign];
        var floatBuffer = new float[512];
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromMilliseconds(250));

        var writer = Task.Run(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                tap.Read(buffer, 0, buffer.Length);
                transition.Read(floatBuffer, 0, floatBuffer.Length);
            }
        }, cancellationToken);

        long lastFrames = 0;
        while (!writer.IsCompleted)
        {
            var m = tap.Measurement;
            if (m.Available)
            {
                Assert.True(m.Frames >= lastFrames);
                lastFrames = m.Frames;
                // Because each Read block has uniform sample magnitude (0.2 or 0.8),
                // Peak and Rms must always come from the same block (no torn read!).
                Assert.Equal(m.Peak, m.Rms, 5);
                Assert.True(Math.Abs(m.Peak - 0.2) < 1e-5 || Math.Abs(m.Peak - 0.8) < 1e-5);
            }

            var cm = transition.Measurement;
            Assert.True(double.IsFinite(cm.OutgoingRms));
            Assert.True(double.IsFinite(cm.IncomingRms));
            Assert.True(cm.MixedFrames >= 0);
        }

        await writer;
    }

    [Theory]
    [InlineData(0d, 0d)]
    [InlineData(-1d, 0d)]
    [InlineData(double.NaN, double.NegativeInfinity)]
    public void FadeEnvelopeSampleProvider_BypassesClockCrossfadeAndPerSampleMathWhenDisabled(double fadeIn, double fadeOut)
    {
        float[] input = [0f, -0.5f, 0.75f, 1e-30f, float.NaN, 1.25f];
        var source = new FixedBlockSampleProvider(input, 48_000, 2);
        var clockCalls = 0;
        var crossfadeCalls = 0;
        var fade = new FadeEnvelopeSampleProvider(
            source,
            () => { clockCalls++; return (TimeSpan.Zero, TimeSpan.FromSeconds(10)); },
            () => { crossfadeCalls++; return false; })
        {
            FadeInSeconds = fadeIn,
            FadeOutSeconds = fadeOut
        };

        var output = new float[input.Length];
        var read = fade.Read(output, 0, output.Length);

        Assert.Equal(input.Length, read);
        Assert.Equal(0, clockCalls);
        Assert.Equal(0, crossfadeCalls);
        Assert.Equal(BitConverter.SingleToInt32Bits(input[4]), BitConverter.SingleToInt32Bits(output[4]));
        Assert.Equal(input[..4], output[..4]);
        Assert.Equal(input[5], output[5]);
    }

    [Fact]
    public void FadeEnvelopeSampleProvider_SkipsSecondClockWhenSourceReturnsZero()
    {
        var source = new FixedBlockSampleProvider([], 48_000, 2);
        var clockCalls = 0;
        var crossfadeCalls = 0;
        var fade = new FadeEnvelopeSampleProvider(
            source,
            () => { clockCalls++; return (TimeSpan.Zero, TimeSpan.FromSeconds(10)); },
            () => { crossfadeCalls++; return false; })
        {
            FadeInSeconds = 1
        };

        var read = fade.Read(new float[16], 0, 16);

        Assert.Equal(0, read);
        Assert.Equal(1, clockCalls);
        Assert.Equal(0, crossfadeCalls);
    }

    private Track MakeTrack(string path, string title) => new()
    {
        Path = path,
        Title = title,
        Artist = "Artist",
        Album = "Album",
        Duration = TimeSpan.FromSeconds(2),
        SampleRate = 48_000,
        BitsPerSample = 16,
        Channels = 2
    };

    private string WritePcmWav(string name, int sampleRate, int bitsPerSample, int channels, int frames)
    {
        var path = Path.Combine(_root, name);
        var bytesPerSample = bitsPerSample / 8;
        var dataLength = frames * channels * bytesPerSample;
        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream, Encoding.ASCII, false);
        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(36 + dataLength);
        writer.Write(Encoding.ASCII.GetBytes("WAVE"));
        writer.Write(Encoding.ASCII.GetBytes("fmt "));
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)channels);
        writer.Write(sampleRate);
        writer.Write(sampleRate * channels * bytesPerSample);
        writer.Write((short)(channels * bytesPerSample));
        writer.Write((short)bitsPerSample);
        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write(dataLength);
        writer.Write(new byte[dataLength]);
        return path;
    }

    private string WriteDsf(string name, int dsdSampleRate, int channels, int blockSize)
    {
        var path = Path.Combine(_root, name);
        var data = new byte[channels * blockSize];
        Array.Fill(data, (byte)0x69);
        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream, Encoding.ASCII, false);
        writer.Write(Encoding.ASCII.GetBytes("DSD "));
        writer.Write(28L);
        writer.Write(92L + data.Length);
        writer.Write(0L);
        writer.Write(Encoding.ASCII.GetBytes("fmt "));
        writer.Write(52L);
        writer.Write(1);
        writer.Write(0);
        writer.Write(channels);
        writer.Write(channels);
        writer.Write(dsdSampleRate);
        writer.Write(1);
        writer.Write((long)blockSize * 8);
        writer.Write(blockSize);
        writer.Write(0);
        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write(12L + data.Length);
        writer.Write(data);
        return path;
    }

    private string WriteDff(string name, int dsdSampleRate, int channels, int bytesPerChannel)
    {
        var path = Path.Combine(_root, name);
        var payload = new byte[channels * bytesPerChannel];
        Array.Fill(payload, (byte)0x69);

        using var properties = new MemoryStream();
        properties.Write(Encoding.ASCII.GetBytes("SND "));
        WriteDffChunk(properties, "FS  ", stream =>
        {
            Span<byte> b = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(b, checked((uint)dsdSampleRate));
            stream.Write(b);
        });
        WriteDffChunk(properties, "CHNL", stream =>
        {
            Span<byte> b = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(b, checked((ushort)channels));
            stream.Write(b);
            stream.Write(Encoding.ASCII.GetBytes("SLFT"));
            stream.Write(Encoding.ASCII.GetBytes("SRGT"));
        });
        WriteDffChunk(properties, "CMPR", stream =>
        {
            stream.Write(Encoding.ASCII.GetBytes("DSD "));
            stream.WriteByte(0);
        });

        using var form = new MemoryStream();
        form.Write(Encoding.ASCII.GetBytes("DSD "));
        WriteDffChunk(form, "PROP", stream =>
        {
            properties.Position = 0;
            properties.CopyTo(stream);
        });
        WriteDffChunk(form, "DSD ", stream => stream.Write(payload));

        using var file = File.Create(path);
        file.Write(Encoding.ASCII.GetBytes("FRM8"));
        Span<byte> size = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(size, checked((ulong)form.Length));
        file.Write(size);
        form.Position = 0;
        form.CopyTo(file);
        return path;
    }

    private static void WriteDffChunk(Stream destination, string id, Action<Stream> write)
    {
        using var content = new MemoryStream();
        write(content);
        destination.Write(Encoding.ASCII.GetBytes(id));
        Span<byte> size = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(size, checked((ulong)content.Length));
        destination.Write(size);
        content.Position = 0;
        content.CopyTo(destination);
        if ((content.Length & 1) != 0) destination.WriteByte(0);
    }

    private sealed class InfiniteSilenceSampleProvider(int sampleRate, int channels) : ISampleProvider
    {
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
        public int Read(float[] buffer, int offset, int count)
        {
            Array.Clear(buffer, offset, count);
            return count;
        }
    }

    private sealed class InfiniteAmplitudeSampleProvider(int sampleRate, int channels, float amplitude) : ISampleProvider
    {
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
        public int Read(float[] buffer, int offset, int count)
        {
            Array.Fill(buffer, amplitude, offset, count);
            return count;
        }
    }

    private sealed class FixedBlockSampleProvider : ISampleProvider
    {
        private readonly float[] _samples;
        private int _position;

        public FixedBlockSampleProvider(float amplitude, int sampleRate, int channels, int totalSamples)
        {
            _samples = Enumerable.Repeat(amplitude, totalSamples).ToArray();
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
        }

        public FixedBlockSampleProvider(float[] samples, int sampleRate, int channels)
        {
            _samples = samples;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            var available = Math.Min(count, _samples.Length - _position);
            if (available <= 0) return 0;
            Array.Copy(_samples, _position, buffer, offset, available);
            _position += available;
            return available;
        }
    }

    private sealed class RepeatingFloatWaveProvider(WaveFormat waveFormat, float value) : IWaveProvider
    {
        private readonly byte[] _sampleBytes = BitConverter.GetBytes(value);
        public WaveFormat WaveFormat { get; } = waveFormat;

        public int Read(byte[] buffer, int offset, int count)
        {
            var samples = count / 4;
            for (var i = 0; i < samples; i++)
                Buffer.BlockCopy(_sampleBytes, 0, buffer, offset + i * 4, 4);
            return samples * 4;
        }
    }

    private sealed class AlternatingBlockFloatWaveProvider(WaveFormat waveFormat, float first, float second) : IWaveProvider
    {
        private readonly byte[] _firstBytes = BitConverter.GetBytes(first);
        private readonly byte[] _secondBytes = BitConverter.GetBytes(second);
        private bool _flip;

        public WaveFormat WaveFormat { get; } = waveFormat;

        public int Read(byte[] buffer, int offset, int count)
        {
            var bytes = _flip ? _firstBytes : _secondBytes;
            _flip = !_flip;
            var samples = count / 4;
            for (var i = 0; i < samples; i++)
                Buffer.BlockCopy(bytes, 0, buffer, offset + i * 4, 4);
            return samples * 4;
        }
    }
}
