using NAudio.Wave;
using Dextromethorphan.Core.Models;

namespace Dextromethorphan.Infrastructure.Audio.Dsp;

public sealed record TransitionTrace(string Operation, long PositionSamples, long EndSamples, long NextSamplesRead, double ConfiguredSeconds, double ActualOverlapSeconds);

/// <summary>Joins tracks without silence and optionally performs an equal-power crossfade.</summary>
public sealed class TransitionSampleProvider : ISampleProvider, IDisposable
{
    private readonly object _sync = new();
    private readonly RetiredAudioOwners _retiredOwners = new();
    private Source _current;
    private Source? _next;
    private Source? _originalNext;
    private long _queueRevision;
    private long _crossfadeSamples; // configured fallback; never overwritten by a pair-specific plan
    private long _plannedCrossfadeSamples = -1;
    private SmartFadeEnvelope? _plannedSmart;
    private SmartFadeEnvelope? _activeSmart;
    private bool _preserveBoundary;
    private long EffectiveCrossfadeSamples => _preserveBoundary ? 0
        : _plannedCrossfadeSamples >= 0 ? _plannedCrossfadeSamples : _crossfadeSamples;
    internal bool PreservesBoundary { get { lock (_sync) return _preserveBoundary; } }
    private void UpdateBoundaryPolicy() => _preserveBoundary = _shape.SmartFadeEnabled
        && SmartFadePlanner.PreserveBoundary(_current.Track, _next?.Track);
    private void ForgetPairPlan()
    {
        _plannedCrossfadeSamples = -1;
        _plannedSmart = null;
    }
    private long _activeCrossfadeSamples;
    private long _crossfadeConsumed;
    private CrossfadeShape _shape = new();
    private CrossfadeShape _activeShape = new();
    private bool _activeProtectMix;
    public bool ProtectMixHeadroom { get; set; }
    public CrossfadeShape Shape
    {
        get { lock (_sync) return _shape; }
        set
        {
            lock (_sync)
            {
                var next = (value ?? new()).Normalize();
                if (_shape.SmartFadeEnabled != next.SmartFadeEnabled || _shape.DynamicEnabled != next.DynamicEnabled
                    || _shape.SkipTrailingSilence != next.SkipTrailingSilence)
                    RestoreFullEnding(); // retire old cues/plan before the audio thread sees the new mode
                _shape = next;
                UpdateBoundaryPolicy();
            }
        }
    }
    private bool _completedRaised;
    private bool _disposed;
    private float[] _currentBuffer = [];
    private float[] _nextBuffer = [];
    private double _outgoingEnergy, _incomingEnergy;

    private void ApplySourceGain(Span<float> samples, double gain)
    {
        var energy = _outgoingEnergy;
        if (gain == 1)
        {
            foreach (var sample in samples) energy += (double)sample * sample;
        }
        else
        {
            foreach (ref var sample in samples)
            {
                sample = (float)(sample * gain);
                energy += (double)sample * sample;
            }
        }
        _outgoingEnergy = energy;
    }
    private long _mixedFrames;
    private bool _readOverlapped;
    private long _measurementSequence;
    private double _measuredOutgoingRms;
    private double _measuredIncomingRms;
    private long _measuredMixedFrames;
    private int _measuredOverlapping;

    public bool IsOverlapping => Volatile.Read(ref _measuredOverlapping) != 0;

    public CrossfadeMeasurement Measurement
    {
        get
        {
            SpinWait spinner = default;
            while (true)
            {
                var start = Volatile.Read(ref _measurementSequence);
                if ((start & 1) != 0)
                {
                    spinner.SpinOnce();
                    continue;
                }
                var outgoingRms = _measuredOutgoingRms;
                var incomingRms = _measuredIncomingRms;
                var mixedFrames = _measuredMixedFrames;
                var overlapping = _measuredOverlapping != 0;
                Interlocked.MemoryBarrier();
                if (Volatile.Read(ref _measurementSequence) == start)
                    return new CrossfadeMeasurement(outgoingRms, incomingRms, mixedFrames, overlapping);
            }
        }
    }

