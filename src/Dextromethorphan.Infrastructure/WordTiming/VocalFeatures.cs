namespace Dextromethorphan.Infrastructure.WordTiming;

/// <summary>Prepares isolated vocals for the word model: half the sample rate, then a mel spectrogram.</summary>
internal static class VocalFeatures
{
    public const int SampleRate = 22_050;
    public const int Bands = 128;
    private const int Window = 512, Hop = 256, Bins = Window / 2 + 1;
    private const int KernelReach = 64;

    public static float[] HalveRate(ReadOnlySpan<float> samples)
    {
        var kernel = new double[KernelReach * 2 + 1];
        double total = 0;
        for (var i = 0; i < kernel.Length; i++)
        {
            double t = i - KernelReach, x = t * .5 * .95;
            var sinc = x == 0 ? 1 : Math.Sin(Math.PI * x) / (Math.PI * x);
            var edge = t / KernelReach;
            total += kernel[i] = sinc * Bessel(8 * Math.Sqrt(Math.Max(0, 1 - edge * edge))) / Bessel(8);
        }
        var taps = Array.ConvertAll(kernel, value => (float)(value / total));
        var result = new float[(samples.Length + 1) / 2];
        for (var i = 0; i < result.Length; i++)
        {
            var from = i * 2 - KernelReach;
            var first = Math.Max(0, -from);
            var last = Math.Min(taps.Length, samples.Length - from);
            result[i] = last > first
                ? System.Numerics.Tensors.TensorPrimitives.Dot(taps.AsSpan(first, last - first), samples.Slice(from + first, last - first))
                : 0;
        }
        return result;
    }

    private static double Bessel(double x)
    {
        double sum = 1, term = 1;
        for (var k = 1; k < 40; k++)
        {
            term *= x / (2 * k) * (x / (2 * k));
            sum += term;
        }
        return sum;
    }

    /// <summary>Bands × frames, one frame every 256 samples.</summary>
    public static float[] Mel(float[] samples, out int frames)
    {
        var count = samples.Length < 2 ? 0 : 1 + samples.Length / Hop;
        frames = count;
        var mel = new float[Bands * count];
        if (count == 0) return mel;
        var filters = Filters();
        var window = FourierTransform.HannWindow(Window);
        var transform = new FourierTransform(Window);
        Span<float> real = stackalloc float[Window];
        Span<float> imaginary = stackalloc float[Window];
        Span<float> power = stackalloc float[Bins];
        for (var frame = 0; frame < count; frame++)
        {
            var from = frame * Hop - Window / 2;
            for (var i = 0; i < Window; i++)
                real[i] = samples[SeparatorSpectrogram.Reflect(from + i, samples.Length)] * window[i];
            imaginary.Clear();
            transform.Run(real, imaginary);
            for (var bin = 0; bin < Bins; bin++) power[bin] = real[bin] * real[bin] + imaginary[bin] * imaginary[bin];
            for (var band = 0; band < Bands; band++)
            {
                var sum = 0f;
                var (first, weights) = filters[band];
                for (var i = 0; i < weights.Length; i++) sum += weights[i] * power[first + i];
                mel[band * count + frame] = sum;
            }
        }
        return mel;
    }

    internal static (int First, float[] Weights)[] Filters()
    {
        static double ToMel(double hertz) => 2595 * Math.Log10(1 + hertz / 700);
        static double ToHertz(double mel) => 700 * (Math.Pow(10, mel / 2595) - 1);
        var top = ToMel(SampleRate / 2);
        var points = Enumerable.Range(0, Bands + 2).Select(i => ToHertz(top * i / (Bands + 1))).ToArray();
        var filters = new (int, float[])[Bands];
        for (var band = 0; band < Bands; band++)
        {
            double low = points[band], middle = points[band + 1], high = points[band + 2];
            var weights = new float[Bins];
            for (var bin = 0; bin < Bins; bin++)
            {
                var hertz = (double)(SampleRate / 2) * bin / (Bins - 1);
                weights[bin] = (float)Math.Max(0, Math.Min((hertz - low) / (middle - low), (high - hertz) / (high - middle)));
            }
            var first = Array.FindIndex(weights, weight => weight > 0);
            var last = Array.FindLastIndex(weights, weight => weight > 0);
            filters[band] = first < 0 ? (0, []) : (first, weights[first..(last + 1)]);
        }
        return filters;
    }
}
