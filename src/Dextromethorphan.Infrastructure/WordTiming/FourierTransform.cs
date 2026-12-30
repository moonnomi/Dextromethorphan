namespace Dextromethorphan.Infrastructure.WordTiming;

/// <summary>An in-place radix-2 transform. The twiddles and bit order are kept for one size.</summary>
internal sealed class FourierTransform
{
    private readonly float[] _cos, _sin;
    private readonly int[] _order;

    public FourierTransform(int size)
    {
        if (size < 2 || (size & (size - 1)) != 0) throw new ArgumentOutOfRangeException(nameof(size));
        Size = size;
        _cos = new float[size / 2];
        _sin = new float[size / 2];
        for (var i = 0; i < size / 2; i++)
        {
            var (sin, cos) = Math.SinCos(2 * Math.PI * i / size);
            _cos[i] = (float)cos;
            _sin[i] = (float)sin;
        }
        _order = new int[size];
        for (var i = 1; i < size; i++) _order[i] = (_order[i >> 1] >> 1) | ((i & 1) != 0 ? size >> 1 : 0);
    }

    public int Size { get; }

    /// <summary>Neither direction scales its result.</summary>
    public void Run(Span<float> real, Span<float> imaginary, bool inverse = false)
    {
        real = real[..Size];
        imaginary = imaginary[..Size];
        for (var i = 0; i < Size; i++)
        {
            var j = _order[i];
            if (j <= i) continue;
            (real[i], real[j]) = (real[j], real[i]);
            (imaginary[i], imaginary[j]) = (imaginary[j], imaginary[i]);
        }
        var direction = inverse ? 1f : -1f;
        for (var half = 1; half < Size; half <<= 1)
        {
            var stride = Size / (half * 2);
            for (var start = 0; start < Size; start += half * 2)
            {
                var upperReal = real.Slice(start, half);
                var upperImaginary = imaginary.Slice(start, half);
                var lowerReal = real.Slice(start + half, half);
                var lowerImaginary = imaginary.Slice(start + half, half);
                for (var k = 0; k < half; k++)
                {
                    float c = _cos[k * stride], s = direction * _sin[k * stride];
                    var r = lowerReal[k] * c - lowerImaginary[k] * s;
                    var i = lowerReal[k] * s + lowerImaginary[k] * c;
                    lowerReal[k] = upperReal[k] - r;
                    lowerImaginary[k] = upperImaginary[k] - i;
                    upperReal[k] += r;
                    upperImaginary[k] += i;
                }
            }
        }
    }

    public static float[] HannWindow(int size)
    {
        var window = new float[size];
        for (var i = 0; i < size; i++) window[i] = (float)(.5 - .5 * Math.Cos(2 * Math.PI * i / size));
        return window;
    }
}