    public TransitionSampleProvider(
        ISampleProvider initial,
        long totalSamples,
        double crossfadeSeconds = 0,
        IDisposable? owner = null,
        long initialPositionSamples = 0,
        double initialGain = 1,
        Track? initialTrack = null,
        SoundTouchSampleProvider? initialTempo = null)
    {
        ArgumentNullException.ThrowIfNull(initial);
        var alignedTotal = Align(totalSamples, initial.WaveFormat.Channels);
        var alignedPosition = Align(Math.Clamp(initialPositionSamples, 0, alignedTotal), initial.WaveFormat.Channels);
        _current = new Source(initial, alignedTotal, owner, NormalizeGain(initialGain), initialTrack, initialTempo) { SamplesRead = alignedPosition };
        WaveFormat = initial.WaveFormat;
        CrossfadeSeconds = crossfadeSeconds;
    }

    public WaveFormat WaveFormat { get; }
    public event EventHandler? SourceChanged;
    public event EventHandler? Completed;
    public event EventHandler<TransitionTrace>? Trace;
    public double LastTransitionOverlapSeconds { get; private set; }
    private void EmitTrace(string operation, double overlap = 0)
    {
        if (Trace is { } trace)
            trace.Invoke(this, new(operation, _current.SamplesRead, _current.EndSamples, _next?.SamplesRead ?? 0, CrossfadeSeconds, overlap));
    }
    public long PositionSamples { get { lock (_sync) return _current.SamplesRead; } }
    public long TotalSamples { get { lock (_sync) return _current.TotalSamples; } }
    /// <summary>Position in the song itself, however fast it is being played.</summary>
    internal double MediaSeconds
    {
        get
        {
            lock (_sync)
                return _current.SamplesRead / (double)(WaveFormat.SampleRate * WaveFormat.Channels) * (_current.Tempo?.Speed ?? 1);
        }
    }
    internal long QueueRevision { get { lock (_sync) return _queueRevision; } }
    internal Track? CurrentTrack { get { lock (_sync) return _current.Track; } }
    internal Track? NextTrack { get { lock (_sync) return _next?.Track; } }
    internal SoundTouchSampleProvider? CurrentTempo { get { lock (_sync) return _current.Tempo; } }
    internal bool TryGetBoundaryPlanContext(out Track? outgoing, out Track? incoming, out long revision)
    {
        lock (_sync)
        {
            outgoing = _current.Track;
            incoming = _next?.Track;
            revision = _queueRevision;
            return !_disposed && outgoing is not null && incoming is not null;
        }
    }

    public double CrossfadeSeconds
    {
        get { lock (_sync) return EffectiveCrossfadeSamples / (double)(WaveFormat.SampleRate * WaveFormat.Channels); }
        set => SetConfiguredDuration(value, discardPlan: true);
    }

    // A generic DSP refresh (e.g. volume) updates the fallback without replacing a
    // verified pair-specific plan. An explicit public duration edit still takes effect.
    internal void SetConfiguredDuration(double seconds, bool discardPlan = false)
    {
        lock (_sync)
        {
            var requested = double.IsFinite(seconds) ? Math.Clamp(seconds, 0, 10) : 0;
            _crossfadeSamples = Align((long)(requested * WaveFormat.SampleRate * WaveFormat.Channels), WaveFormat.Channels);
            if (discardPlan) { _queueRevision++; ForgetPairPlan(); }
        }
    }

