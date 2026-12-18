using System.Runtime.InteropServices;
using System.Threading.Channels;
using Dextromethorphan.Core.Abstractions;
using Dextromethorphan.Core.Models;
using Dextromethorphan.Infrastructure.Audio;
using NAudio.Wave;
using State = Dextromethorphan.Core.Models.PlaybackState;

namespace Dextromethorphan.Tests;

// Only the physical output and retry clock are replaced. Samples go through the
// real WAV decoder, direct/DSP/tempo/overlap paths and normal engine commands.
public sealed class AudioTransportIntentTests : IDisposable
{
    private const int Rate = 8000;
    private readonly string _root = Directory.CreateTempSubdirectory("dxm-transport-").FullName;
    private readonly List<Endpoint> _outputs = [];
    private readonly RetryClock _clock = new();
    private bool _failNextInit;
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData("direct")]
    [InlineData("gain")]
    [InlineData("overlap")]
    [InlineData("tempo")]
    public async Task EmptyingTheQueueDropsTheDecoderAndStagedSuccessor(string mode)
    {
        await using var engine = await Engine(mode);
        var a = MakeTrack("clear-A", 1); var b = MakeTrack("clear-B", 2);
        await engine.LoadAsync(a, Token);
        await engine.QueueNextAsync(b, Token);
        await engine.PlayAsync(Token);
        var original = Assert.Single(_outputs);
        Assert.NotEmpty(original.ReadFrames(64));
        if (mode == "tempo") await engine.StopAsync(Token); // parked and active variants
        await engine.UnloadAsync(Token);
        await engine.PlayAsync(Token);
        Assert.Null(engine.Snapshot.Track);
        Assert.Equal(State.Stopped, engine.Snapshot.State);
        Assert.Equal(TimeSpan.Zero, engine.Snapshot.Position);
        Assert.Equal(TimeSpan.Zero, engine.Snapshot.Duration);
        Assert.Null(engine.Diagnostics);
        Assert.True(original.Disposed);
        Assert.Single(_outputs); // no decoder or endpoint is reopened by Play
    }

    [Theory]
    [InlineData("direct")]
    [InlineData("gain")]
    [InlineData("overlap")]
    [InlineData("tempo")]
    public async Task StopThenPlayRewindsActualSamplesWithoutPromoting(string mode)
    {
        await using var engine = await Engine(mode);
        var track = MakeTrack("A", 1);
        var staged = MakeTrack("B", 2);
        var replacement = staged with { }; // equal record, different occurrence
        var transitions = new List<Track>();
        var ended = 0;
        engine.TrackTransitioned += (_, change) => transitions.Add(change.Current);
        engine.PlaybackEnded += (_, _) => ended++;
        await engine.LoadAsync(track, Token);
        await engine.QueueNextAsync(staged, Token);
        await engine.PlayAsync(Token);
        var firstOutput = Assert.Single(_outputs);
        var firstSamples = firstOutput.ReadFrames(128);
        Assert.Contains(firstSamples, value => value != 0);
        firstOutput.ReadFrames(mode == "overlap" ? 7150 : 1700);
        Assert.True(engine.Snapshot.Position > TimeSpan.Zero);
        var delayedFailure = firstOutput.PostedStop(DeviceInvalidated());

        await engine.StopAsync(Token);
        await engine.StopAsync(Token);
        Assert.Equal(State.Stopped, engine.Snapshot.State);
        Assert.Equal(TimeSpan.Zero, engine.Snapshot.Position);
        Assert.Same(track, engine.Snapshot.Track);
        Assert.Same(staged, engine.ActiveNextTrackForTest);
        Assert.True(firstOutput.Disposed);
        Assert.Single(_outputs); // Stop itself must not open/reclaim an endpoint
        await engine.QueueNextAsync(null, Token);
        Assert.Null(engine.ActiveNextTrackForTest);
        await engine.QueueNextAsync(replacement, Token);

        await engine.PlayAsync(Token);
        Assert.Equal(State.Playing, engine.Snapshot.State);
        Assert.Equal(TimeSpan.Zero, engine.Snapshot.Position);
        var restarted = _outputs[1];
        delayedFailure(); // callback from a discarded player, delivered after replay
        Assert.Equal(State.Playing, engine.Snapshot.State);
        Assert.Same(replacement, engine.ActiveNextTrackForTest);
        Assert.Equal(firstSamples, restarted.ReadFrames(128));
        Assert.Empty(transitions);
        Assert.Equal(0, ended);
        restarted.ReadFrames(Rate + 2048);
        Assert.Same(replacement, Assert.Single(transitions));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PendingRecoveryUsesLatestSeekPauseAndQueue(bool remainPaused)
    {
        await using var engine = await Engine("direct");
        var track = MakeTrack("A", 1);
        var staged = MakeTrack("B", 2);
        await engine.LoadAsync(track, Token);
        await engine.PlayAsync(Token);
        _outputs[0].ReadFrames(Rate / 4);

        var recovery = engine.RecoverEndpointForTestAsync();
        var release = await _clock.Next();
        await engine.SeekAsync(TimeSpan.FromMilliseconds(750), Token);
        await engine.PauseAsync(Token);
        await engine.QueueNextAsync(staged, Token);
        if (!remainPaused) await engine.PlayAsync(Token);

        release.SetResult();
        await recovery.WaitAsync(Timeout, Token);
        Assert.Equal(remainPaused ? State.Paused : State.Playing, engine.Snapshot.State);
        Assert.Equal(TimeSpan.FromMilliseconds(750), engine.Snapshot.Position);
        Assert.Same(track, engine.Snapshot.Track);
        Assert.Same(staged, engine.ActiveNextTrackForTest);
        Assert.Equal(remainPaused ? 0 : 1, _outputs[1].PlayCalls);
        if (remainPaused) await engine.PlayAsync(Token);
        Assert.Equal(SampleAt(6000, 1), BitConverter.ToInt16(_outputs[1].ReadFrames(1)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopCancelsDelayedRecoveryEvenIfSameOccurrenceIsReplayed(bool replay)
    {
        await using var engine = await Engine("gain");
        var track = MakeTrack("A", 1);
        await engine.LoadAsync(track, Token);
        await engine.PlayAsync(Token);
        _outputs[0].ReadFrames(2300);
        var recovery = engine.RecoverEndpointForTestAsync();
        var release = await _clock.Next();

        await engine.StopAsync(Token);
        if (replay) await engine.PlayAsync(Token);
        release.SetResult();
        await recovery.WaitAsync(Timeout, Token);
        Assert.Equal(replay ? 2 : 1, _outputs.Count);
        Assert.Equal(replay ? State.Playing : State.Stopped, engine.Snapshot.State);
        Assert.Equal(TimeSpan.Zero, engine.Snapshot.Position);
        Assert.Same(track, engine.Snapshot.Track);
    }

    [Fact]
    public async Task ReplacingTrackDoesNotSuppressItsOwnEndpointRecovery()
    {
        await using var engine = await Engine("direct");
        var a = MakeTrack("A", 1);
        var b = MakeTrack("B", 2);
        await engine.LoadAsync(a, Token);
        await engine.PlayAsync(Token);
        _outputs[0].ReadFrames(4100);
        var first = engine.RecoverEndpointForTestAsync();
        var releaseA = await _clock.Next();
        await engine.LoadAsync(b, Token);
        await engine.SeekAsync(TimeSpan.FromMilliseconds(125), Token);
        var second = engine.RecoverEndpointForTestAsync(); // selection was paused
        var releaseB = await _clock.Next();
        releaseA.SetResult();
        await first.WaitAsync(Timeout, Token);
        Assert.Equal(2, _outputs.Count);
        Assert.Same(b, engine.Snapshot.Track);
        releaseB.SetResult();
        await second.WaitAsync(Timeout, Token);
        Assert.Equal(3, _outputs.Count);
        Assert.Equal(0, _outputs[2].PlayCalls);
        Assert.Equal(TimeSpan.FromMilliseconds(125), engine.Snapshot.Position);
        Assert.Same(b, engine.Snapshot.Track);
    }

    [Fact]
    public async Task FailedDeviceOpenRetainsLatestPositionAndSuccessorAcrossBackoff()
    {
        await using var engine = await Engine("gain");
        var track = MakeTrack("A", 1);
        var staged = MakeTrack("B", 2);
        await engine.LoadAsync(track, Token);
        await engine.PlayAsync(Token);
        _outputs[0].ReadFrames(2100);
        await engine.QueueNextAsync(staged, Token);
        var recovery = engine.RecoverEndpointForTestAsync();
        var first = await _clock.Next();
        _failNextInit = true;
        first.SetResult();
        var second = await _clock.Next();
        Assert.True(_outputs[1].Disposed);
        Assert.Same(staged, engine.ActiveNextTrackForTest);
        await engine.QueueNextAsync(null, Token);
        await engine.SeekAsync(TimeSpan.FromMilliseconds(375), Token);
        await engine.PauseAsync(Token);
        second.SetResult();
        await recovery.WaitAsync(Timeout, Token);
        Assert.Equal(State.Paused, engine.Snapshot.State);
        Assert.Equal(TimeSpan.FromMilliseconds(375), engine.Snapshot.Position);
        Assert.Null(engine.ActiveNextTrackForTest);
        Assert.Equal(0, _outputs[2].PlayCalls);
    }

    [Fact]
    public async Task PausedNativeFaultDoesNotInferPlayFromFaultedState()
    {
        await using var engine = await Engine("direct");
        var track = MakeTrack("A", 1);
        await engine.LoadAsync(track, Token);
        // Emulate a captured native PlaybackStopped callback, not a direct retry call.
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.StateChanged += (_, state) =>
        {
            if (_outputs.Count == 2 && state.State == State.Paused) recovered.TrySetResult();
        };
        _outputs[0].PostedStop(DeviceInvalidated())();
        var retry = await _clock.Next();
        retry.SetResult();
        await recovered.Task.WaitAsync(Timeout, Token);
        Assert.Equal(0, _outputs[1].PlayCalls);
        Assert.Same(track, engine.Snapshot.Track);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResumeFromSuspendHonorsInterveningUserPause(bool userPaused)
    {
        await using var engine = await Engine("direct");
        var track = MakeTrack("A", 1);
        await engine.LoadAsync(track, Token);
        await engine.PlayAsync(Token);
        await engine.PauseForSuspendAsync();
        if (userPaused) await engine.PauseAsync(Token); // deliberate pause, even if already paused
        var resume = engine.ResumeFromSuspendAsync();
        (await _clock.Next()).SetResult();
        await resume.WaitAsync(Timeout, Token);
        Assert.Equal(userPaused ? State.Paused : State.Playing, engine.Snapshot.State);
        Assert.Equal(userPaused ? 0 : 1, _outputs[1].PlayCalls);
    }

    [Fact]
    public async Task StopThenPlayRestartsDopPayloadAndMarkerSequence()
    {
        await using var engine = await Engine("direct");
        await engine.ConfigureOutputAsync(new AudioOutputProfile
        {
            Mode = WasapiMode.Exclusive, DsdMode = DsdMode.Dop, VolumeControl = VolumeControlMode.Fixed
        }, Token);
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "AudioFormats", "reference.dsf");
        var track = new Track { Title = "generated DSD corpus", Path = path };
        await engine.LoadAsync(track, Token);
        await engine.PlayAsync(Token);
        var first = _outputs[0].ReadFrames(1);
        var second = _outputs[0].ReadFrames(1);
        Assert.Equal(6, first.Length);
        Assert.Equal(0x05, first[2]);
        Assert.Equal(0xFA, second[2]);
        var duration = engine.Snapshot.Duration;
        await engine.StopAsync(Token);
        Assert.Equal(TimeSpan.Zero, engine.Snapshot.Position);
        Assert.Equal(duration, engine.Snapshot.Duration);
        await engine.PlayAsync(Token);
        Assert.Equal(first, _outputs[1].ReadFrames(1));
        Assert.Equal(second, _outputs[1].ReadFrames(1));
    }

    [Fact]
    public async Task StoppedTrackStaysStoppedThroughSuspendAndInvalidParkedPreload()
    {
        await using var engine = await Engine("gain");
        var track = MakeTrack("A", 1);
        var next = MakeTrack("B", 2);
        await engine.LoadAsync(track, Token);
        await engine.QueueNextAsync(next, Token);
        await engine.StopAsync(Token);
        await engine.PauseForSuspendAsync();
        await engine.ResumeFromSuspendAsync().WaitAsync(Timeout, Token);
        Assert.Equal(State.Stopped, engine.Snapshot.State);
        Assert.Single(_outputs);
        var dsf = new Track { Title = "not allowed in PCM DSP", Path = Path.Combine(
            AppContext.BaseDirectory, "Fixtures", "AudioFormats", "reference.dsf") };
        await Assert.ThrowsAsync<NotSupportedException>(() => engine.QueueNextAsync(dsf, Token));
        Assert.Null(engine.ActiveNextTrackForTest);
        Assert.Same(track, engine.Snapshot.Track);
    }

    [Fact]
    public async Task StopAfterGaplessPromotionReplaysThePromotedOccurrence()
    {
        await using var engine = await Engine("direct");
        var a = MakeTrack("A", 1);
        var b = MakeTrack("B", 2);
        await engine.LoadAsync(a, Token);
        await engine.QueueNextAsync(b, Token);
        await engine.PlayAsync(Token);
        _outputs[0].ReadFrames(Rate + 500);
        Assert.Same(b, engine.Snapshot.Track);
        await engine.StopAsync(Token);
        await engine.PlayAsync(Token);
        Assert.Same(b, engine.Snapshot.Track);
        Assert.Equal(SampleAt(0, 2), BitConverter.ToInt16(_outputs[1].ReadFrames(1)));
    }

    [Fact]
    public async Task SmartFadeDecodesBothRatesAndRestagesTheActualPairAfterSeek()
    {
        // Use the real decoder, analysis worker, two-deck renderer, seek path and
        // transport commands; only the WASAPI endpoint is replaced.
        var planLog = new PlanLog();
        await using var engine = await Engine("smart", planLog);
        Track Wave(string name, int rate, bool incoming)
        {
            var path = Path.Combine(_root, name + ".wav");
            using var writer = new WaveFileWriter(path, new WaveFormat(rate, 16, 2));
            var data = new short[rate * 4 * 2];
            for (var f = 0; f < rate * 4; f++)
            {
                var sec = f / (double)rate;
                var level = (incoming ? sec < .45 : sec >= 2.5) ? .007 : .65;
                data[f * 2 + (incoming ? 1 : 0)] = (short)(short.MaxValue * level * Math.Sin(2 * Math.PI * 220 * sec));
            }
            writer.WriteSamples(data, 0, data.Length);
            return new Track { Title = name, Path = path, Duration = TimeSpan.FromSeconds(4) };
        }
        var a = Wave("out", Rate, false); var b = Wave("in", Rate * 2, true);
        await engine.LoadAsync(a, Token);
        await engine.QueueNextAsync(b, Token);
        var first = await planLog.Next();
        Assert.Contains("Independent ramps", first["result"]?.ToString());
        Assert.Equal(.75, Assert.IsType<double>(first["effectiveSeconds"]));
        await engine.SeekAsync(TimeSpan.FromMilliseconds(500), Token);
        var restaged = await planLog.Next();
        Assert.Equal(b.Title, restaged["nextTitle"]);
        Assert.Equal(first["effectiveSeconds"], restaged["effectiveSeconds"]);
        var promoted = new List<TrackTransitionedEventArgs>();
        engine.TrackTransitioned += (_, e) => promoted.Add(e);
        await engine.PlayAsync(Token);
        var endpoint = _outputs[^1];
        Assert.Equal(Rate, endpoint.OutputWaveFormat.SampleRate);
        var bytes = endpoint.ReadFrames(Rate * 8);
        // 3.5s remaining + 4s next - .75s overlap. A resampler may round the last frame.
        Assert.InRange(bytes.Length / endpoint.OutputWaveFormat.BlockAlign, Rate * 27 / 4 - 2, Rate * 27 / 4 + 2);
        var transition = Assert.Single(promoted);
        Assert.True(transition.Crossfaded);
        Assert.Same(b, transition.Current);
        var activeLeft = false; var activeRight = false;
        Assert.Equal(WaveFormatEncoding.IeeeFloat, endpoint.OutputWaveFormat.Encoding);
        for (var i = 0; i + 8 <= bytes.Length; i += 8)
        {
            var left = BitConverter.ToSingle(bytes, i); var right = BitConverter.ToSingle(bytes, i + 4);
            Assert.True(float.IsFinite(left) && float.IsFinite(right));
            activeLeft |= Math.Abs(left) > .01; activeRight |= Math.Abs(right) > .01;
        }
        Assert.True(activeLeft && activeRight);
    }

    private sealed class PlanLog : IApplicationLog
    {
        private readonly Channel<IReadOnlyDictionary<string, object?>> _plans = Channel.CreateUnbounded<IReadOnlyDictionary<string, object?>>();
        public void Write(ApplicationLogLevel level, string category, string operation,
            IReadOnlyDictionary<string, object?>? data = null, Exception? exception = null)
        {
            if (operation == "boundary-plan" && data is not null) _plans.Writer.TryWrite(data);
        }
        public Task CompleteAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyDictionary<string, object?>> Next() => _plans.Reader.ReadAsync(Token).AsTask().WaitAsync(Timeout, Token);
    }

    private async Task<WasapiAudioEngine> Engine(string mode, IApplicationLog? log = null)
    {
        var engine = new WasapiAudioEngine(log, registerEndpointNotifications: false,
            headlessOutput: () =>
            {
                var output = new Endpoint(_failNextInit);
                _failNextInit = false;
                _outputs.Add(output);
                return output;
            },
            recoveryDelay: _clock.Delay);
        await engine.ConfigureOutputAsync(new AudioOutputProfile
        {
            VolumeControl = mode == "direct" ? VolumeControlMode.Fixed : VolumeControlMode.Software,
            SampleRatePolicy = SampleRatePolicy.MatchSource
        }, Token);
        await engine.SetPlaybackOptionsAsync(new AudioPlaybackOptions
        {
            ReplayGainMode = ReplayGainMode.Off,
            Speed = mode == "tempo" ? 1.1 : 1,
            TransitionMode = mode is "overlap" or "smart" ? TransitionMode.Crossfade : TransitionMode.Gapless,
            CrossfadeSeconds = mode == "smart" ? .75 : mode == "overlap" ? .25 : 0,
            CrossfadeShape = mode == "smart" ? new() { BeforeSmartFade = SmartFadeReturnMode.FixedCrossfade } : new()
        }, Token);
        return engine;
    }

    private Track MakeTrack(string name, int seed)
    {
        var path = Path.Combine(_root, name + ".wav");
        using var wav = new WaveFileWriter(path, new WaveFormat(Rate, 16, 2));
        var samples = new short[Rate * 2];
        for (var f = 0; f < Rate; f++)
            samples[f * 2] = samples[f * 2 + 1] = SampleAt(f, seed);
        wav.WriteSamples(samples, 0, samples.Length);
        return new Track { Title = name, Path = path, Duration = TimeSpan.FromSeconds(1) };
    }

    private static short SampleAt(int frame, int seed) => (short)(100 + ((frame * 37 + seed * 301) % 13000));
    private static COMException DeviceInvalidated() => new("synthetic endpoint lost", unchecked((int)0x88890004));

    private sealed class Endpoint(bool failInit) : IWavePlayer
    {
        private IWaveProvider _provider = null!;
        public bool Disposed { get; private set; }
        public int PlayCalls { get; private set; }
        public float Volume { get; set; } = 1;
        public NAudio.Wave.PlaybackState PlaybackState { get; private set; }
        public WaveFormat OutputWaveFormat => _provider.WaveFormat;
        public event EventHandler<StoppedEventArgs>? PlaybackStopped;
        public void Init(IWaveProvider provider) { _provider = provider; if (failInit) throw DeviceInvalidated(); }
        public void Play() { PlayCalls++; PlaybackState = NAudio.Wave.PlaybackState.Playing; }
        public void Stop() => PlaybackState = NAudio.Wave.PlaybackState.Stopped;
        public void Pause() => PlaybackState = NAudio.Wave.PlaybackState.Paused;
        public void Dispose() => Disposed = true;
        public Action PostedStop(Exception error)
        {
            var captured = PlaybackStopped;
            return () => captured?.Invoke(this, new StoppedEventArgs(error));
        }
        public byte[] ReadFrames(int frames)
        {
            Assert.False(Disposed);
            var buffer = new byte[frames * OutputWaveFormat.BlockAlign];
            var count = _provider.Read(buffer, 0, buffer.Length);
            return count == buffer.Length ? buffer : buffer[..count];
        }
    }

    private sealed class RetryClock
    {
        private readonly Channel<TaskCompletionSource> _waits = Channel.CreateUnbounded<TaskCompletionSource>();
        public Task Delay(TimeSpan _, CancellationToken token)
        {
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waits.Writer.TryWrite(release);
            return release.Task.WaitAsync(token);
        }
        public Task<TaskCompletionSource> Next() => _waits.Reader.ReadAsync(Token).AsTask().WaitAsync(Timeout, Token);
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(_root)) File.Delete(file);
        Directory.Delete(_root);
    }
}
