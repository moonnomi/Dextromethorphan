using Dextromethorphan.Core.Models;
using NAudio.Wave;

namespace Dextromethorphan.Infrastructure.Audio;

/// <summary>
/// Copies decoded samples into a small analysis ring while returning the exact
/// bytes supplied by the source. Output metering also runs when visualization is off.
/// </summary>
internal sealed class AudioVisualizationTapWaveProvider : IWaveProvider
{
    private const int FftSize = 2048;
    private static readonly double[] Window = Enumerable.Range(0, FftSize)
        .Select(i => .5 - .5 * Math.Cos(2 * Math.PI * i / (FftSize - 1)))
        .ToArray();
    private readonly IWaveProvider _source;
    private readonly bool _canAnalyze;
    private readonly bool _isFloat;
    private float[] _ring = [];
    private double[] _real = [], _imaginary = [], _smoothed = [];
    private readonly object _analysisGate = new();
    private int _writeIndex;
    private int _sampleCount;
    private volatile bool _enabled;
    private long _outputFrames, _nonFiniteSamples;
    private long _capturedFrames, _capturedAt;
    private double _playhead;
    private long _playheadAt;
    private long _measurementSequence;
    private long _measuredFrames;
    private double _measuredRms;
    private double _measuredPeak;
    private long _measuredNonFiniteSamples;
    private int _measuredAvailable;

