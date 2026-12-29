using Dextromethorphan.Infrastructure.Audio;
using NAudio.Wave;
using Dextromethorphan.Infrastructure.Audio.Dsp;

namespace Dextromethorphan.Tests;

public sealed class AudioVisualizationTapTests
{
    [Fact]
    public void TrackFadeOutDoesNotDuckTheIncomingCrossfadeAtBoundary()
    {
        using var transition = new TransitionSampleProvider(new ConstantSamples(.4f), 8, 1);
        transition.QueueNext(new ConstantSamples(.2f), 8);
        var fade = new FadeEnvelopeSampleProvider(transition,
            () => (TimeSpan.FromSeconds(1.99), TimeSpan.FromSeconds(2)),
            () => transition.Measurement.Overlapping)
        { FadeOutSeconds = 1 };
        var buffer = new float[4];
        fade.Read(buffer, 0, 4);
        fade.Read(buffer, 0, 4);
        Assert.True(transition.Measurement.Overlapping);
        Assert.Equal(.4f, buffer[0], 6);
        Assert.Equal(.2f, buffer[^1], 6);
        Assert.All(buffer, sample => Assert.True(sample >= .2f));
    }

    [Fact]
    public void OutputProbeMeasuresWeightedMixAfterFinalGainWithoutChangingBytes()
    {
        using var transition = new TransitionSampleProvider(new ConstantSamples(.4f), 8, 1);
        transition.QueueNext(new ConstantSamples(.2f), 8);
        var gain = new GainLimiterSampleProvider(transition) { Gain = .5 };
        var tap = new AudioVisualizationTapWaveProvider(gain.ToWaveProvider());
        var buffer = new byte[16];
        Assert.Equal(16, tap.Read(buffer, 0, 16));
        Assert.False(transition.Measurement.Overlapping);
        Assert.Equal(16, tap.Read(buffer, 0, 16));
        var samples = Enumerable.Range(0, 4).Select(i => BitConverter.ToSingle(buffer, i * 4)).ToArray();
        Assert.True(transition.Measurement.Overlapping);
        Assert.Equal(4, transition.Measurement.MixedFrames);
        Assert.True(transition.Measurement.OutgoingRms > 0);
        Assert.True(transition.Measurement.IncomingRms > 0);
        Assert.Equal(8, tap.Measurement.Frames);
        Assert.Equal(Math.Sqrt(samples.Average(x => (double)x * x)), tap.Measurement.Rms, 8);
        Assert.Equal(samples.Max(x => Math.Abs((double)x)), tap.Measurement.Peak, 8);
        Assert.Equal(.2, samples[0], 6);
        Assert.Equal(.1, samples[^1], 6);
    }

    [Fact]
    public void OutputProbeDoesNotCancelOppositeStereoChannels()
    {
        var bytes = new byte[8];
        BitConverter.GetBytes(.5f).CopyTo(bytes, 0);
        BitConverter.GetBytes(-.5f).CopyTo(bytes, 4);
        var tap = new AudioVisualizationTapWaveProvider(new MemoryWaveProvider(
            WaveFormat.CreateIeeeFloatWaveFormat(48000, 2), bytes));
        var buffer = new byte[12];
        Assert.Equal(8, tap.Read(buffer, 4, 8));
        Assert.Equal(bytes, buffer.Skip(4));
        Assert.Equal(.5, tap.Measurement.Rms);
        Assert.Equal(.5, tap.Measurement.Peak);
        Assert.Equal(1, tap.Measurement.Frames);
    }

    private sealed class ConstantSamples(float value) : ISampleProvider
    {
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(4, 1);
        public int Read(float[] buffer, int offset, int count) { Array.Fill(buffer, value, offset, count); return count; }
    }

    [Fact]
    public void Read_ReturnsExactSourceBytes_WhenVisualizationIsEnabled()
    {
        var format = new WaveFormat(48000, 16, 2);
        var sourceBytes = CreateSine(format, 4096, 880);
        var source = new MemoryWaveProvider(format, sourceBytes);
        var tap = new AudioVisualizationTapWaveProvider(source)
        {
            Enabled = true
        };
        var output = new byte[sourceBytes.Length];

        var read = tap.Read(output, 0, output.Length);

        Assert.Equal(sourceBytes.Length, read);
        Assert.Equal(sourceBytes, output);
    }

    [Fact]
    public void EnabledTapMetersAllChannelsAndCopiesOnlyCompleteFrames()
    {
        float[] samples = [.5f, -.5f, .25f, .75f, float.NaN, .5f, -1];
        var bytes = new byte[samples.Length * sizeof(float)];
        Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
        var format = WaveFormat.CreateIeeeFloatWaveFormat(48_000, 2);
        var tap = new AudioVisualizationTapWaveProvider(new MemoryWaveProvider(format, bytes)) { Enabled = true };
        var output = new byte[bytes.Length + 4];
        Assert.Equal(bytes.Length, tap.Read(output, 4, bytes.Length));
        Assert.Equal(bytes, output[4..]);
        Assert.Equal(3, tap.Measurement.Frames);
        Assert.Equal(1, tap.Measurement.NonFiniteSamples);
        Assert.Equal(1, tap.Measurement.Peak);
        Assert.Equal(Math.Sqrt(2.375 / 7), tap.Measurement.Rms, 10);
        var mono = new float[3];
        Assert.True(tap.TryCopyAudible(mono));
        Assert.Equal(0, mono[0]);
        Assert.Equal(.5f, mono[1]);
        Assert.True(float.IsNaN(mono[2]));
        Assert.False(tap.TryCopyAudible(new float[4]));
    }