    public void QueueNext(
        ISampleProvider? provider,
        long totalSamples = 0,
        IDisposable? owner = null,
        double gain = 1,
        Track? track = null,
        SoundTouchSampleProvider? tempo = null)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (provider is not null && !FormatsMatch(provider.WaveFormat, WaveFormat))
                throw new ArgumentException("The next source must be normalized to the pipeline format.", nameof(provider));
            if (_activeCrossfadeSamples > 0) EmitTrace("next-replaced-during-overlap", _crossfadeConsumed / (double)(WaveFormat.SampleRate * WaveFormat.Channels));
            _retiredOwners.Retire(_next?.Owner);
            _retiredOwners.Retire(_originalNext?.Owner);
            _originalNext = null;
            _queueRevision++;
            _next = provider is null ? null : new Source(
                provider,
                Align(totalSamples, WaveFormat.Channels),
                owner,
                NormalizeGain(gain),
                track,
                tempo);
            ForgetPairPlan();
            UpdateBoundaryPolicy(); // fixed fallback/protection is in place before the next Read
            _crossfadeConsumed = 0;
            _activeCrossfadeSamples = 0;
            _completedRaised = false;
            _current.EndSamples = _current.TotalSamples;
            EmitTrace(provider is null ? "next-cleared" : "next-ready");
        }
    }

    /// <summary>
    /// Updates track-specific normalization before the two sources are mixed. Applying
    /// ReplayGain here avoids changing the gain of both sources at the hand-off and
    /// keeps the overlap representative of each track's own metadata.
    /// </summary>
    public void SetSourceGains(double currentGain, double? nextGain = null)
    {
        lock (_sync)
        {
            _current.Gain = NormalizeGain(currentGain);
            if (_next is not null && nextGain is { } queued)
            {
                _next.Gain = NormalizeGain(queued);
                if (_originalNext is not null) _originalNext.Gain = _next.Gain;
            }
        }
    }

    internal void UpdateSourceGains(Func<Track, double> gainSelector)
    {
        ArgumentNullException.ThrowIfNull(gainSelector);
        lock (_sync)
        {
            if (_current.Track is { } currentTrack)
                _current.Gain = NormalizeGain(gainSelector(currentTrack));
            if (_next?.Track is { } nextTrack)
                _next.Gain = NormalizeGain(gainSelector(nextTrack));
            if (_originalNext?.Track is { } originalTrack)
                _originalNext.Gain = NormalizeGain(gainSelector(originalTrack));
        }
    }

    public bool TrySetPlannedCrossfade(
        double seconds,
        double trimTrailingSeconds = 0) =>
        TryInstallPlan(QueueRevision, seconds, trimTrailingSeconds, null);

    // The replacement owns an already-opened and already-cued reader. Ownership
    // transfers only on success; no decoder seeks or opens run under this lock.
    internal bool TryInstallPlan(
        long revision,
        double seconds,
        double trimTrailingSeconds,
        PreparedCue? cue,
        SmartFadeEnvelope? smart = null)
    {
        lock (_sync)
        {
            if (_preserveBoundary || smart is { IsValid: false } || (smart is not null && !_shape.SmartFadeEnabled)
                || revision != _queueRevision || _next is null || _originalNext is not null
                || _activeCrossfadeSamples > 0 || !double.IsFinite(seconds) || seconds is < 0 or > 10) return false;
            if (!double.IsFinite(trimTrailingSeconds) || trimTrailingSeconds < 0 || trimTrailingSeconds > 20) return false;
            var end = _current.TotalSamples - Align((long)(trimTrailingSeconds * WaveFormat.SampleRate * WaveFormat.Channels), WaveFormat.Channels);
            var samplesPerSecond = WaveFormat.SampleRate * (double)WaveFormat.Channels;
            var margin = .25 * samplesPerSecond;
            // The original and proposed starts use different end points. A
            // large tail trim should not inherit the old overlap's deadline.
            if (Remaining(_current) <= CrossfadeTargetSamples() + margin
                || end - _current.SamplesRead <= seconds * samplesPerSecond + margin)
                return false;
            if (cue is not null)
            {
                var start = Align(cue.StartSamples, WaveFormat.Channels);
                var total = Align(cue.TotalSamples, WaveFormat.Channels);
                if (_next.SamplesRead != 0 || start <= 0 || start >= total
                    || !FormatsMatch(cue.Provider.WaveFormat, WaveFormat))
                    return false;
                _originalNext = _next;
                _next = new Source(cue.Provider, total, cue.Owner, _originalNext.Gain, _originalNext.Track) { SamplesRead = start };
            }
            _current.EndSamples = end;
            _plannedCrossfadeSamples = smart is null
                ? Align((long)(seconds * WaveFormat.SampleRate * WaveFormat.Channels), WaveFormat.Channels)
                : (long)Math.Round(seconds * WaveFormat.SampleRate) * WaveFormat.Channels;
            _plannedSmart = smart;
            return true;
        }
    }

    public void RestoreFullEnding(double? fixedSeconds = null)
    {
        lock (_sync)
        {
            if (fixedSeconds is { } seconds) SetConfiguredDuration(seconds);
            _queueRevision++;
            ForgetPairPlan();
            if (_activeCrossfadeSamples == 0)
            {
                _current.EndSamples = _current.TotalSamples;
                if (_originalNext is not null)
                {
                    _retiredOwners.Retire(_next?.Owner);
                    _next = _originalNext;
                    _originalNext = null;
                }
            }
        }
    }

    /// <summary>
    /// Turns speed and pitch between two reads, without a gap. The first turn slips the tempo
    /// stage in front of the running source; it then stays until the next song or seek, because
    /// it always holds a little audio that has not been heard yet.
    /// </summary>
    /// <returns>False when only a rebuilt pipeline can do it.</returns>
    /// <param name="staleNext">The queued song lacks a tempo stage it needs, or carries one it does not.</param>
    internal bool TryRetune(double speed, double pitchSemitones, bool preservePitch, out bool staleNext)
    {
        lock (_sync)
        {
            staleNext = false;
            var normal = Math.Abs(speed - 1) <= .0001 && Math.Abs(pitchSemitones) <= .0001;
            if (_disposed || WaveFormat.Channels > 2) return false;
            // Two songs are sounding: both must be able to follow.
            if (_activeCrossfadeSamples > 0 && (_current.Tempo is null || _next?.Tempo is null)) return false;
            if (_activeCrossfadeSamples == 0) RestoreFullEnding(); // a planned ending counts in the old tempo
            if (_current.Tempo is not null) _current.Retune(speed, pitchSemitones, preservePitch);
            else if (!normal) _current = _current.WithTempo(speed, pitchSemitones, preservePitch, WaveFormat.Channels);
            if (_next is not null)
            {
                if (_activeCrossfadeSamples > 0 || _next.Tempo is not null && !normal) _next.Retune(speed, pitchSemitones, preservePitch);
                else staleNext = _next.Tempo is null != normal;
            }
            return true;
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        lock (_sync)
        {
            if (_disposed) return 0;
            var channels = WaveFormat.Channels;
            count = Align(count, channels);
            var written = 0;
            _outgoingEnergy = _incomingEnergy = 0;
            _readOverlapped = false;
            while (written < count)
            {
                var fadeTarget = CrossfadeTargetSamples();
                if (_next is not null
                    && (_activeCrossfadeSamples > 0 || (fadeTarget > 0
                    && Remaining(_current) <= fadeTarget)))
                {
                    var mixed = ReadCrossfade(buffer, offset + written, count - written);
                    written += mixed;
                    if (mixed > 0) continue;
                }

                var beforeFade = _next is null || EffectiveCrossfadeSamples == 0
                    ? (int)Math.Min(count - written, Remaining(_current))
                    : (int)Math.Min(
                        count - written,
                        Math.Max(0, Remaining(_current) - fadeTarget));
                beforeFade = Align(beforeFade, channels);
                if (beforeFade > 0)
                {
                    var read = _current.Provider.Read(buffer, offset + written, beforeFade);
                    ApplySourceGain(buffer.AsSpan(offset + written, read), _current.Gain);
                    _current.SamplesRead += read;
                    written += read;
                    if (read > 0) continue;
                }

                if (_next is not null)
                {
                    SwitchToNext();
                    continue;
                }

                var tail = _current.EndSamples < _current.TotalSamples ? 0 : _current.Provider.Read(buffer, offset + written, count - written);
                ApplySourceGain(buffer.AsSpan(offset + written, tail), _current.Gain);
                _current.SamplesRead += tail;
                written += tail;
                if (tail == 0) RaiseCompleted();
                break;
            }
            PublishMeasurement(
                Rms(_outgoingEnergy, written),
                Rms(_incomingEnergy, written),
                _mixedFrames,
                _readOverlapped);
            return written;
        }
    }

    private void PublishMeasurement(double outgoingRms, double incomingRms, long mixedFrames, bool overlapping)
    {
        var sequence = Volatile.Read(ref _measurementSequence);
        Volatile.Write(ref _measurementSequence, sequence + 1);
        Interlocked.MemoryBarrier();
        _measuredOutgoingRms = outgoingRms;
        _measuredIncomingRms = incomingRms;
        _measuredMixedFrames = mixedFrames;
        _measuredOverlapping = overlapping ? 1 : 0;
        Volatile.Write(ref _measurementSequence, sequence + 2);
    }

    private int ReadCrossfade(float[] destination, int offset, int count)
    {
        if (_next is null) return 0;
        var channels = WaveFormat.Channels;
        if (_activeCrossfadeSamples == 0)
        {
            _activeShape = _shape;
            _activeSmart = _plannedSmart;
            _activeProtectMix = ProtectMixHeadroom;
            _activeCrossfadeSamples = Align(
                Math.Min(
                    CrossfadeTargetSamples(),
                    Math.Min(Remaining(_current), Remaining(_next))),
                channels);
            EmitTrace("overlap-started", _activeCrossfadeSamples / (double)(WaveFormat.SampleRate * channels));
        }
        var remainingFade =
            _activeCrossfadeSamples - _crossfadeConsumed;
        var requested = Align((int)Math.Min(count, remainingFade), channels);
        if (requested <= 0) { SwitchToNext(); return 0; }
        EnsureBuffer(ref _currentBuffer, requested);
        EnsureBuffer(ref _nextBuffer, requested);
        var currentRead = ReadFully(
            _current.Provider,
            _currentBuffer,
            requested);
        var nextRead = ReadFully(
            _next.Provider,
            _nextBuffer,
            requested);
        _current.SamplesRead += currentRead;
        _next.SamplesRead += nextRead;
        var produced = Math.Max(currentRead, nextRead);
        for (var sample = 0; sample < produced; sample += channels)
        {
            var fadeFrames = _activeCrossfadeSamples / channels;
            var frame = (_crossfadeConsumed + sample) / channels;
            var frameProgress = fadeFrames <= 1
                ? 1
                : frame / (double)(fadeFrames - 1);
            var gains = _activeSmart is { } smart ? smart.Gains(frameProgress) : _activeShape.Gains(frameProgress);
            // A correlated pair can exceed full scale even if each source is
            // valid. Use a smooth shared scale rather than flattening peaks.
            var scale = _activeProtectMix ? 1d / Math.Max(1d, gains.Outgoing + gains.Incoming) : 1d;
            var outgoingGain = _current.Gain * gains.Outgoing * scale;
            var incomingGain = _next.Gain * gains.Incoming * scale;
            for (var channel = 0; channel < channels && sample + channel < produced; channel++)
            {
                var index = sample + channel;
                var outgoing = index < currentRead ? _currentBuffer[index] * outgoingGain : 0;
                var incoming = index < nextRead ? _nextBuffer[index] * incomingGain : 0;
                _outgoingEnergy += outgoing * outgoing;
                _incomingEnergy += incoming * incoming;
                destination[offset + index] = (float)(outgoing + incoming);
            }
        }
        _crossfadeConsumed += produced;
        _readOverlapped |= produced > 0;
        _mixedFrames += Math.Min(currentRead, nextRead) / channels;
        if (_crossfadeConsumed >= _activeCrossfadeSamples
            || currentRead == 0)
            SwitchToNext();
        return produced;
    }

    private void SwitchToNext()
    {
        if (_next is null) return;
        LastTransitionOverlapSeconds = _crossfadeConsumed / (double)(WaveFormat.SampleRate * WaveFormat.Channels);
        EmitTrace(LastTransitionOverlapSeconds > 0 ? "overlap-completed" : "gapless-switch", LastTransitionOverlapSeconds);
        var previous = _current;
        var next = _next;
        var retired = previous.Owner;
        _current = next;
        _next = null;
        ForgetPairPlan();
        _activeSmart = null;
        _preserveBoundary = false;
        _retiredOwners.Retire(_originalNext?.Owner);
        _originalNext = null;
        _queueRevision++;
        _crossfadeConsumed = 0;
        _activeCrossfadeSamples = 0;
        _completedRaised = false;
        _retiredOwners.Retire(retired);
        SourceChanged?.Invoke(
            this,
            new PipelineSourceChangedEventArgs(
                previous.Track,
                next.Track,
                next.Tempo,
                LastTransitionOverlapSeconds,
                (next.Owner as DecodedAudio)?.SourceInfo));
    }

    private void RaiseCompleted()
    {
        if (_completedRaised) return;
        _completedRaised = true;
        Completed?.Invoke(this, EventArgs.Empty);
    }

    private static long Remaining(Source source) => Math.Max(0, source.EndSamples - source.SamplesRead);
    private static double Rms(double energy, int samples) =>
        samples > 0 && double.IsFinite(energy) ? Math.Sqrt(energy / samples) : 0;
    private long CrossfadeTargetSamples() => _next is null
        ? 0
        : Align(
            Math.Min(
                EffectiveCrossfadeSamples,
                Math.Min(_current.EndSamples, Remaining(_next))),
            WaveFormat.Channels);
    private static int Align(int value, int channels) => value - (value % channels);
    private static long Align(long value, int channels) => value - (value % channels);
    private static double NormalizeGain(double value) => double.IsFinite(value) ? Math.Clamp(value, 0, 16) : 1;
    private static bool FormatsMatch(WaveFormat a, WaveFormat b) => a.SampleRate == b.SampleRate && a.Channels == b.Channels && a.Encoding == b.Encoding;
    private static void EnsureBuffer(ref float[] buffer, int required) { if (buffer.Length < required) buffer = new float[required]; }
    private static int ReadFully(
        ISampleProvider source,
        float[] buffer,
        int requested)
    {
        var read = 0;
        while (read < requested)
        {
            var current = source.Read(
                buffer,
                read,
                requested - read);
            if (current == 0) break;
            read += current;
        }
        return read;
    }
    internal Task DrainRetiredOwnersAsync() => _retiredOwners.WhenIdleAsync();

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _current.Owner?.Dispose();
            _next?.Owner?.Dispose();
            _originalNext?.Owner?.Dispose();
            _originalNext = null;
            _next = null;
            _queueRevision++;
        }
    }

    internal sealed record PreparedCue(ISampleProvider Provider, IDisposable? Owner, long TotalSamples, long StartSamples);

    private sealed class Source(
        ISampleProvider provider,
        long totalSamples,
        IDisposable? owner,
        double gain,
        Track? track = null,
        SoundTouchSampleProvider? tempo = null)
    {
        public ISampleProvider Provider { get; } = provider;
        public long TotalSamples { get; private set; } = totalSamples;
        public long EndSamples { get; set; } = totalSamples;
        public IDisposable? Owner { get; } = owner;
        public long SamplesRead { get; set; }
        public double Gain { get; set; } = gain;
        public Track? Track { get; } = track;
        public SoundTouchSampleProvider? Tempo { get; } = tempo;

        internal void Retune(double speed, double pitchSemitones, bool preservePitch)
        {
            var before = Tempo!.Speed;
            Tempo.Retune(speed, pitchSemitones, preservePitch);
            Rescale(before / Tempo.Speed, Provider.WaveFormat.Channels);
        }

        internal Source WithTempo(double speed, double pitchSemitones, bool preservePitch, int channels)
        {
            var stage = new SoundTouchSampleProvider(Provider, Math.Max(0, TotalSamples - SamplesRead), speed, pitchSemitones, preservePitch);
            var source = new Source(stage, TotalSamples, Owner, Gain, Track, stage) { EndSamples = EndSamples, SamplesRead = SamplesRead };
            source.Rescale(1 / stage.Speed, channels);
            return source;
        }

        private void Rescale(double factor, int channels)
        {
            SamplesRead = Align((long)Math.Round(SamplesRead * factor), channels);
            TotalSamples = Align((long)Math.Round(TotalSamples * factor), channels);
            EndSamples = Align((long)Math.Round(EndSamples * factor), channels);
        }
    }
}
