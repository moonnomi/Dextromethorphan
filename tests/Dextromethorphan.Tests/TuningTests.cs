using System.Text.RegularExpressions;
using System.Windows.Media;
using Dextromethorphan.App.UI.Tuning;
using Dextromethorphan.Core.Models;
using Dextromethorphan.Infrastructure.Audio.Dsp;
using Dextromethorphan.Infrastructure.Settings;
using Dextromethorphan.Infrastructure.Storage;
using NAudio.Wave;

namespace Dextromethorphan.Tests;

public sealed class TuningTests
{
    private const int Rate = 48_000;

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // as a record running fast or slow
    public void SpeedAndPitchTurnWithoutAGapOrALostPosition(bool keepPitch)
    {
        var mix = new TransitionSampleProvider(new Tone(Rate * 30), Rate * 30);
        var buffer = new float[Rate / 100]; // ten milliseconds
        double heard = 0;
        var quietest = double.MaxValue;
        void Play(int blocks)
        {
            for (var i = 0; i < blocks; i++)
            {
                Assert.Equal(buffer.Length, mix.Read(buffer, 0, buffer.Length));
                quietest = Math.Min(quietest, buffer.Max(Math.Abs));
                heard += buffer.Length / (double)Rate * (mix.CurrentTempo?.Speed ?? 1);
                Assert.InRange(mix.MediaSeconds, heard - .002, heard + .002);
            }
        }

        Play(50);
        Assert.Null(mix.CurrentTempo); // untouched audio stays unprocessed
        for (var speed = 1.0; speed < 2; speed += .02) { Assert.True(mix.TryRetune(speed, 0, keepPitch, out _)); Play(2); }
        for (var pitch = 0; pitch >= -6; pitch--) { Assert.True(mix.TryRetune(2, pitch, keepPitch, out _)); Play(5); }
        for (var speed = 2.0; speed > .3; speed -= .05) { Assert.True(mix.TryRetune(speed, -6, keepPitch, out _)); Play(3); }
        Assert.True(mix.TryRetune(1, 0, keepPitch, out _));
        Play(50);
        Assert.True(quietest > .2, $"the tone fell to {quietest:0.000}");
    }

    [Fact]
    public void ASongTurnedHalfwayEndsWhenItsRemainderHasPlayed()
    {
        var mix = new TransitionSampleProvider(new Tone(Rate * 4), Rate * 4);
        var ended = false;
        mix.Completed += (_, _) => ended = true;
        var buffer = new float[Rate / 10];
        for (var i = 0; i < 20; i++) mix.Read(buffer, 0, buffer.Length); // two of four seconds
        Assert.True(mix.TryRetune(2, 0, true, out _));
        long rest = 0;
        for (int read; (read = mix.Read(buffer, 0, buffer.Length)) > 0;) rest += read;
        Assert.InRange(rest / (double)Rate, .95, 1.05);
        for (var i = 0; i < 3 && !ended; i++) mix.Read(buffer, 0, buffer.Length);
        Assert.True(ended);
    }

    [Fact]
    public void TheQueuedSongFollowsOrIsPreparedAgain()
    {
        var mix = new TransitionSampleProvider(new Tone(Rate * 4), Rate * 4);
        mix.QueueNext(new Tone(Rate), Rate);
        Assert.True(mix.TryRetune(1, 0, true, out var stale));
        Assert.False(stale); // nothing to do
        Assert.True(mix.TryRetune(1.5, 0, true, out stale));
        Assert.True(stale); // it was prepared without a tempo stage
        var stage = new SoundTouchSampleProvider(new Tone(Rate), Rate, 1.5, 0, true);
        mix.QueueNext(stage, stage.MaximumOutputFrames, tempo: stage);
        Assert.True(mix.TryRetune(.5, 2, true, out stale));
        Assert.False(stale);
        Assert.Equal((.5, 2d), (stage.Speed, stage.PitchSemitones));
        Assert.True(mix.TryRetune(1, 0, true, out stale));
        Assert.True(stale); // the next song goes back to unprocessed audio
    }

    [Theory]
    [InlineData(DialKind.Speed)]
    [InlineData(DialKind.Pitch)]
    public void ADialRunsFromStopToStopWithNormalAtTheTop(DialKind kind)
    {
        Assert.Equal(0, DialScale.TurnOf(kind, DialScale.Normal(kind)), 9);
        Assert.Equal(-1, DialScale.TurnOf(kind, DialScale.Lowest(kind)), 9);
        Assert.Equal(1, DialScale.TurnOf(kind, DialScale.Highest(kind)), 9);
        foreach (var fine in new[] { false, true })
        {
            var (last, pointer) = DialScale.Feel(kind, -1.2, fine);
            Assert.Equal(DialScale.Lowest(kind), last);
            for (var hand = -1.0; hand <= 1.0001; hand += .001)
            {
                var (value, at) = DialScale.Feel(kind, hand, fine);
                Assert.True(value >= last - 1e-9 && at >= pointer - 1e-9, $"went back at {hand}");
                Assert.InRange(at, hand - .09, hand + .09);
                (last, pointer) = (value, at);
            }
            Assert.Equal(DialScale.Highest(kind), last);
        }
    }

