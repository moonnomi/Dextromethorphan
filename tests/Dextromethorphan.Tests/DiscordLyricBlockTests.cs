using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using Dextromethorphan.App.ViewModels;
using Dextromethorphan.App.WindowsIntegration;
using Dextromethorphan.Core.Lyrics;
using Dextromethorphan.Core.Models;

namespace Dextromethorphan.Tests;

public sealed class DiscordLyricBlockTests
{
    [Fact]
    public void WindowsUseTrackTimeKeepTheirTextStableAndDoNotCrossGaps()
    {
        var first = Line(0, 2, "first phrase");
        var second = Line(2, 4, "second phrase");
        var timeline = new LyricPlaybackTimeline([
            first, Line(0, 2, "duet reply"), Line(0, 2, "unshared translation", LyricLineRole.Translation),
            second, Line(2, 4, "unshared romanization", LyricLineRole.Romanization),
            Line(4, 6, "third phrase"), Line(6, 9, "new verse"),
            Line(9, 13, "instrumental marker", LyricLineRole.Instrumental),
            Line(13, 16, "returning verse"), Line(16, 21, "after the boundary")
        ]);
        timeline.Update(TimeSpan.FromSeconds(1), false);
        var length = TimeSpan.FromSeconds(21);
        DiscordLyricBlock? At(double position, int window = 5) =>
            timeline.DiscordBlockAt(TimeSpan.FromSeconds(position), window, length);

        var initial = Assert.IsType<DiscordLyricBlock>(At(0));
        Assert.Equal("\u266A first phrase \u00B7 duet reply \u00B7 second phrase \u00B7 third phrase", initial.Text);
        Assert.Equal(TimeSpan.FromSeconds(5), initial.Until);
        Assert.Same(initial, At(2.5));
        Assert.Same(initial, At(4.999));
        Assert.Equal("\u266A third phrase \u00B7 new verse", At(5)!.Text);
        Assert.Equal(TimeSpan.FromSeconds(9), At(8)!.Until);
        Assert.Null(At(9));
        Assert.Null(At(11.5));
        Assert.Equal("\u266A returning verse", At(13)!.Text);
        Assert.Equal(initial, At(1.4)); // Backward committed seek selects the old window afresh.
        Assert.Null(At(-1));
        Assert.Null(At(21));
        Assert.True(first.IsActive);
        Assert.False(second.IsActive);
    }

    [Fact]
    public void DurationChangesRebuildTheWindowWithoutMovingLyricHighlight()
    {
        var timeline = new LyricPlaybackTimeline([
            Line(0, 4, "alpha"), Line(4, 7, "beta"), Line(7, 11, "gamma")
        ]);
        var end = TimeSpan.FromSeconds(11);
        var shortWindow = timeline.DiscordBlockAt(TimeSpan.FromSeconds(2), 5, end)!;
        var longWindow = timeline.DiscordBlockAt(TimeSpan.FromSeconds(2), 10, end)!;
        Assert.Equal("\u266A alpha \u00B7 beta", shortWindow.Text);
        Assert.Equal("\u266A alpha \u00B7 beta \u00B7 gamma", longWindow.Text);
        Assert.Equal(TimeSpan.FromSeconds(10), longWindow.Until);
        Assert.Equal(TimeSpan.FromSeconds(3),
            timeline.DiscordBlockAt(TimeSpan.FromSeconds(2), 10, TimeSpan.FromSeconds(3))!.Until);
        Assert.Equal("\u266A alpha",
            timeline.DiscordBlockAt(TimeSpan.FromSeconds(2), 10, TimeSpan.FromSeconds(3))!.Text);
    }

