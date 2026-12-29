using Dextromethorphan.Core.Abstractions;
using Dextromethorphan.Core.Models;
using Dextromethorphan.Core.Playback;
using Dextromethorphan.Infrastructure.Audio.Dsp;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using Microsoft.Win32;
using PlaybackState = Dextromethorphan.Core.Models.PlaybackState;

namespace Dextromethorphan.Infrastructure.Audio;

public sealed class WasapiAudioEngine : IAudioEngine
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly IApplicationLog? _log;
    private readonly Timer _positionTimer;
    private readonly MMDeviceEnumerator? _endpointEnumerator;
    private readonly AudioEndpointNotificationClient? _endpointNotifications;
    private readonly bool _registeredPowerEvents;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CallbackTimingAccumulator _callbackTiming = new();
    private readonly BoundaryEnvelopeAnalyzer _boundaryAnalyzer = new();
    // Canceled analyses can still be unwinding a decoder. Keep their lifetime tied to the engine.
    private readonly List<Task> _boundaryTasks = [];
    private readonly List<Task> _retiredPipelineDrains = [];
    private CancellationTokenSource? _boundaryCancellation;
    private CancellationToken _boundaryToken;
    private string _dynamicStatus = "Dynamic crossfade: off";
    private sealed record TransitionDescription(
        string Reason, TransitionMode Mode, double Configured, double Effective,
        bool Queued, double Overlap, string? Status, string Text);

    private volatile TransitionDescription? _description;

    private string DescribeTransition(string reason, TransitionSampleProvider? transition)
    {
        var options = _options;
        var shape = options.CrossfadeShape;
        var status = shape.DynamicEnabled || shape.SmartFadeEnabled || shape.SkipTrailingSilence ? _dynamicStatus : null;
        var effective = transition?.CrossfadeSeconds ?? 0;
        var overlap = transition?.LastTransitionOverlapSeconds ?? 0;
        var queued = ActiveNextTrack is not null;
        var cached = _description;
        if (cached is not null && cached.Reason == reason && cached.Mode == options.TransitionMode
            && cached.Configured == options.CrossfadeSeconds && cached.Effective == effective
            && cached.Queued == queued && cached.Overlap == overlap && cached.Status == status)
            return cached.Text;

        var text = reason + $" · Transition: {options.TransitionMode}, configured {options.CrossfadeSeconds:0.##}s, effective {effective:0.##}s, next {(queued ? "queued" : "not queued")}, last actual overlap {overlap:0.##}s"
            + (status is null ? "" : " · " + status);
        _description = new(reason, options.TransitionMode, options.CrossfadeSeconds, effective, queued, overlap, status, text);
        return text;
    }
    private IWavePlayer? _output;
    private readonly Func<IWavePlayer>? _headlessOutput;
    private readonly Func<TimeSpan, CancellationToken, Task> _recoveryDelay;
    private readonly CancellationToken _lifetimeToken;

    // A stopped or invalidated device owns no decoder/output. These are the actual
    // occurrence objects, not copies: queue promotion needs to distinguish duplicates.
    private sealed record ParkedSource(Track Track, TimeSpan Position, TimeSpan Duration, Track? Next);
    private sealed class Recovery(bool play) { public bool Play = play; }
    private volatile ParkedSource? _parked;
    private Recovery? _recovery; // accessed under _gate
    private long _transportRevision;
    private long _suspendedPlaybackRevision = -1;
    private MMDevice? _outputDevice;
    private DirectGaplessWaveProvider? _direct;
    private TransitionSampleProvider? _transition;
    private SoundTouchSampleProvider? _tempo;
    private FadeEnvelopeSampleProvider? _fade;
    private GainLimiterSampleProvider? _gain;
    private TimingWaveProvider? _timedProvider;
    private AudioVisualizationTapWaveProvider? _visualizationTap;
    private DecodedAudio? _incompatibleNext;
    private Track? _track;
    private volatile DecodedSourceInfo? _activeSource;
    private AudioOutputProfile _profile = new();
    private AudioPlaybackOptions _options = new();
    private AudioDiagnostics? _diagnostics;
    private double _volume = 0.82;
    private PlaybackState _state = PlaybackState.Stopped;
    private string? _error;
    private volatile bool _disposed;
    private volatile bool _pipelineCompleted;
    private int _recoveryAttempts;
    private volatile bool _visualizationEnabled;
    private long _lastOutputLogTick;

    public WasapiAudioEngine(IApplicationLog? log = null)
        : this(log, registerEndpointNotifications: true)
    {
    }

    internal WasapiAudioEngine(
        IApplicationLog? log,
        bool registerEndpointNotifications,
        Func<IWavePlayer>? headlessOutput = null,
        Func<TimeSpan, CancellationToken, Task>? recoveryDelay = null)
    {
        _log = log;
        _headlessOutput = headlessOutput;
        _recoveryDelay = recoveryDelay ?? Task.Delay;
        _lifetimeToken = _lifetime.Token;
        if (registerEndpointNotifications)
        {
            _endpointEnumerator = new MMDeviceEnumerator();
            _endpointNotifications = new AudioEndpointNotificationClient(
                OnEndpointChanged);
            _endpointEnumerator.RegisterEndpointNotificationCallback(
                _endpointNotifications);
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            _registeredPowerEvents = true;
        }
        _positionTimer = new Timer(
            _ =>
        {
            if (_state is PlaybackState.Playing or PlaybackState.Buffering)
                Publish();
        },
        null,
        TimeSpan.FromMilliseconds(100),
        TimeSpan.FromMilliseconds(100));
    }

    private Track? CurrentTrack
    {
        get
        {
            if (_parked is { } parked) return parked.Track;
            var direct = _direct;
            if (direct is not null) return direct.CurrentTrack;
            var transition = _transition;
            if (transition is not null) return transition.CurrentTrack;
            return Volatile.Read(ref _track);
        }
    }

    private Track? ActiveNextTrack => _parked is { } parked ? parked.Next :
        _incompatibleNext?.Track
        ?? _direct?.NextTrack
        ?? _transition?.NextTrack;

    public PlaybackSnapshot Snapshot => new(CurrentTrack, _state, Position, Duration, _volume, _error, Diagnostics, _options.Speed, _gain?.Peak ?? 0);
    public AudioDiagnostics? Diagnostics
    {
        get
        {
            var diagnostics = _diagnostics;
            if (diagnostics is null) return null;
            var timed = _timedProvider;
            var transition = _transition;
            var tap = _visualizationTap;
            var gain = _gain;
            var source = _activeSource;
            return diagnostics with
            {
                Reason = DescribeTransition(diagnostics.Reason, transition),
                SourceFormat = source?.Format ?? diagnostics.SourceFormat,
                Decoder = source?.Decoder ?? diagnostics.Decoder,
                RecoveryAttempts = _recoveryAttempts,
                LastCallbackMilliseconds =
                    timed?.LastReadMilliseconds ?? 0,
                MaximumCallbackMilliseconds =
                    _callbackTiming.MaximumMilliseconds(timed),
                Underruns = _callbackTiming.DeadlineMisses(timed),
                OutputMeasurement = tap?.Measurement,
                CrossfadeMeasurement = transition?.Measurement,
                DspClippedSamples = gain?.ClippedSamples ?? 0,
                DspInvalidSamples = gain?.InvalidSamples ?? 0
            };
        }
    }
    public event EventHandler<PlaybackSnapshot>? StateChanged;
    public event EventHandler<TrackTransitionedEventArgs>? TrackTransitioned;
    public event EventHandler? PlaybackEnded;
    public event EventHandler<AudioEndpointChangedEventArgs>? OutputDevicesChanged;

    public void SetVisualizationEnabled(bool enabled)
    {
        _visualizationEnabled = enabled;
        if (_visualizationTap is not { } tap) return;
        tap.Enabled = enabled;
        if (!enabled) tap.Reset();
    }

    public AudioVisualizationSnapshot GetVisualizationSnapshot(int bandCount = 40)
    {
        var tap = _visualizationTap;
        return tap is null || _state != PlaybackState.Playing
            ? AudioVisualizationSnapshot.Empty(bandCount)
            : tap.Snapshot(bandCount);
    }

    public int CopyAudibleSamples(Span<float> destination)
    {
        var tap = _visualizationTap;
        return tap is not null && _state == PlaybackState.Playing && tap.TryCopyAudible(destination)
            ? tap.WaveFormat.SampleRate
            : 0;
    }

    private TimeSpan Position
    {
        get
        {
            if (_parked is { } parked) return parked.Position;
            var direct = _direct;
            if (direct is not null) return direct.Position;
            var transition = _transition;
            if (transition is null) return TimeSpan.Zero;
            return TimeSpan.FromSeconds(transition.MediaSeconds);
        }
    }
    private TimeSpan Duration => _parked?.Duration ?? _direct?.Duration ?? _activeSource?.Duration ?? CurrentTrack?.Duration ?? TimeSpan.Zero;

    public Task<IReadOnlyList<AudioDeviceInfo>> GetOutputDevicesAsync(CancellationToken cancellationToken = default)
    {
        using var enumerator = new MMDeviceEnumerator();
        using var defaultDevice = enumerator.GetDefaultAudioEndpoint(
            DataFlow.Render,
            Role.Multimedia);
        using var defaultClient = defaultDevice.AudioClient;
        var defaultId = defaultDevice.ID;
        var physical = enumerator.EnumerateAudioEndPoints(
            DataFlow.Render,
            DeviceState.Active).Select(device =>
        {
            using var client = device.AudioClient;
            return new AudioDeviceInfo(device.ID, device.FriendlyName, device.ID == defaultId, device.State.ToString(), FormatInfo(client.MixFormat).ToString());
        }).ToArray();
        IReadOnlyList<AudioDeviceInfo> devices =
        [
            new(
                "default",
                $"System default — {defaultDevice.FriendlyName}",
                true,
                defaultDevice.State.ToString(),
                FormatInfo(defaultClient.MixFormat).ToString()),
            .. physical
        ];
        return Task.FromResult(devices);
    }

    // Some drivers take several milliseconds for each of the eighty questions, so never ask on the caller's thread.
    public Task<AudioDeviceCapabilities> GetDeviceCapabilitiesAsync(string deviceId, CancellationToken cancellationToken = default) =>
        Task.Run(() => QueryDeviceCapabilities(deviceId, cancellationToken), cancellationToken);

    private AudioDeviceCapabilities QueryDeviceCapabilities(string deviceId, CancellationToken cancellationToken)
    {
        using var device = ResolveDevice(deviceId);
        using var client = device.AudioClient;
        var supported = new List<AudioFormatInfo>();
        foreach (var channels in new[] { 1, 2 })
        foreach (var rate in new[]
                 {
                     44_100, 48_000, 88_200, 96_000, 176_400, 192_000,
                     352_800, 384_000, 705_600, 768_000
                 })
        foreach (var bits in new[] { 16, 24, 32 })
        {
            cancellationToken.ThrowIfCancellationRequested();
            var format = new WaveFormat(rate, bits, channels);
            if (client.IsFormatSupported(AudioClientShareMode.Exclusive, format)) supported.Add(FormatInfo(format));
        }
        foreach (var channels in new[] { 1, 2 })
        foreach (var rate in new[]
                 {
                     44_100, 48_000, 88_200, 96_000, 176_400, 192_000,
                     352_800, 384_000, 705_600, 768_000
                 })
        {
            var format = WaveFormat.CreateIeeeFloatWaveFormat(rate, channels);
            if (client.IsFormatSupported(AudioClientShareMode.Exclusive, format)) supported.Add(FormatInfo(format));
        }
        return new AudioDeviceCapabilities(
            deviceId,
            device.FriendlyName,
            FormatInfo(client.MixFormat),
            supported
                .Distinct()
                .OrderBy(format => format.Channels)
                .ThenBy(format => format.SampleRate)
                .ThenBy(format => format.BitsPerSample)
                .ToArray(),
            supported.Count > 0);
    }

    public async Task LoadAsync(Track track, CancellationToken cancellationToken = default)
    {
        LogTransition("load-request", new Dictionary<string, object?> { ["requestedTitle"] = track.Title });
        await _gate.WaitAsync(cancellationToken);
        try
        {
            Interlocked.Increment(ref _transportRevision);
            _recovery = null;
            _parked = null;
            await LoadCoreAsync(track, TimeSpan.Zero, false, cancellationToken);
        }
        finally { _gate.Release(); Publish(); }
    }

    public async Task QueueNextAsync(Track? track, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            CancelBoundaryAnalysis();
            LogTransition("next-request", new Dictionary<string, object?> { ["requestedNextTitle"] = track?.Title });
            if (_parked is { } parked)
            {
                // Preserve QueueNext's format/DoP rejection contract even while the
                // endpoint is closed. Do not retain an open decoder just to park it.
                _parked = parked with { Next = null };
                if (track is not null)
                {
                    using var candidate = await Task.Run(() => AudioDecoderFactory.Open(track));
                    ValidateTrackPolicyAndRequiresDsp(candidate);
                    _parked = parked with { Next = track };
                }
                return;
            }
            _incompatibleNext?.Dispose();
            _incompatibleNext = null;
            if (track is null)
            {
                _direct?.QueueNext(null);
                _transition?.QueueNext(null);
                return;
            }
            await QueueNextCoreAsync(track, cancellationToken);
        }
        catch (Exception exception)
        {
            _direct?.QueueNext(null);
            _transition?.QueueNext(null);
            LogTransition("predecode-failed", new Dictionary<string, object?>
            {
                ["requestedNextTitle"] = track?.Title,
                ["errorType"] = exception.GetType().Name,
                ["message"] = exception.Message
            });
            throw;
        }
        finally { _gate.Release(); }
    }

    public async Task PlayAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            Interlocked.Increment(ref _transportRevision);
            if (_recovery is { } retry)
            {
                retry.Play = true;
                _state = PlaybackState.Buffering;
                return;
            }
            if (_parked is not null)
                await OpenParkedAsync(true, cancellationToken);
            else if (_output is not null)
            {
                _output.Play();
                _state = PlaybackState.Playing;
            }
            _error = null;
        }
        finally { _gate.Release(); Publish(); }
    }

    public async Task PauseAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            Interlocked.Increment(ref _transportRevision);
            PauseCore();
        }
        finally { _gate.Release(); Publish(); }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            Interlocked.Increment(ref _transportRevision);
            _recovery = null;
            ParkCurrent(rewind: true);
            _state = PlaybackState.Stopped;
            _error = null;
        }
        finally { _gate.Release(); Publish(); }
    }

    public async Task UnloadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            Interlocked.Increment(ref _transportRevision);
            _recovery = null;
            _parked = null;
            _pipelineCompleted = false;
            DisposePlayback();
            Volatile.Write(ref _track, null);
            _diagnostics = null;
            _state = PlaybackState.Stopped;
            _error = null;
        }
        finally { _gate.Release(); Publish(); }
    }

    public async Task SeekAsync(TimeSpan position, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            Interlocked.Increment(ref _transportRevision);
            if (_parked is { } parked)
            {
                var end = parked.Duration;
                _parked = parked with { Position = position < TimeSpan.Zero ? TimeSpan.Zero
                    : end > TimeSpan.Zero && position > end ? end : position };
            }
            else if (_direct is { } direct) await Task.Run(() => direct.Seek(position));
            else if (CurrentTrack is not null)
            {
                StopOutputForRebuild();
                var current = CurrentTrack;
                if (current is null) return;
                var wasPlaying = _state == PlaybackState.Playing;
                var next = ActiveNextTrack;
                await LoadCoreAsync(current, position, wasPlaying, cancellationToken, next);
            }
        }
        finally { _gate.Release(); Publish(); }
    }

    public async Task SetVolumeAsync(double volume, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            _volume = Math.Clamp(volume, 0, 1);
            if (UsesHardwareVolume(_profile))
            {
                using var device = ResolveDevice(_profile.DeviceId);
                device.AudioEndpointVolume.MasterVolumeLevelScalar = (float)_volume;
            }
            else if (_profile.VolumeControl == VolumeControlMode.Fixed)
            {
                if (_gain is not null) UpdateGain();
            }
            else if (_gain is not null) UpdateGain();
            else if (CurrentTrack is not null
                     && _profile.PreferBitPerfect
                     && _volume < 0.999999)
                await RebuildAtCurrentPositionAsync(cancellationToken);
        }
        finally { _gate.Release(); Publish(); }
    }

    public async Task SetPlaybackOptionsAsync(AudioPlaybackOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var effectiveVolume = EffectiveSoftwareVolume();
            var tempoSettingsChanged =
                Math.Abs(_options.Speed - options.Speed) > 0.0001
                || Math.Abs(
                    _options.PitchSemitones
                    - options.PitchSemitones) > 0.0001
                || _options.PreservePitch != options.PreservePitch;
            var requiredModeChanged =
                _options.RequiresDsp(effectiveVolume)
                != options.RequiresDsp(effectiveVolume);
            _options = options.Copy();
            CancelBoundaryAnalysis();
            _options.Speed = TuningRange.Speed(_options.Speed);
            _options.PitchSemitones = TuningRange.Pitch(_options.PitchSemitones);
            _options.CrossfadeSeconds = Math.Clamp(_options.CrossfadeSeconds, 0, 10);
            LogTransition("settings-applied");
            var needsDsp = _options.RequiresDsp(effectiveVolume);
            var wrongPipeline = _direct is not null ? needsDsp
                : requiredModeChanged && (_transition is null || !needsDsp);
            if (CurrentTrack is not null
                && (wrongPipeline
                    || tempoSettingsChanged && _direct is null
                    && !await TryRetuneAsync(cancellationToken)))
                await RebuildAtCurrentPositionAsync(cancellationToken);
            else UpdateDspParameters();
            if (ActiveNextTrack is { } queued) StartBoundaryAnalysis(queued);
        }
        finally { _gate.Release(); Publish(); }
    }

    public async Task ConfigureOutputAsync(AudioOutputProfile profile, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            _profile = profile;
            if (profile.CrossfadeSeconds > 0) { _options.TransitionMode = TransitionMode.Crossfade; _options.CrossfadeSeconds = profile.CrossfadeSeconds; }
            if (CurrentTrack is not null) await RebuildAtCurrentPositionAsync(cancellationToken);
        }
        finally { _gate.Release(); Publish(); }
    }

    // Turning a dial must be heard at once and without a gap, so the running pipeline is retuned.
    private async Task<bool> TryRetuneAsync(CancellationToken cancellationToken)
    {
        if (_transition is not { } transition
            || !transition.TryRetune(_options.Speed, _options.PitchSemitones, _options.PreservePitch, out var staleNext))
            return false;
        Volatile.Write(ref _tempo, transition.CurrentTempo);
        if (_diagnostics is { } diagnostics) _diagnostics = WithTempo(diagnostics) with { Reason = DspReason() };
        if (staleNext && ActiveNextTrack is { } next)
        {
            try { await QueueNextCoreAsync(next, cancellationToken); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                transition.QueueNext(null);
                LogTransition("predecode-failed", new Dictionary<string, object?>
                { ["requestedNextTitle"] = next.Title, ["message"] = ex.Message });
            }
        }
        return true;
    }

    private void StopOutputForRebuild()
    {
        if (_output is null) return;
        _output.PlaybackStopped -= OutputOnPlaybackStopped;
        StopRetiringOutput(_output);
    }

    private static void StopRetiringOutput(IWavePlayer output)
    {
        try { output.Stop(); }
        catch (Exception ex) when (AudioRecoveryPolicy.IsRecoverable(ex))
        {
            // The disconnected endpoint can already be stopped by Windows.
            // Still release the old player and its decoders.
        }
    }

    private async Task RebuildAtCurrentPositionAsync(CancellationToken cancellationToken)
    {
        if (_parked is not null || CurrentTrack is null) return;
        Interlocked.Increment(ref _transportRevision);
        StopOutputForRebuild();
        var current = CurrentTrack;
        if (current is null) return;
        var position = Position;
        var playing = _state == PlaybackState.Playing;
        var next = ActiveNextTrack;
        await LoadCoreAsync(current, position, playing, cancellationToken, next);
    }

    private bool ValidateTrackPolicyAndRequiresDsp(DecodedAudio decoded)
    {
        if (decoded.IsDsd && _profile.DsdMode != DsdMode.Dop)
            throw new NotSupportedException("Select DoP in this output device profile to play DSF or DFF files.");
        if (_profile.ChannelPolicy == ChannelPolicy.RejectNonStereo
            && decoded.Reader.WaveFormat.Channels != 2)
            throw new NotSupportedException(
                $"This output profile accepts stereo files only; the source has {decoded.Reader.WaveFormat.Channels} channels.");
        var requiresFormatConversion =
            _profile.SampleRatePolicy != SampleRatePolicy.MatchSource
            || _profile.BitDepthPolicy == BitDepthPolicy.Fixed
            || (_profile.ChannelPolicy == ChannelPolicy.DownmixToStereo
                && decoded.Reader.WaveFormat.Channels != 2);
        var useDsp = !_profile.PreferBitPerfect
                     || requiresFormatConversion
                     || _options.RequiresDsp(EffectiveSoftwareVolume());
        if (decoded.IsDsd && _profile.Mode != WasapiMode.Exclusive)
            throw new NotSupportedException("DSD over PCM (DoP) requires exclusive WASAPI; its carrier cannot go through the shared PCM mixer.");
        if (decoded.IsDsd && useDsp)
            throw new NotSupportedException("ReplayGain, software volume, crossfade, fades, and speed/pitch are unavailable during DoP. Use hardware volume and gapless direct mode.");
        return useDsp;
    }

    private async Task LoadCoreAsync(Track track, TimeSpan position, bool startPlaying, CancellationToken cancellationToken, Track? restage = null)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        DecodedAudio? decoded = null;
        var ownershipTransferred = false;
        var replaced = false;
        void Replace()
        {
            replaced = true;
            DisposePlayback();
            Volatile.Write(ref _track, track);
            Volatile.Write(ref _tempo, null);
            _state = PlaybackState.Buffering;
            _error = null;
            _diagnostics = null;
            _pipelineCompleted = false;
            Publish();
        }
        try
        {
            // Reading the headers and finding the position can take a while and the caller is often
            // the interface thread. The previous pipeline stays until its successor is ready, so
            // nobody sees a player without a position in between.
            decoded = await Task.Run(() => OpenAt(track, position));
            Replace();
            var isDsd = decoded.IsDsd;
            var useDsp = ValidateTrackPolicyAndRequiresDsp(decoded);
            IWaveProvider waveProvider;
            WaveFormat outputFormat;
            if (!useDsp)
            {
                _direct = new DirectGaplessWaveProvider(decoded.Reader, decoded, track, isDsd);
                ownershipTransferred = true;
                _direct.SourceChanged += OnPipelineSourceChanged;
                _direct.Completed += OnPipelineCompleted;
                waveProvider = _direct;
                outputFormat = decoded.Reader.WaveFormat;
            }
            else
            {
                var rate = ResolveTargetSampleRate(
                    decoded.Reader.WaveFormat.SampleRate);
                var channels =
                    _profile.ChannelPolicy == ChannelPolicy.DownmixToStereo
                        ? 2
                        : decoded.Reader.WaveFormat.Channels;
                var target = WaveFormat.CreateIeeeFloatWaveFormat(
                    rate,
                    channels);
                var normalized = AudioDecoderFactory.Normalize(decoded, target);
                var totalInputSamples = AudioDecoderFactory.TotalSamples(
                    decoded,
                    target);
                var initialInputSamples = (long)Math.Round(
                    decoded.Reader.CurrentTime.TotalSeconds
                    * target.SampleRate
                    * target.Channels);
                ISampleProvider processed = normalized;
                var transitionTotalSamples = totalInputSamples;
                var initialPositionSamples = initialInputSamples;
                SoundTouchSampleProvider? initialTempo = null;
                if (NeedsTempoProcessing())
                {
                    initialTempo = new SoundTouchSampleProvider(
                        normalized,
                        Math.Max(0, totalInputSamples - initialInputSamples),
                        _options.Speed,
                        _options.PitchSemitones,
                        _options.PreservePitch);
                    Volatile.Write(ref _tempo, initialTempo);
                    processed = initialTempo;
                    initialPositionSamples = AlignSamples(
                        (long)Math.Round(
                            initialInputSamples / _options.Speed),
                        target.Channels);
                    transitionTotalSamples = initialPositionSamples
                                             + initialTempo.MaximumOutputFrames
                                             * target.Channels;
                }
                _transition = new TransitionSampleProvider(
                    processed,
                    transitionTotalSamples,
                    _options.TransitionMode == TransitionMode.Crossfade
                        ? _options.CrossfadeSeconds
                        : 0,
                    decoded,
                    initialPositionSamples,
                    ReplayGainCalculator.LinearGain(track, _options),
                    track,
                    initialTempo);
                ownershipTransferred = true;
                _transition.SourceChanged += OnPipelineSourceChanged;
                _transition.Trace += OnTransitionTrace;
                _transition.Completed += OnPipelineCompleted;
                _fade = new FadeEnvelopeSampleProvider(
                    _transition,
                    () => (Position, Duration),
                    () => _transition?.IsOverlapping == true);
                _gain = new GainLimiterSampleProvider(_fade) { PreventClipping = _options.PreventClipping };
                UpdateDspParameters();
                waveProvider =
                    _profile.BitDepthPolicy == BitDepthPolicy.Fixed
                        ? new PcmSampleWaveProvider(
                            _gain,
                            NormalizeBitDepth(_profile.PreferredBitDepth))
                        : _gain.ToWaveProvider();
                outputFormat = waveProvider.WaveFormat;
            }

            _visualizationTap = new AudioVisualizationTapWaveProvider(
                waveProvider,
                canAnalyze: !isDsd)
            {
                Enabled = _visualizationEnabled,
                OutputLatency = Math.Clamp(_profile.BufferMilliseconds, 2, 300) / 1000d
            };
            waveProvider = _visualizationTap;
            _timedProvider = new TimingWaveProvider(waveProvider);
            waveProvider = _timedProvider;
            if (_headlessOutput is not null)
            {
                // Test seam replaces only the physical endpoint, not our decoder/DSP chain.
                _output = _headlessOutput();
                _output.PlaybackStopped += OutputOnPlaybackStopped;
                _output.Init(waveProvider);
                _diagnostics = BuildDiagnostics(decoded, outputFormat, useDsp, _profile.Mode, "In-memory test endpoint");
            }
            else
            {
                var effectiveOutput = ResolveEffectiveOutput(outputFormat, isDsd);
                try
                {
                    _output = CreateOutput(_profile, effectiveOutput);
                    _output.PlaybackStopped += OutputOnPlaybackStopped;
                    _output.Init(waveProvider);
                }
                catch
                {
                    if (_output is null) effectiveOutput.Device.Dispose();
                    throw;
                }
                // Never set WasapiOut.Volume here; it changes the user's Windows endpoint.
                _diagnostics = BuildDiagnostics(decoded, outputFormat, useDsp, effectiveOutput.Mode,
                    effectiveOutput.Name, effectiveOutput.Fallback, effectiveOutput.FallbackReason);
            }
            _activeSource = decoded.SourceInfo;
            // WASAPI may pull its first packet before Play returns. Seek, reconfigure
            // and recovery must all restore the exact successor before that first read.
            if (restage is not null)
            {
                try { await QueueNextCoreAsync(restage, cancellationToken); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // A missing successor must not silence the still-playable current track.
                    LogTransition("predecode-failed", new Dictionary<string, object?>
                    { ["requestedNextTitle"] = restage.Title, ["message"] = ex.Message });
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            _state = startPlaying ? PlaybackState.Playing : PlaybackState.Paused;
            LogTransition("pipeline-ready");
            if (startPlaying) _output.Play();
        }
        catch (Exception error)
        {
            if (replaced) DisposePlayback();
            else Replace();
            if (!ownershipTransferred) decoded?.Dispose();
            _state = error is OperationCanceledException ? PlaybackState.Stopped : PlaybackState.Faulted;
            _error = error is OperationCanceledException ? null : FriendlyAudioError(error);
            _diagnostics = null;
            throw;
        }
    }

    private static DecodedAudio OpenAt(Track track, TimeSpan position)
    {
        var decoded = AudioDecoderFactory.Open(track);
        try
        {
            if (position > TimeSpan.Zero)
                decoded.Reader.CurrentTime = position > decoded.Reader.TotalTime ? decoded.Reader.TotalTime : position;
            return decoded;
        }
        catch
        {
            decoded.Dispose();
            throw;
        }
    }

    private async Task QueueNextCoreAsync(Track track, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LogTransition("predecode-start", new Dictionary<string, object?> { ["requestedNextTitle"] = track.Title });
        var decoded = await Task.Run(() => AudioDecoderFactory.Open(track));
        var ownershipTransferred = false;
        try
        {
            var useDsp = ValidateTrackPolicyAndRequiresDsp(decoded);
            if (_direct is not null)
            {
                if (!useDsp && _direct.CanQueue(decoded.Reader.WaveFormat, decoded.IsDsd))
                {
                    _direct.QueueNext(decoded.Reader, decoded, track, decoded.IsDsd);
                    ownershipTransferred = true;
                }
                else
                {
                    _direct.QueueNext(null);
                    _incompatibleNext = decoded;
                    ownershipTransferred = true;
                }
            }
            else if (_transition is not null)
            {
                if (decoded.IsDsd)
                {
                    // Never normalize or feed DSD DoP frames into the PCM DSP pipeline.
                    _transition.QueueNext(null);
                    _incompatibleNext = decoded;
                    ownershipTransferred = true;
                }
                else
                {
                    var normalized = AudioDecoderFactory.Normalize(
                        decoded,
                        _transition.WaveFormat);
                    ISampleProvider processed = normalized;
                    var totalSamples = AudioDecoderFactory.TotalSamples(
                        decoded,
                        _transition.WaveFormat);
                    SoundTouchSampleProvider? nextTempo = null;
                    if (NeedsTempoProcessing())
                    {
                        nextTempo = new SoundTouchSampleProvider(
                            normalized,
                            totalSamples,
                            _options.Speed,
                            _options.PitchSemitones,
                            _options.PreservePitch);
                        processed = nextTempo;
                        totalSamples = nextTempo.MaximumOutputFrames
                                       * _transition.WaveFormat.Channels;
                    }
                    _transition.QueueNext(
                        processed,
                        totalSamples,
                        decoded,
                        ReplayGainCalculator.LinearGain(track, _options),
                        track,
                        nextTempo);
                    ownershipTransferred = true;
                    StartBoundaryAnalysis(track);
                }
            }
        }
        finally
        {
            if (!ownershipTransferred)
                decoded.Dispose();
        }
        LogTransition("predecode-completed", new Dictionary<string, object?> { ["nextTitle"] = track.Title });
    }

    private void CancelBoundaryAnalysis()
    {
        _boundaryCancellation?.Cancel();
        _boundaryCancellation?.Dispose();
        _boundaryCancellation = null;
        _boundaryToken = default;
    }

    private void StartBoundaryAnalysis(Track incoming)
    {
        CancelBoundaryAnalysis();
        _transition?.RestoreFullEnding(_options.TransitionMode == TransitionMode.Crossfade ? _options.CrossfadeSeconds : 0);
        var trim = _options.CrossfadeShape.SkipTrailingSilence;
        var crossfading = _options.TransitionMode == TransitionMode.Crossfade && _options.CrossfadeSeconds > 0;
        var smart = crossfading && _options.CrossfadeShape.SmartFadeEnabled;
        var adaptive = crossfading && !smart && _options.CrossfadeShape.DynamicEnabled;
        if (smart && _transition?.PreservesBoundary == true)
        {
            _dynamicStatus = "Smart Fade: consecutive album, continuous cue or repeat; original gapless boundary";
            return;
        }
        if (!smart && !adaptive && !trim) { _dynamicStatus = "Boundary analysis: off"; return; }
        if (_transition is not { } pipeline
            || !pipeline.TryGetBoundaryPlanContext(out var outgoing, out var queued, out var revision)
            || outgoing is null
            || !ReferenceEquals(queued, incoming)
            || NeedsTempoProcessing())
        {
            _dynamicStatus = "Boundary analysis inactive: requires PCM DSP and normal speed/pitch";
            return;
        }
        _boundaryCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _boundaryCancellation.CancelAfter(TimeSpan.FromSeconds(5));
        var token = _boundaryCancellation.Token;
        _boundaryToken = token;
        _dynamicStatus = smart ? "Smart Fade: analyzing both boundaries; configured fixed fade ready"
            : "Dynamic demo: analyzing boundaries; regular crossfade remains ready";
        _boundaryTasks.RemoveAll(static task => task.IsCompleted);
        _boundaryTasks.Add(ApplyBoundaryPlanAsync(outgoing, incoming, pipeline, revision, _options.TransitionMode == TransitionMode.Crossfade ? _options.CrossfadeSeconds : 0, token, trim, adaptive, smart));
    }

    private async Task ApplyBoundaryPlanAsync(Track outgoing, Track incoming, TransitionSampleProvider pipeline, long revision, double maximum, CancellationToken token, bool trim, bool adaptive, bool smart)
    {
        var label = smart ? "Smart Fade" : "Dynamic demo";
        TransitionSampleProvider.PreparedCue? prepared = null;
        try
        {
            var plan = await _boundaryAnalyzer.AnalyzeAsync(outgoing, incoming, maximum, token, trim, adaptive, smart).ConfigureAwait(false);
            if (plan.SkipLeadingSeconds > 0)
                prepared = await _boundaryAnalyzer.PrepareCueAsync(incoming, pipeline.WaveFormat, plan.SkipLeadingSeconds, token).ConfigureAwait(false);
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(_transition, pipeline) || !ReferenceEquals(CurrentTrack, outgoing)
                    || !ReferenceEquals(ActiveNextTrack, incoming) || _boundaryToken != token) return;
                if (pipeline.TryInstallPlan(
                        revision,
                        plan.Seconds,
                        plan.TrimTrailingSeconds,
                        prepared, plan.SmartEnvelope))
                {
                    prepared = null; // owned by the transition from here
                    _dynamicStatus = $"{(smart ? "Smart Fade · " : "")}Boundary plan: {plan.Seconds:0.##}s overlap | {plan.TrimTrailingSeconds:0.##}s outgoing tail advanced | {plan.SkipLeadingSeconds:0.##}s incoming silence skipped | {plan.Reason}";
                }
                else _dynamicStatus = $"{label}: plan arrived after transition deadline; regular crossfade retained";
                LogTransition("boundary-plan", new Dictionary<string, object?> { ["result"] = _dynamicStatus });
            }
            finally { _gate.Release(); }
            Publish();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Decoder failures or cancellation never escape into playback. A stale request must not overwrite a newer status.
            if (ReferenceEquals(_transition, pipeline) && ReferenceEquals(CurrentTrack, outgoing)
                && ReferenceEquals(ActiveNextTrack, incoming) && _boundaryToken == token)
                _dynamicStatus = error is OperationCanceledException
                    ? $"{label}: analysis budget expired; regular crossfade retained"
                    : $"{label}: regular crossfade fallback ({error.GetType().Name})";
            LogTransition("boundary-analysis-ended", new Dictionary<string, object?> { ["errorType"] = error.GetType().Name, ["requestCancelled"] = token.IsCancellationRequested });
        }
        finally { prepared?.Owner?.Dispose(); }
    }

    // All fallbacks use shared WASAPI. The Windows mixer must never receive DoP bytes.
    internal static OutputFallbackPolicy EffectiveFallbackPolicy(OutputFallbackPolicy requested, bool isDsd) =>
        isDsd ? OutputFallbackPolicy.Never : requested;

    private EffectiveOutput ResolveEffectiveOutput(WaveFormat format, bool isDsd)
    {
        var fallback = EffectiveFallbackPolicy(_profile.FallbackPolicy, isDsd);
        MMDevice device;
        try
        {
            device = ResolveDevice(_profile.DeviceId);
        }
        catch when (fallback == OutputFallbackPolicy.SystemDefaultShared)
        {
            device = ResolveDevice("default");
            return new(
                WasapiMode.Shared,
                device.ID,
                device.FriendlyName,
                true,
                "The configured endpoint is unavailable; the system default shared endpoint is active.",
                device);
        }

        try
        {
            if (_profile.Mode == WasapiMode.Shared)
                return new(
                    WasapiMode.Shared,
                    device.ID,
                    device.FriendlyName,
                    false,
                    "",
                    device);
            using var client = device.AudioClient;
            if (client.IsFormatSupported(
                    AudioClientShareMode.Exclusive,
                    format))
                return new(
                    WasapiMode.Exclusive,
                    device.ID,
                    device.FriendlyName,
                    false,
                    "",
                    device);
            if (fallback == OutputFallbackPolicy.SharedMode)
                return new(
                    WasapiMode.Shared,
                    device.ID,
                    device.FriendlyName,
                    true,
                    $"The endpoint rejected {FormatInfo(format)} in exclusive mode; shared mode is active.",
                    device);
            if (fallback == OutputFallbackPolicy.SystemDefaultShared)
            {
                device.Dispose();
                var systemDefault = ResolveDevice("default");
                return new(
                    WasapiMode.Shared,
                    systemDefault.ID,
                    systemDefault.FriendlyName,
                    true,
                    $"The requested endpoint rejected {FormatInfo(format)}; the system default shared endpoint is active.",
                    systemDefault);
            }
            var name = device.FriendlyName;
            device.Dispose();
            throw new NotSupportedException(
                $"{name} does not accept {FormatInfo(format)} in exclusive mode.");
        }
        catch
        {
            device.Dispose();
            throw;
        }
    }

    private AudioDiagnostics BuildDiagnostics(
        DecodedAudio decoded,
        WaveFormat format,
        bool dsp,
        WasapiMode effectiveMode,
        string endpointName,
        bool fallback = false,
        string fallbackReason = "")
    {
        var direct = !dsp;
        var bitPerfect =
            direct
            && effectiveMode == WasapiMode.Exclusive
            && (_profile.VolumeControl != VolumeControlMode.Software
                || _volume >= 0.999999);
        var reason = bitPerfect ? (decoded.IsDsd ? "Native DSD payload in DoP 1.1 frames, exclusive event-driven WASAPI, no software processing." : "Direct decoded PCM, exclusive event-driven WASAPI, no software processing.")
            : dsp ? DspReason()
            : effectiveMode == WasapiMode.Shared
                ? fallback
                    ? fallbackReason
                    : "Shared WASAPI uses the Windows audio engine."
                : "Software volume is below unity.";
        return WithTempo(new AudioDiagnostics(
            dsp ? AudioPipelineMode.Dsp : AudioPipelineMode.Direct,
            _profile.Mode,
            effectiveMode,
            decoded.SourceInfo.Format,
            FormatInfo(format),
            bitPerfect,
            true,
            decoded.Decoder,
            reason,
            _profile.Name,
            endpointName,
            fallback,
            fallbackReason,
            _recoveryAttempts));
    }

    private AudioDiagnostics WithTempo(AudioDiagnostics diagnostics)
    {
        var tempo = Volatile.Read(ref _tempo);
        return diagnostics with
        {
            Processor = tempo is null
                ? "None"
                : "SoundTouch.Net 2.3.2 (high-quality mode)",
            ProcessingLatencyMilliseconds =
                tempo?.ProcessingLatencyMilliseconds ?? 0,
            TimelineClock = tempo is null
                ? "Decoded source frames"
                : "Presented output frames × media speed"
        };
    }

    private string DspReason()
    {
        var reasons = new List<string>();
        if (!_profile.PreferBitPerfect) reasons.Add("DSP was selected");
        if (_profile.VolumeControl == VolumeControlMode.Software
            && _volume < 0.999999)
            reasons.Add("software volume");
        if (_options.ReplayGainMode != ReplayGainMode.Off) reasons.Add("ReplayGain");
        if (_options.TransitionMode == TransitionMode.Crossfade) reasons.Add("crossfade");
        if (_options.FadeInSeconds > 0 || _options.FadeOutSeconds > 0) reasons.Add("fade envelope");
        if (Math.Abs(_options.Speed - 1) > 0.0001) reasons.Add("speed processing");
        if (Math.Abs(_options.PitchSemitones) > 0.0001) reasons.Add("pitch processing");
        return string.Join(", ", reasons) + " requires the 32-bit float DSP path.";
    }

    private void UpdateDspParameters()
    {
        if (_transition is not null)
        {
            _transition.SetConfiguredDuration(_options.TransitionMode == TransitionMode.Crossfade ? _options.CrossfadeSeconds : 0);
            _transition.Shape = _options.CrossfadeShape;
            _transition.ProtectMixHeadroom = _options.PreventClipping;
        }
        if (_gain is not null) { _gain.PreventClipping = _options.PreventClipping; UpdateGain(); }
        if (_fade is not null) { _fade.FadeInSeconds = Math.Clamp(_options.FadeInSeconds, 0, 10); _fade.FadeOutSeconds = Math.Clamp(_options.FadeOutSeconds, 0, 10); }
    }

    private void UpdateGain()
    {
        var gain = _gain;
        if (gain is null) return;
        // Track normalization belongs before the transition mixer so each side of
        // an overlap retains its own ReplayGain. The final stage is only the user's
        // software volume plus clipping protection.
        gain.Gain = EffectiveSoftwareVolume();
        var transition = _transition;
        if (transition is null) return;
        var options = _options.Copy();
        transition.UpdateSourceGains(track => ReplayGainCalculator.LinearGain(track, options));
    }

    private void LogTransition(string operation, IReadOnlyDictionary<string, object?>? extra = null)
    {
        if (_log is null) return;
        var data = new Dictionary<string, object?>
        {
            ["currentTitle"] = CurrentTrack?.Title,
            ["nextTitle"] = ActiveNextTrack?.Title,
            ["mode"] = _options.TransitionMode.ToString(),
            ["configuredSeconds"] = _options.CrossfadeSeconds,
            ["effectiveSeconds"] = _transition?.CrossfadeSeconds ?? 0,
            ["curve"] = _options.CrossfadeShape.Curve.ToString(),
            ["dynamic"] = _options.CrossfadeShape.DynamicEnabled,
            ["smartFade"] = _options.CrossfadeShape.SmartFadeEnabled,
            ["skipSilence"] = _options.CrossfadeShape.SkipTrailingSilence,
            ["pipeline"] = _transition is not null ? "PCM DSP" : _direct is not null ? "Direct gapless" : "None",
            ["speed"] = _options.Speed
        };
        if (extra is not null) foreach (var pair in extra) data[pair.Key] = pair.Value;
        _log.Write(ApplicationLogLevel.Information, "audio-transition", operation, data);
    }

    private void OnTransitionTrace(object? sender, TransitionTrace trace) => LogTransition(trace.Operation,
        new Dictionary<string, object?>
        {
            ["positionSamples"] = trace.PositionSamples,
            ["effectiveEndSamples"] = trace.EndSamples,
            ["incomingSamplesConsumed"] = trace.NextSamplesRead,
            ["actualOverlapSeconds"] = trace.ActualOverlapSeconds,
            ["sampleRate"] = _transition?.WaveFormat.SampleRate,
            ["channels"] = _transition?.WaveFormat.Channels
        });

    private void OnPipelineSourceChanged(object? sender, EventArgs e)
    {
        if (e is not PipelineSourceChangedEventArgs changed
            || changed.PreviousTrack is not { } previous
            || changed.CurrentTrack is not { } current)
            return;
        _activeSource = changed.SourceInfo;
        Volatile.Write(ref _track, current);
        Volatile.Write(ref _tempo, changed.CurrentTempo);
        TrackTransitioned?.Invoke(this, new TrackTransitionedEventArgs(previous, current, changed.OverlapSeconds > 0));
        Publish();
    }

    private void OnPipelineCompleted(object? sender, EventArgs e) => _pipelineCompleted = true;

    private void PauseCore()
    {
        if (_recovery is { } retry) retry.Play = false;
        _output?.Pause();
        _state = CurrentTrack is null ? PlaybackState.Stopped : PlaybackState.Paused;
    }

    // Stop and device loss share the same decoder lifetime rule: silence the old
    // output first; only then capture the *actual* promoted source and successor.
    // A fresh decoder on replay also resets resamplers, SoundTouch and crossfade
    // look-ahead, none of which can be rewound by just changing a time counter.
    private void ParkCurrent(bool rewind)
    {
        if (_parked is { } parked)
        {
            if (rewind) _parked = parked with { Position = TimeSpan.Zero };
            return;
        }
        StopOutputForRebuild();
        if (CurrentTrack is { } current)
        {
            _parked = new(current, rewind ? TimeSpan.Zero : Position, Duration, ActiveNextTrack);
            Volatile.Write(ref _track, current);
        }
        _pipelineCompleted = false;
        DisposePlayback(outputAlreadyStopped: true);
    }

    private async Task OpenParkedAsync(bool play, CancellationToken token)
    {
        var saved = _parked ?? throw new InvalidOperationException("No parked audio source.");
        _parked = null;
        try
        {
            await LoadCoreAsync(saved.Track, saved.Position, play, token, saved.Next);
        }
        catch (Exception ex)
        {
            DisposePlayback();
            _parked = saved;
            _state = PlaybackState.Faulted;
            _error = FriendlyAudioError(ex);
            throw;
        }
    }

    private void OutputOnPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        if (sender is IWavePlayer output)
            _ = HandleOutputStoppedAsync(output, e, Interlocked.Read(ref _transportRevision));
    }

    private async Task HandleOutputStoppedAsync(IWavePlayer output, StoppedEventArgs e, long revision)
    {
        // Never stop, join, or dispose a device from inside its own render callback.
        await Task.Yield();
        bool ended = false;
        TrackTransitionedEventArgs? handoff = null;
        try
        {
            await _gate.WaitAsync(_lifetimeToken);
            try
            {
                // NAudio can post a queued notification from a disposed output to
                // the UI synchronization context, after another source has started.
                if (_disposed || !ReferenceEquals(output, _output)) return;
                if (e.Exception is null && revision != Interlocked.Read(ref _transportRevision)) return;
                if (e.Exception is { } error)
                {
                    var play = _state == PlaybackState.Playing;
                    _state = PlaybackState.Faulted;
                    _error = FriendlyAudioError(error);
                    if (AudioRecoveryPolicy.IsRecoverable(error))
                        _ = RecoverAsync(play, Interlocked.Read(ref _transportRevision), output);
                }
                else if (_pipelineCompleted)
                {
                    if (_incompatibleNext is { } staged)
                    {
                        var previous = CurrentTrack;
                        var next = staged.Track;
                        await LoadCoreAsync(next, TimeSpan.Zero, true, _lifetimeToken);
                        if (previous is not null)
                            handoff = new TrackTransitionedEventArgs(previous, next, false);
                    }
                    else { _state = PlaybackState.Stopped; ended = true; }
                }
                else if (_state != PlaybackState.Paused) _state = PlaybackState.Stopped;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _state = PlaybackState.Faulted;
                _error = FriendlyAudioError(ex);
            }
            finally { _gate.Release(); }
            if (!_disposed && revision == Interlocked.Read(ref _transportRevision))
            {
                // Consumers may call back into transport: deliver outside its gate.
                if (handoff is not null) TrackTransitioned?.Invoke(this, handoff);
                if (ended) PlaybackEnded?.Invoke(this, EventArgs.Empty);
            }
            Publish();
        }
        catch (OperationCanceledException) when (_disposed) { }
        catch (ObjectDisposedException) when (_disposed) { }
    }

    private async Task RecoverAsync(bool? playOverride = null, long? expectedRevision = null,
        IWavePlayer? expectedOutput = null)
    {
        var atSignal = expectedRevision ?? Interlocked.Read(ref _transportRevision);
        var signalledOutput = expectedOutput ?? Volatile.Read(ref _output);
        // System endpoint notifications must return before releasing WASAPI interfaces.
        await Task.Yield();
        try
        {
            Recovery request;
            await _gate.WaitAsync(_lifetimeToken);
            try
            {
                if (_disposed || CurrentTrack is null || _state == PlaybackState.Stopped
                    || (expectedOutput is not null && !ReferenceEquals(expectedOutput, _output))) return;
                if (atSignal != Interlocked.Read(ref _transportRevision))
                {
                    if (signalledOutput is null || !ReferenceEquals(signalledOutput, _output)) return;
                    // This same endpoint was paused/seeked before the notification ran.
                    // Still replace the device, but use its current position and intent.
                    playOverride = null;
                }
                if (_recovery is { } underway)
                {
                    // A validated resume signal may arrive during an endpoint retry.
                    if (playOverride.HasValue) underway.Play = playOverride.Value;
                    return;
                }
                request = new(playOverride ?? _state == PlaybackState.Playing);
                ParkCurrent(rewind: false);
                _recovery = request;
                _state = request.Play ? PlaybackState.Buffering : PlaybackState.Paused;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _recovery = null;
                _state = PlaybackState.Faulted;
                _error = "Could not prepare audio device recovery: " + FriendlyAudioError(ex);
                return;
            }
            finally { _gate.Release(); if (!_disposed) Publish(); }

            for (var attempt = 1; ; attempt++)
            {
                await _recoveryDelay(AudioRecoveryPolicy.DelayForAttempt(attempt,
                    _profile.RecoveryInitialDelayMilliseconds), _lifetimeToken);
                await _gate.WaitAsync(_lifetimeToken);
                try
                {
                    // Stop/Load invalidates the ticket. Seek/queue/pause/play update
                    // the parked source or its intent, never a stale captured tuple.
                    if (_disposed || !ReferenceEquals(_recovery, request)) return;
                    _recoveryAttempts = attempt;
                    try
                    {
                        await OpenParkedAsync(request.Play, _lifetimeToken);
                        _recovery = null;
                        return;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        if (!AudioRecoveryPolicy.IsRecoverable(ex)
                            || attempt >= _profile.RecoveryMaximumAttempts)
                        {
                            _recovery = null;
                            _error = $"Audio device recovery failed after {attempt} attempt(s): " + FriendlyAudioError(ex);
                            _state = PlaybackState.Faulted;
                            return;
                        }
                        _state = request.Play ? PlaybackState.Buffering : PlaybackState.Paused;
                    }
                }
                finally { _gate.Release(); if (!_disposed) Publish(); }
            }
        }
        catch (OperationCanceledException) when (_disposed) { }
        catch (ObjectDisposedException) when (_disposed) { }
    }

    private static string FriendlyAudioError(Exception error) => error.HResult switch
    {
        unchecked((int)0x88890008) => "The output device does not support this exact format in exclusive mode.",
        unchecked((int)0x88890004) => "The output device was disconnected or became unavailable.",
        unchecked((int)0x8889000A) => "The audio service changed the device; reopening the endpoint.",
        unchecked((int)0xC00D36C4) => "Windows could not decode this audio format.",
        _ => error.Message
    };

    private WasapiOut CreateOutput(
        AudioOutputProfile profile,
        EffectiveOutput output)
    {
        _outputDevice = output.Device;
        return new WasapiOut(
            output.Device,
            output.Mode == WasapiMode.Exclusive
                ? AudioClientShareMode.Exclusive
                : AudioClientShareMode.Shared,
            true,
            Math.Clamp(profile.BufferMilliseconds, 2, 1_000));
    }

    private static MMDevice ResolveDevice(string deviceId)
    {
        using var enumerator = new MMDeviceEnumerator();
        return deviceId == "default" ? enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia) : enumerator.GetDevice(deviceId);
    }

    private static AudioFormatInfo FormatInfo(WaveFormat format) => new(format.SampleRate, format.BitsPerSample, format.Channels, format.Encoding.ToString());

    private bool NeedsTempoProcessing() =>
        Math.Abs(_options.Speed - 1) > 0.0001
        || Math.Abs(_options.PitchSemitones) > 0.0001;

    private static long AlignSamples(long samples, int channels) =>
        samples - samples % channels;

    private double EffectiveSoftwareVolume() =>
        _profile.VolumeControl == VolumeControlMode.Software
        && !UsesHardwareVolume(_profile)
            ? _volume
            : 1;

    private static bool UsesHardwareVolume(AudioOutputProfile profile) =>
        profile.VolumeControl == VolumeControlMode.Hardware
        || profile.HardwareVolume;

    private int ResolveTargetSampleRate(int sourceRate)
    {
        if (_profile.SampleRatePolicy == SampleRatePolicy.Fixed)
            return _profile.PreferredSampleRate > 0
                ? _profile.PreferredSampleRate
                : sourceRate;
        if (_profile.SampleRatePolicy
            == SampleRatePolicy.EndpointMixFormat)
        {
            using var device = ResolveDevice(_profile.DeviceId);
            using var client = device.AudioClient;
            return client.MixFormat.SampleRate;
        }
        return sourceRate;
    }

    private static int NormalizeBitDepth(int requested) =>
        requested switch
        {
            <= 16 => 16,
            <= 24 => 24,
            _ => 32
        };

    private void OnEndpointChanged(AudioEndpointChangedEventArgs change)
    {
        OutputDevicesChanged?.Invoke(this, change);
        var affectsActive =
            _profile.DeviceId.Equals(
                "default",
                StringComparison.OrdinalIgnoreCase)
            && change.Kind == AudioEndpointChangeKind.DefaultChanged
            || change.DeviceId.Equals(
                _profile.DeviceId,
                StringComparison.OrdinalIgnoreCase)
            && change.Kind is
                AudioEndpointChangeKind.Removed
                or AudioEndpointChangeKind.StateChanged;
        if (affectsActive && CurrentTrack is not null)
            _ = RecoverAsync();
    }

    private void OnPowerModeChanged(
        object sender,
        PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
        {
            _ = PauseForSuspendAsync();
            return;
        }
        if (e.Mode != PowerModes.Resume || CurrentTrack is null) return;
        OutputDevicesChanged?.Invoke(
            this,
            new(
                AudioEndpointChangeKind.StateChanged,
                _profile.DeviceId,
                "System resumed"));
        _ = ResumeFromSuspendAsync();
    }

    internal Task ResumeFromSuspendAsync()
    {
        var revision = Interlocked.Read(ref _transportRevision);
        bool? resume = Interlocked.Exchange(ref _suspendedPlaybackRevision, -1) == revision ? true : null;
        return RecoverAsync(resume, revision);
    }

    internal Task PauseForSuspendAsync() => PauseForSuspendAsync(Interlocked.Read(ref _transportRevision));

    private async Task PauseForSuspendAsync(long atSignal)
    {
        try
        {
            await _gate.WaitAsync(_lifetimeToken);
            try
            {
                if (_disposed || atSignal != Interlocked.Read(ref _transportRevision)
                    || _state == PlaybackState.Stopped || CurrentTrack is null) return;
                var wasPlaying = _state == PlaybackState.Playing || _recovery?.Play == true;
                var revision = Interlocked.Increment(ref _transportRevision);
                Interlocked.Exchange(ref _suspendedPlaybackRevision, wasPlaying ? revision : -1);
                PauseCore();
            }
            finally { _gate.Release(); }
            Publish();
        }
        catch (OperationCanceledException) when (_disposed) { }
        catch (ObjectDisposedException) when (_disposed) { }
    }

    private void DisposePlayback(bool outputAlreadyStopped = false)
    {
        LogTransition("pipeline-disposed");
        CancelBoundaryAnalysis();
        if (Interlocked.Exchange(ref _output, null) is { } output)
        {
            output.PlaybackStopped -= OutputOnPlaybackStopped;
            if (!outputAlreadyStopped) StopRetiringOutput(output);
            try { output.Dispose(); }
            catch (Exception ex) when (AudioRecoveryPolicy.IsRecoverable(ex)) { }
        }
        if (_direct is { } direct)
        {
            _direct = null;
            direct.SourceChanged -= OnPipelineSourceChanged;
            direct.Completed -= OnPipelineCompleted;
            try { direct.Dispose(); }
            finally { RememberRetiredPipeline(direct.DrainRetiredOwnersAsync()); }
        }
        if (_transition is { } transition)
        {
            _transition = null;
            transition.Trace -= OnTransitionTrace;
            transition.SourceChanged -= OnPipelineSourceChanged;
            transition.Completed -= OnPipelineCompleted;
            try { transition.Dispose(); }
            finally { RememberRetiredPipeline(transition.DrainRetiredOwnersAsync()); }
        }
        if (_timedProvider is { } timed)
            _callbackTiming.Capture(timed);
        _outputDevice?.Dispose(); _outputDevice = null;
        _incompatibleNext?.Dispose(); _incompatibleNext = null;
        Volatile.Write(ref _tempo, null);
        _activeSource = null;
        _fade = null; _gain = null;
        _visualizationTap = null;
        _timedProvider = null;
    }

    private void RememberRetiredPipeline(Task drain)
    {
        // A track change/device rebuild must not wait for an old decoder.
        // Keep its completion available until engine shutdown instead.
        _retiredPipelineDrains.RemoveAll(static task => task.IsCompleted);
        if (!drain.IsCompleted) _retiredPipelineDrains.Add(drain);
    }

    private void Publish()
    {
        var snapshot = Snapshot;
        if (snapshot.Diagnostics?.OutputMeasurement is { Available: true } output && _state == PlaybackState.Playing)
        {
            var mixed = snapshot.Diagnostics.CrossfadeMeasurement;
            var now = Environment.TickCount64;
            var previous = Interlocked.Read(ref _lastOutputLogTick);
            if (now - previous >= (mixed?.Overlapping == true ? 100 : 1000)
                && Interlocked.CompareExchange(ref _lastOutputLogTick, now, previous) == previous)
                LogTransition("output-measured", new Dictionary<string, object?>
                {
                    ["submittedFrames"] = output.Frames, ["outputRms"] = output.Rms,
                    ["outputPeak"] = output.Peak, ["nonFiniteSamples"] = output.NonFiniteSamples,
                    ["dspClippedSamples"] = snapshot.Diagnostics.DspClippedSamples,
                    ["dspInvalidSamples"] = snapshot.Diagnostics.DspInvalidSamples,
                    ["outgoingRms"] = mixed?.OutgoingRms, ["incomingRms"] = mixed?.IncomingRms,
                    ["mixedFrames"] = mixed?.MixedFrames, ["overlapping"] = mixed?.Overlapping,
                    ["sampleRate"] = snapshot.Diagnostics.OutputFormat?.SampleRate
                });
        }
        StateChanged?.Invoke(this, snapshot);
    }
    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    internal Track? ActiveNextTrackForTest => ActiveNextTrack;
    internal bool HasIncompatibleNextForTest => _incompatibleNext is not null;
    internal Task RecoverEndpointForTestAsync() => RecoverAsync();

    internal void InstallDirectPipelineForTest(
        DirectGaplessWaveProvider direct,
        Track track,
        AudioOutputProfile? profile = null,
        AudioPlaybackOptions? options = null)
    {
        DisposePlayback();
        if (profile is not null) _profile = profile;
        if (options is not null) _options = options.Copy();
        Volatile.Write(ref _track, track);
        _direct = direct;
        _direct.SourceChanged += OnPipelineSourceChanged;
        _direct.Completed += OnPipelineCompleted;
        _state = PlaybackState.Playing;
    }

    internal void InstallDspPipelineForTest(
        TransitionSampleProvider transition,
        Track track,
        AudioOutputProfile? profile = null,
        AudioPlaybackOptions? options = null,
        FadeEnvelopeSampleProvider? fade = null,
        GainLimiterSampleProvider? gain = null)
    {
        DisposePlayback();
        if (profile is not null) _profile = profile;
        if (options is not null) _options = options.Copy();
        Volatile.Write(ref _track, track);
        Volatile.Write(ref _tempo, transition.CurrentTempo);
        _transition = transition;
        _transition.SourceChanged += OnPipelineSourceChanged;
        _transition.Trace += OnTransitionTrace;
        _transition.Completed += OnPipelineCompleted;
        _fade = fade;
        _gain = gain;
        _state = PlaybackState.Playing;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        if (_registeredPowerEvents)
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        if (_endpointNotifications is not null && _endpointEnumerator is not null)
            _endpointEnumerator.UnregisterEndpointNotificationCallback(
                _endpointNotifications);
        _endpointEnumerator?.Dispose();
        await _positionTimer.DisposeAsync().ConfigureAwait(false);
        await _gate.WaitAsync().ConfigureAwait(false);
        Task[] decoderShutdown;
        try
        {
            DisposePlayback();
            decoderShutdown = [.. _boundaryTasks, .. _retiredPipelineDrains];
            _boundaryTasks.Clear();
            _retiredPipelineDrains.Clear();
        }
        finally { _gate.Release(); }
        // Canceled analyses and retired decoders still own media handles.
        // Await them after releasing the engine gate and stopping the output.
        try { await Task.WhenAll(decoderShutdown).ConfigureAwait(false); }
        finally
        {
            _gate.Dispose();
            _lifetime.Dispose();
        }
    }

    private sealed record EffectiveOutput(
        WasapiMode Mode,
        string DeviceId,
        string Name,
        bool Fallback,
        string FallbackReason,
        MMDevice Device);
}
