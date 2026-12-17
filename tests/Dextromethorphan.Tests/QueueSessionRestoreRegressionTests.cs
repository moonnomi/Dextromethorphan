using System.Text.Json;
using Dextromethorphan.App.ViewModels;
using Dextromethorphan.Core.Models;
using Dextromethorphan.Core.Playback;

namespace Dextromethorphan.Tests;

public sealed class QueueSessionRestoreRegressionTests
{
    private static Track T(string name) => new() { Path = $@"C:\fixture\{name}.flac", Title = name, Duration = TimeSpan.FromMinutes(3) };
    private static Dictionary<string, Track> Known(params Track[] tracks) =>
        tracks.ToDictionary(t => t.Path, StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void EarlierRemoved_DuplicateOccurrenceKeepsItsOwnPositionAndRemainingDeck()
    {
        var a = T("A"); var b = T("B"); var c = T("C");
        var session = new PlaybackSessionSettings
        {
            QueuePaths = [a.Path, b.Path, c.Path, b.Path], CurrentIndex = 3,
            PositionSeconds = 47, Shuffle = true, ShuffleUpcomingIndices = [1, 0],
        };
        var restored = PlaybackSessionRestorePlan.Build(session, Known(b, c));
        Assert.Equal(2, restored.CurrentIndex);
        Assert.Equal(47, restored.PositionSeconds);
        var queue = new PlaybackQueue { Shuffle = true };
        queue.Replace(restored.Tracks, restored.CurrentIndex);
        queue.RestoreShuffleUpcomingIndices(restored.UpcomingIndices!);
        var current = queue.CurrentEntryId;
        Assert.Equal(queue.Items[0].Id, queue.PeekSuccessor()!.Id);
        Assert.Equal(b, queue.Advance());
        Assert.NotEqual(current, queue.CurrentEntryId);
        Assert.Null(queue.Advance()); // previously consumed C stays consumed
    }

    [Theory]
    [InlineData(1, 1)] // active B removed: first survivor after B (C)
    [InlineData(3, 1)] // no survivor after active D: fall back to C
    public void RemovedCurrentNeverSeeksAnotherRecording(int saved, int expected)
    {
        var a = T("A"); var b = T("B"); var c = T("C"); var d = T("D");
        var session = new PlaybackSessionSettings { QueuePaths = [a.Path, b.Path, c.Path, d.Path], CurrentIndex = saved, PositionSeconds = 89 };
        var restored = PlaybackSessionRestorePlan.Build(session, Known(a, c));
        Assert.Equal(new[] { a, c }, restored.Tracks);
        Assert.Equal(expected, restored.CurrentIndex);
        Assert.Equal(0, restored.PositionSeconds);
        var empty = PlaybackSessionRestorePlan.Build(session, Known());
        Assert.Empty(empty.Tracks);
        Assert.Equal(-1, empty.CurrentIndex);
        Assert.Equal(0, empty.PositionSeconds);
    }

    [Fact]
    public void FreshLegacyAndExhaustedShuffleDecksRemainDistinct()
    {
        var a = T("A"); var b = T("B"); var c = T("C");
        var queue = new PlaybackQueue { Shuffle = true };
        queue.Replace([a, b, c]);
        var absent = JsonSerializer.Deserialize<PlaybackSessionSettings>("{}")!;
        Assert.Null(absent.ShuffleUpcomingPaths);
        Assert.Null(absent.ShuffleUpcomingIndices);
        Assert.Equal(2, queue.UpcomingCount); // legacy session before a deck was saved: use newly built cycle
        queue.RestoreShuffleUpcoming([c.Path]);
        Assert.Equal(c, queue.Advance());
        Assert.Null(queue.Advance());
        queue.RestoreShuffleUpcoming([]);
        Assert.Null(queue.PeekSuccessor());
        queue.RestoreShuffleUpcomingIndices([]);
        Assert.Null(queue.Advance());
        queue.RepeatMode = RepeatMode.All;
        var first = queue.PeekSuccessor()!;
        Assert.NotEqual(queue.CurrentEntryId, first.Id);
        Assert.Equal(first, queue.PeekSuccessor()); // multiple views/preload peeks don't reshuffle
        Assert.Equal(first.Track, queue.Advance());
        Assert.Equal(first.Id, queue.CurrentEntryId);
    }

    [Fact]
    public void PreviousIsEnabledAtRawSlotZeroWhenShuffleHistoryCanReturnToB()
    {
        var a = T("A"); var b = T("B");
        var q = new PlaybackQueue { Shuffle = true };
        q.Replace([a, b], 1);
        q.RestoreShuffleUpcomingIndices([0]);
        Assert.Equal(a, q.Advance());
        Assert.Equal(0, q.CurrentIndex);
        Assert.True(q.HasPrevious);
        Assert.Equal(b, q.Previous());
        q.Replace([a, b], 0);
        Assert.False(q.HasPrevious);
        q.Shuffle = false;
        q.Advance();
        q.Remove(q.CurrentEntryId!.Value);
        Assert.False(q.HasPrevious); // removal promotes A; its own history entry is not a previous track
    }
}