    [Fact]
    public void TimedFragmentsOfAnActiveLineCanFollowLaterWindowsWithoutCarryingAnOldVerse()
    {
        var continuous = new LyricLine(TimeSpan.Zero, TimeSpan.FromSeconds(16), "Opening, middle break ending!", [
            new(TimeSpan.Zero, TimeSpan.FromSeconds(3), "Opening, "),
            new(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(5), "middle "),
            new(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(11), "break "),
            new(TimeSpan.FromSeconds(11), TimeSpan.FromSeconds(16), "ending!")
        ]);
        var timeline = new LyricPlaybackTimeline([new(continuous), Line(16, 22, "fresh verse")]);
        var duration = TimeSpan.FromSeconds(22);
        string At(int position) => timeline.DiscordBlockAt(TimeSpan.FromSeconds(position), 5, duration)!.Text;
        Assert.Equal("\u266A Opening, middle", At(2));
        Assert.Equal("\u266A break", At(6));
        Assert.Equal("\u266A break ending!", At(11));
        Assert.Equal("\u266A ending! \u00B7 fresh verse", At(16)); // Both fit in the same window.
    }

    [Fact]
    public void EnhancedLrcKeepsUntaggedWordsBeforeTheFirstInlineTimestamp()
    {
        var parsed = LrcParser.Parse("[00:00.00]Hello <00:05.00>world\n[00:11.00]New phrase");
        var timeline = new LyricPlaybackTimeline(parsed.Lines.Select(cue => new LyricLineViewModel(cue)).ToArray());
        var length = TimeSpan.FromSeconds(15);
        Assert.Equal("\u266A Hello", timeline.DiscordBlockAt(TimeSpan.FromSeconds(2), 5, length)!.Text);
        Assert.Equal("\u266A world", timeline.DiscordBlockAt(TimeSpan.FromSeconds(7), 5, length)!.Text);
    }

    [Fact]
    public void UntaggedIntroAndLastOpenEndedWordStayActiveAcrossTheirOwnWindows()
    {
        var parsed = LrcParser.Parse("[00:00.00]Hello <00:12.00>world");
        var timeline = new LyricPlaybackTimeline(parsed.Lines.Select(cue => new LyricLineViewModel(cue)).ToArray());
        var length = TimeSpan.FromSeconds(21);
        Assert.Equal("\u266A Hello", timeline.DiscordBlockAt(TimeSpan.FromSeconds(7), 5, length)!.Text);
        Assert.Equal("\u266A world", timeline.DiscordBlockAt(TimeSpan.FromSeconds(17), 5, length)!.Text);
        Assert.Null(timeline.DiscordBlockAt(TimeSpan.FromSeconds(21), 5, length));
    }

    [Fact]
    public void OverflowingCarryInCannotCrowdOutTheNewWindowsLyrics()
    {
        var manyWords = string.Join(' ', Enumerable.Repeat("existing", 30));
        var timeline = new LyricPlaybackTimeline([Line(1, 9, manyWords), Line(9, 13, "fresh words")]);
        Assert.Equal("\u266A fresh words",
            timeline.DiscordBlockAt(TimeSpan.FromSeconds(6), 5, TimeSpan.FromSeconds(13))!.Text);
    }

    [Fact]
    public void ClipsAtWordAndTextElementBoundariesWithinTheUtf8Budget()
    {
        const string east = "\u82B1\u706B"; // Two multibyte characters.
        const string family = "\U0001F469\u200D\U0001F467";
        var word = east + family;
        var words = string.Join(' ', Enumerable.Repeat(word, 30));
        var timeline = new LyricPlaybackTimeline([Line(0, 5, words), Line(5, 10, "not sent early")]);
        var display = timeline.DiscordBlockAt(TimeSpan.Zero, 5, TimeSpan.FromSeconds(10))!.Text;
        Assert.InRange(Encoding.UTF8.GetByteCount(display), 5, 128);
        Assert.DoesNotContain("not sent early", display, StringComparison.Ordinal);
        foreach (var token in display[2..].Split(' ', StringSplitOptions.RemoveEmptyEntries))
            Assert.True(token == word || token == "\u2026");

        var unspaced = string.Concat(Enumerable.Repeat(family, 30));
        var longWord = new LyricPlaybackTimeline([Line(0, 6, unspaced)]);
        var clipped = longWord.DiscordBlockAt(TimeSpan.Zero, 5, TimeSpan.FromSeconds(6))!.Text;
        Assert.EndsWith(" \u2026", clipped, StringComparison.Ordinal);
        Assert.All(StringInfoElements(clipped[2..^2]), element => Assert.Equal(family, element));
        Assert.InRange(Encoding.UTF8.GetByteCount(clipped), 5, 128);

        var tooBigForOneCluster = new LyricPlaybackTimeline([Line(0, 6, "a" + new string('\u0301', 200))]);
        Assert.Null(tooBigForOneCluster.DiscordBlockAt(TimeSpan.Zero, 5, TimeSpan.FromSeconds(6)));
    }