    [Fact]
    public void SmallerTapRejectsPreviousRatesWindowAndCopiesAcrossRingWrap()
    {
        var format = new WaveFormat(8_000, 16, 2); // 8,192 frame ring
        var bytes = CreateSine(format, 16_400, 230);
        var tap = new AudioVisualizationTapWaveProvider(new MemoryWaveProvider(format, bytes)) { Enabled = true };
        Assert.Equal(bytes.Length, tap.Read(new byte[bytes.Length], 0, bytes.Length));
        Assert.False(tap.TryCopyAudible(new float[16_384])); // previous 192 kHz window
        var mono = new float[4_096];
        Assert.True(tap.TryCopyAudible(mono));
        for (var i = 0; i < mono.Length; i++)
            Assert.Equal(BitConverter.ToInt16(bytes, bytes.Length - (mono.Length - i) * format.BlockAlign) / 32768f, mono[i]);
        tap.Reset();
        Assert.False(tap.TryCopyAudible(mono));
    }

    [Fact]
    public void Snapshot_ReportsFrequencyEnergy_AfterEnoughAudio()
    {
        var format = new WaveFormat(48000, 16, 2);
        var sourceBytes = CreateSine(format, 4096, 1000);
        var tap = new AudioVisualizationTapWaveProvider(
            new MemoryWaveProvider(format, sourceBytes))
        {
            Enabled = true
        };
        tap.Read(new byte[sourceBytes.Length], 0, sourceBytes.Length);

        var snapshot = tap.Snapshot(28);

        Assert.True(snapshot.IsActive);
        Assert.Equal(28, snapshot.Bands.Count);
        Assert.Contains(snapshot.Bands, value => value > .2);
        Assert.InRange(snapshot.Peak, .49, .51);
    }

    [Fact]
    public void DisabledTap_DoesNotRetainVisualizationData()
    {
        var format = new WaveFormat(44100, 16, 2);
        var sourceBytes = CreateSine(format, 4096, 440);
        var tap = new AudioVisualizationTapWaveProvider(
            new MemoryWaveProvider(format, sourceBytes));
        tap.Read(new byte[sourceBytes.Length], 0, sourceBytes.Length);

        var snapshot = tap.Snapshot(28);

        Assert.False(snapshot.IsActive);
        Assert.All(snapshot.Bands, value => Assert.Equal(0, value));
    }

    [Fact]
    public void HighRateTapDefersBuffersAndReusesThemAcrossVisibilityChanges()
    {
        var format = new WaveFormat(192000, 16, 2);
        var bytes = CreateSine(format, 8192, 440);
        var source = new MemoryWaveProvider(format, bytes);
        var output = new byte[bytes.Length];
        var half = output.Length / 2;
        _ = new AudioVisualizationTapWaveProvider(source);
        var start = GC.GetAllocatedBytesForCurrentThread();
        var tap = new AudioVisualizationTapWaveProvider(source);
        tap.Reset();
        var disabledBytes = tap.Read(output, 0, half);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.InRange(allocated, 0, 8192);
        Assert.Equal(half, disabledBytes);
        Assert.Equal(4096, tap.Measurement.Frames);

        tap.Enabled = true;
        Assert.Equal(half, tap.Read(output, half, half));
        Assert.True(tap.TryCopyAudible(new float[4096]));
        Assert.True(tap.Snapshot(28).IsActive);
        Assert.Equal(bytes, output);
        start = GC.GetAllocatedBytesForCurrentThread();
        tap.Enabled = false;
        tap.Reset();
        tap.Enabled = true;
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - start, 0, 8192);
        Assert.False(tap.Snapshot(28).IsActive);
    }

    private static byte[] CreateSine(
        WaveFormat format,
        int frames,
        double frequency)
    {
        var bytes = new byte[frames * format.BlockAlign];
        for (var frame = 0; frame < frames; frame++)
        {
            var sample = (short)Math.Round(
                Math.Sin(2 * Math.PI * frequency * frame / format.SampleRate)
                * short.MaxValue * .5);
            for (var channel = 0; channel < format.Channels; channel++)
            {
                var offset = frame * format.BlockAlign + channel * 2;
                bytes[offset] = (byte)sample;
                bytes[offset + 1] = (byte)(sample >> 8);
            }
        }
        return bytes;
    }

    private sealed class MemoryWaveProvider(
        WaveFormat waveFormat,
        byte[] bytes) : IWaveProvider
    {
        private int _position;
        public WaveFormat WaveFormat { get; } = waveFormat;

        public int Read(byte[] buffer, int offset, int count)
        {
            var available = Math.Min(count, bytes.Length - _position);
            if (available <= 0) return 0;
            Array.Copy(bytes, _position, buffer, offset, available);
            _position += available;
            return available;
        }
    }
}
