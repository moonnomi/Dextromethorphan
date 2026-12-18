using Dextromethorphan.App.ViewModels;
using Dextromethorphan.Core.Models;
using Dextromethorphan.Infrastructure.Audio.Dsp;
using Dextromethorphan.Infrastructure.Settings;
using Dextromethorphan.Infrastructure.Storage;
using NAudio.Wave;

namespace Dextromethorphan.Tests;

public sealed class SmartFadeTests
{
    private static double[] Flat(double db, int n = 200) => Enumerable.Repeat(db, n).ToArray();
    private static BoundaryEnvelope Boundary(double[] values, double duration = 60) =>
        new(values, values, duration, HeadPeakDb: values.Select(x => x + 4).ToArray(),
            TailPeakDb: values.Select(x => x + 4).ToArray());

    [Fact]
    public void MovingTheAttackMovesTheHandoffAndSetsDifferentRampSpans()
    {
        var tail = Boundary(Flat(-43));
        DynamicCrossfadePlan WithAttack(int bin) => SmartFadePlanner.Plan(tail,
            Boundary(Flat(-42, bin).Concat(Flat(-9, 200 - bin)).ToArray()), 4);
        var early = WithAttack(6);
        var late = WithAttack(32);
        Assert.Equal(4, early.Seconds);
        Assert.Equal(4, late.Seconds);
        var a = Assert.IsType<SmartFadeEnvelope>(early.SmartEnvelope);
        var b = Assert.IsType<SmartFadeEnvelope>(late.SmartEnvelope);
        Assert.True(a.IsValid && b.IsValid);
        Assert.True(a.InEnd * early.Seconds < b.InEnd * late.Seconds - .5);
        Assert.True(Math.Abs((b.OutEnd - b.OutStart) - (b.InEnd - b.InStart)) * late.Seconds > .2);
        Assert.Equal((1d, 0d), b.Gains(0));
        Assert.Equal((0d, 1d), b.Gains(1));
    }

    [Fact]
    public void LinesUpOppositeEndsNotTheBeginningsOfTwoArrays()
    {
        var tail = Boundary(Flat(-8, 140).Concat(Flat(-40, 60)).ToArray());
        var incoming = Boundary(Flat(-40, 20).Concat(Flat(-9, 180)).ToArray());
        var safe = SmartFadePlanner.Plan(tail, incoming, 8);
        Assert.InRange(safe.Seconds, 3.7, 4.2);
        var reversed = SmartFadePlanner.Plan(tail with {
            TailDb = tail.TailDb.Reverse().ToArray(), TailPeakDb = tail.TailPeakDb!.Reverse().ToArray()
        }, incoming, 8);
        Assert.True(reversed.Seconds < safe.Seconds - 2);
        Assert.True(SmartFadePlanner.Plan(tail with { DurationSeconds = 2 }, incoming, 8).Seconds <= .5);
    }

    [Fact]
    public void TransientPeaksPreventLongBlendsEvenWhenRmsIsQuiet()
    {
        var drums = Boundary(Flat(-48));
        var hits = Enumerable.Range(0, 200).Select(i => i % 3 == 0 ? -2d : -46d).ToArray();
        var plan = SmartFadePlanner.Plan(drums with { TailPeakDb = hits }, drums with { HeadPeakDb = hits }, 8);
        Assert.InRange(plan.Seconds, .08, .15);
        Assert.NotNull(plan.SmartEnvelope);
    }

    [Fact]
    public void ConfidentSilenceGetsPrerollButUnboundedSilenceAndCurrentTrackArePreserved()
    {
        var tail = Boundary(Flat(-7, 160).Concat(Flat(-110, 40)).ToArray());
        var head = Boundary(Flat(-110, 20).Concat(Flat(-8, 180)).ToArray());
        var trim = SmartFadePlanner.Plan(tail, head, 3, trimTrailing: true);
        Assert.Equal(1.8, trim.TrimTrailingSeconds, 6);
        Assert.Equal(.9, trim.SkipLeadingSeconds, 6);
        Assert.Equal(0, SmartFadePlanner.Plan(tail, head, 3).TrimTrailingSeconds);
        var unbounded = SmartFadePlanner.Plan(tail, Boundary(Flat(-110)), 3, trimTrailing: true);
        Assert.Equal(0, unbounded.Seconds);
        Assert.Equal(0, unbounded.SkipLeadingSeconds);
        Assert.Equal(0, unbounded.TrimTrailingSeconds);
    }

    [Fact]
    public void InvalidOrIncompatibleAnalysisRetainsConfiguredFixedDuration()
    {
        var valid = Boundary(Flat(-25));
        foreach (var bad in new[] { valid with { HeadPeakDb = null },
            valid with { HeadDb = [double.NaN] }, valid with { DurationSeconds = double.PositiveInfinity },
            valid with { WindowSeconds = .1 }, valid with { WindowSeconds = double.NaN } })
        {
            var plan = SmartFadePlanner.Plan(valid, bad, 3.75, true);
            Assert.Equal(3.75, plan.Seconds);
            Assert.Null(plan.SmartEnvelope);
            Assert.Equal(0, plan.TrimTrailingSeconds);
            Assert.Equal(0, plan.SkipLeadingSeconds);
        }
    }

