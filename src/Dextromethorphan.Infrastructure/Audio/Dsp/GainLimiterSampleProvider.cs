using NAudio.Wave;

namespace Dextromethorphan.Infrastructure.Audio.Dsp;

/// <summary>Applies gain using double precision and provides a final clipping guard.</summary>
public sealed class GainLimiterSampleProvider(ISampleProvider source) : ISampleProvider
{
    private double _gain = 1;
    private double _peak;
    private long _clippedSamples, _invalidSamples;
    public WaveFormat WaveFormat => source.WaveFormat;
    public double Gain { get => Volatile.Read(ref _gain); set => Volatile.Write(ref _gain, Math.Clamp(value, 0, 16)); }
    public bool PreventClipping { get; set; } = true;
    public double Peak => Volatile.Read(ref _peak);
    public long ClippedSamples => Interlocked.Read(ref _clippedSamples);
    public long InvalidSamples => Interlocked.Read(ref _invalidSamples);

    public int Read(float[] buffer, int offset, int count)
    {
        var read = source.Read(buffer, offset, count);
        var gain = Gain;
        var preventClipping = PreventClipping;
        long clipped = 0, invalid = 0;
        double blockPeak = 0;
        for (var i = offset; i < offset + read; i++)
        {
            var mixed = (double)buffer[i] * gain;
            if (!double.IsFinite(mixed) || (!preventClipping && Math.Abs(mixed) > float.MaxValue))
            {
                buffer[i] = 0;
                invalid++;
                continue;
            }
            blockPeak = Math.Max(blockPeak, Math.Abs(mixed));
            if (preventClipping && Math.Abs(mixed) > 1)
            {
                clipped++;
                mixed = Math.Clamp(mixed, -1d, 1d);
            }
            buffer[i] = (float)mixed;
        }
        Volatile.Write(ref _peak, blockPeak);
        if (clipped > 0) Interlocked.Add(ref _clippedSamples, clipped);
        if (invalid > 0) Interlocked.Add(ref _invalidSamples, invalid);
        return read;
    }
}
