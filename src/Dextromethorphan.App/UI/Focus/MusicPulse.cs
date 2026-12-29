namespace Dextromethorphan.App.UI.Focus;

/// <summary>
/// Turns the samples being heard into something worth looking at: a log-spaced spectrum that
/// adapts to the recording's own loudness, and a few slow and fast envelopes of the music.
/// Every response is written in seconds, so it moves the same at 60 and 144 frames per second.
/// </summary>
internal sealed class MusicPulse
{
    internal const int BandCount = 64;
    internal const double AnalysisInterval = 1 / 60d;
    private const int Size = 4096;          // about 90 ms: fine enough to separate bass notes
    private const int HighestRate = 50_000; // faster streams are averaged down to about this rate
    private const double LowestFrequency = 38, HighestFrequency = 13_000;
    private const double Range = 40;        // decibels shown below the loudest recent band
    private static readonly float[] Hann = Enumerable.Range(0, Size)
        .Select(i => (float)(.5 - .5 * Math.Cos(2 * Math.PI * i / (Size - 1)))).ToArray();
    private static readonly (float Cos, float Sin)[] Turns = Enumerable.Range(0, Size / 2)
        .Select(i => ((float)Math.Cos(-2 * Math.PI * i / Size), (float)Math.Sin(-2 * Math.PI * i / Size))).ToArray();

    private static readonly double[] Cloth = [.28, .21, .11, .04];

    private readonly float[] _real = new float[Size], _imaginary = new float[Size], _power = new float[Size / 2];
    private readonly double[] _decibels = new double[BandCount], _held = new double[BandCount];
    private readonly double[] _edges = new double[BandCount + 1], _tilt = new double[BandCount];
    private float[] _input = new float[Size];
    private double _reference = -30, _bassAverage, _bandRate, _elapsed, _phase;
    private bool _started;

    /// <summary>0..1 per band, bass first, smoothed so neighbours rise together like cloth.</summary>
    internal double[] Bands { get; } = new double[BandCount];
    internal double Bass { get; private set; }
    internal double Voice { get; private set; }
    internal double Level { get; private set; }
    /// <summary>Jumps on a kick and falls away.</summary>
    internal double Beat { get; private set; }

    internal delegate int SampleSource(Span<float> destination);
    private int _step = 1;
    private readonly double[] _targets = new double[BandCount];
    private double _targetBass, _targetVoice, _targetLevel;

    internal void Update(SampleSource? source, double seconds)
    {
        // A new analysis for each history row is enough. Keep following the envelopes
        // at the display's own rate, including on frames between transforms.
        _elapsed += seconds;
        _phase += seconds;
        if (!_started || _phase >= AnalysisInterval - 1e-9)
        {
            _phase = _started ? Math.Clamp(_phase - AnalysisInterval, 0, AnalysisInterval) : 0;
            _started = true;
            if (source is null || !ReadWindow(source, _elapsed)) Array.Clear(_held);
            UpdateTargets();
            _elapsed = 0;
        }
        Respond(seconds);
    }

    private bool ReadWindow(SampleSource source, double seconds)
    {
        var rate = source(_input);
        // The next song may have a much smaller ring. Probe a short window to
        // discover its rate without waiting for the old window to fill.
        if (rate <= 0 && _step > 1)
        {
            rate = source(_input.AsSpan(0, Size));
            if (rate <= 0 || StepFor(rate) == _step) return false;
        }
        if (rate <= 0) return false;
        var step = StepFor(rate);
        if (step != _step)
        {
            _step = step;
            _input = new float[Size * step];
            if (source(_input) != rate) return false;
        }
        Analyze(_input, _step, rate / (double)_step, seconds);
        return true;
    }

    private static int StepFor(int rate) => Math.Max(1, (int)Math.Round(rate / (double)HighestRate));

    private void MapBands(double rate)
    {
        _bandRate = rate;
        var ratio = Math.Min(HighestFrequency, rate * .46) / LowestFrequency;
        for (var band = 0; band <= BandCount; band++)
            _edges[band] = LowestFrequency * Math.Pow(ratio, band / (double)BandCount) * Size / rate;
        // Music falls off by a few decibels an octave. Lean against it so treble is seen too.
        for (var band = 0; band < BandCount; band++)
            _tilt[band] = 3.2 * Math.Log2(LowestFrequency * Math.Pow(ratio, (band + .5) / BandCount) / 220);
    }