    [Fact]
    public void LyricSharingMustBeOnAndBlockTextNeverPassesThroughTheLegacyClip()
    {
        var track = new Track { Path = @"C:\fixture\example.wav", Title = "Fixture", Artist = "Fixture artist" };
        var manyWords = "\u266A " + string.Join(' ', Enumerable.Repeat("phrase", 14));
        var cfg = new DiscordPresenceOptions { LyricBlocksEnabled = true, ShareTime = true };
        var when = DateTimeOffset.FromUnixTimeSeconds(1000);
        PresenceActivity Create(DiscordPresenceOptions options) =>
            PresenceActivity.Create(options, track, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), 2, when, "one line", manyWords);
        var optedOut = Create(cfg);
        Assert.Equal("Fixture artist", optedOut.State);
        Assert.False(optedOut.IsLyricBlock);
        var legacy = Create(cfg with { ShareSyncedLyric = true, LyricBlocksEnabled = false });
        Assert.Equal("\u266A one line", legacy.State);
        Assert.False(legacy.IsLyricBlock);
        var block = Create(cfg with { ShareSyncedLyric = true });
        Assert.Equal(manyWords, block.State);
        Assert.True(block.IsLyricBlock);
        Assert.True(block.IsSyncedLyric);
        Assert.Equal(optedOut with { State = manyWords, IsSyncedLyric = true, IsLyricBlock = true }, block);
    }

    [Fact]
    public async Task ExpiredPendingBlockCannotPublishAndASameTextFreshWindowWakesTheWorker()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var ct = timeout.Token;
        var writes = Channel.CreateUnbounded<PresenceActivity?>();
        var socket = new Session(writes);
        var publisher = new DiscordPresencePublisher(_ => { }, (_, _) => Task.FromResult<IPresenceSession>(socket), spacing: TimeSpan.Zero);
        var normal = new PresenceActivity("Fixture", "Fixture artist", 50, 60);
        var block = normal with { State = "\u266A repeating verse", IsSyncedLyric = true, IsLyricBlock = true };
        try
        {
            publisher.Set("123456789012345678", normal);
            Assert.Equal(normal, await writes.Reader.ReadAsync(ct));
            publisher.Set("123456789012345678", block, lyricBlockUntil: Stopwatch.GetTimestamp() - 1);
            await Task.Delay(90, ct);
            Assert.False(writes.Reader.TryPeek(out _));

            publisher.Set("123456789012345678", block, lyricBlockUntil: Stopwatch.GetTimestamp() + Stopwatch.Frequency * 10);
            Assert.Equal(block, await writes.Reader.ReadAsync(ct));
            publisher.RefreshBlockDeadline(Stopwatch.GetTimestamp() + Stopwatch.Frequency * 10);
            publisher.Set(null, null);
            Assert.Null(await writes.Reader.ReadAsync(ct));
        }
        finally { await publisher.StopAsync().WaitAsync(ct); }
    }

    private static IEnumerable<string> StringInfoElements(string text)
    {
        var enumerator = System.Globalization.StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext()) yield return enumerator.GetTextElement();
    }

    private static LyricLineViewModel Line(double start, double end, string text, LyricLineRole role = LyricLineRole.Primary) =>
        new(new LyricLine(TimeSpan.FromSeconds(start), TimeSpan.FromSeconds(end), text, []) { Role = role });

    private sealed class Session(Channel<PresenceActivity?> writes) : IPresenceSession
    {
        private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Ended => _ended.Task;
        public Task SetAsync(PresenceActivity? activity, CancellationToken cancellation) =>
            writes.Writer.WriteAsync(activity, cancellation).AsTask();
        public ValueTask DisposeAsync() { _ended.TrySetResult(); return ValueTask.CompletedTask; }
    }
}
