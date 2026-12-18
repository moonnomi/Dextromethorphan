using System.Text;
using Dextromethorphan.Core.Models;
using Dextromethorphan.Infrastructure.Audio;
using NAudio.Wave;
using State = Dextromethorphan.Core.Models.PlaybackState;

namespace Dextromethorphan.Tests;

// Real files, decoder, DSP and public transport commands. The endpoint only pulls
// bytes into memory; Play may ask for its first packet before returning to the caller.
public sealed class AudioBoundaryAuditTests : IDisposable
{
    private const int Rate = 8000;
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("dxm-audio-boundary-");
    private readonly List<PacketSink> _outputs = [];
    private int _firstPacketFrames;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task FirstPlayingPacketAfterDspRebuildContainsTheQueuedSuccessor(bool outputChange, bool smart)
    {
        var profile = new AudioOutputProfile { PreferBitPerfect = false, VolumeControl = VolumeControlMode.Fixed };
        await using var engine = await Create(profile, smart);
        var a = Wave("out", 9000, 0);
        var b = Wave("in", 0, 11000);
        var handoffs = new List<TrackTransitionedEventArgs>();
        engine.TrackTransitioned += (_, e) => handoffs.Add(e);
        await engine.LoadAsync(a, Token);
        await engine.QueueNextAsync(b, Token);
        var nearEnd = TimeSpan.FromMilliseconds(998); // 16 source frames remain
        if (outputChange) await engine.SeekAsync(nearEnd, Token);
        await engine.PlayAsync(Token);
        _firstPacketFrames = 128;
        if (outputChange) await engine.ConfigureOutputAsync(profile, Token);
        else await engine.SeekAsync(nearEnd, Token);

        var packet = Assert.IsType<byte[]>(_outputs[^1].FirstPacket);
        Assert.Equal(_firstPacketFrames * 2 * sizeof(float), packet.Length);
        Assert.True(BitConverter.ToSingle(packet, 0) > .1f);
        Assert.True(BitConverter.ToSingle(packet, packet.Length - sizeof(float)) > .1f);
        var handoff = Assert.Single(handoffs);
        Assert.Same(a, handoff.Previous);
        Assert.Same(b, handoff.Current);
        Assert.Equal(smart, handoff.Crossfaded);
        Assert.Same(b, engine.Snapshot.Track);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SharedDopIsRejectedBeforeAnyCarrierCanReachTheMixer(bool staged)
    {
        await using var engine = await Create(new AudioOutputProfile
        {
            Mode = WasapiMode.Shared, DsdMode = DsdMode.Dop, VolumeControl = VolumeControlMode.Fixed
        });
        var dop = new Track { Title = "generated DSF", Path = Path.Combine(
            AppContext.BaseDirectory, "Fixtures", "AudioFormats", "reference.dsf") };
        if (staged) await engine.LoadAsync(Wave("pcm", 6000, 6000), Token);
        var error = await Assert.ThrowsAsync<NotSupportedException>(() =>
            staged ? engine.QueueNextAsync(dop, Token) : engine.LoadAsync(dop, Token));
        Assert.Contains("exclusive", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Null(engine.ActiveNextTrackForTest);
        Assert.Equal(staged ? 1 : 0, _outputs.Count);
    }

    [Theory]
    [InlineData(OutputFallbackPolicy.Never)]
    [InlineData(OutputFallbackPolicy.SharedMode)]
    [InlineData(OutputFallbackPolicy.SystemDefaultShared)]
    public void OnlyPcmMayUseTheConfiguredSharedFallback(OutputFallbackPolicy requested)
    {
        Assert.Equal(requested, WasapiAudioEngine.EffectiveFallbackPolicy(requested, isDsd: false));
        Assert.Equal(OutputFallbackPolicy.Never, WasapiAudioEngine.EffectiveFallbackPolicy(requested, isDsd: true));
    }

    [Theory]
    [InlineData(3, 3, true)] // IEEE float vs integer PCM with the same container size
    [InlineData(1, 12, true)] // different speaker layout, same subtype/width/channel count
    [InlineData(1, 3, false)] // identical full extensible format still joins gaplessly
    public async Task DirectGaplessDoesNotReinterpretIncomingPcm(int subtype, int speakerMask, bool mustReopen)
    {
        await using var engine = await Create(new AudioOutputProfile { VolumeControl = VolumeControlMode.Fixed });
        var a = Extensible("int32", 1, 3);
        var b = Extensible("next", subtype, speakerMask);
        await engine.LoadAsync(a, Token);
        await engine.QueueNextAsync(b, Token);
        Assert.Equal(mustReopen, engine.HasIncompatibleNextForTest);
        Assert.Same(b, engine.ActiveNextTrackForTest);
        var output = Assert.Single(_outputs);
        var packet = output.ReadFrames(Rate + 5);
        Assert.Equal((mustReopen ? Rate : Rate + 5) * 8, packet.Length);
        Assert.Same(mustReopen ? a : b, engine.Snapshot.Track);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PromotionPublishesTheNewDecoderNotTheFirstFileOnTheEndpoint(bool dsp)
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "AudioFormats");
        var a = dsp ? Wave("out", 6000, 0)
            : new Track { Path = Path.Combine(folder, "reference.wav"), Title = "WAV" };
        // Missing library metadata must not suppress the decoded duration or cause B
        // to inherit A's source format. No particular physical endpoint is required.
        var b = new Track { Path = Path.Combine(folder, "reference.flac"), Title = "FLAC" };
        await using var engine = await Create(new AudioOutputProfile
        {
            PreferBitPerfect = !dsp, VolumeControl = VolumeControlMode.Fixed
        });
        await engine.LoadAsync(a, Token);
        await engine.QueueNextAsync(b, Token);
        await engine.PlayAsync(Token);
        var first = Assert.IsType<AudioDiagnostics>(engine.Diagnostics);
        var firstRate = dsp ? Rate : 48000;
        Assert.Equal(firstRate, first.SourceFormat?.SampleRate);
        Assert.Equal("NAudio native", first.Decoder);
        var duration = engine.Snapshot.Duration;
        Assert.True(duration > TimeSpan.Zero);
        var frames = (int)(firstRate * duration.TotalSeconds) + 10;
        _outputs[0].ReadFrames(frames);
        Assert.Same(b, engine.Snapshot.Track);
        var active = Assert.IsType<AudioDiagnostics>(engine.Diagnostics);
        Assert.Equal("Managed FLAC decoder", active.Decoder);
        Assert.Equal(48000, active.SourceFormat?.SampleRate);
        Assert.Equal(first.OutputFormat, active.OutputFormat);
        Assert.Equal(TimeSpan.FromSeconds(2), engine.Snapshot.Duration);
    }

    [Fact]
    public async Task UnreadableReplacementDoesNotLeaveEngineBufferingWithNoOutput()
    {
        await using var engine = await Create(new AudioOutputProfile { VolumeControl = VolumeControlMode.Fixed });
        var good = Wave("working", 8000, -8000);
        await engine.LoadAsync(good, Token);
        await engine.PlayAsync(Token);
        var bad = good with { Path = Path.Combine(_temp.FullName, "missing.wav") };
        await Assert.ThrowsAnyAsync<IOException>(() => engine.LoadAsync(bad, Token));
        Assert.Equal(State.Faulted, engine.Snapshot.State);
        Assert.False(string.IsNullOrWhiteSpace(engine.Snapshot.Error));
        Assert.Null(engine.ActiveNextTrackForTest);
        await engine.LoadAsync(good, Token);
        await engine.PlayAsync(Token);
        Assert.Equal(State.Playing, engine.Snapshot.State);
        Assert.Null(engine.Snapshot.Error);
        Assert.NotEmpty(_outputs[^1].ReadFrames(2));
    }

    private async Task<WasapiAudioEngine> Create(AudioOutputProfile profile, bool smart = false)
    {
        var engine = new WasapiAudioEngine(null, registerEndpointNotifications: false,
            headlessOutput: () =>
            {
                var sink = new PacketSink(() => _firstPacketFrames);
                _outputs.Add(sink);
                return sink;
            });
        await engine.ConfigureOutputAsync(profile, Token);
        await engine.SetPlaybackOptionsAsync(new()
        {
            ReplayGainMode = ReplayGainMode.Off,
            TransitionMode = smart ? TransitionMode.Crossfade : TransitionMode.Gapless,
            CrossfadeSeconds = smart ? .1 : 0,
            CrossfadeShape = smart ? new() { BeforeSmartFade = SmartFadeReturnMode.Gapless } : new()
        }, Token);
        return engine;
    }

    private Track Wave(string name, short left, short right)
    {
        var path = Path.Combine(_temp.FullName, name + ".wav");
        using var wave = new WaveFileWriter(path, new WaveFormat(Rate, 16, 2));
        for (var i = 0; i < Rate; i++)
        {
            wave.WriteSample(left / 32768f);
            wave.WriteSample(right / 32768f);
        }
        return new Track { Path = path, Title = name, Duration = TimeSpan.FromSeconds(1) };
    }

    private Track Extensible(string name, int subtype, int channelMask)
    {
        var path = Path.Combine(_temp.FullName, name + ".wav");
        using var stream = File.Create(path);
        using var w = new BinaryWriter(stream, Encoding.ASCII);
        const int bytes = Rate * 8;
        w.Write("RIFF"u8); w.Write(60 + bytes); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write(40);
        w.Write((ushort)0xfffe); w.Write((ushort)2); w.Write(Rate); w.Write(Rate * 8);
        w.Write((ushort)8); w.Write((ushort)32); w.Write((ushort)22);
        w.Write((ushort)32); w.Write(channelMask);
        w.Write(new Guid($"{subtype:x8}-0000-0010-8000-00aa00389b71").ToByteArray());
        w.Write("data"u8); w.Write(bytes);
        for (var i = 0; i < Rate * 2; i++)
            w.Write(subtype == 1 ? 0x40000000 : BitConverter.SingleToInt32Bits(.25f));
        return new Track { Path = path, Title = name, Duration = TimeSpan.FromSeconds(1) };
    }

    private sealed class PacketSink(Func<int> firstPacketFrames) : IWavePlayer
    {
        private IWaveProvider _source = null!;
        public byte[]? FirstPacket { get; private set; }
        public float Volume { get; set; } = 1;
        public WaveFormat OutputWaveFormat => _source.WaveFormat;
        public NAudio.Wave.PlaybackState PlaybackState { get; private set; }
        public event EventHandler<StoppedEventArgs>? PlaybackStopped { add { } remove { } }
        public void Init(IWaveProvider source) => _source = source;
        public void Play()
        {
            PlaybackState = NAudio.Wave.PlaybackState.Playing;
            var frames = firstPacketFrames();
            if (frames > 0) FirstPacket = ReadFrames(frames);
        }
        public byte[] ReadFrames(int frames)
        {
            var bytes = new byte[frames * OutputWaveFormat.BlockAlign];
            var n = _source.Read(bytes, 0, bytes.Length);
            return n == bytes.Length ? bytes : bytes[..n];
        }
        public void Stop() => PlaybackState = NAudio.Wave.PlaybackState.Stopped;
        public void Pause() => PlaybackState = NAudio.Wave.PlaybackState.Paused;
        public void Dispose() { }
    }

    public void Dispose() => _temp.Delete(recursive: true);
}