    [Fact]
    public void PitchClicksInSemitonesAndNormalSpeedIsEasyToFind()
    {
        Assert.Equal(2, DialScale.Feel(DialKind.Pitch, 2.4 / 6, fine: false).Value);
        Assert.Equal(2.4, DialScale.Feel(DialKind.Pitch, 2.4 / 6, fine: true).Value, 9);
        Assert.Equal(1, DialScale.Feel(DialKind.Speed, .015, fine: false).Value);
        Assert.NotEqual(1, DialScale.Feel(DialKind.Speed, .015, fine: true).Value);
    }

    [Theory]
    [InlineData(DialKind.Speed, 1.03, 1, false, 1.05)]
    [InlineData(DialKind.Speed, 1.05, -1, false, 1.0)]
    [InlineData(DialKind.Speed, 1.05, 1, true, 1.06)]
    [InlineData(DialKind.Speed, 4, 1, false, 4)]
    [InlineData(DialKind.Pitch, 1.5, -1, false, 1)]
    [InlineData(DialKind.Pitch, 0, 1, true, .1)]
    [InlineData(DialKind.Pitch, -6, -1, false, -6)]
    public void StepsLandOnEvenValues(DialKind kind, double from, int direction, bool fine, double expected) =>
        Assert.Equal(expected, DialScale.Step(kind, from, direction, fine), 9);

    [Theory]
    [InlineData(DialKind.Speed, "1.37", 1.37)]
    [InlineData(DialKind.Speed, "1,37x", 1.37)]
    [InlineData(DialKind.Speed, "125%", 1.25)]
    [InlineData(DialKind.Speed, "99", 4)]
    [InlineData(DialKind.Pitch, "+2 st", 2)]
    [InlineData(DialKind.Pitch, "−3.5", -3.5)]
    [InlineData(DialKind.Pitch, "-40", -6)]
    public void TypedNumbersAreRead(DialKind kind, string text, double expected)
    {
        Assert.True(DialScale.TryRead(kind, text, out var value));
        Assert.Equal(expected, value, 9);
    }

    [Theory]
    [InlineData("")]
    [InlineData("fast")]
    [InlineData("NaN")]
    public void NonsenseIsNotRead(string text) => Assert.False(DialScale.TryRead(DialKind.Speed, text, out _));

    [Fact]
    public async Task SavedValuesAreHeldToTheRangeAndToHundredths()
    {
        var root = Directory.CreateTempSubdirectory("tuning-");
        try
        {
            var service = new JsonSettingsService(new AppPaths(root.FullName));
            await service.InitializeAsync(TestContext.Current.CancellationToken);
            // An old slider could leave 1.0035, which reads 1.00 but still processes every song.
            await service.UpdateAsync(x => (x.PlaybackSpeed, x.PitchSemitones) = (1.0034542314335058, 12), TestContext.Current.CancellationToken);
            Assert.Equal((1d, TuningRange.Semitones), (service.Current.PlaybackSpeed, service.Current.PitchSemitones));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void PlayAndPauseBalanceOnTheMiddleOfTheirDisc()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !Directory.Exists(Path.Combine(folder.FullName, "src", "Dextromethorphan.App"))) folder = folder.Parent;
        var theme = File.ReadAllText(Path.Combine(folder!.FullName, "src", "Dextromethorphan.App", "UI", "Styles", "Theme.xaml"));
        var style = theme[theme.IndexOf("x:Key=\"PrimaryTransportButton\"", StringComparison.Ordinal)..];
        var play = Geometry.Parse(Regex.Match(style, "x:Name=\"Icon\" Data=\"([^\"]+)\"").Groups[1].Value).Bounds;
        var pause = Geometry.Parse(Regex.Match(style, "Property=\"Data\" Value=\"([^\"]+)\"").Groups[1].Value).Bounds;
        Assert.InRange(play.X + play.Width / 3, 22.7, 23.3); // a triangle balances a third of the way in
        Assert.Equal(23, play.Y + play.Height / 2, 3);
        Assert.Equal(23, pause.X + pause.Width / 2, 3);
        Assert.Equal(23, pause.Y + pause.Height / 2, 3);
    }

    private sealed class Tone(int frames) : ISampleProvider
    {
        private int _frame;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(Rate, 1);
        public int Read(float[] buffer, int offset, int count)
        {
            count = Math.Min(count, frames - _frame);
            for (var i = 0; i < count; i++) buffer[offset + i] = (float)(.5 * Math.Sin(2 * Math.PI * 440 * _frame++ / Rate));
            return count;
        }
    }
}