    [Theory]
    [InlineData(44100)]
    [InlineData(48000)]
    public void RendersIndependentFrameAlignedGainsAcrossCallbackBoundaries(int rate)
    {
        var frames = 2 * rate;
        var fade = new SmartFadeEnvelope(.1, .92, .3, .75);
        using var mix = Mixer(rate, frames, 1, 0);
        mix.QueueNext(new StereoSource(rate, frames, 0, 1), frames * 2);
        Assert.True(mix.TryInstallPlan(mix.QueueRevision, .75, 0, null, fade));
        var output = Drain(mix);
        var overlap = rate * 3 / 4;
        Assert.Equal((2 * frames - overlap) * 2, output.Count);
        Assert.Equal(.75, mix.LastTransitionOverlapSeconds, 8);
        for (var f = 0; f < overlap; f += 23)
        {
            var i = (frames - overlap + f) * 2;
            var gains = fade.Gains(f / (double)(overlap - 1));
            // PCM output is float32: use an absolute bound, not decimal mid-point rounding.
            Assert.InRange(Math.Abs(gains.Outgoing - output[i]), 0, 1e-7);
            Assert.InRange(Math.Abs(gains.Incoming - output[i + 1]), 0, 1e-7);
        }
        Assert.Equal(0, output[^2]); Assert.Equal(1, output[^1]);
    }

    [Fact]
    public void CorrelatedFullScaleSourcesRemainBoundedWithoutFlatTopping()
    {
        const int rate = 8000, frames = 16000;
        using var mix = Mixer(rate, frames, .98f, -.98f);
        mix.ProtectMixHeadroom = true;
        mix.QueueNext(new StereoSource(rate, frames, .98f, -.98f), frames * 2);
        var shape = new SmartFadeEnvelope(.12, .92, .24, .68);
        Assert.True(mix.TryInstallPlan(mix.QueueRevision, 1, 0, null, shape));
        var guard = new GainLimiterSampleProvider(mix);
        var output = Drain(guard);
        Assert.Equal(0, guard.ClippedSamples);
        Assert.Equal(0, guard.InvalidSamples);
        Assert.InRange(output.Max(Math.Abs), .97f, .981f);
        // Smooth envelopes don't create a dropout or a step at either edge.
        for (var i = 2; i < output.Count; i += 2)
        {
            Assert.InRange(output[i], .83f, .981f);
            Assert.InRange(Math.Abs(output[i] - output[i - 2]), 0, .002f);
        }
    }

    [Fact]
    public void QueueReplacementCannotApplyOrInheritAnOldPlanAndALatePlanCannotStart()
    {
        const int rate = 8000, frames = rate * 4;
        using var mix = Mixer(rate, frames, .5f, .5f);
        mix.QueueNext(new StereoSource(rate, frames, .9f, .9f), frames * 2);
        var stale = mix.QueueRevision;
        var shape = new SmartFadeEnvelope(.1, .9, .3, .7);
        Assert.True(mix.TryInstallPlan(stale, 2, .2, null, shape));
        mix.QueueNext(new StereoSource(rate, frames, .25f, .25f), frames * 2);
        Assert.Equal(.5, mix.CrossfadeSeconds); // configured fallback, not 2s
        Assert.False(mix.TryInstallPlan(stale, 2, .2, null, shape));
        var nearEnd = new float[(frames - rate / 2) * 2];
        Assert.Equal(nearEnd.Length, mix.Read(nearEnd, 0, nearEnd.Length));
        Assert.False(mix.TryInstallPlan(mix.QueueRevision, 1, 0, null, shape));
        Assert.Equal(.25f, Drain(mix)[^1]);
        Assert.Equal(.5, mix.LastTransitionOverlapSeconds);
    }

    [Fact]
    public void ExplicitDurationSupersedesAPlanButIncidentalDspRefreshDoesNot()
    {
        const int rate = 8000, frames = rate * 4;
        using var mix = Mixer(rate, frames, .4f, .4f);
        mix.QueueNext(new StereoSource(rate, frames, .2f, .2f), frames * 2);
        var revision = mix.QueueRevision;
        Assert.True(mix.TryInstallPlan(revision, 2, 0, null, new(0, 1, .1, .8)));
        mix.SetConfiguredDuration(.75);
        Assert.Equal(2, mix.CrossfadeSeconds);
        mix.CrossfadeSeconds = .75;
        Assert.Equal(.75, mix.CrossfadeSeconds);
        Assert.False(mix.TryInstallPlan(revision, 2, 0, null, new(0, 1, .1, .8)));
    }

