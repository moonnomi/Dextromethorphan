using System.Text;
using Dextromethorphan.App.ViewModels;
using Dextromethorphan.Core.Lyrics;
using Dextromethorphan.Core.Models;

namespace Dextromethorphan.Tests;

public sealed class LyricPresentationTests
{
    [Fact]
    public void WordProgressTracksAuthoritativeTimelineInBothDirections()
    {
        var word = new LyricWordViewModel(new LyricWord(
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(2),
            "hello"));

        word.UpdatePosition(TimeSpan.FromSeconds(1.75));
        Assert.Equal(0.75, word.Progress, 3);

        word.UpdatePosition(TimeSpan.FromSeconds(1.25));
        Assert.Equal(0.25, word.Progress, 3);

        word.UpdatePosition(TimeSpan.FromSeconds(3));
        Assert.Equal(1, word.Progress);
    }

    [Fact]
    public void ReducedMotionSnapsWordHighlightWithoutChangingTiming()
    {
        var word = new LyricWordViewModel(new LyricWord(
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(2),
            "hello"));

        word.UpdatePosition(TimeSpan.FromSeconds(1.01), animate: false);

        Assert.Equal(1, word.Progress);
    }

    [Fact]
    public void TimelineFollowsDuplicateTimestampsAndRewindsColorsAndWordProgress()
    {
        var lines = BuildLines("""
            [00:01.00]<00:01.00>first <00:01.50>second
            [00:01.00][tr]translation
            [00:02.00]<00:02.00>next
            [00:03.00]last
            """);
        var timeline = new LyricPlaybackTimeline(lines);

        Assert.Null(timeline.Update(TimeSpan.FromSeconds(.8), true));
        Assert.Same(lines[0], timeline.Update(TimeSpan.FromSeconds(1.25), true));
        Assert.True(lines[1].IsActive);
        Assert.True(lines[2].IsNext);
        Assert.Equal(.5, lines[0].Words[0].Progress, 3);
        Assert.Equal(0, lines[0].Words[1].Progress);
        Assert.Same(lines[0], timeline.Update(TimeSpan.FromSeconds(1.25), false));
        Assert.Equal(1, lines[0].Words[0].Progress);

        Assert.Same(lines[3], timeline.Update(TimeSpan.FromSeconds(3.25), true));
        Assert.All(lines[..3], line => Assert.True(line.IsPast));
        Assert.True(lines[2].IsPrevious);
        Assert.All(lines[0].Words, word => Assert.Equal(1, word.Progress));

        Assert.Same(lines[0], timeline.Update(TimeSpan.FromSeconds(1.75), true));
        Assert.Equal(.5, lines[0].Words[1].Progress, 3);
        Assert.False(lines[0].IsPast);
        Assert.False(lines[2].IsPast);
        Assert.False(lines[2].IsPrevious);
        Assert.True(lines[2].IsNext);
        Assert.Equal(0, lines[2].Words[0].Progress);

        Assert.Null(timeline.Update(TimeSpan.Zero, true));
        Assert.All(lines, line => Assert.False(line.IsActive || line.IsNext || line.IsPrevious || line.IsPast));
        Assert.All(lines[0].Words, word => Assert.Equal(0, word.Progress));
    }

    [Fact]
    public void AClampedTimestampDoesNotHighlightAnExpiredLine()
    {
        var lines = new[]
        {
            new LyricLineViewModel(new LyricLine(TimeSpan.Zero, TimeSpan.Zero, "Expired", [])),
            new LyricLineViewModel(new LyricLine(TimeSpan.Zero, TimeSpan.FromSeconds(1), "First visible", []))
        };
        var timeline = new LyricPlaybackTimeline(lines);

        Assert.Same(lines[1], timeline.Update(TimeSpan.Zero, true));
        Assert.False(lines[0].IsActive);
        Assert.False(lines[0].IsPast);
        Assert.Same(lines[1], timeline.Update(TimeSpan.FromMilliseconds(10), true));
        Assert.True(lines[0].IsPast);
    }

    [Fact]
    public void MaximumLengthEnhancedLyricsSupportTicksAndDistantSeeks()
    {
        const int groups = 10_000;
        var lrc = new StringBuilder();
        for (var index = 0; index < groups; index++)
        {
            var time = TimeSpan.FromMilliseconds(index * 100);
            lrc.AppendLine($"[{Tag(time)}]<{Tag(time)}>Alpha <{Tag(time + TimeSpan.FromMilliseconds(50))}>beta");
            lrc.AppendLine($"[{Tag(time)}][tr]Translation");
        }
        var lines = BuildLines(lrc.ToString());
        var timeline = new LyricPlaybackTimeline(lines);
        Assert.Equal(LrcParser.MaximumLines, lines.Length);

        var changes = 0;
        foreach (var line in lines)
        {
            line.PropertyChanged += CountChange;
            foreach (var word in line.Words) word.PropertyChanged += CountChange;
        }
        timeline.Update(TimeSpan.FromMilliseconds(500_005), true);
        changes = 0;
        for (var tick = 6; tick < 48; tick++)
            Assert.Same(lines[10_000], timeline.Update(TimeSpan.FromMilliseconds(500_000 + tick), true));
        Assert.Equal(42, changes);

        Assert.Same(lines[^2], timeline.Update(TimeSpan.FromMilliseconds(999_925), true));
        Assert.True(lines[^3].IsPrevious);
        Assert.True(lines[0].IsPast);
        Assert.Same(lines[0], timeline.Update(TimeSpan.FromMilliseconds(25), true));
        Assert.False(lines[^2].IsPast);
        Assert.Equal(0, lines[^2].Words[0].Progress);
        Assert.Equal(.5, lines[0].Words[0].Progress, 3);

        void CountChange(object? sender, System.ComponentModel.PropertyChangedEventArgs args) => changes++;
        static string Tag(TimeSpan time) => $"{(int)time.TotalMinutes:00}:{time.Seconds:00}.{time.Milliseconds:000}";
    }

    private static LyricLineViewModel[] BuildLines(string lrc) =>
        LrcParser.Parse(lrc).Lines.Select(line => new LyricLineViewModel(line)).ToArray();
}
