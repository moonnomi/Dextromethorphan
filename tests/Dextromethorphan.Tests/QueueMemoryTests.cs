using Dextromethorphan.App.ViewModels;
using Dextromethorphan.Core.Models;
using Dextromethorphan.Core.Playback;

namespace Dextromethorphan.Tests;

public sealed class QueueMemoryTests
{
    private static Track Song => new()
    {
        Path = "same.flac", Title = "Same title", Artist = "Singer", Duration = TimeSpan.FromSeconds(215)
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FiftyEditsKeepTheirExactOccurrenceOrders(bool shuffle)
    {
        var queue = new PlaybackQueue { Shuffle = shuffle };
        queue.Replace(Enumerable.Repeat(Song, 1_025));
        if (shuffle) queue.RestoreShuffleUpcomingIndices(Enumerable.Range(1, 1_024).Reverse());
        var expected = queue.PlaybackOrder.Select(item => item.Id).ToList();
        var original = expected.ToArray();
        var orders = new List<Guid[]> { original };
        for (var step = 0; step < 55; step++)
        {
            var from = step % 2 == 0 ? 13 + step : 985 - step;
            var to = step % 2 == 0 ? 840 - step : 104 + step;
            var moving = expected[from];
            queue.MoveInPlaybackOrder([moving], to);
            expected.RemoveAt(from);
            expected.Insert(from < to ? to - 1 : to, moving);
            orders.Add(expected.ToArray());
        }
        Assert.Equal(orders[^1], queue.PlaybackOrder.Select(row => row.Id));
        for (var i = 54; i >= 5; i--)
        {
            Assert.True(queue.Undo());
            Assert.Equal(orders[i], queue.PlaybackOrder.Select(row => row.Id));
        }
        Assert.False(queue.Undo());
        for (var i = 6; i < orders.Count; i++)
        {
            Assert.True(queue.Redo());
            Assert.Equal(orders[i], queue.PlaybackOrder.Select(row => row.Id));
        }
        Assert.False(queue.Redo());
        Assert.Equal(original[0], queue.CurrentEntryId);
    }

    [Fact]
    public void MetadataChangesReachSharedHistoryOnceIncludingRemovedOccurrences()
    {
        var queue = new PlaybackQueue { Shuffle = true };
        queue.Replace(Enumerable.Repeat(Song, 1_000));
        var removed = queue.Items[400].Id;
        queue.Add([Song]);
        queue.Add([Song]);
        queue.Remove(removed);
        queue.Add([Song]);
        Assert.True(queue.Undo());
        queue.UpdateMatchingTracks(t => t with { Rating = t.Rating + 1 });
        Assert.True(queue.Undo());
        Assert.Equal(1, queue.GetEntry(removed)!.Track.Rating);
        Assert.True(queue.Undo());
        Assert.All(queue.Items, row => Assert.Equal(1, row.Track.Rating));
        Assert.True(queue.Redo());
        Assert.True(queue.Redo());
        Assert.True(queue.Redo());
        Assert.Null(queue.GetEntry(removed));
        Assert.All(queue.Items, row => Assert.Equal(1, row.Track.Rating));
    }

    [Fact]
    public void ShuffledMovesDoNotCopyTheEntireQueueAndDeckOnEveryEdit()
    {
        const int size = 8_192;
        var queue = new PlaybackQueue { Shuffle = true };
        queue.Replace(Enumerable.Repeat(Song, size));
        queue.RestoreShuffleUpcomingIndices(Enumerable.Range(1, size - 1));
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 1; i <= 50; i++)
            queue.MoveInPlaybackOrder([queue.Items[i].Id], size);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        // Fifty complete snapshots alone cost over 9 MiB. Leave room for the
        // first snapshot, edited pages and temporary selection structures.
        Assert.True(allocated < 4 * 1024 * 1024, $"Allocated {allocated:N0} bytes.");
    }

    [Fact]
    public void UnchangedRowsSkipFormattingButStillNotifyAccessibleLabelChanges()
    {
        var entry = new QueueEntry(Guid.NewGuid(), Song, DateTimeOffset.UtcNow);
        var row = new QueueEntryViewModel(entry, null, 5, 5);
        var changes = new List<string?>();
        row.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        row.Update(entry, 5, 5, false, false, null);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1_000; i++) row.Update(entry, 5, 5, false, false, null);
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 1_024);
        Assert.Empty(changes);
        row.Update(entry, 1, 1, false, true, null);
        Assert.Contains(nameof(row.AutomationName), changes);
        Assert.Contains(nameof(row.ToolTipText), changes);
        changes.Clear();
        row.Update(entry, 1, 1, false, true, "unavailable");
        Assert.Contains(nameof(row.ToolTipText), changes);
        Assert.DoesNotContain(nameof(row.AutomationName), changes);
        changes.Clear();
        var renamed = entry with { Track = entry.Track with { Title = "New title" } };
        row.Update(renamed, 1, 1, false, true, "unavailable");
        Assert.Contains(nameof(row.AutomationName), changes);
        Assert.DoesNotContain(nameof(row.ToolTipText), changes);
        Assert.Contains("New title", row.AutomationName);
        changes.Clear();
        row.Update(renamed, 1, 1, false, true, null);
        Assert.Contains(nameof(row.ToolTipText), changes);
        Assert.Equal(row.AutomationName, row.ToolTipText);
    }
}