    [Fact]
    public void AlbumAdjacentCueAndReplayKeepTheirOriginalBoundaryBeforeAnalysis()
    {
        const int rate = 8000, frames = rate * 2;
        var track = new Track { Path = @"C:\music\a.wav", Title = "A", Album = "Set", AlbumArtist = "Artist", TrackNumber = 4 };
        var next = track with { Path = @"C:\music\b.wav", TrackNumber = 5 };
        Assert.True(SmartFadePlanner.PreserveBoundary(track, track with { }));
        Assert.True(SmartFadePlanner.PreserveBoundary(track, next));
        Assert.False(SmartFadePlanner.PreserveBoundary(track, next with { AlbumArtist = "Other" }));
        Assert.False(SmartFadePlanner.PreserveBoundary(track, next with { TrackNumber = 2 }));
        var cue = track with { Path = "set:1", CueSheetPath = "set.cue", MediaPath = "set.wav", SegmentEnd = TimeSpan.FromSeconds(3) };
        Assert.True(SmartFadePlanner.PreserveBoundary(cue, cue with { Path = "set:2", SegmentStart = TimeSpan.FromSeconds(3), SegmentEnd = TimeSpan.FromSeconds(7) }));
        using var mix = Mixer(rate, frames, 1, 0, track);
        mix.QueueNext(new StereoSource(rate, frames, 0, 1), frames * 2, track: next);
        Assert.True(mix.PreservesBoundary);
        Assert.False(mix.TryInstallPlan(mix.QueueRevision, .5, 0, null, new(0, 1, 0, 1)));
        var output = Drain(mix);
        Assert.Equal(2 * frames * 2, output.Count);
        Assert.Equal(new float[] { 1, 0, 0, 1 }, output.GetRange(frames * 2 - 2, 4));
        Assert.Equal(0, mix.LastTransitionOverlapSeconds);
    }

    [Theory]
    [InlineData(TransitionChoice.Gapless)]
    [InlineData(TransitionChoice.Crossfade)]
    [InlineData(TransitionChoice.DynamicCrossfade)]
    public async Task SwitchPersistsAndRestoresPriorModeWithoutChangingCustomCurve(TransitionChoice prior)
    {
        var token = TestContext.Current.CancellationToken;
        var temp = Directory.CreateTempSubdirectory("dxm-smart-settings-");
        try
        {
            var settings = new JsonSettingsService(new AppPaths(temp.FullName));
            await settings.InitializeAsync(token);
            await settings.UpdateAsync(x => {
                x.TransitionMode = prior == TransitionChoice.Gapless ? TransitionMode.Gapless : TransitionMode.Crossfade;
                x.CrossfadeSeconds = 3.75;
                x.CrossfadeShape = new() { DynamicEnabled = prior == TransitionChoice.DynamicCrossfade, Curve = CrossfadeCurve.Custom, IncomingPower = 2.5 };
            }, token);
            var vm = new SettingsWorkspaceViewModel(settings, null!, null!);
            vm.RevertPlayback();
            Assert.False(vm.SmartFadeEnabled);
            Assert.Equal(prior, vm.SelectedTransition);
            vm.SmartFadeEnabled = true;
            Assert.False(vm.CanChooseRegularTransition);
            Assert.False(vm.CrossfadeShape.DynamicEnabled);
            await settings.UpdateAsync(x => { x.CrossfadeShape = vm.CrossfadeShape; x.TransitionMode = TransitionMode.Crossfade; }, token);
            var reloaded = new JsonSettingsService(new AppPaths(temp.FullName));
            await reloaded.InitializeAsync(token);
            vm = new SettingsWorkspaceViewModel(reloaded, null!, null!);
            vm.RevertPlayback();
            Assert.True(vm.SmartFadeEnabled);
            Assert.Equal(prior, vm.SelectedTransition);
            vm.SmartFadeEnabled = false;
            Assert.True(vm.CanChooseRegularTransition);
            Assert.Equal(prior, vm.SelectedTransition);
            Assert.Equal(prior == TransitionChoice.DynamicCrossfade, vm.CrossfadeShape.DynamicEnabled);
            Assert.Equal(CrossfadeCurve.Custom, vm.CrossfadeCurve);
            Assert.Equal(2.5, vm.CrossfadeIncomingPower);
            Assert.Equal(3.75, vm.CrossfadeSeconds);
        }
        finally { temp.Delete(true); }
    }

    private static TransitionSampleProvider Mixer(int rate, int frames, float l, float r, Track? track = null) =>
        new(new StereoSource(rate, frames, l, r), frames * 2, .5, initialTrack: track)
        { Shape = new() { BeforeSmartFade = SmartFadeReturnMode.FixedCrossfade } };

    private static List<float> Drain(ISampleProvider source)
    {
        var result = new List<float>();
        var chunk = new float[674];
        int read;
        while ((read = source.Read(chunk, 0, chunk.Length)) > 0)
            result.AddRange(chunk.AsSpan(0, read).ToArray());
        return result;
    }

    private sealed class StereoSource(int rate, int frames, float left, float right) : ISampleProvider
    {
        private int _remaining = frames * 2;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(rate, 2);
        public int Read(float[] buffer, int offset, int count)
        {
            var n = Math.Min(count - count % 2, _remaining);
            for (var i = 0; i < n; i += 2) { buffer[offset + i] = left; buffer[offset + i + 1] = right; }
            _remaining -= n;
            return n;
        }
    }
}