    public AudioOutputMeasurement Measurement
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
                var available = _measuredAvailable != 0;
                var frames = _measuredFrames;
                var rms = _measuredRms;
                var peak = _measuredPeak;
                var nonFinite = _measuredNonFiniteSamples;
                Interlocked.MemoryBarrier();
                if (Volatile.Read(ref _measurementSequence) == start)
                    return new AudioOutputMeasurement(frames, rms, peak, nonFinite, available);
            }
        }
    }
    private static readonly Guid IeeeFloatSubFormat =
        new("00000003-0000-0010-8000-00AA00389B71");

    public AudioVisualizationTapWaveProvider(
        IWaveProvider source,
        bool canAnalyze = true)
    {
        _source = source;
        WaveFormat = source.WaveFormat;
        _canAnalyze = canAnalyze && Supports(WaveFormat);
        _isFloat = IsFloatFormat(WaveFormat);
    }

    public WaveFormat WaveFormat { get; }
    public bool Enabled
    {
        get => _enabled;
        set
        {
            // Publish storage before enabling capture. Never allocate or lock on Read,
            // and keep the same ring across rapid visibility changes.
            if (value && _canAnalyze && _ring.Length == 0)
            {
                lock (_analysisGate)
                {
                    if (_ring.Length == 0)
                    {
                        var frames = Math.Max(8192, WaveFormat.SampleRate * 3 / 5);
                        _ring = new float[System.Numerics.BitOperations.RoundUpToPowerOf2((uint)frames)];
                    }
                }
            }
            _enabled = value;
        }
    }
    /// <summary>How far ahead of the speakers samples pass through here, in seconds.</summary>
    public double OutputLatency { get; init; }

    public int Read(byte[] buffer, int offset, int count)
    {
        var read = _source.Read(buffer, offset, count);
        if (_canAnalyze && read > 0)
        {
            double energy = 0, peak = 0;
            var bytes = WaveFormat.BitsPerSample / 8;
            var samples = read / bytes;
            var channels = Math.Max(1, WaveFormat.Channels);
            var captured = _enabled ? samples / channels : 0;
            var i = 0;
            if (captured > 0)
            {
                // Meter each channel before downmixing so opposite channels never cancel in the probe.
                var write = Volatile.Read(ref _writeIndex);
                for (var frame = 0; frame < captured; frame++)
                {
                    double mixed = 0;
                    for (var channel = 0; channel < channels; channel++, i++)
                        mixed += MeasureSample(buffer, offset + i * bytes, ref energy, ref peak);
                    _ring[write] = (float)(mixed / channels);
                    write = (write + 1) & (_ring.Length - 1);
                }
                Volatile.Write(ref _writeIndex, write);
                Volatile.Write(ref _capturedAt, System.Diagnostics.Stopwatch.GetTimestamp());
                Volatile.Write(ref _capturedFrames, _capturedFrames + captured);
                Volatile.Write(ref _sampleCount, Math.Min(_ring.Length, Volatile.Read(ref _sampleCount) + captured));
            }

            // All samples when visualization is off, or just a trailing incomplete frame.
            for (; i < samples; i++)
                MeasureSample(buffer, offset + i * bytes, ref energy, ref peak);
            _outputFrames += read / WaveFormat.BlockAlign;
            PublishMeasurement(
                _outputFrames,
                Math.Sqrt(energy / Math.Max(1, samples)),
                peak,
                _nonFiniteSamples);
        }
        return read;
    }

    private void PublishMeasurement(long frames, double rms, double peak, long nonFiniteSamples)
    {
        var sequence = Volatile.Read(ref _measurementSequence);
        Volatile.Write(ref _measurementSequence, sequence + 1);
        Interlocked.MemoryBarrier();
        _measuredFrames = frames;
        _measuredRms = rms;
        _measuredPeak = peak;
        _measuredNonFiniteSamples = nonFiniteSamples;
        _measuredAvailable = 1;
        Volatile.Write(ref _measurementSequence, sequence + 2);
    }

    public void Reset()
    {
        Array.Clear(_ring);
        Array.Clear(_smoothed);
        Volatile.Write(ref _writeIndex, 0);
        Volatile.Write(ref _sampleCount, 0);
        _playhead = 0;
    }

    /// <summary>
    /// Copies the mono samples being heard right now, oldest first. The device pulls audio in
    /// blocks well ahead of time, so the newest samples would arrive early and in visible jerks;
    /// a playhead that runs on the wall clock and follows the blocks turns that into a smooth feed.
    /// Call from one thread. Returns false when there is nothing to read yet.
    /// </summary>
    public bool TryCopyAudible(Span<float> destination)
    {
        // A rate change can leave the caller with a larger window than this tap can hold.
        if (!_enabled || !_canAnalyze || destination.Length > Volatile.Read(ref _sampleCount)) return false;
        long captured = Volatile.Read(ref _capturedFrames), at = Volatile.Read(ref _capturedAt);
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        double rate = WaveFormat.SampleRate;
        var since = System.Diagnostics.Stopwatch.GetElapsedTime(at, now).TotalSeconds;
        if (since > .6) return false; // starved: paused or stopped
        var audible = captured - OutputLatency * rate + since * rate;
        if (_playhead <= 0 || Math.Abs(audible - _playhead) > rate * .25) _playhead = audible;
        else
        {
            var step = System.Diagnostics.Stopwatch.GetElapsedTime(_playheadAt, now).TotalSeconds;
            _playhead += step * rate;
            _playhead += (audible - _playhead) * (1 - Math.Exp(-step * 3));
        }
        _playheadAt = now;

        var behind = Math.Clamp(captured - (long)_playhead, 0, _ring.Length - destination.Length);
        var start = (Volatile.Read(ref _writeIndex) - (int)behind - destination.Length) & (_ring.Length - 1);
        var first = Math.Min(destination.Length, _ring.Length - start);
        _ring.AsSpan(start, first).CopyTo(destination);
        _ring.AsSpan(0, destination.Length - first).CopyTo(destination[first..]);
        return true;
    }

    public AudioVisualizationSnapshot Snapshot(int requestedBandCount)
    {
        var bandCount = Math.Clamp(requestedBandCount, 8, 96);
        if (!_enabled)
            return AudioVisualizationSnapshot.Empty(bandCount);
        if (!_canAnalyze)
            return AudioVisualizationSnapshot.Empty(
                bandCount,
                "Spectrum analysis is unavailable for this encoded stream.");
        if (Volatile.Read(ref _sampleCount) < FftSize)
            return AudioVisualizationSnapshot.Empty(bandCount);

        lock (_analysisGate)
        {
            // Focus reads mono samples directly and never needs this spectrum workspace.
            if (_real.Length == 0)
            {
                _real = new double[FftSize];
                _imaginary = new double[FftSize];
                _smoothed = new double[96];
            }
            CopyLatestSamples();
            double peak = 0;
            for (var i = 0; i < FftSize; i++)
                peak = Math.Max(peak, Math.Abs(_real[i]));
            ApplyWindow();
            Transform();

            var bands = new double[bandCount];
            var nyquist = WaveFormat.SampleRate / 2d;
            var maximumFrequency = Math.Min(18000d, nyquist);
            const double minimumFrequency = 45d;
            for (var band = 0; band < bandCount; band++)
            {
                var startFrequency = minimumFrequency * Math.Pow(
                    maximumFrequency / minimumFrequency,
                    band / (double)bandCount);
                var endFrequency = minimumFrequency * Math.Pow(
                    maximumFrequency / minimumFrequency,
                    (band + 1d) / bandCount);
                var startBin = Math.Clamp(
                    (int)Math.Floor(startFrequency * FftSize / WaveFormat.SampleRate),
                    1,
                    FftSize / 2 - 1);
                var endBin = Math.Clamp(
                    (int)Math.Ceiling(endFrequency * FftSize / WaveFormat.SampleRate),
                    startBin + 1,
                    FftSize / 2);
                double maximum = 0;
                for (var bin = startBin; bin < endBin; bin++)
                {
                    var magnitude = Math.Sqrt(
                        _real[bin] * _real[bin]
                        + _imaginary[bin] * _imaginary[bin]) / (FftSize / 2d);
                    var normalized = Math.Clamp(
                        (20 * Math.Log10(magnitude + 1e-9) + 72) / 72,
                        0,
                        1);
                    maximum = Math.Max(maximum, Math.Sqrt(normalized));
                }

                var previous = _smoothed[band];
                var next = maximum > previous
                    ? previous + (maximum - previous) * .68
                    : previous * .82;
                _smoothed[band] = next;
                bands[band] = next;
            }

            return new(bands, Math.Clamp(peak, 0, 1), true);
        }
    }

    private double MeasureSample(byte[] buffer, int offset, ref double energy, ref double peak)
    {
        var sample = ReadSample(buffer, offset);
        if (!double.IsFinite(sample)) _nonFiniteSamples++;
        else
        {
            energy += sample * sample;
            peak = Math.Max(peak, Math.Abs(sample));
        }
        return sample;
    }

    private double ReadSample(byte[] buffer, int offset)
    {
        if (_isFloat)
            return WaveFormat.BitsPerSample == 64
                ? BitConverter.ToDouble(buffer, offset)
                : BitConverter.ToSingle(buffer, offset);
        return WaveFormat.BitsPerSample switch
        {
            8 => (buffer[offset] - 128) / 128d,
            16 => BitConverter.ToInt16(buffer, offset) / 32768d,
            24 => ReadInt24(buffer, offset) / 8388608d,
            32 => BitConverter.ToInt32(buffer, offset) / 2147483648d,
            _ => 0
        };
    }

    private static int ReadInt24(byte[] buffer, int offset)
    {
        var value = buffer[offset]
                    | buffer[offset + 1] << 8
                    | buffer[offset + 2] << 16;
        return (value & 0x800000) == 0 ? value : value | unchecked((int)0xFF000000);
    }

    private void CopyLatestSamples()
    {
        var end = Volatile.Read(ref _writeIndex);
        var start = (end - FftSize + _ring.Length) & (_ring.Length - 1);
        for (var i = 0; i < FftSize; i++)
        {
            _real[i] = _ring[(start + i) & (_ring.Length - 1)];
            _imaginary[i] = 0;
        }
    }

    private void ApplyWindow()
    {
        for (var i = 0; i < FftSize; i++)
            _real[i] *= Window[i];
    }

    private void Transform()
    {
        var j = 0;
        for (var i = 1; i < FftSize; i++)
        {
            var bit = FftSize >> 1;
            while ((j & bit) != 0) { j ^= bit; bit >>= 1; }
            j ^= bit;
            if (i >= j) continue;
            (_real[i], _real[j]) = (_real[j], _real[i]);
            (_imaginary[i], _imaginary[j]) = (_imaginary[j], _imaginary[i]);
        }
        for (var length = 2; length <= FftSize; length <<= 1)
        {
            var angle = -2 * Math.PI / length;
            var stepReal = Math.Cos(angle);
            var stepImaginary = Math.Sin(angle);
            for (var start = 0; start < FftSize; start += length)
            {
                double wr = 1, wi = 0;
                for (var offset = 0; offset < length / 2; offset++)
                {
                    var even = start + offset;
                    var odd = even + length / 2;
                    var tr = wr * _real[odd] - wi * _imaginary[odd];
                    var ti = wr * _imaginary[odd] + wi * _real[odd];
                    _real[odd] = _real[even] - tr;
                    _imaginary[odd] = _imaginary[even] - ti;
                    _real[even] += tr;
                    _imaginary[even] += ti;
                    (wr, wi) = (wr * stepReal - wi * stepImaginary,
                        wr * stepImaginary + wi * stepReal);
                }
            }
        }
    }

    private static bool Supports(WaveFormat format)
    {
        if (IsFloatFormat(format))
            return format.BitsPerSample is 32 or 64;
        return format.Encoding is WaveFormatEncoding.Pcm
                or WaveFormatEncoding.Extensible
            && format.BitsPerSample is 8 or 16 or 24 or 32;
    }

    private static bool IsFloatFormat(WaveFormat format) =>
        format.Encoding == WaveFormatEncoding.IeeeFloat
        || format is WaveFormatExtensible extensible
        && extensible.SubFormat == IeeeFloatSubFormat;
}
