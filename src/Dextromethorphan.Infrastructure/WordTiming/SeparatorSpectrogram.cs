namespace Dextromethorphan.Infrastructure.WordTiming;

/// <summary>
/// The spectrogram the vocal separator takes and returns. It is worked out here because the
/// separator's own transform uses complex numbers, which its converted form cannot hold.
/// </summary>
internal sealed class SeparatorSpectrogram
{
    public const int SampleRate = 44_100;
    /// <summary>The separator always hears 7.8 seconds at a time.</summary>
    public const int PieceLength = 343_980;
    public const int Bins = 2048, Frames = 336;
    private const int Window = 4096, Hop = 1024, Lead = 1536;
    // Every sample lies under four windows whose squares always add up to this.
    private const float Overlap = 1.5f;

    private readonly FourierTransform _transform = new(Window);
    private readonly float[] _window = FourierTransform.HannWindow(Window);
    private readonly float[] _real = new float[Window], _imaginary = new float[Window];

    /// <summary>Fills [left real, left imaginary, right real, right imaginary] × bins × frames.</summary>
    public void Forward(ReadOnlySpan<float> left, ReadOnlySpan<float> right, Span<float> spectrum)
    {
        const int channel = Bins * Frames;
        var leftReal = spectrum[..channel];
        var leftImaginary = spectrum.Slice(channel, channel);
        var rightReal = spectrum.Slice(channel * 2, channel);
        var rightImaginary = spectrum.Slice(channel * 3, channel);
        for (var frame = 0; frame < Frames; frame++)
        {
            var from = frame * Hop - Lead;
            // Two real signals share one complex transform.
            for (var i = 0; i < Window; i++)
            {
                var at = Reflect(from + i, PieceLength);
                _real[i] = left[at] * _window[i];
                _imaginary[i] = right[at] * _window[i];
            }
            _transform.Run(_real, _imaginary);
            const float scale = 1f / 128; // half, over the square root of the window's length
            for (int bin = 0, at = frame; bin < Bins; bin++, at += Frames)
            {
                var mirror = (Window - bin) & (Window - 1);
                leftReal[at] = (_real[bin] + _real[mirror]) * scale;
                leftImaginary[at] = (_imaginary[bin] - _imaginary[mirror]) * scale;
                rightReal[at] = (_imaginary[bin] + _imaginary[mirror]) * scale;
                rightImaginary[at] = (_real[mirror] - _real[bin]) * scale;
            }
        }
    }

    /// <summary>Turns a spectrogram back into sound and adds the mean of both channels to <paramref name="mono"/>.</summary>
    public void AddInverse(ReadOnlySpan<float> spectrum, Span<float> mono)
    {
        const int channel = Bins * Frames;
        for (var frame = 0; frame < Frames; frame++)
        {
            Array.Clear(_real);
            Array.Clear(_imaginary);
            for (int bin = 0, at = frame; bin < Bins; bin++, at += Frames)
            {
                // Mean of two channels, doubled to stand in for the mirrored half.
                var weight = bin == 0 ? .5f : 1f;
                _real[bin] = (spectrum[at] + spectrum[channel * 2 + at]) * weight;
                _imaginary[bin] = (spectrum[channel + at] + spectrum[channel * 3 + at]) * weight;
            }
            _transform.Run(_real, _imaginary, inverse: true);
            var from = frame * Hop - Lead;
            var first = Math.Max(0, -from);
            var last = Math.Min(Window, PieceLength - from);
            const float scale = 1f / 64 / Overlap;
            for (var i = first; i < last; i++) mono[from + i] += _real[i] * _window[i] * scale;
        }
    }

    internal static int Reflect(int index, int length)
    {
        if (length == 1) return 0;
        while ((uint)index >= (uint)length) index = index < 0 ? -index : 2 * (length - 1) - index;
        return index;
    }
}
