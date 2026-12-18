using Dextromethorphan.Core.Models;
using Dextromethorphan.Infrastructure.Audio;
using Dextromethorphan.Infrastructure.Audio.Dsp;
using NAudio.Wave;

namespace Dextromethorphan.Tests;

public sealed class DspQualificationTests
{
    private static readonly string Corpus = Path.Combine(
        AppContext.BaseDirectory,
        "Fixtures",
        "AudioFormats");

    [Fact]
    public void GaplessJoinsChunkedStereoFixturesWithoutLossOrDuplication()
    {
        var firstSamples = Enumerable.Range(1, 514)
            .Select(value => value / 10_000f)
            .ToArray();
        var secondSamples = Enumerable.Range(1_001, 386)
            .Select(value => value / 10_000f)
            .ToArray();
        var first = new ChunkedSampleProvider(
            firstSamples,
            48_000,
            2,
            37);
        var second = new ChunkedSampleProvider(
            secondSamples,
            48_000,
            2,
            23);
        using var transition = new TransitionSampleProvider(
            first,
            firstSamples.Length);
        var traces = new List<TransitionTrace>();
        transition.Trace += (_, trace) => traces.Add(trace);
        transition.QueueNext(second, secondSamples.Length);

        var output = Drain(transition, [62, 254, 18, 512]);

        Assert.Equal(
            firstSamples.Concat(secondSamples),
            output);
        Assert.Equal(0, transition.LastTransitionOverlapSeconds);
        Assert.Contains(traces, trace => trace.Operation == "gapless-switch");
        Assert.DoesNotContain(traces, trace => trace.Operation == "overlap-started");
    }

    [Fact]
    public void CrossfadeHasEqualPowerEndpointsAndNoBoundarySilence()
    {
        var first = new ChunkedSampleProvider(
            Enumerable.Repeat(1f, 8).ToArray(),
            4,
            1,
            2);
        var second = new ChunkedSampleProvider(
            Enumerable.Repeat(0.5f, 8).ToArray(),
            4,
            1,
            3);
        using var transition = new TransitionSampleProvider(
            first,
            8,
            crossfadeSeconds: 1);
        var traces = new List<TransitionTrace>();
        transition.Trace += (_, trace) => traces.Add(trace);
        transition.QueueNext(second, 8);

        var output = Drain(transition, [3, 2, 7]);

        Assert.Equal(12, output.Length);
        Assert.Equal(1, transition.LastTransitionOverlapSeconds);
        Assert.Equal(new[] { "next-ready", "overlap-started", "overlap-completed" },
            traces.Select(trace => trace.Operation));
        Assert.Equal(1, traces[^1].ActualOverlapSeconds);
        var fade = output.Skip(4).Take(4).ToArray();
        for (var frame = 0; frame < fade.Length; frame++)
        {
            var angle = frame / 3d * Math.PI / 2;
            var expected = Math.Cos(angle)
                           + 0.5 * Math.Sin(angle);
            Assert.Equal(expected, fade[frame], precision: 6);
        }
        Assert.All(output, sample => Assert.True(sample >= 0.5f));
        Assert.Equal(1f, fade[0]);
        Assert.Equal(0.5f, fade[^1]);
    }

    [Fact]
    public void CrossfadeAppliesEachTracksReplayGainBeforeMixing()
    {
        using var transition = new TransitionSampleProvider(
            new ChunkedSampleProvider(Enumerable.Repeat(1f, 8).ToArray(), 4, 1, 3),
            8,
            crossfadeSeconds: 1,
            initialGain: .5)
        { Shape = new CrossfadeShape { Curve = CrossfadeCurve.Linear } };
        transition.QueueNext(
            new ChunkedSampleProvider(Enumerable.Repeat(1f, 8).ToArray(), 4, 1, 3),
            8,
            gain: .25);

        var output = Drain(transition, [3, 5, 2]);
        var overlap = output.Skip(4).Take(4).ToArray();

        Assert.Equal(12, output.Length);
        Assert.Equal(.5f, output[0]);
        Assert.Equal(.25f, output[^1]);
        for (var frame = 0; frame < overlap.Length; frame++)
        {
            var progress = frame / 3d;
            Assert.Equal(.5 * (1 - progress) + .25 * progress, overlap[frame], 6);
        }
    }