    private void Analyze(ReadOnlySpan<float> input, int step, double rate, double seconds)
    {
        for (var i = 0; i < Size; i++)
        {
            float sum = 0;
            for (var j = 0; j < step; j++) sum += input[i * step + j];
            _real[i] = float.IsFinite(sum) ? sum / step * Hann[i] : 0;
            _imaginary[i] = 0;
        }
        Transform(_real, _imaginary);
        for (var i = 0; i < Size / 2; i++)
            _power[i] = (_real[i] * _real[i] + _imaginary[i] * _imaginary[i]) * (16f / Size / Size);

        if (rate != _bandRate) MapBands(rate);
        double loudest = -120;
        for (var band = 0; band < BandCount; band++)
        {
            double low = _edges[band], high = _edges[band + 1];
            double power;
            if (high - low < 1.5)
            {
                // Narrower than a bin: read between bins, or neighbouring bass bands move as one.
                var centre = (low + high) * .5;
                var bin = (int)centre;
                power = _power[bin] + (_power[bin + 1] - _power[bin]) * (centre - bin);
            }
            else
            {
                power = 0;
                for (var bin = (int)low; bin < (int)high; bin++) power = Math.Max(power, _power[bin]);
            }
            _decibels[band] = 10 * Math.Log10(power + 1e-16) + _tilt[band];
            loudest = Math.Max(loudest, _decibels[band]);
        }
        // Follow the song's own level: quickly up, slowly down, and never far enough to turn noise into a show.
        _reference += (loudest - _reference) * (1 - Math.Exp(-seconds / (loudest > _reference ? .12 : 5)));
        _reference = Math.Max(_reference, -62);
        for (var band = 0; band < BandCount; band++)
            _held[band] = Math.Pow(Math.Clamp((_decibels[band] - _reference + Range) / Range, 0, 1), 1.7);
    }

    private void UpdateTargets()
    {
        for (var band = 0; band < BandCount; band++)
        {
            double target = 0;
            for (var k = -3; k <= 3; k++) target += Cloth[Math.Abs(k)] * _held[Math.Clamp(band + k, 0, BandCount - 1)];
            _targets[band] = target;
        }
        _targetBass = Mean(_held, 0, 14);
        _targetVoice = Mean(_held, 22, 44);
        _targetLevel = Mean(_held, 0, BandCount);
    }

    private void Respond(double seconds)
    {
        double attack = 1 - Math.Exp(-seconds / .022), release = 1 - Math.Exp(-seconds / .17);
        for (var band = 0; band < BandCount; band++)
        {
            var target = _targets[band];
            Bands[band] += (target - Bands[band]) * (target > Bands[band] ? attack : release);
        }
        double bass = _targetBass, voice = _targetVoice, level = _targetLevel;
        var rise = bass - _bassAverage;
        _bassAverage += rise * (1 - Math.Exp(-seconds / .35));
        Beat = Math.Max(Beat * Math.Exp(-seconds / .22), Math.Clamp((rise - .06) * 3.2, 0, 1));
        Bass = Follow(Bass, bass, seconds, .03, .22);
        Voice = Follow(Voice, voice, seconds, .05, .30);
        Level = Follow(Level, level, seconds, .25, .8);
    }

    private static double Follow(double value, double target, double seconds, double up, double down) =>
        value + (target - value) * (1 - Math.Exp(-seconds / (target > value ? up : down)));

    private static double Mean(double[] values, int first, int end)
    {
        double sum = 0;
        for (var i = first; i < end; i++) sum += values[i];
        return sum / (end - first);
    }

    private static void Transform(float[] real, float[] imaginary)
    {
        for (int i = 1, j = 0; i < Size; i++)
        {
            var bit = Size >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) (real[i], real[j]) = (real[j], real[i]);
        }
        for (var length = 2; length <= Size; length <<= 1)
        {
            int half = length / 2, stride = Size / length;
            for (var start = 0; start < Size; start += length)
                for (var k = 0; k < half; k++)
                {
                    var (cos, sin) = Turns[k * stride];
                    int even = start + k, odd = even + half;
                    float r = cos * real[odd] - sin * imaginary[odd], m = cos * imaginary[odd] + sin * real[odd];
                    real[odd] = real[even] - r;
                    imaginary[odd] = imaginary[even] - m;
                    real[even] += r;
                    imaginary[even] += m;
                }
        }
    }
}