    [Fact]
    public void DynamicPlanUsesOutgoingAndIncomingCuePointsWithoutEditingSources()
    {
        var incoming = Enumerable.Repeat(0f, 4).Concat(Enumerable.Repeat(.8f, 8)).ToArray();
        using var transition = new TransitionSampleProvider(
            new ChunkedSampleProvider(Enumerable.Repeat(.4f, 16).ToArray(), 4, 1, 3),
            16,
            crossfadeSeconds: 1)
        { Shape = new CrossfadeShape { Curve = CrossfadeCurve.Linear } };
        transition.QueueNext(new ChunkedSampleProvider(incoming, 4, 1, 3), 12);

        var cue = new TransitionSampleProvider.PreparedCue(
            new ChunkedSampleProvider(incoming[4..], 4, 1, 3), null, 12, 4);
        Assert.True(transition.TryInstallPlan(transition.QueueRevision, 1, 2, cue));
        var output = Drain(transition, [3, 5, 2]);

        Assert.Equal(12, output.Length);
        Assert.Equal(.4f, output[0]);
        Assert.Equal(.8f, output[^1]);
        Assert.DoesNotContain(output, sample => sample == 0);
        Assert.Equal(1, transition.LastTransitionOverlapSeconds);
    }

    [Fact]
    public void DisablingDynamicPlanRestoresIncomingFileStart()
    {
        var incoming = Enumerable.Repeat(0f, 4).Concat(Enumerable.Repeat(.8f, 8)).ToArray();
        using var transition = new TransitionSampleProvider(
            new ChunkedSampleProvider(Enumerable.Repeat(.4f, 16).ToArray(), 4, 1, 3),
            16,
            crossfadeSeconds: 1);
        transition.QueueNext(new ChunkedSampleProvider(incoming, 4, 1, 3), 12);
        var cue = new TransitionSampleProvider.PreparedCue(
            new ChunkedSampleProvider(incoming[4..], 4, 1, 3), null, 12, 4);
        Assert.True(transition.TryInstallPlan(transition.QueueRevision, 1, 1, cue));

        transition.RestoreFullEnding(fixedSeconds: 0);
        var output = Drain(transition, [3, 5, 2]);

        Assert.Equal(28, output.Length);
        Assert.Equal(incoming, output[16..]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LateOrSupersededCueLeavesTheCurrentQueuedReaderUntouched(bool replaceQueue)
    {
        var outgoing = Enumerable.Repeat(.2f, 16).ToArray();
        using var transition = new TransitionSampleProvider(new ChunkedSampleProvider(outgoing, 4, 1, 4), 16);
        var incoming = new[] { .3f, .4f, .5f, .6f };
        transition.QueueNext(new ChunkedSampleProvider(incoming, 4, 1, 4), 4);
        var revision = transition.QueueRevision;
        if (replaceQueue)
        {
            incoming = [.7f, .8f, .9f, 1f];
            transition.QueueNext(new ChunkedSampleProvider(incoming, 4, 1, 4), 4);
        }
        else Assert.Equal(12, transition.Read(new float[12], 0, 12));
        var cue = new TransitionSampleProvider.PreparedCue(
            new ChunkedSampleProvider([.95f, .95f], 4, 1, 4), null, 4, 2);

        Assert.False(transition.TryInstallPlan(revision, 1, 1, cue));
        transition.CrossfadeSeconds = 0;
        Assert.Equal(incoming, Drain(transition, [3, 5, 2])[^4..]);
    }

    [Fact]
    public void CorrelatedLoudCleanTonesDoNotClipDuringProtectedCrossfade()
    {
        const int rate = 48_000;
        const int trackFrames = 4800;
        var clean = Enumerable.Range(0, trackFrames)
            .SelectMany(frame =>
            {
                var sine = (float)Math.Sin(frame * Math.Tau / 48);
                return new[] { .98f * sine, -.35f * sine };
            })
            .ToArray();
        float[] Render(bool protectedMix, out long clipped)
        {
            using var transition = new TransitionSampleProvider(
                new ChunkedSampleProvider(clean, rate, 2, 512), clean.Length, .05)
            { ProtectMixHeadroom = protectedMix };
            transition.QueueNext(new ChunkedSampleProvider(clean, rate, 2, 512), clean.Length);
            var guard = new GainLimiterSampleProvider(transition);
            var output = Drain(guard, [512, 178, 1800]);
            clipped = guard.ClippedSamples;
            return output;
        }

        Render(false, out var before);
        var after = Render(true, out var clipped);
        Assert.True(before > 0);
        Assert.Equal(0, clipped);
        Assert.Equal(14_400, after.Length);
        for (var index = 0; index < after.Length; index++)
            Assert.InRange(Math.Abs(after[index] - clean[index % clean.Length]), 0, 1e-6);
    }

    [Fact]
    public void ShorterCueCanInstallAfterTheTrimmedEndEntersTheOldFadeWindow()
    {
        var outgoing = Enumerable.Repeat(.2f, 40).ToArray();
        var incoming = Enumerable.Repeat(.3f, 40).ToArray();
        using var transition = new TransitionSampleProvider(
            new ChunkedSampleProvider(outgoing, 4, 1, 8), 40, crossfadeSeconds: 4);
        transition.QueueNext(new ChunkedSampleProvider(incoming, 4, 1, 8), 40);
        Assert.Equal(20, transition.Read(new float[20], 0, 20));

        Assert.True(transition.TrySetPlannedCrossfade(1, trimTrailingSeconds: 2));
        Assert.Equal(48, Drain(transition, [11]).Length);
        Assert.Equal(1, transition.LastTransitionOverlapSeconds);
    }

    [Fact]
    public void PlannedEndingSkipsSilenceAndJoinsNextTrackInSameRead()
    {
        var first = Enumerable.Repeat(.4f, 8).Concat(Enumerable.Repeat(0f, 8)).ToArray();
        using var transition = new TransitionSampleProvider(new ChunkedSampleProvider(first, 4, 1, 3), 16);
        transition.QueueNext(new ChunkedSampleProvider(Enumerable.Repeat(.7f, 8).ToArray(), 4, 1, 3), 8);
        Assert.True(transition.TrySetPlannedCrossfade(0, 2));
        var output = Drain(transition, [3, 6, 8]);
        Assert.Equal(16, output.Length);
        Assert.Equal(Enumerable.Repeat(.4f, 8).Concat(Enumerable.Repeat(.7f, 8)), output);
    }

    [Fact]
    public void RemovingNextTrackRestoresTheOriginalEnding()
    {
        var first = Enumerable.Repeat(.4f, 8).Concat(Enumerable.Repeat(0f, 8)).ToArray();
        using var transition = new TransitionSampleProvider(new ChunkedSampleProvider(first, 4, 1, 3), 16);
        transition.QueueNext(new ChunkedSampleProvider(first, 4, 1, 3), 16);
        Assert.True(transition.TrySetPlannedCrossfade(0, 2));
        transition.QueueNext(null);
        Assert.Equal(first, Drain(transition, [3, 6, 8]));
    }

    [Theory]
    [InlineData(CrossfadeCurve.Linear)]
    [InlineData(CrossfadeCurve.Smoothstep)]
    [InlineData(CrossfadeCurve.Custom)]
    public void CrossfadeUsesSelectedShapeAndKeepsItDuringAnActiveOverlap(CrossfadeCurve curve)
    {
        var shape = new CrossfadeShape { Curve = curve, IncomingPower = 2, OutgoingPower = .5 };
        using var transition = new TransitionSampleProvider(
            new ChunkedSampleProvider(Enumerable.Repeat(1f, 16).ToArray(), 4, 2, 4), 16, 1)
        { Shape = shape };
        transition.QueueNext(new ChunkedSampleProvider(Enumerable.Repeat(.5f, 16).ToArray(), 4, 2, 4), 16);
        var first = new float[10];
        Assert.Equal(10, transition.Read(first, 0, 10));
        transition.Shape = new CrossfadeShape();
        transition.CrossfadeSeconds = 0;
        var output = first.Concat(Drain(transition, [2, 4, 8])).ToArray();
        Assert.Equal(24, output.Length);
        for (var i = 0; i < 8; i++)
        {
            var gains = shape.Gains((i / 2) / 3d);
            Assert.Equal(gains.Outgoing + .5 * gains.Incoming, output[8 + i], 6);
        }
    }

    [Fact]
    public void CrossfadeClampsToVeryShortIncomingTrackWithoutDroppingTail()
    {
        var outgoing = Enumerable.Range(1, 20)
            .Select(value => value / 100f)
            .ToArray();
        var incoming = new[] { 0.7f, 0.8f, 0.9f, 1f };
        using var transition = new TransitionSampleProvider(
            new ChunkedSampleProvider(outgoing, 4, 1, 5),
            outgoing.Length,
            crossfadeSeconds: 3);
        transition.QueueNext(
            new ChunkedSampleProvider(incoming, 4, 1, 2),
            incoming.Length);

        var output = Drain(transition, [7, 3, 9]);

        Assert.Equal(20, output.Length);
        Assert.Equal(outgoing.Take(16), output.Take(16));
        Assert.Equal(outgoing[16], output[16], precision: 6);
        Assert.Equal(incoming[^1], output[^1], precision: 6);
    }

    [Fact]
    public void CrossfadeNormalizesDifferentRatesChannelsAndBitDepths()
    {
        var first = AudioDecoderFactory.Open(
            TrackFor("transition-mono-44100.wav"));
        var second = AudioDecoderFactory.Open(
            TrackFor("transition-stereo-48000.wav"));
        var target = WaveFormat.CreateIeeeFloatWaveFormat(
            48_000,
            2);
        var firstTotal = AudioDecoderFactory.TotalSamples(first, target);
        var secondTotal = AudioDecoderFactory.TotalSamples(second, target);
        const double fadeSeconds = 0.02;
        var fadeSamples = (long)(
            fadeSeconds * target.SampleRate * target.Channels);
        using var transition = new TransitionSampleProvider(
            AudioDecoderFactory.Normalize(first, target),
            firstTotal,
            fadeSeconds,
            first);
        transition.QueueNext(
            AudioDecoderFactory.Normalize(second, target),
            secondTotal,
            second);

        var output = Drain(transition, [510, 2048, 126]);

        Assert.Equal(
            firstTotal + secondTotal - fadeSamples,
            output.LongLength);
        Assert.All(
            output.Skip((int)(firstTotal - fadeSamples))
                .Take((int)fadeSamples),
            sample => Assert.True(
                Math.Abs(sample) > 0.15f,
                $"Unexpected transition silence: {sample}"));
        // The WDL resampler has a short, expected filter warm-up. Verify the
        // steady-state level rather than treating its first tap as audio loss.
        Assert.InRange(output[2_000], 0.34f, 0.36f);
        Assert.InRange(output[^1], 0.19f, 0.21f);
    }

    [Fact]
    public void EbuR128AnalyzerMeasuresGeneratedReferenceAndReplayGainTarget()
    {
        using var decoded = AudioDecoderFactory.Open(
            TrackFor("reference.wav"));
        var target = WaveFormat.CreateIeeeFloatWaveFormat(48_000, 2);

        var result = EbuR128Analyzer.Analyze(
            AudioDecoderFactory.Normalize(decoded, target),
            cancellationToken:
                TestContext.Current.CancellationToken);

        Assert.InRange(result.IntegratedLufs, -21.2, -20.9);
        Assert.InRange(result.ReplayGainDb, 2.9, 3.2);
        Assert.InRange(result.SamplePeak, 0.088, 0.089);
        Assert.Equal(96_000, result.Frames);
        Assert.Equal(17, result.BlockEnergies.Count);
    }

    [Fact]
    public void EbuR128IntegratedLoudnessAppliesRelativeGate()
    {
        var foreground = Math.Pow(10, (-20 + 0.691) / 10);
        var quiet = Math.Pow(10, (-60 + 0.691) / 10);

        var result = EbuR128Analyzer.IntegratedLoudness(
            Enumerable.Repeat(foreground, 10)
                .Concat(Enumerable.Repeat(quiet, 10))
                .ToArray());

        Assert.Equal(-20, result, precision: 8);
    }

    [Fact]
    public void TempoProcessingFeedsGaplessTransitionInOutputTime()
    {
        const int sampleRate = 48_000;
        const double speed = 1.5;
        var firstInput = Enumerable.Repeat(0.2f, sampleRate * 2).ToArray();
        var secondInput = Enumerable.Repeat(0.4f, sampleRate).ToArray();
        var first = new SoundTouchSampleProvider(
            new ChunkedSampleProvider(
                firstInput,
                sampleRate,
                1,
                997),
            firstInput.Length,
            speed,
            pitchSemitones: 0,
            preservePitch: true);
        var second = new SoundTouchSampleProvider(
            new ChunkedSampleProvider(
                secondInput,
                sampleRate,
                1,
                733),
            secondInput.Length,
            speed,
            pitchSemitones: 0,
            preservePitch: true);
        using var transition = new TransitionSampleProvider(
            first,
            first.MaximumOutputFrames);
        transition.QueueNext(
            second,
            second.MaximumOutputFrames);

        var output = Drain(transition, [257, 2048, 510]);

        Assert.Equal(
            first.MaximumOutputFrames + second.MaximumOutputFrames,
            output.LongLength);
        Assert.All(
            output.Skip(sampleRate / 4).Take(sampleRate),
            sample => Assert.True(Math.Abs(sample) > 0.05f));
    }

    private static Track TrackFor(string file) =>
        new()
        {
            Path = Path.Combine(Corpus, file),
            Title = file,
            Duration = file.Contains("44100", StringComparison.Ordinal)
                ? TimeSpan.FromMilliseconds(80)
                : TimeSpan.FromMilliseconds(30)
        };

    private static float[] Drain(
        ISampleProvider provider,
        IReadOnlyList<int> callbackSizes)
    {
        var output = new List<float>();
        var index = 0;
        while (true)
        {
            var requested = callbackSizes[index++ % callbackSizes.Count];
            requested -= requested % provider.WaveFormat.Channels;
            var buffer = new float[requested];
            var read = provider.Read(buffer, 0, buffer.Length);
            if (read == 0) break;
            output.AddRange(buffer.AsSpan(0, read).ToArray());
        }
        return output.ToArray();
    }

    private sealed class ChunkedSampleProvider(
        float[] samples,
        int sampleRate,
        int channels,
        int maximumRead) : ISampleProvider
    {
        private int _position;

        public WaveFormat WaveFormat { get; } =
            WaveFormat.CreateIeeeFloatWaveFormat(
                sampleRate,
                channels);

        public int Read(float[] buffer, int offset, int count)
        {
            var available = Math.Min(
                Math.Min(count, maximumRead),
                samples.Length - _position);
            available -= available % channels;
            if (available <= 0) return 0;
            Array.Copy(
                samples,
                _position,
                buffer,
                offset,
                available);
            _position += available;
            return available;
        }
    }

}
